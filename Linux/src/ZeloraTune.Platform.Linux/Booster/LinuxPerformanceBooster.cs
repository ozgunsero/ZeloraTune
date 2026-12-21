// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux.Booster;

/// <summary>
/// Boost on Linux. Linux has no "trim another process's working set" call; the quick boost instead writes dirty pages
/// and drops clean caches (<c>sync; echo 3 &gt; drop_caches</c>) and compacts memory — as root, through the helper —
/// which helps before starting a large game. Game/Work mode stops background services (system services through the
/// helper, the user's own with <c>systemctl --user</c>), closes background apps (SIGTERM, as when the user quits
/// them), and switches the power profile to "performance" when power-profiles-daemon or tuned is present. Everything is
/// journaled first and restored when the session ends — or at the next start after a crash.
/// </summary>
public sealed partial class LinuxPerformanceBooster : IPlatformPerformanceBooster
{
    /// <summary>Prefix for user units in the service lists ("user:localsearch-3.service").</summary>
    public const string UserUnitPrefix = "user:";

    private static readonly TimeSpan CpuSampleWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Never stopped, whatever the user lists.</summary>
    private static readonly HashSet<string> NeverStop = new(StringComparer.Ordinal)
    {
        "dbus.service", "systemd-logind.service", "NetworkManager.service", "systemd-resolved.service", "polkit.service",
        "gdm.service", "sddm.service", "lightdm.service", "display-manager.service", "pipewire.service", "wireplumber.service",
        "pipewire-pulse.service", "pulseaudio.service", "bluetooth.service", "udisks2.service", "upower.service",
        "apparmor.service", "firewalld.service", "ufw.service", "wpa_supplicant.service", "iwd.service",
        "unattended-upgrades.service", "packagekit-offline-update.service", "snapd.service", "systemd-journald.service",
    };

    private readonly IPlatformProtectionPolicy _protection;
    private readonly PrivilegedHelper _helper;
    private readonly ILogger<LinuxPerformanceBooster> _logger;
    private readonly string _journal;
    private readonly Lock _journalGate = new();

    public LinuxPerformanceBooster(IPlatformProtectionPolicy protection, PrivilegedHelper helper, IAppPaths paths, ILogger<LinuxPerformanceBooster> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _protection = protection;
        _helper = helper;
        _logger = logger;
        _journal = Path.Combine(paths.ProtectedDataDirectory, "boost-session.json");
    }

