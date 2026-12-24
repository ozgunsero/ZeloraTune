// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Interop;
using ZeloraTune.Platform.Windows.Setup;

namespace ZeloraTune.Platform.Windows.Services;

/// <summary>
/// Windows services through the Service Control Manager. Lists every Win32 service with its state, start type,
/// command and account; starts and stops them (system and security services are never stopped, see
/// <see cref="WindowsPerformanceBooster.IsNeverStopped"/>); registers programs as new services, either directly
/// (a real service executable) or through <see cref="ApplicationServiceHost"/>; and deletes only the services it
/// created, which carry a marker value in their registry key.
/// </summary>
public sealed partial class WindowsServiceManager : IPlatformServiceManager
{
    internal const string CreatedMarker = "ZeloraTuneCreated";
    internal const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services";
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<WindowsServiceManager> _logger;
    private readonly Func<string?> _hostExecutable;
    private readonly Func<string, bool> _isProtected;

    public WindowsServiceManager(ILogger<WindowsServiceManager> logger)
        : this(logger, DefaultHostExecutable, WindowsPerformanceBooster.IsNeverStopped)
    {
    }

    internal WindowsServiceManager(ILogger<WindowsServiceManager> logger, Func<string?> hostExecutable, Func<string, bool> isProtected)
    {
        _logger = logger;
        _hostExecutable = hostExecutable;
        _isProtected = isProtected;
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    public bool CanHostApplications => _hostExecutable() is not null;

    /// <summary>The installed copy, if no standard user can replace it (the host runs with the service's rights).</summary>
    private static string? DefaultHostExecutable()
    {
        var exe = WindowsInstallation.InstalledExecutable;
        return File.Exists(exe) && !UnelevatedProcess.IsWritableByStandardUser(exe) ? exe : null;
    }

    public Task<IReadOnlyList<SystemServiceInfo>> GetServicesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SystemServiceInfo>>(() =>
        {
            var publishers = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var result = new List<SystemServiceInfo>();
            using var root = Registry.LocalMachine.OpenSubKey(ServicesRoot);
            foreach (var service in ServiceController.GetServices())
            {
                using (service)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        result.Add(Describe(service, root, publishers));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        // Removed meanwhile, or not readable: skip it.
                    }
                }
            }

            return result.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, cancellationToken);

    private SystemServiceInfo Describe(ServiceController service, RegistryKey? root, Dictionary<string, bool> publishers)
    {
        var name = service.ServiceName;
        using var key = TryOpen(root, name);
        var command = key?.GetValue("ImagePath") as string;
        var (exe, _) = CommandLines.Split(command is null ? null : Environment.ExpandEnvironmentVariables(command));
        var delayed = key?.GetValue("DelayedAutostart") is int d && d != 0;
        var startMode = service.StartType switch
        {
            System.ServiceProcess.ServiceStartMode.Disabled => Core.Models.ServiceStartMode.Disabled,
            System.ServiceProcess.ServiceStartMode.Manual => Core.Models.ServiceStartMode.Manual,
            _ => delayed ? Core.Models.ServiceStartMode.AutomaticDelayed : Core.Models.ServiceStartMode.Automatic,
        };
        var state = service.Status switch
        {
            ServiceControllerStatus.Running => ServiceRunState.Running,
            ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
            ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => ServiceRunState.Starting,
            ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => ServiceRunState.Stopping,
            ServiceControllerStatus.Paused => ServiceRunState.Paused,
            _ => ServiceRunState.Unknown,
        };
        var created = key?.GetValue(CreatedMarker) is int marker && marker != 0;
        var hosted = created && command?.Contains(ApplicationServiceHost.ArgumentPrefix, StringComparison.OrdinalIgnoreCase) == true
            ? ApplicationServiceHost.ReadProgram(name)?.Application
            : null;
        var isProtected = _isProtected(name);
        return new SystemServiceInfo(
            name,
            service.DisplayName,
            ResolveText(key?.GetValue("Description") as string),
            state,
            startMode,
            command,
            exe,
            key?.GetValue("ObjectName") as string,
            exe is not null && IsMicrosoft(exe, publishers),
            isProtected,
            !isProtected && state == ServiceRunState.Running && service.CanStop,
            created,
            hosted);
    }

