// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security;
using System.Security.Principal;
using System.Text;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Startup;

/// <summary>
/// Silent background cleanups through Task Scheduler: a calendar task (daily/weekly/monthly) and, when the low-disk
/// trigger is on, a periodic check task. Both run with highest privileges for the signed-in user (no UAC prompt), and
/// honour the "only when idle" / "only on AC power" settings natively.
/// </summary>
public sealed class WindowsTaskScheduler(IAppPaths paths) : IPlatformTaskScheduler
{
    internal const string CleanupTask = @"ZeloraTune\ScheduledCleanup";
    internal const string LowDiskTask = @"ZeloraTune\LowDiskCheck";

    public async Task RegisterAsync(AutomationSettings schedule, string executablePath, string arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        if (schedule.ScheduledCleanupEnabled)
            await CreateAsync(CleanupTask, BuildXml(schedule, executablePath, "--scheduled-clean", lowDisk: false), cancellationToken).ConfigureAwait(false);
        else
            await DeleteIfExistsAsync(CleanupTask, cancellationToken).ConfigureAwait(false);

        if (schedule.LowDiskSpaceTriggerEnabled)
            await CreateAsync(LowDiskTask, BuildXml(schedule, executablePath, "--low-disk-check", lowDisk: true), cancellationToken).ConfigureAwait(false);
        else
            await DeleteIfExistsAsync(LowDiskTask, cancellationToken).ConfigureAwait(false);
    }

    public async Task UnregisterAsync(CancellationToken cancellationToken = default)
    {
        await DeleteIfExistsAsync(CleanupTask, cancellationToken).ConfigureAwait(false);
        await DeleteIfExistsAsync(LowDiskTask, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IsRegisteredAsync(CancellationToken cancellationToken = default) =>
        (await SystemTool.RunAsync("schtasks.exe", ["/Query", "/TN", CleanupTask], cancellationToken: cancellationToken).ConfigureAwait(false)).Succeeded;

    internal static string BuildXml(AutomationSettings schedule, string executablePath, string arguments, bool lowDisk)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = SecurityElement.Escape(identity.Name);
        var start = DateTime.Today.Add(schedule.TimeOfDay.ToTimeSpan()).ToString("s", CultureInfo.InvariantCulture);

        var trigger = lowDisk
            ? $"""
              <TimeTrigger>
                <StartBoundary>{start}</StartBoundary>
                <Repetition><Interval>PT4H</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                <Enabled>true</Enabled>
              </TimeTrigger>
              """
            : schedule.Frequency switch
            {
                ScheduleFrequency.Daily => $"""
                    <CalendarTrigger>
                      <StartBoundary>{start}</StartBoundary>
                      <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                    </CalendarTrigger>
                    """,
                ScheduleFrequency.Monthly => $"""
                    <CalendarTrigger>
                      <StartBoundary>{start}</StartBoundary>
                      <ScheduleByMonth>
                        <DaysOfMonth><Day>{schedule.DayOfMonth}</Day></DaysOfMonth>
                        <Months><January/><February/><March/><April/><May/><June/><July/><August/><September/><October/><November/><December/></Months>
                      </ScheduleByMonth>
                    </CalendarTrigger>
                    """,
                _ => $"""
                    <CalendarTrigger>
                      <StartBoundary>{start}</StartBoundary>
                      <ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><{schedule.DayOfWeek}/></DaysOfWeek></ScheduleByWeek>
                    </CalendarTrigger>
                    """,
            };

        var idle = schedule.OnlyWhenIdle
            ? "<IdleSettings><Duration>PT10M</Duration><WaitTimeout>PT4H</WaitTimeout><StopOnIdleEnd>true</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings><RunOnlyIfIdle>true</RunOnlyIfIdle>"
            : "<RunOnlyIfIdle>false</RunOnlyIfIdle>";
        var power = schedule.OnlyOnAcPower ? "true" : "false";

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Zelora Tune with AI silent cleanup.</Description></RegistrationInfo>
              <Triggers>{trigger}</Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>{power}</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>{power}</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                {idle}
                <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(executablePath)}</Command>
                  <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private async Task CreateAsync(string name, string xml, CancellationToken cancellationToken)
    {
        var definition = await TaskDefinitionFile.CreateAsync(paths.ProtectedDataDirectory, xml, cancellationToken).ConfigureAwait(false);
        await using (definition.ConfigureAwait(false))
        {
            var result = await SystemTool.RunAsync("schtasks.exe", ["/Create", "/TN", name, "/XML", definition.Path, "/F"], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                throw new InvalidOperationException($"schtasks /Create {name} failed ({result.ExitCode}): {result.Combined}");
        }
    }

    private static async Task DeleteIfExistsAsync(string name, CancellationToken cancellationToken)
    {
        if ((await SystemTool.RunAsync("schtasks.exe", ["/Query", "/TN", name], cancellationToken: cancellationToken).ConfigureAwait(false)).Succeeded)
            await SystemTool.RunAsync("schtasks.exe", ["/Delete", "/TN", name, "/F"], cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
