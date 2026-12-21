// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.Tests;

/// <summary>Dashboard health sections with deterministic fake data (the real machine's state would vary).</summary>
public class DashboardHealthTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly DiskHealth[] Disks =
    [
        new("Samsung SSD 990 EVO Plus 2TB", DriveMediaType.Nvme, 2000 * Gb, DiskHealthStatus.Healthy, 3, 41, 1260, 0, false),
        new("WD Elements 2620", DriveMediaType.Hdd, 4000 * Gb, DiskHealthStatus.Warning, null, null, null, null, true),
    ];

    private static readonly SecuritySummary Security =
        new([new AntivirusInfo("Windows Defender", true, true)], true, true, true, false, Now.AddDays(-3), Now.AddDays(-2));

    private sealed class FakeProbe : IPlatformHealthProbe
    {
        private long _received;

        public Task<IReadOnlyList<DiskHealth>> GetDiskHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DiskHealth>>(Disks);

        public Task<BootInfo> GetBootInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(Boot);

        public Task<HardwareSummary> GetHardwareAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HardwareSummary(
            "ASUS", "ROG Desktop",
            new CpuInfo("AMD Ryzen 7 5700X3D 8-Core Processor", 8, 16, 3000),
            [new GpuInfo("NVIDIA GeForce RTX 3080 Ti", "32.0.16.1088", 12 * Gb)],
            new MemoryInfo(2, 4, 32 * Gb, 3600),
            "ASUSTeK COMPUTER INC. ROG STRIX B450-F GAMING II", "5901", new DateOnly(2025, 10, 3)));

        public Task<IReadOnlyList<TemperatureReading>> GetTemperaturesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TemperatureReading>>(
            [
                new(TemperatureSource.Gpu, "NVIDIA GeForce RTX 3080 Ti", 62),
                new(TemperatureSource.Disk, "Samsung SSD 990 EVO Plus 2TB", 41),
            ]);

        public IReadOnlyList<NetworkAdapterInfo> GetNetworkAdapters()
        {
            _received += 2_500_000; // 2.5 MB per 2 s sample
            return [new NetworkAdapterInfo("Ethernet", NetworkKind.Ethernet, "192.168.1.20", 1_000_000_000, _received, _received / 10)];
        }

        public Task<SecuritySummary> GetSecurityAsync(CancellationToken cancellationToken = default) => Task.FromResult(Security);
    }

    private static readonly BootInfo Boot = new(Now.AddHours(-30), TimeSpan.FromHours(30),
    [
        new(Now.AddHours(-30), TimeSpan.FromSeconds(38.2)),
        new(Now.AddDays(-2), TimeSpan.FromSeconds(24)),
        new(Now.AddDays(-4), TimeSpan.FromSeconds(27)),
    ]);

    private sealed class FakeHealth : ISystemHealthService
    {
        public Task<SystemHealthSnapshot> EvaluateAsync(bool refreshJunk = false, CancellationToken cancellationToken = default)
        {
            var inputs = new HealthInputs(1000 * Gb, 80 * Gb, 6 * Gb, 11, 2, TimeSpan.FromSeconds(38.2), TimeSpan.FromHours(30), Disks, Now.AddDays(-40), Now) { Security = Security };
            return Task.FromResult(new SystemHealthSnapshot(HealthScoring.Compute(inputs), Disks, Boot, Security, 6 * Gb));
        }
    }

    private static Task<ShellFixture> StartAsync(string culture) => ShellFixture.StartAsync(culture, configure: s =>
    {
        s.AddSingleton<IPlatformHealthProbe>(new FakeProbe());
        s.AddSingleton<ISystemHealthService>(new FakeHealth());
    });

    [AvaloniaFact]
    public async Task Dashboard_shows_score_issues_and_every_section()
    {
        await using var app = await StartAsync("tr-TR");
        app.FeedDashboard();
        var dashboard = app.Services.GetRequiredService<DashboardViewModel>();
        await ShellTests.WaitUntilAsync(app, () => dashboard.HasHealth && dashboard.HardwareRows.Count > 0 && dashboard.Temperatures.Count > 0, TimeSpan.FromSeconds(10));

        // 100 − disk space 10 − junk 15 − start-up 9 − boot 5 − disk warning 15 − cleanup overdue 5 = 41.
        Assert.Equal(41, dashboard.HealthScore);
        Assert.Equal("Zayıf", dashboard.HealthGradeText);
        Assert.Equal("6 öneri puanınızı yükseltebilir.", dashboard.HealthSummaryText);
        Assert.Equal("6,00 GB gereksiz dosya güvenle temizlenebilir.", dashboard.HealthIssues.Single(i => i.Issue.Id == "junk").Text);

        Assert.Equal(2, dashboard.DiskHealthItems.Count);
        Assert.Equal("Kalan ömür %97", dashboard.DiskHealthItems[0].LifeText);
        Assert.True(dashboard.DiskHealthItems[1].IsWarning);
        Assert.Equal("38,2 sn", dashboard.LastBootDurationText);
        Assert.Contains(dashboard.HardwareRows, r => r.Value == "AMD Ryzen 7 5700X3D 8-Core Processor · 8 çekirdek / 16 iş parçacığı");
        Assert.Contains(dashboard.SecurityRows, r => r.Label == "Antivirüs" && r.Value == "Windows Defender · etkin" && r.IsGood);
        Assert.Contains(dashboard.Temperatures, t => t.ValueText == "62 °C");

        // "Fix" jumps to the page that fixes the issue.
        string? page = null, action = null;
        dashboard.NavigateRequested = (p, a) => (page, action) = (p, a);
        dashboard.HealthIssues.Single(i => i.Issue.Id == "junk").FixCommand.Execute(null);
        Assert.Equal(("Junk", "scan"), (page, action));

        app.Window.Height = 2100;
        app.Capture("dashboard-health-tr");
    }

    [AvaloniaTheory]
    [InlineData("en-US", "System health")]
    [InlineData("de-DE", "Systemzustand")]
    [InlineData("fr-FR", "Santé du système")]
    [InlineData("it-IT", "Salute del sistema")]
    public async Task Health_sections_are_localized(string culture, string title)
    {
        await using var app = await StartAsync(culture);
        var dashboard = app.Services.GetRequiredService<DashboardViewModel>();
        await ShellTests.WaitUntilAsync(app, () => dashboard.HasHealth && dashboard.HardwareRows.Count > 0, TimeSpan.FromSeconds(10));
        ShellFixture.Pump();

        var texts = app.VisibleTexts().ToList();
        Assert.Contains(title, texts);
        Assert.DoesNotContain(texts, t => t.StartsWith("Dashboard.", StringComparison.Ordinal) || t.StartsWith("Health.", StringComparison.Ordinal));
        Assert.All(dashboard.HealthIssues, i => Assert.DoesNotContain("Health.", i.Text, StringComparison.Ordinal));
    }
}