    public async Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default)
    {
        var first = await Task.Run(SampleCpu, cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        await Task.Delay(CpuSampleWindow, cancellationToken).ConfigureAwait(false);

        return await Task.Run<IReadOnlyList<ProcessSnapshot>>(() =>
        {
            // USER_HZ is 100 on every supported kernel configuration.
            var elapsedTicks = stopwatch.Elapsed.TotalSeconds * 100 * Environment.ProcessorCount;
            var self = Environment.ProcessId;
            var result = new List<ProcessSnapshot>();
            foreach (var pid in ProcFs.ProcessIds())
            {
                var name = ProcFs.ProcessName(pid);
                if (name is null)
                    continue;
                var (rss, priv) = ProcFs.Memory(pid);
                if (rss == 0)
                    continue; // kernel threads
                double cpu = 0;
                if (first.TryGetValue(pid, out var before) && ProcFs.ProcessCpuTicks(pid) is { } now && elapsedTicks > 0)
                    cpu = Math.Clamp((now - before) / elapsedTicks * 100, 0, 100);
                // There is no portable "foreground window" on Wayland; the app itself stands in for it.
                result.Add(new ProcessSnapshot(pid, name, ProcFs.ExecutablePath(pid), rss, priv, Math.Round(cpu, 1), pid == self, _protection.IsCriticalProcess(name) || pid == self));
            }

            return result.OrderByDescending(p => p.WorkingSetBytes).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<int, long> SampleCpu()
    {
        var result = new Dictionary<int, long>();
        foreach (var pid in ProcFs.ProcessIds())
        {
            if (ProcFs.ProcessCpuTicks(pid) is { } ticks)
                result[pid] = ticks;
        }

        return result;
    }

    /// <summary>
    /// Indexers, package metadata refreshes, firmware/update checks and printing — all restartable and only doing
    /// background work. Units that do not exist on this distribution are skipped silently.
    /// </summary>
    public IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile) => profile switch
    {
        BoostProfile.Game =>
        [
            "user:localsearch-3.service", "user:tracker-miner-fs-3.service", "user:tracker-extract-3.service", "user:evolution-source-registry.service",
            "packagekit.service", "fwupd.service", "cups.service", "cups-browsed.service", "ModemManager.service",
            "apt-daily.timer", "apt-daily-upgrade.timer", "dnf-makecache.timer", "packagekit-refresh.timer", "man-db.timer",
            "plocate-updatedb.timer", "mlocate-updatedb.timer", "updatedb.timer", "fwupd-refresh.timer", "snapd.refresh.timer",
            "pamac-mirrorlist.timer", "archlinux-keyring-wkd-sync.timer", "logrotate.timer",
        ],
        BoostProfile.Work => ["fwupd.service", "apt-daily.timer", "dnf-makecache.timer", "packagekit-refresh.timer", "man-db.timer", "fwupd-refresh.timer"],
        _ => [],
    };

    public IReadOnlyList<string> GetDefaultClosableApps() =>
    [
        // Cloud sync
        "dropbox", "megasync", "nextcloud", "owncloud", "insync", "onedrive", "pcloud", "maestral",
        // Messengers and meetings
        "Discord", "discord", "slack", "teams-for-linux", "skypeforlinux", "zoom", "telegram-desktop", "Telegram", "signal-desktop",
        "whatsapp-for-linux", "whatsdesk", "element-desktop", "viber",
        // Remote access user interface
        "teamviewer", "anydesk",
        // Updaters / tray helpers
        "mintUpdate", "mintupdate", "update-notifier", "gnome-software", "plasma-discover", "pamac-tray",
    ];

    public Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run<IBoostSession>(async () =>
        {
            var failures = new List<ItemResult>();
            var closed = options.Profile == BoostProfile.Game && options.AppsToClose is { Count: > 0 } apps
                ? CloseApps(apps, options.ExcludedProcesses, failures, cancellationToken)
                : [];

            var released = await DropCachesAsync(failures, cancellationToken).ConfigureAwait(false);
            var stopped = options.Profile == BoostProfile.Quick
                ? []
                : await StopUnitsAsync(options.ServicesToSuspend, failures, cancellationToken).ConfigureAwait(false);
            var previousProfile = options.Profile == BoostProfile.Game ? await SetPowerProfileAsync("performance", cancellationToken).ConfigureAwait(false) : null;
            if (previousProfile is not null)
                Journal(j => j.PowerProfile = previousProfile);

            LogBoost(options.Profile, released, stopped.Count, closed.Count);
            var result = new BoostResult(released, 0, stopped, failures) { ClosedApps = closed.Select(a => a.Name).ToArray() };
            return new BoostSession(this, result, stopped, closed, previousProfile);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> RecoverInterruptedSessionAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(async () =>
        {
            var journal = ReadJournal();
            if (journal is null || (journal.Units.Count == 0 && journal.Apps.Count == 0 && journal.PowerProfile is null))
                return [];
            var restarted = await StartUnitsAsync(journal.Units, cancellationToken).ConfigureAwait(false);
            foreach (var app in journal.Apps)
                Relaunch(app);
            if (journal.PowerProfile is { } profile)
                _ = await SetPowerProfileAsync(profile, cancellationToken).ConfigureAwait(false);
            ClearJournal();
            LogRecovered(restarted.Count);
            return [.. restarted, .. journal.Apps.Select(a => a.Name)];
        }, cancellationToken);

    // ---------- memory ----------

    /// <summary>Reports the page cache released, measured from <c>/proc/meminfo</c> before and after.</summary>
    private async Task<long> DropCachesAsync(List<ItemResult> failures, CancellationToken cancellationToken)
    {
        if (!_helper.IsAvailable)
        {
            failures.Add(new ItemResult("drop-caches", ItemOutcome.AccessDenied, 0, new LocalizedMessage("Linux.HelperMissing")));
            return 0;
        }

        var (_, _, before) = ProcFs.MemoryInfo();
        var result = await _helper.RunAsync("drop-caches", [], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            failures.Add(new ItemResult("drop-caches", ItemOutcome.AccessDenied, 0, result.Denied ? result.DeniedMessage : new LocalizedMessage("Linux.HelperFailed", result.ExitCode)));
            return 0;
        }

        var (_, _, after) = ProcFs.MemoryInfo();
        return Math.Max(0, before - after);
    }

    // ---------- services ----------

    private async Task<List<string>> StopUnitsAsync(IReadOnlyList<string> units, List<ItemResult> failures, CancellationToken cancellationToken)
    {
        var stopped = new List<string>();
        var system = new List<string>();
        foreach (var raw in units.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isUser = raw.StartsWith(UserUnitPrefix, StringComparison.Ordinal);
            var unit = Normalize(isUser ? raw[UserUnitPrefix.Length..] : raw);
            if (unit is null || NeverStop.Contains(unit))
                continue;
            if (!await IsActiveAsync(unit, isUser, cancellationToken).ConfigureAwait(false))
                continue;
            if (isUser)
            {
                Journal(j => j.Units.Add(UserUnitPrefix + unit));
                var run = await LinuxTool.RunAsync("systemctl", ["--user", "stop", unit], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (run.Succeeded)
                    stopped.Add(UserUnitPrefix + unit);
                else
                    failures.Add(new ItemResult(unit, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", run.Combined)));
            }
            else
            {
                system.Add(unit);
            }
        }

        if (system.Count > 0)
        {
            // One prompt for all system units.
            Journal(j => j.Units.AddRange(system));
            var run = await _helper.RunAsync("units-stop", system, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (run.Succeeded)
            {
                stopped.AddRange(system);
            }
            else
            {
                Journal(j => j.Units.RemoveAll(system.Contains));
                failures.AddRange(system.Select(u => new ItemResult(u, ItemOutcome.AccessDenied, 0, run == HelperResult.Unavailable ? new LocalizedMessage("Linux.HelperMissing") : run.DeniedMessage)));
            }
        }

        return stopped;
    }

    private async Task<List<string>> StartUnitsAsync(IReadOnlyList<string> units, CancellationToken cancellationToken)
    {
        var started = new List<string>();
        var system = new List<string>();
        foreach (var raw in units)
        {
            if (raw.StartsWith(UserUnitPrefix, StringComparison.Ordinal))
            {
                var unit = Normalize(raw[UserUnitPrefix.Length..]);
                if (unit is null)
                    continue;
                try
                {
                    if ((await LinuxTool.RunAsync("systemctl", ["--user", "start", unit], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false)).Succeeded)
                        started.Add(unit);
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
                {
                    LogRestartFailed(unit, ex);
                }
            }
            else if (Normalize(raw) is { } unit)
            {
                system.Add(unit);
            }
        }

        if (system.Count > 0 && (await _helper.RunAsync("units-start", system, cancellationToken: cancellationToken).ConfigureAwait(false)).Succeeded)
            started.AddRange(system);
        return started;
    }

    private static async Task<bool> IsActiveAsync(string unit, bool user, CancellationToken cancellationToken)
    {
        var output = await LinuxTool.TryReadAsync("systemctl", user ? ["--user", "is-active", unit] : ["is-active", unit], TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        return output?.Trim() == "active";
    }

    /// <summary>Unit names as systemd allows them; a bare name means a .service.</summary>
    internal static string? Normalize(string unit)
    {
        var name = unit.Trim();
        if (name.Length == 0 || name.Length > 200 || name.Contains('/', StringComparison.Ordinal) || name.StartsWith('-')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '@' or ':' or '\\'))
            return null;
        return name.EndsWith(".service", StringComparison.Ordinal) || name.EndsWith(".timer", StringComparison.Ordinal) ? name : name + ".service";
    }

    // ---------- power profile ----------

    /// <summary>Sets the profile and returns the previous one, or <c>null</c> when there is no profile daemon.</summary>
    private static async Task<string?> SetPowerProfileAsync(string profile, CancellationToken cancellationToken)
    {
        if (LinuxTool.Exists("powerprofilesctl"))
        {
            var current = (await LinuxTool.TryReadAsync("powerprofilesctl", ["get"], TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))?.Trim();
            if (current is null || current == profile)
                return null;
            var set = await LinuxTool.TryReadAsync("powerprofilesctl", ["set", profile], TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return set is null ? null : current;
        }

        return null;
    }

    // ---------- apps ----------

    private List<ClosedLinuxApp> CloseApps(IReadOnlyList<string> names, IReadOnlySet<string> excluded, List<ItemResult> failures, CancellationToken cancellationToken)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        var uid = LibC.UserId;
        var closed = new List<ClosedLinuxApp>();
        var targets = ProcFs.ProcessIds()
            .Select(pid => (Pid: pid, Name: ProcFs.ProcessName(pid)))
            .Where(p => p.Name is not null && wanted.Contains(p.Name) && !excluded.Contains(p.Name) && !_protection.IsCriticalProcess(p.Name))
            .Where(p => uid is null || ProcFs.OwnerUid(p.Pid) == uid)
            .ToList();

        // Only the main process of each app is relaunched (Electron apps run many processes of the same name).
        foreach (var group in targets.GroupBy(t => t.Name!))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var main = group.OrderBy(t => t.Pid).First();
            var app = Describe(main.Pid, group.Key);
            if (app is not null)
                Journal(j => j.Apps.Add(app));
            foreach (var (pid, _) in group)
                _ = LibC.Kill(pid, LibC.SigTerm);
            var deadline = DateTime.UtcNow + CloseTimeout;
            while (DateTime.UtcNow < deadline && group.Any(p => ProcFs.ProcessName(p.Pid) == group.Key))
                Thread.Sleep(200);
            if (group.Any(p => ProcFs.ProcessName(p.Pid) == group.Key))
            {
                failures.Add(new ItemResult(group.Key, ItemOutcome.Locked));
                continue;
            }

            if (app is not null)
                closed.Add(app);
        }

        return closed;
    }

    /// <summary>What it takes to start the app again: its command line, or <c>flatpak run</c> for sandboxed apps.</summary>
    private static ClosedLinuxApp? Describe(int pid, string name)
    {
        var flatpakInfo = ProcFs.Read($"/proc/{pid}/root/.flatpak-info");
        if (flatpakInfo is not null)
        {
            var id = flatpakInfo.Split('\n').FirstOrDefault(l => l.StartsWith("name=", StringComparison.Ordinal))?[5..].Trim();
            return id is null ? null : new ClosedLinuxApp(name, "flatpak", ["run", id]);
        }

        var command = ProcFs.CommandLine(pid);
        var exe = ProcFs.ExecutablePath(pid);
        if (command.Count == 0 || exe is null)
            return null;
        return new ClosedLinuxApp(name, exe, command.Skip(1).ToList());
    }

    private static void Relaunch(ClosedLinuxApp app)
    {
        try
        {
            var path = app.Executable == "flatpak" ? LinuxTool.Find("flatpak") : app.Executable;
            if (path is null || !File.Exists(path))
                return;
            var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = XdgDirectories.Current.Home };
            foreach (var argument in app.Arguments)
                start.ArgumentList.Add(argument);
            using var _ = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    // ---------- journal ----------

    private void Journal(Action<LinuxBoostJournal> change)
    {
        lock (_journalGate)
        {
            var journal = ReadJournal() ?? new LinuxBoostJournal();
            change(journal);
            Directory.CreateDirectory(Path.GetDirectoryName(_journal)!);
            File.WriteAllText(_journal, JsonSerializer.Serialize(journal, LinuxBoosterJsonContext.Default.LinuxBoostJournal));
        }
    }

    private LinuxBoostJournal? ReadJournal()
    {
        try
        {
            return File.Exists(_journal) ? JsonSerializer.Deserialize(File.ReadAllText(_journal), LinuxBoosterJsonContext.Default.LinuxBoostJournal) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class BoostSession(LinuxPerformanceBooster owner, BoostResult result, List<string> stopped, List<ClosedLinuxApp> closed, string? powerProfile) : IBoostSession
    {
        private bool _disposed;

        public BoostResult Result { get; } = result;

        public bool IsActive => !_disposed && (stopped.Count > 0 || closed.Count > 0 || powerProfile is not null);

        public ValueTask DisposeAsync()
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            return new ValueTask(Task.Run(async () =>
            {
                await owner.StartUnitsAsync(stopped, CancellationToken.None).ConfigureAwait(false);
                foreach (var app in closed)
                    Relaunch(app);
                if (powerProfile is not null)
                    _ = await SetPowerProfileAsync(powerProfile, CancellationToken.None).ConfigureAwait(false);
                owner.ClearJournal();
            }));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Profile} boost: released {Bytes} bytes of cache, stopped {Units} units, closed {Apps} apps.")]
    private partial void LogBoost(BoostProfile profile, long bytes, int units, int apps);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restarted {Count} units left stopped by an interrupted boost session.")]
    private partial void LogRecovered(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unit {Name} could not be restarted.")]
    private partial void LogRestartFailed(string name, Exception exception);
}

/// <summary>An app closed for game mode and how to start it again.</summary>
public sealed record ClosedLinuxApp(string Name, string Executable, List<string> Arguments);

/// <summary>What an unfinished boost session changed.</summary>
internal sealed class LinuxBoostJournal
{
    public List<string> Units { get; set; } = [];

    public List<ClosedLinuxApp> Apps { get; set; } = [];

    public string? PowerProfile { get; set; }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(LinuxBoostJournal))]
internal sealed partial class LinuxBoosterJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
