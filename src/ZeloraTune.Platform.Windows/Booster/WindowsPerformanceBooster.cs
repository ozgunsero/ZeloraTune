// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Booster;

/// <summary>
/// Live booster: trims the working sets of idle background processes (<c>K32EmptyWorkingSet</c> — pages move to the
/// standby list and come back on demand, nothing is killed) and, in Game/Work mode, temporarily stops non-essential
/// services. Stopped services are journaled to disk first, so a crash or power loss never leaves them stopped:
/// <see cref="RecoverInterruptedSessionAsync"/> restarts them on the next launch.
/// </summary>
public sealed partial class WindowsPerformanceBooster : IPlatformPerformanceBooster
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetQuota = 0x0100;
    private static readonly TimeSpan CpuSampleWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Services that must never be stopped by a boost, whatever the user lists.</summary>
    private static readonly HashSet<string> NeverStop = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "mpssvc", "BFE", "Dhcp", "Dnscache", "EventLog", "RpcSs", "RpcEptMapper", "LSM", "Power",
        "ProfSvc", "Schedule", "SamSs", "Winmgmt", "wuauserv", "TrustedInstaller", "CryptSvc", "nsi", "AudioSrv",
        "AudioEndpointBuilder", "Themes", "UserManager", "Wcmsvc", "WlanSvc", "netprofm", "NlaSvc", "SecurityHealthService",
        // Security, identity, auditing and core brokers: never switched off by a speed mode, whatever the settings say.
        "Sense", "WdNisSvc", "MDCoreSvc", "wscsvc", "SgrmBroker", "KeyIso", "VaultSvc", "Netlogon", "gpsvc", "EventSystem",
        "SENS", "BrokerInfrastructure", "DcomLaunch", "PlugPlay", "CoreMessagingRegistrar", "SystemEventsBroker",
        "TimeBrokerSvc", "StateRepository", "AppIDSvc", "Appinfo", "BDESVC", "EFS", "NgcSvc", "NgcCtnrSvc", "WbioSrvc",
        "Sysmon", "Sysmon64",
    };

    private readonly IPlatformProtectionPolicy _protection;
    private readonly ILogger<WindowsPerformanceBooster> _logger;
    private readonly string _journal;
    private readonly Lock _journalGate = new();

    public WindowsPerformanceBooster(IPlatformProtectionPolicy protection, IAppPaths paths, ILogger<WindowsPerformanceBooster> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _protection = protection;
        _logger = logger;
        // Admin-only folder: the journal decides which services get (re)started with admin rights.
        _journal = Path.Combine(paths.ProtectedDataDirectory, "boost-session.json");
    }

    public async Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default)
    {
        var first = await Task.Run(SampleCpu, cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        await Task.Delay(CpuSampleWindow, cancellationToken).ConfigureAwait(false);

        return await Task.Run<IReadOnlyList<ProcessSnapshot>>(() =>
        {
            var elapsed = stopwatch.Elapsed.TotalMilliseconds * Environment.ProcessorCount;
            var foreground = ForegroundProcessId();
            var result = new List<ProcessSnapshot>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.Id is 0 or 4)
                            continue;
                        double cpu = 0;
                        if (first.TryGetValue(process.Id, out var before))
                            cpu = Math.Clamp((process.TotalProcessorTime - before).TotalMilliseconds / elapsed * 100, 0, 100);

                        result.Add(new ProcessSnapshot(
                            process.Id,
                            process.ProcessName,
                            TryGetPath(process),
                            process.WorkingSet64,
                            process.PrivateMemorySize64,
                            Math.Round(cpu, 1),
                            process.Id == foreground,
                            _protection.IsCriticalProcess(process.ProcessName)));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // Exited meanwhile, or protected (System, csrss…).
                    }
                }
            }

            return result.OrderByDescending(p => p.WorkingSetBytes).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Services that only do background work while they run — indexing, prefetching, telemetry, error reporting,
    /// updaters, printing, media sharing — and are started again when the mode ends. Update downloads (BITS,
    /// Delivery Optimization) keep running: game stores use them.
    /// </summary>
    public IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile) => profile switch
    {
        BoostProfile.Game =>
        [
            "WSearch", "SysMain", "DiagTrack", "dmwappushservice", "diagsvc", "MapsBroker", "WerSvc", "wercplsupport", "PcaSvc",
            "TrkWks", "WMPNetworkSvc", "Spooler", "Fax", "PhoneSvc", "SEMgrSvc", "RetailDemo", "lfsvc", "wisvc",
            "edgeupdate", "gupdate", "gupdatem",
            // Idle while gaming: diagnostics, remote registry, scanners, legacy and phone/wallet/sensor services,
            // browser and vendor updaters. Xbox, network discovery, Office Click-to-Run, Windows Update and
            // input services are left alone.
            "DPS", "WdiServiceHost", "WdiSystemHost", "RemoteRegistry", "WiaRpc", "AJRouter", "lltdsvc", "Wecsvc", "pla",
            "diagnosticshub.standardcollector.service", "NetTcpPortSharing", "WalletService", "SmsRouter", "AxInstSV",
            "SensorDataService", "SensrSvc", "edgeupdatem", "MicrosoftEdgeElevationService", "AdobeARMservice",
            "MozillaMaintenance", "brave", "bravem",
        ],
        BoostProfile.Work => ["DiagTrack", "dmwappushservice", "MapsBroker", "WerSvc", "WMPNetworkSvc", "Fax", "RetailDemo", "lfsvc", "wisvc"],
        _ => [],
    };

    public IReadOnlyList<string> GetDefaultClosableApps() => BackgroundApps.DefaultGameModeApps;

    public Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run<IBoostSession>(() =>
        {
            // Close apps first: their memory is then gone before the trim, and their services can stop cleanly.
            var failures = new List<ItemResult>();
            var closed = options.Profile == BoostProfile.Game && options.AppsToClose is { Count: > 0 } apps
                ? BackgroundApps.Close(apps, options.ExcludedProcesses, _protection.IsCriticalProcess, JournalApp, failures, cancellationToken)
                : [];
            var (released, trimmed, trimFailures) = TrimWorkingSets(options, cancellationToken);
            failures.AddRange(trimFailures);
            var stopped = options.Profile == BoostProfile.Quick ? [] : StopServices(options.ServicesToSuspend, failures, holdDisabled: options.Profile == BoostProfile.Game, cancellationToken);
            LogBoost(options.Profile, trimmed, released, stopped.Count);
            var result = new BoostResult(released, trimmed, stopped, failures) { ClosedApps = closed.Select(a => a.Name).ToArray() };
            return new BoostSession(this, result, stopped, closed);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> RecoverInterruptedSessionAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var journal = ReadJournal();
            if (journal.Services.Count == 0 && journal.Apps.Count == 0)
                return [];
            var restarted = StartAll(journal.Services);
            restarted.AddRange(journal.Apps.Where(BackgroundApps.Relaunch).Select(a => a.Name));
            ClearJournal();
            LogRecovered(restarted.Count);
            return restarted;
        }, cancellationToken);

    private (long Released, int Trimmed, List<ItemResult> Failures) TrimWorkingSets(BoostOptions options, CancellationToken cancellationToken)
    {
        long released = 0;
        var trimmed = 0;
        var failures = new List<ItemResult>();
        var foreground = ForegroundProcessId();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (process.Id is 0 or 4 || process.Id == Environment.ProcessId || process.Id == foreground)
                        continue;
                    if (_protection.IsCriticalProcess(process.ProcessName) || options.ExcludedProcesses.Contains(process.ProcessName))
                        continue;
                    var before = process.WorkingSet64;
                    if (before < options.MinimumWorkingSetBytes)
                        continue;

                    var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetQuota, false, process.Id);
                    if (handle == 0)
                        continue;
                    try
                    {
                        if (!K32EmptyWorkingSet(handle))
                            continue;
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }

                    process.Refresh();
                    released += Math.Max(0, before - process.WorkingSet64);
                    trimmed++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Exited or inaccessible: nothing to trim.
                }
            }
        }

        return (released, trimmed, failures);
    }

    /// <summary>Stops the running, installed services of <paramref name="names"/> that may be stopped.</summary>
    /// <param name="names">Services to stop.</param>
    /// <param name="failures">Receives the services that were refused or failed.</param>
    /// <param name="holdDisabled">
    /// Game mode: the stopped services are also set to Disabled for the session, so that triggers and other services
    /// cannot start them again mid-game. Their start types are journaled first and restored before they are started.
    /// </param>
    /// <param name="cancellationToken">Stops issuing further stop requests.</param>
    private List<string> StopServices(IReadOnlyList<string> names, List<ItemResult> failures, bool holdDisabled, CancellationToken cancellationToken)
    {
        // All stop requests go out first, then we wait for them together: services stop in parallel.
        var stopping = new List<(string Name, ServiceController Service)>();
        var installed = InstalledServices();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!installed.Contains(name))
                continue; // e.g. Fax or an updater that is not installed on this PC
            if (IsNeverStopped(name))
            {
                failures.Add(new ItemResult(name, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Protected")));
                continue;
            }

            var service = new ServiceController(name);
            try
            {
                if (service.Status != ServiceControllerStatus.Running)
                {
                    service.Dispose();
                    continue;
                }

                if (!service.CanStop)
                {
                    failures.Add(new ItemResult(name, ItemOutcome.Skipped));
                    service.Dispose();
                    continue;
                }

                // Journal first: if we crash after stopping, the next launch restarts it.
                AppendJournal(name);
                if (holdDisabled)
                    HoldDisabled(name, service);
                service.Stop();
                stopping.Add((name, service));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                failures.Add(new ItemResult(name, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
                service.Dispose();
            }
        }

        var stopped = new List<string>();
        var deadline = DateTime.UtcNow + ServiceTimeout;
        foreach (var (name, service) in stopping)
        {
            using (service)
            {
                // Even if it is slow to stop, it was asked to: it must be started again when the session ends.
                stopped.Add(name);
                try
                {
                    var remaining = deadline - DateTime.UtcNow;
                    service.WaitForStatus(ServiceControllerStatus.Stopped, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
                {
                    failures.Add(new ItemResult(name, ItemOutcome.Skipped, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
                }
            }
        }

        return stopped;
    }

    /// <summary>
    /// The service list comes from settings; whatever it names, system and security services are refused, and so is
    /// every service Windows launches as a protected process (anti-malware and EDR products register theirs that way).
    /// </summary>
    internal static bool IsNeverStopped(string name) => NeverStop.Contains(name) || IsLaunchProtected(name);

    /// <summary><c>SERVICE_CONFIG_LAUNCH_PROTECTED</c> ≠ none. Fails closed: a service that cannot be queried is not stopped.</summary>
    private static bool IsLaunchProtected(string name)
    {
        var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.ScManagerConnect);
        if (manager == 0)
            return true;
        try
        {
            var service = NativeMethods.OpenService(manager, name, NativeMethods.ServiceQueryConfig);
            if (service == 0)
                return true;
            try
            {
                return !NativeMethods.QueryServiceConfig2(service, NativeMethods.ServiceConfigLaunchProtected, out var launchProtected, sizeof(uint), out _) ||
                       launchProtected != 0;
            }
            finally
            {
                NativeMethods.CloseServiceHandle(service);
            }
        }
        finally
        {
            NativeMethods.CloseServiceHandle(manager);
        }
    }

    private static HashSet<string> InstalledServices()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in ServiceController.GetServices())
        {
            using (service)
                names.Add(service.ServiceName);
        }

        return names;
    }

    /// <summary>Journals the start type, then sets the service to Disabled (best effort: it is stopped either way).</summary>
    private void HoldDisabled(string name, ServiceController service)
    {
        try
        {
            var original = (uint)service.StartType;
            if (original == NativeMethods.ServiceDisabled)
                return;
            UpdateJournal(j => j.StartTypes.TryAdd(name, original));
            if (!NativeMethods.SetStartType(name, NativeMethods.ServiceDisabled))
                UpdateJournal(j => j.StartTypes.Remove(name));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            LogRestartFailed(name, ex);
        }
    }

    /// <summary>Gives the services held Disabled by game mode their journaled start types back.</summary>
    private void RestoreStartTypes(IReadOnlyList<string> names)
    {
        var journal = ReadJournal();
        foreach (var name in names)
        {
            if (journal.StartTypes.TryGetValue(name, out var original) && !NativeMethods.SetStartType(name, original))
                LogRestartFailed(name, new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    /// <summary>Starts the services again (all requests first, then one shared wait); returns those that run.</summary>
    private List<string> StartAll(IReadOnlyList<string> names)
    {
        RestoreStartTypes(names);
        var starting = new List<(string Name, ServiceController Service)>();
        foreach (var name in names)
        {
            var service = new ServiceController(name);
            try
            {
                // A service that is still stopping cannot be started yet: wait for it briefly first.
                if (service.Status == ServiceControllerStatus.StopPending)
                    service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
                if (service.Status == ServiceControllerStatus.Stopped)
                    service.Start();
                starting.Add((name, service));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
            {
                LogRestartFailed(name, ex);
                service.Dispose();
            }
        }

        var running = new List<string>();
        var deadline = DateTime.UtcNow + ServiceTimeout;
        foreach (var (name, service) in starting)
        {
            using (service)
            {
                try
                {
                    var remaining = deadline - DateTime.UtcNow;
                    service.WaitForStatus(ServiceControllerStatus.Running, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                    running.Add(name);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
                {
                    LogRestartFailed(name, ex);
                }
            }
        }

        return running;
    }

    private void AppendJournal(string name) => UpdateJournal(j =>
    {
        if (!j.Services.Contains(name, StringComparer.OrdinalIgnoreCase))
            j.Services.Add(name);
    });

    private void JournalApp(ClosedApp app) => UpdateJournal(j =>
    {
        if (!j.Apps.Any(a => string.Equals(a.Path, app.Path, StringComparison.OrdinalIgnoreCase)))
            j.Apps.Add(app);
    });

    private void UpdateJournal(Action<BoostJournal> change)
    {
        lock (_journalGate)
        {
            var journal = ReadJournal();
            change(journal);
            Directory.CreateDirectory(Path.GetDirectoryName(_journal)!);
            File.WriteAllText(_journal, JsonSerializer.Serialize(journal, BoosterJsonContext.Default.BoostJournal));
        }
    }

    /// <summary>Reads the journal; also accepts the 1.0 format (a plain array of service names).</summary>
    private BoostJournal ReadJournal()
    {
        lock (_journalGate)
        {
            try
            {
                if (!File.Exists(_journal))
                    return new BoostJournal();
                var text = File.ReadAllText(_journal);
                return text.TrimStart().StartsWith('[')
                    ? new BoostJournal { Services = JsonSerializer.Deserialize(text, BoosterJsonContext.Default.ListString) ?? [] }
                    : JsonSerializer.Deserialize(text, BoosterJsonContext.Default.BoostJournal) ?? new BoostJournal();
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return new BoostJournal();
            }
        }
    }

    private void ClearJournal()
    {
        lock (_journalGate)
        {
            try
            {
                File.Delete(_journal);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Dictionary<int, TimeSpan> SampleCpu()
    {
        var samples = new Dictionary<int, TimeSpan>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    samples[process.Id] = process.TotalProcessorTime;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }

        return samples;
    }

    private static string? TryGetPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static int ForegroundProcessId()
    {
        var window = GetForegroundWindow();
        return window == 0 ? -1 : GetWindowThreadProcessId(window, out var pid) == 0 ? -1 : (int)pid;
    }

    private sealed class BoostSession(WindowsPerformanceBooster owner, BoostResult result, List<string> stopped, List<ClosedApp> closed) : IBoostSession
    {
        private bool _disposed;

        public BoostResult Result { get; } = result;

        public bool IsActive => !_disposed && (stopped.Count > 0 || closed.Count > 0);

        public ValueTask DisposeAsync()
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            return new ValueTask(Task.Run(() =>
            {
                // Services first: apps such as OneDrive expect theirs to be running when they start.
                owner.StartAll(stopped);
                foreach (var app in closed)
                    BackgroundApps.Relaunch(app);
                owner.ClearJournal();
            }));
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32EmptyWorkingSet(nint process);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Profile} boost: trimmed {Count} processes, released {Bytes} bytes, stopped {Services} services.")]
    private partial void LogBoost(BoostProfile profile, int count, long bytes, int services);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restarted {Count} services left stopped by an interrupted boost session.")]
    private partial void LogRecovered(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Service {Name} could not be restarted.")]
    private partial void LogRestartFailed(string name, Exception exception);
}

/// <summary>What an unfinished boost session changed: stopped services and closed apps, restored at next launch.</summary>
internal sealed class BoostJournal
{
    public List<string> Services { get; set; } = [];

    /// <summary>Original start types of the services game mode holds Disabled (SERVICE_AUTO_START = 2, …).</summary>
    public Dictionary<string, uint> StartTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ClosedApp> Apps { get; set; } = [];
}

[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(BoostJournal))]
internal sealed partial class BoosterJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
