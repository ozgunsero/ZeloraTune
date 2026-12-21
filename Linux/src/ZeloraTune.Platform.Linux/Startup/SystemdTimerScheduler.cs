// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Startup;

/// <summary>
/// Scheduled and low-disk cleanups as systemd <b>user</b> timers (<c>~/.config/systemd/user/zeloratune-*.timer</c>):
/// they run with the user's rights — nothing is elevated — catch up after the machine was off (<c>Persistent=</c>),
/// skip battery power (<c>ConditionACPower=</c>) and run at idle CPU/IO priority.
/// </summary>
public sealed class SystemdTimerScheduler : IPlatformTaskScheduler
{
    internal const string CleanupUnit = "zeloratune-cleanup";
    internal const string LowDiskUnit = "zeloratune-lowdisk";

    private readonly string _folder;

    public SystemdTimerScheduler()
        : this(XdgDirectories.Current.SystemdUser)
    {
    }

    internal SystemdTimerScheduler(string unitFolder) => _folder = unitFolder;

    public async Task RegisterAsync(AutomationSettings schedule, string executablePath, string arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        Directory.CreateDirectory(_folder);

        await WriteAsync(CleanupUnit, schedule.ScheduledCleanupEnabled, BuildService(executablePath, "--scheduled-clean", schedule), BuildCleanupTimer(schedule), cancellationToken).ConfigureAwait(false);
        await WriteAsync(LowDiskUnit, schedule.LowDiskSpaceTriggerEnabled, BuildService(executablePath, "--low-disk-check", schedule), BuildLowDiskTimer(), cancellationToken).ConfigureAwait(false);
        await SystemctlAsync(["daemon-reload"], cancellationToken).ConfigureAwait(false);
        foreach (var (unit, enabled) in new[] { (CleanupUnit, schedule.ScheduledCleanupEnabled), (LowDiskUnit, schedule.LowDiskSpaceTriggerEnabled) })
        {
            if (enabled)
                await SystemctlAsync(["enable", "--now", unit + ".timer"], cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UnregisterAsync(CancellationToken cancellationToken = default)
    {
        foreach (var unit in new[] { CleanupUnit, LowDiskUnit })
            await RemoveAsync(unit, cancellationToken).ConfigureAwait(false);
        await SystemctlAsync(["daemon-reload"], cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsRegisteredAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(File.Exists(Path.Combine(_folder, CleanupUnit + ".timer")) || File.Exists(Path.Combine(_folder, LowDiskUnit + ".timer")));

    private async Task WriteAsync(string unit, bool enabled, string service, string timer, CancellationToken cancellationToken)
    {
        if (!enabled)
        {
            await RemoveAsync(unit, cancellationToken).ConfigureAwait(false);
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(_folder, unit + ".service"), service, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(_folder, unit + ".timer"), timer, cancellationToken).ConfigureAwait(false);
    }

    private async Task RemoveAsync(string unit, CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(_folder, unit + ".timer")))
            await SystemctlAsync(["disable", "--now", unit + ".timer"], cancellationToken).ConfigureAwait(false);
        foreach (var suffix in new[] { ".timer", ".service" })
        {
            var file = Path.Combine(_folder, unit + suffix);
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    internal static string BuildService(string executablePath, string argument, AutomationSettings schedule) =>
        $"""
        [Unit]
        Description=Zelora Tune with AI ({argument.TrimStart('-')})
        {(schedule.OnlyOnAcPower ? "ConditionACPower=true" : string.Empty)}

        [Service]
        Type=oneshot
        ExecStart={Quote(executablePath)} {argument}
        Nice=19
        IOSchedulingClass=idle
        CPUSchedulingPolicy=idle
        TimeoutStartSec=2h

        """;

    internal static string BuildCleanupTimer(AutomationSettings schedule)
    {
        var time = schedule.TimeOfDay.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var calendar = schedule.Frequency switch
        {
            ScheduleFrequency.Daily => $"*-*-* {time}",
            ScheduleFrequency.Monthly => $"*-*-{schedule.DayOfMonth.ToString("00", CultureInfo.InvariantCulture)} {time}",
            _ => $"{schedule.DayOfWeek.ToString()[..3]} *-*-* {time}",
        };
        return $"""
            [Unit]
            Description=Zelora Tune with AI scheduled cleanup

            [Timer]
            OnCalendar={calendar}
            Persistent=true
            RandomizedDelaySec=5min

            [Install]
            WantedBy=timers.target

            """;
    }

    internal static string BuildLowDiskTimer() =>
        """
        [Unit]
        Description=Zelora Tune with AI low disk space check

        [Timer]
        OnStartupSec=15min
        OnUnitActiveSec=4h

        [Install]
        WantedBy=timers.target

        """;

    /// <summary>systemd command-line quoting; '%' is a specifier and must be doubled.</summary>
    internal static string Quote(string path)
    {
        var escaped = path.Replace("%", "%%", StringComparison.Ordinal);
        return escaped.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' or ';' or '$')
            ? "\"" + escaped.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : escaped;
    }

    private static async Task SystemctlAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await LinuxTool.RunAsync("systemctl", ["--user", .. arguments], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException($"systemctl --user {string.Join(' ', arguments)} failed: {result.Combined}");
    }
}
