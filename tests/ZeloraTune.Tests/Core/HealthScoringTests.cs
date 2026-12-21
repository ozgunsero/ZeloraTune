// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Tests.Core;

public class HealthScoringTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);
    private const long Gb = 1024L * 1024 * 1024;

    private static HealthInputs Healthy() => new(
        SystemDriveTotalBytes: 1000 * Gb,
        SystemDriveFreeBytes: 500 * Gb,
        ReclaimableJunkBytes: 50L * 1024 * 1024,
        EnabledStartupItems: 5,
        HighImpactStartupItems: 0,
        LastBootDuration: TimeSpan.FromSeconds(18),
        Uptime: TimeSpan.FromHours(6),
        Disks: [new DiskHealth("Samsung SSD 990", DriveMediaType.Nvme, 2000 * Gb, DiskHealthStatus.Healthy, 3, 41, 1200, 0, false)],
        LastCleanup: Now.AddDays(-2),
        Now: Now)
    {
        Security = new SecuritySummary([new AntivirusInfo("Windows Defender", true, true)], true, true, true, false, Now.AddDays(-5), Now.AddDays(-1)),
    };

    [Fact]
    public void A_well_kept_pc_scores_100()
    {
        var report = HealthScoring.Compute(Healthy());

        Assert.Equal(100, report.Score);
        Assert.Equal(HealthGrade.Excellent, report.Grade);
        Assert.Empty(report.Issues);
    }

    [Theory]
    [InlineData(150, null, 0)]   // 15 % free: no warning (the old limit was 20 %)
    [InlineData(100, null, 0)]   // exactly 10 %: still fine
    [InlineData(99, "Health.Issue.DiskSpaceLow", 10)]
    [InlineData(50, "Health.Issue.DiskSpaceLow", 10)]
    [InlineData(49, "Health.Issue.DiskSpaceCritical", 20)]
    public void System_drive_space_is_low_below_10_percent_and_critical_below_5(int freeGb, string? key, int penalty)
    {
        var report = HealthScoring.Compute(Healthy() with { SystemDriveFreeBytes = freeGb * Gb });
        var issue = report.Issues.SingleOrDefault(i => i.Id == "disk-space");
        Assert.Equal(key, issue?.Message.Key);
        Assert.Equal(penalty, issue?.Penalty ?? 0);
    }

    [Fact]
    public void Every_lost_point_is_explained_most_expensive_first_with_its_fix()
    {
        var inputs = Healthy() with
        {
            SystemDriveFreeBytes = 40 * Gb,          // 4 % free → -20
            ReclaimableJunkBytes = 7 * Gb,           // → -15
            EnabledStartupItems = 12,                // 4 over 8 …
            HighImpactStartupItems = 2,              // … + 2×3 → -10
            LastBootDuration = TimeSpan.FromSeconds(75), // → -10
            Uptime = TimeSpan.FromDays(9),           // → -5
            LastCleanup = null,                      // → -5
        };

        var report = HealthScoring.Compute(inputs);

        Assert.Equal(100 - 20 - 15 - 10 - 10 - 5 - 5, report.Score);
        Assert.Equal(HealthGrade.Poor, report.Grade); // 35
        Assert.Equal(["disk-space", "junk", "startup", "boot", "uptime", "maintenance"], report.Issues.Select(i => i.Id));
        Assert.Equal(new HealthAction("Junk", "scan"), report.Issues.Single(i => i.Id == "junk").Fix);
        Assert.Equal(new HealthAction("Storage"), report.Issues[0].Fix);
        Assert.Null(report.Issues.Single(i => i.Id == "uptime").Fix); // advice only
    }

    [Fact]
    public void A_failing_drive_costs_more_than_anything_else()
    {
        var failing = new DiskHealth("Old HDD", DriveMediaType.Hdd, 1000 * Gb, DiskHealthStatus.Unhealthy, null, 50, 40000, 12, false);
        var worn = new DiskHealth("Worn SSD", DriveMediaType.Ssd, 500 * Gb, DiskHealthStatus.Healthy, 95, 38, 30000, 0, false);

        var report = HealthScoring.Compute(Healthy() with { Disks = [worn, failing] });

        var issue = Assert.Single(report.Issues);
        Assert.Equal(30, issue.Penalty);
        Assert.Equal("Health.Issue.DiskFailing", issue.Message.Key);
        Assert.Equal("Old HDD", issue.Message.Args[0]);
    }

    [Fact]
    public void Security_gaps_lower_the_score()
    {
        var inputs = Healthy() with { };
        inputs = inputs with
        {
            Security = new SecuritySummary([new AntivirusInfo("Defender", false, true)], false, false, null, true, Now.AddDays(-60), null),
        };

        var report = HealthScoring.Compute(inputs);

        Assert.Equal(["antivirus", "firewall", "uac", "updates", "reboot"], report.Issues.Select(i => i.Id));
        Assert.Equal(100 - 20 - 10 - 10 - 8 - 5, report.Score);
    }

    [Theory]
    [InlineData(100, HealthGrade.Excellent)]
    [InlineData(90, HealthGrade.Excellent)]
    [InlineData(89, HealthGrade.Good)]
    [InlineData(75, HealthGrade.Good)]
    [InlineData(74, HealthGrade.Fair)]
    [InlineData(50, HealthGrade.Fair)]
    [InlineData(49, HealthGrade.Poor)]
    public void Grades_follow_the_score(int score, HealthGrade grade) => Assert.Equal(grade, HealthScoring.GradeOf(score));
}
