// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Services;

/// <summary>
/// The health score: 100 minus a fixed penalty per problem found. Deterministic and explainable — every lost point
/// is listed as an issue, most expensive first, with the page that fixes it.
/// </summary>
public static class HealthScoring
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Mb = 1024L * 1024;

    /// <summary>Below this share of free space the system drive is reported as low.</summary>
    public const double LowFreeSpace = 0.10;

    /// <summary>Below this share it is critical.</summary>
    public const double CriticalFreeSpace = 0.05;

    public static HealthReport Compute(HealthInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var issues = new List<HealthIssue>();

        // Free space on the system drive: Windows Update, temp files and the page file all need room.
        if (inputs.SystemDriveTotalBytes > 0)
        {
            var free = (double)inputs.SystemDriveFreeBytes / inputs.SystemDriveTotalBytes;
            if (free < CriticalFreeSpace)
                issues.Add(new("disk-space", new LocalizedMessage("Health.Issue.DiskSpaceCritical", free), 20, new HealthAction("Storage")));
            else if (free < LowFreeSpace)
                issues.Add(new("disk-space", new LocalizedMessage("Health.Issue.DiskSpaceLow", free), 10, new HealthAction("Storage")));
        }

        // Junk that can be removed right now.
        if (inputs.ReclaimableJunkBytes is { } junk)
        {
            var penalty = junk >= 5 * Gb ? 15 : junk >= Gb ? 8 : junk >= 200 * Mb ? 3 : 0;
            if (penalty > 0)
                issues.Add(new("junk", new LocalizedMessage("Health.Issue.Junk", new ByteSize(junk)), penalty, new HealthAction("Junk", "scan")));
        }

        // Start-up load.
        var startupPenalty = Math.Min(15, (inputs.HighImpactStartupItems * 3) + Math.Max(0, inputs.EnabledStartupItems - 8));
        if (startupPenalty > 0)
            issues.Add(new("startup", new LocalizedMessage("Health.Issue.Startup", inputs.EnabledStartupItems, inputs.HighImpactStartupItems), startupPenalty, new HealthAction("Performance")));

        // Boot duration.
        if (inputs.LastBootDuration is { } boot)
        {
            if (boot > TimeSpan.FromSeconds(60))
                issues.Add(new("boot", new LocalizedMessage("Health.Issue.BootSlow", boot.TotalSeconds), 10, new HealthAction("Performance")));
            else if (boot > TimeSpan.FromSeconds(30))
                issues.Add(new("boot", new LocalizedMessage("Health.Issue.BootModerate", boot.TotalSeconds), 5, new HealthAction("Performance")));
        }

        // Disk health: a failing drive matters more than anything else (back up first).
        var worst = inputs.Disks
            .Select(d => (Disk: d, Penalty: DiskPenalty(d)))
            .Where(x => x.Penalty > 0)
            .OrderByDescending(x => x.Penalty)
            .FirstOrDefault();
        if (worst.Disk is { } disk)
        {
            var key = disk.Status == DiskHealthStatus.Unhealthy ? "Health.Issue.DiskFailing"
                : disk.Status == DiskHealthStatus.Warning ? "Health.Issue.DiskWarning"
                : "Health.Issue.DiskWorn";
            issues.Add(new("disk-health", new LocalizedMessage(key, disk.Name, disk.LifeRemainingPercent ?? 0), worst.Penalty, new HealthAction("Safety")));
        }

        // Security basics.
        if (inputs.Security is { } security)
        {
            if (security.Antivirus.Count == 0 || !security.Antivirus.Any(a => a.Enabled))
                issues.Add(new("antivirus", new LocalizedMessage("Health.Issue.AntivirusOff"), 20, null));
            else if (!security.Antivirus.Any(a => a.Enabled && a.UpToDate))
                issues.Add(new("antivirus", new LocalizedMessage("Health.Issue.AntivirusOutdated"), 8, null));
            if (security.FirewallEnabled == false)
                issues.Add(new("firewall", new LocalizedMessage("Health.Issue.FirewallOff"), 10, null));
            if (!security.UacEnabled)
                issues.Add(new("uac", new LocalizedMessage("Health.Issue.UacOff"), 10, null));
            if (security.RebootPending)
                issues.Add(new("reboot", new LocalizedMessage("Health.Issue.RebootPending"), 5, null));
            if (security.LastUpdateInstalled is { } updated && inputs.Now - updated > TimeSpan.FromDays(45))
                issues.Add(new("updates", new LocalizedMessage("Health.Issue.UpdatesOld", (int)(inputs.Now - updated).TotalDays), 8, null));
        }

        // Long uptime: pending updates and leaked resources only clear on restart.
        if (inputs.Uptime > TimeSpan.FromDays(7))
            issues.Add(new("uptime", new LocalizedMessage("Health.Issue.Uptime", (int)inputs.Uptime.TotalDays), 5, null));

        // Maintenance overdue.
        if (inputs.LastCleanup is null || inputs.Now - inputs.LastCleanup.Value > TimeSpan.FromDays(30))
            issues.Add(new("maintenance", new LocalizedMessage(inputs.LastCleanup is null ? "Health.Issue.NeverCleaned" : "Health.Issue.CleanupOverdue",
                inputs.LastCleanup is { } last ? (int)(inputs.Now - last).TotalDays : 0), 5, new HealthAction("Junk", "scan")));

        issues.Sort((a, b) => b.Penalty.CompareTo(a.Penalty));
        var score = Math.Clamp(100 - issues.Sum(i => i.Penalty), 0, 100);
        return new HealthReport(score, GradeOf(score), issues);
    }

    public static HealthGrade GradeOf(int score) => score switch
    {
        >= 90 => HealthGrade.Excellent,
        >= 75 => HealthGrade.Good,
        >= 50 => HealthGrade.Fair,
        _ => HealthGrade.Poor,
    };

    private static int DiskPenalty(DiskHealth disk) => disk switch
    {
        { Status: DiskHealthStatus.Unhealthy } => 30,
        { Status: DiskHealthStatus.Warning } => 15,
        { UncorrectedErrors: > 0 } => 15,
        { LifeRemainingPercent: <= 10 } => 15,
        { LifeRemainingPercent: <= 30 } => 5,
        _ => 0,
    };
}