    /// <summary>Some service keys deny reading even to administrators: list those with what the SCM reports.</summary>
    internal static RegistryKey? TryOpen(RegistryKey? root, string name)
    {
        try
        {
            return root?.OpenSubKey(name);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static bool IsMicrosoft(string exe, Dictionary<string, bool> cache)
    {
        if (cache.TryGetValue(exe, out var known))
            return known;
        var result = false;
        try
        {
            result = File.Exists(exe) && FileVersionInfo.GetVersionInfo(exe).CompanyName?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (FileNotFoundException)
        {
        }

        cache[exe] = result;
        return result;
    }

    /// <summary>Descriptions are often <c>@%SystemRoot%\x.dll,-123</c> resource references.</summary>
    private static string? ResolveText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text[0] != '@')
            return string.IsNullOrWhiteSpace(text) ? null : text;
        var buffer = new char[2048];
        return NativeMethods.SHLoadIndirectString(text, buffer, (uint)buffer.Length, 0) == 0
            ? new string(buffer, 0, Array.IndexOf(buffer, '\0') is var end and >= 0 ? end : buffer.Length)
            : null;
    }

    // ---------- control ----------

    public Task<ItemResult> StartAsync(string name, CancellationToken cancellationToken = default) =>
        Task.Run(() => Control(name, service =>
        {
            if (service.Status != ServiceControllerStatus.Running)
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, ControlTimeout);
            }
        }), cancellationToken);

    public Task<ItemResult> StopAsync(string name, CancellationToken cancellationToken = default) =>
        Task.Run(() => _isProtected(name) ? Protected(name) : Control(name, Stop), cancellationToken);

    public Task<ItemResult> RestartAsync(string name, CancellationToken cancellationToken = default) =>
        Task.Run(() => _isProtected(name)
            ? Protected(name)
            : Control(name, service =>
            {
                Stop(service);
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, ControlTimeout);
            }), cancellationToken);

    private static ItemResult Protected(string name) => new(name, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Protected"));

    private static void Stop(ServiceController service)
    {
        if (service.Status is ServiceControllerStatus.Stopped)
            return;
        if (service.Status != ServiceControllerStatus.StopPending)
            service.Stop(); // dependent services are stopped first
        service.WaitForStatus(ServiceControllerStatus.Stopped, ControlTimeout);
    }

    private ItemResult Control(string name, Action<ServiceController> action)
    {
        try
        {
            using var service = new ServiceController(name);
            action(service);
            return new ItemResult(name, ItemOutcome.Succeeded);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: NativeMethods.ErrorAccessDenied })
        {
            return new ItemResult(name, ItemOutcome.AccessDenied, 0, new LocalizedMessage("Common.ErrorDetail", ex.InnerException.Message));
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: NativeMethods.ErrorServiceDoesNotExist })
        {
            return new ItemResult(name, ItemOutcome.NotFound);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return new ItemResult(name, ItemOutcome.Failed, 0, new LocalizedMessage("Services.Error.Timeout"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            LogControlFailed(name, ex);
            return new ItemResult(name, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.InnerException?.Message ?? ex.Message));
        }
    }

    // ---------- create / delete ----------

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$")]
    private static partial Regex NamePattern();

    public string? Validate(ServiceCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!NamePattern().IsMatch(request.Name ?? string.Empty))
            return "Services.Error.Name";
        if (Exists(request.Name!))
            return "Services.Error.Exists";
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 256)
            return "Services.Error.DisplayName";
        var exe = request.ExecutablePath?.Trim().Trim('"') ?? string.Empty;
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe))
            return "Services.Error.Program";
        if (string.Equals(Path.GetFileName(exe), WindowsInstallation.ExecutableName, StringComparison.OrdinalIgnoreCase))
            return "Services.Error.OwnProgram";
        if (request.Arguments?.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return "Services.Error.Arguments";
        if (request.UseHost)
        {
            if (!CanHostApplications)
                return "Services.Error.HostNeedsInstall";
            if (request.Account != ServiceAccount.LocalSystem)
                return "Services.Error.HostAccount";
            if (!string.IsNullOrWhiteSpace(request.WorkingDirectory) &&
                (!Path.IsPathFullyQualified(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory)))
                return "Services.Error.Folder";
        }

        return null;
    }

    public bool IsWritableByStandardUsers(string executablePath) => UnelevatedProcess.IsWritableByStandardUser(executablePath);

    private static bool Exists(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{name}");
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return true; // there is a key, we just may not read it
        }
    }

    /// <summary>The service's command line: the program itself, or the host that runs it.</summary>
    internal static string CommandLine(ServiceCreateRequest request, string? host)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.UseHost)
            return $"\"{host}\" {ApplicationServiceHost.ArgumentPrefix}{request.Name}";
        var exe = request.ExecutablePath.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(request.Arguments) ? $"\"{exe}\"" : $"\"{exe}\" {request.Arguments.Trim()}";
    }

    internal static string? AccountName(ServiceAccount account) => account switch
    {
        ServiceAccount.LocalService => @"NT AUTHORITY\LocalService",
        ServiceAccount.NetworkService => @"NT AUTHORITY\NetworkService",
        _ => null, // LocalSystem
    };

    public Task<ItemResult> CreateAsync(ServiceCreateRequest request, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Validate(request) is { } problem)
            return new ItemResult(request.Name, ItemOutcome.Failed, 0, new LocalizedMessage(problem));

        var host = request.UseHost ? _hostExecutable() : null;
        var startType = request.StartMode switch
        {
            Core.Models.ServiceStartMode.Disabled => NativeMethods.ServiceDisabled,
            Core.Models.ServiceStartMode.Manual => NativeMethods.ServiceDemandStart,
            _ => NativeMethods.ServiceAutoStart,
        };

        var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.ScManagerConnect | NativeMethods.ScManagerCreateService);
        if (manager == 0)
            return Win32Failure(request.Name, Marshal.GetLastPInvokeError());
        try
        {
            var service = NativeMethods.CreateService(
                manager, request.Name, request.DisplayName.Trim(), NativeMethods.ServiceAllAccess, NativeMethods.ServiceWin32OwnProcess,
                startType, NativeMethods.ServiceErrorNormal, CommandLine(request, host), null, 0, null, AccountName(request.Account), null);
            if (service == 0)
                return Win32Failure(request.Name, Marshal.GetLastPInvokeError());
            try
            {
                try
                {
                    Configure(service, request);
                    WriteRegistry(request);
                }
                catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
                {
                    // Half-made services are not left behind.
                    NativeMethods.DeleteService(service);
                    LogCreateFailed(request.Name, ex);
                    return new ItemResult(request.Name, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message));
                }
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

        LogCreated(request.Name, request.UseHost);
        if (!request.StartNow || request.StartMode == Core.Models.ServiceStartMode.Disabled)
            return new ItemResult(request.Name, ItemOutcome.Succeeded);
        var started = Control(request.Name, s =>
        {
            s.Start();
            s.WaitForStatus(ServiceControllerStatus.Running, ControlTimeout);
        });
        return started.Outcome == ItemOutcome.Succeeded
            ? started
            : new ItemResult(request.Name, ItemOutcome.Skipped, 0, new LocalizedMessage("Services.CreatedNotStarted", started.Message is { Args.Count: > 0 } m ? m.Args[0] : started.Outcome.ToString()));
    }, cancellationToken);

    private static ItemResult Win32Failure(string name, int error) => error switch
    {
        NativeMethods.ErrorAccessDenied => new ItemResult(name, ItemOutcome.AccessDenied),
        NativeMethods.ErrorServiceExists or NativeMethods.ErrorDuplicateServiceName => new ItemResult(name, ItemOutcome.Failed, 0, new LocalizedMessage("Services.Error.Exists")),
        NativeMethods.ErrorServiceMarkedForDelete => new ItemResult(name, ItemOutcome.ScheduledForReboot, 0, new LocalizedMessage("Services.Error.MarkedForDelete")),
        _ => new ItemResult(name, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", new Win32Exception(error).Message)),
    };

    /// <summary>Description, delayed start and recovery actions (restart after 5 s, 30 s and 60 s; counter reset after a day).</summary>
    private static void Configure(nint service, ServiceCreateRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            var text = Marshal.StringToHGlobalUni(request.Description.Trim());
            var info = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(info, text);
                Check(NativeMethods.ChangeServiceConfig2(service, NativeMethods.ServiceConfigDescription, info));
            }
            finally
            {
                Marshal.FreeHGlobal(info);
                Marshal.FreeHGlobal(text);
            }
        }

        if (request.StartMode == Core.Models.ServiceStartMode.AutomaticDelayed)
        {
            var info = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(info, 1);
                Check(NativeMethods.ChangeServiceConfig2(service, NativeMethods.ServiceConfigDelayedAutoStartInfo, info));
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        if (request.RestartOnFailure)
        {
            int[] delays = [5000, 30000, 60000];
            var actions = Marshal.AllocHGlobal(delays.Length * 8);
            var info = Marshal.AllocHGlobal(Marshal.SizeOf<FailureActions>());
            try
            {
                for (var i = 0; i < delays.Length; i++)
                {
                    Marshal.WriteInt32(actions, i * 8, NativeMethods.ScActionRestart);
                    Marshal.WriteInt32(actions, (i * 8) + 4, delays[i]);
                }

                Marshal.StructureToPtr(new FailureActions { ResetPeriod = 86400, ActionCount = (uint)delays.Length, Actions = actions }, info, false);
                Check(NativeMethods.ChangeServiceConfig2(service, NativeMethods.ServiceConfigFailureActions, info));
            }
            finally
            {
                Marshal.FreeHGlobal(info);
                Marshal.FreeHGlobal(actions);
            }
        }

        static void Check(bool ok)
        {
            if (!ok)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        public uint ResetPeriod;
        public nint RebootMessage;
        public nint Command;
        public uint ActionCount;
        public nint Actions;
    }

    /// <summary>The marker, and for hosted services the program to run and the host's extraction folder.</summary>
    private static void WriteRegistry(ServiceCreateRequest request)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesRoot}\{request.Name}", writable: true)
            ?? throw new IOException("The new service's registry key is missing.");
        key.SetValue(CreatedMarker, 1, RegistryValueKind.DWord);
        if (!request.UseHost)
            return;

        // The single-file host unpacks its runtime before Main: into the admin-only data folder, not %TEMP%.
        var runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZeloraTune", "runtime");
        key.SetValue("Environment", new[] { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={runtime}" }, RegistryValueKind.MultiString);
        using var parameters = key.CreateSubKey(ApplicationServiceHost.ParametersKey, writable: true);
        parameters.SetValue(ApplicationServiceHost.ApplicationValue, request.ExecutablePath.Trim().Trim('"'));
        parameters.SetValue(ApplicationServiceHost.ArgumentsValue, request.Arguments?.Trim() ?? string.Empty);
        parameters.SetValue(ApplicationServiceHost.DirectoryValue, request.WorkingDirectory?.Trim() ?? string.Empty);
        parameters.SetValue(ApplicationServiceHost.RestartValue, request.RestartOnFailure ? 1 : 0, RegistryValueKind.DWord);
    }

    public Task<ItemResult> DeleteAsync(string name, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        using (var root = Registry.LocalMachine.OpenSubKey(ServicesRoot))
        using (var key = TryOpen(root, name))
        {
            if (key is null)
                return Exists(name)
                    ? new ItemResult(name, ItemOutcome.Excluded, 0, new LocalizedMessage("Services.Error.NotOurs"))
                    : new ItemResult(name, ItemOutcome.NotFound);
            if (key.GetValue(CreatedMarker) is not int marker || marker == 0)
                return new ItemResult(name, ItemOutcome.Excluded, 0, new LocalizedMessage("Services.Error.NotOurs"));
        }

        var stopped = Control(name, Stop);
        if (stopped.Outcome is not ItemOutcome.Succeeded and not ItemOutcome.NotFound)
            LogControlFailed(name, new InvalidOperationException(stopped.Message?.Key));
        var result = DeleteService(name);
        if (result.Outcome == ItemOutcome.Succeeded)
            LogDeleted(name);
        return result;
    }, cancellationToken);

    internal static ItemResult DeleteService(string name)
    {
        var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.ScManagerConnect);
        if (manager == 0)
            return Win32Failure(name, Marshal.GetLastPInvokeError());
        try
        {
            var service = NativeMethods.OpenService(manager, name, NativeMethods.ServiceDelete);
            if (service == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                return error == NativeMethods.ErrorServiceDoesNotExist ? new ItemResult(name, ItemOutcome.NotFound) : Win32Failure(name, error);
            }

            try
            {
                return NativeMethods.DeleteService(service) ? new ItemResult(name, ItemOutcome.Succeeded) : Win32Failure(name, Marshal.GetLastPInvokeError());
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Service {Name} created (hosted: {Hosted})")]
    private partial void LogCreated(string name, bool hosted);

    [LoggerMessage(Level = LogLevel.Information, Message = "Service {Name} deleted")]
    private partial void LogDeleted(string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Creating service {Name} failed")]
    private partial void LogCreateFailed(string name, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Controlling service {Name} failed")]
    private partial void LogControlFailed(string name, Exception exception);
}

/// <summary>
/// Services that run programs through the installed executable's host. An update stops them before the executable
/// is replaced and starts them again afterwards; uninstalling deletes them, since their host is going away.
/// </summary>
internal static class HostedServices
{
    /// <summary>Names of the hosted services whose command runs <paramref name="hostExecutable"/>.</summary>
    public static IReadOnlyList<string> Find(string hostExecutable)
    {
        var names = new List<string>();
        using var root = Registry.LocalMachine.OpenSubKey(WindowsServiceManager.ServicesRoot);
        if (root is null)
            return names;
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = WindowsServiceManager.TryOpen(root, name);
            if (key?.GetValue(WindowsServiceManager.CreatedMarker) is int marker && marker != 0 &&
                key.GetValue("ImagePath") is string command &&
                command.Contains(ApplicationServiceHost.ArgumentPrefix, StringComparison.OrdinalIgnoreCase) &&
                command.Contains(hostExecutable, StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }

        return names;
    }

    /// <summary>Stops the hosted services; returns those that were running (to start again later).</summary>
    public static IReadOnlyList<string> StopAll(string hostExecutable)
    {
        var running = new List<string>();
        foreach (var name in Find(hostExecutable))
        {
            try
            {
                using var service = new ServiceController(name);
                if (service.Status is ServiceControllerStatus.Stopped)
                    continue;
                running.Add(name);
                if (service.Status != ServiceControllerStatus.StopPending)
                    service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
            {
                // Running copies are ended afterwards anyway.
            }
        }

        return running;
    }

    public static void StartAll(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            try
            {
                using var service = new ServiceController(name);
                if (service.Status == ServiceControllerStatus.Stopped)
                    service.Start();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        }
    }

    public static void DeleteAll(string hostExecutable)
    {
        foreach (var name in StopAllAndList(hostExecutable))
            WindowsServiceManager.DeleteService(name);
    }

    private static IReadOnlyList<string> StopAllAndList(string hostExecutable)
    {
        StopAll(hostExecutable);
        return Find(hostExecutable);
    }
}
