// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels.Debloat;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Debloat;

namespace ZeloraTune.App.Tests;

/// <summary>
/// The debloat page end to end with an in-memory service (the real tweaks are covered against a sandbox registry in
/// the core tests): live states, presets, pending changes, confirmation, restore point, apply/revert, Explorer
/// restart and app removal.
/// </summary>
public sealed class DebloatPageTests
{
    private sealed class FakeRestorePoints : IPlatformRestorePointService
    {
        public int Calls { get; private set; }

        public bool IsSupported => true;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new RestorePointResult(true, Calls, null));
        }

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>([]);
    }

    /// <summary>The real catalog with states kept in memory.</summary>
    private sealed class FakeDebloat : IDebloatService
    {
        public Dictionary<string, DebloatState> States { get; } =
            new WindowsDebloatService(Microsoft.Extensions.Logging.Abstractions.NullLogger<WindowsDebloatService>.Instance).Rules
                .ToDictionary(r => r.Id, r => r.Id == "Recall" ? DebloatState.NotAvailable : DebloatState.NotApplied);

        public List<DebloatChange> Applied { get; } = [];

        public List<string> RemovedFamilies { get; } = [];

        public bool? Deprovisioned { get; private set; }

        public int ExplorerRestarts { get; private set; }

        public bool IsSupported => true;

        public IReadOnlyList<DebloatRuleInfo> Rules { get; } =
            new WindowsDebloatService(Microsoft.Extensions.Logging.Abstractions.NullLogger<WindowsDebloatService>.Instance).Rules;

        public Task<IReadOnlyList<DebloatRuleItem>> InspectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DebloatRuleItem>>([.. Rules.Select(r => new DebloatRuleItem(r, States[r.Id]))]);

        public IReadOnlyList<ArtifactReference> GetBackupArtifacts(IReadOnlyCollection<DebloatChange> changes) => [];

        public Task<IReadOnlyList<DebloatChangeResult>> ApplyAsync(IReadOnlyList<DebloatChange> changes, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Applied.AddRange(changes);
            foreach (var change in changes)
                States[change.RuleId] = change.Apply ? DebloatState.Applied : DebloatState.NotApplied;
            return Task.FromResult<IReadOnlyList<DebloatChangeResult>>([.. changes.Select(c => new DebloatChangeResult(c.RuleId, c.Apply, ItemOutcome.Succeeded, States[c.RuleId]))]);
        }

        public Task<IReadOnlyList<AppxBloatPackage>> FindPackagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AppxBloatPackage>>(
            [
                new("Microsoft.BingNews", "Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews_4.1_x64__8wekyb3d8bbwe", "Microsoft News", "Microsoft Corporation", "4.1", AppxBloatCategory.SafeToRemove, true),
                new("Clipchamp.Clipchamp", "Clipchamp.Clipchamp_yxz26nhyzhsrt", "Clipchamp.Clipchamp_3.0_neutral__yxz26nhyzhsrt", "Microsoft Clipchamp", "Microsoft Corporation", "3.0", AppxBloatCategory.SafeToRemove, false),
                new("Microsoft.XboxGamingOverlay", "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe", "Microsoft.XboxGamingOverlay_7.2_x64__8wekyb3d8bbwe", "Xbox Game Bar", "Microsoft Corporation", "7.2", AppxBloatCategory.Caution, true),
            ]);

        public Task<IReadOnlyList<ItemResult>> RemovePackagesAsync(IReadOnlyList<AppxBloatPackage> packages, bool deprovision, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Deprovisioned = deprovision;
            RemovedFamilies.AddRange(packages.Select(p => p.FamilyName));
            return Task.FromResult<IReadOnlyList<ItemResult>>([.. packages.Select(p => new ItemResult(p.FamilyName, ItemOutcome.Succeeded))]);
        }

        public bool OpenStorePage(string familyName) => true;

        public Task<bool> RestartExplorerAsync(CancellationToken cancellationToken = default)
        {
            ExplorerRestarts++;
            return Task.FromResult(true);
        }
    }

    /// <summary>Fictional auto-starts of every kind; the debloat page shows only the hidden ones (services, tasks).</summary>
    private sealed class FakeStartup : IPlatformStartupManager
    {
        public List<StartupEntry> Entries { get; } =
        [
            Entry("svc", "Fabrikam Update Service", StartupLocationKind.Service, "FabrikamUpdate"),
            Entry("task", "Contoso Tray Launcher", StartupLocationKind.ScheduledTask, @"\Contoso Tray Launcher"),
            Entry("run", "Litware Chat", StartupLocationKind.RegistryRun, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run"),
        ];

        public List<(string Id, bool Enabled)> Changes { get; } = [];

        private static StartupEntry Entry(string id, string name, StartupLocationKind kind, string detail) =>
            new(id, name, $@"C:\Program Files\{name}pp.exe", null, "Fabrikam", kind, StartupScope.AllUsers, detail, true, false, StartupImpact.Low, null);

        public Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StartupEntry>>([.. Entries]);

        public Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default)
        {
            Changes.Add((entry.Id, enabled));
            return Task.FromResult(entry with { IsEnabled = enabled });
        }

        public Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IReadOnlyList<ArtifactReference> GetArtifacts(StartupEntry entry) => [];
    }

    private static async Task<(ShellFixture App, DebloatViewModel Page, FakeDebloat Service, FakeRestorePoints RestorePoints)> OpenAsync(string language = "tr-TR", FakeStartup? startup = null)
    {
        var service = new FakeDebloat();
        var restorePoints = new FakeRestorePoints();
        var app = await ShellFixture.StartAsync(language, configure: s =>
        {
            s.AddSingleton<IDebloatService>(service);
            s.AddSingleton<IPlatformRestorePointService>(restorePoints);
            s.AddSingleton<IPlatformStartupManager>(startup ?? new FakeStartup());
        });
        app.Window.Width = 1400;
        app.Window.Height = 950;
        app.Shell.Navigate("Debloat");
        var page = Assert.IsType<DebloatViewModel>(app.Shell.CurrentPage);
        for (var i = 0; i < 200 && (page.IsLoading || !page.HasApps); i++)
        {
            ShellFixture.Pump();
            await Task.Delay(10);
        }

        return (app, page, service, restorePoints);
    }

    [AvaloniaFact]
    public async Task Every_tweak_is_localized_and_shows_its_live_state()
    {
        var (app, page, _, _) = await OpenAsync();
        await using var _app = app;

        var rules = page.PrivacyRules.Concat(page.ModernRules).Concat(page.TweakRules).ToList();
        Assert.Equal(24, rules.Count);
        foreach (var rule in rules)
        {
            foreach (var part in new[] { "Name", "Description", "SideEffect" })
                Assert.True(app.Localization.TryGet($"Debloat.Rule.{rule.Info.Id}.{part}", out _), $"{rule.Info.Id}.{part}");
        }

        var recall = rules.Single(r => r.Info.Id == "Recall");
        Assert.False(recall.IsAvailable);
        recall.IsOn = true; // a tweak that does not exist here cannot be switched
        Assert.False(recall.IsPending);
        Assert.Contains(app.Localization["Debloat.Rule.Telemetry.Name"], page.PrivacyRules.Select(r => r.Name));
        Assert.Equal(3, page.VisibleApps.Count);

        page.SelectedTab = 1;
        app.Capture("debloat-privacy-tr");
    }

    [AvaloniaFact]
    public async Task Preset_selects_switches_and_apply_confirms_takes_a_restore_point_and_applies_only_the_pending_tweaks()
    {
        var (app, page, service, restorePoints) = await OpenAsync();
        await using var _app = app;

        page.ApplyPresetCommand.Execute(page.Presets.Single(p => p.Preset == DebloatPreset.Recommended));
        var expected = service.Rules.Where(r => r.Presets.Contains(DebloatPreset.Recommended)).Select(r => r.Id).ToHashSet();
        Assert.Equal(expected.Count, page.PendingCount);
        Assert.Empty(service.Applied); // a preset only flips switches

        await page.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Equal(1, restorePoints.Calls);
        Assert.Contains(app.Dialogs.Confirmations, m => m.Contains(app.Localization["Debloat.Rule.Telemetry.Name"], StringComparison.Ordinal));
        Assert.Equal(expected, service.Applied.Select(c => c.RuleId).ToHashSet());
        Assert.All(service.Applied, c => Assert.True(c.Apply));
        Assert.Equal(0, page.PendingCount);
        Assert.True(page.ExplorerRestartPending); // Bing search needs Explorer to restart
        Assert.Contains(ZeloraTune.App.ViewModels.RestartReason.SystemSettings, app.Shell.Restart.Reasons); // telemetry policy and services

        await page.RestartExplorerCommand.ExecuteAsync(null);
        Assert.Equal(1, service.ExplorerRestarts);
        Assert.False(page.ExplorerRestartPending);

        // Switching one off again reverts only that tweak.
        service.Applied.Clear();
        page.PrivacyRules.Single(r => r.Info.Id == "AdvertisingId").IsOn = false;
        await page.ApplyChangesCommand.ExecuteAsync(null);
        Assert.Equal([new DebloatChange("AdvertisingId", false)], service.Applied);
        Assert.Equal(DebloatState.NotApplied, page.PrivacyRules.Single(r => r.Info.Id == "AdvertisingId").State);
    }

    [AvaloniaFact]
    public async Task Hidden_services_and_tasks_are_listed_and_switched_off_with_the_other_changes()
    {
        var startup = new FakeStartup();
        var (app, page, service, restorePoints) = await OpenAsync(startup: startup);
        await using var _app = app;

        Assert.Equal(["Contoso Tray Launcher", "Fabrikam Update Service"], page.VisibleBackground.Select(b => b.Name).Order());
        page.VisibleBackground.Single(b => b.Entry.Location == StartupLocationKind.Service).IsOn = false;
        Assert.Equal(1, page.PendingCount);

        await page.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Equal([("svc", false)], startup.Changes);
        Assert.Empty(service.Applied);
        Assert.Equal(1, restorePoints.Calls);
        Assert.Contains(app.Dialogs.Confirmations, m => m.Contains("Fabrikam Update Service", StringComparison.Ordinal));
        Assert.Equal(0, page.PendingCount);
        Assert.False(page.VisibleBackground.Single(b => b.Entry.Location == StartupLocationKind.Service).Entry.IsEnabled);

        page.SelectedTab = 3;
        app.Capture("debloat-background-tr");
    }

    [AvaloniaFact]
    public async Task Startup_page_lists_only_what_task_manager_shows()
    {
        var (app, _, _, _) = await OpenAsync();
        await using var _app = app;

        app.Shell.Navigate("Performance");
        var performance = Assert.IsType<ZeloraTune.App.ViewModels.Performance.PerformanceViewModel>(app.Shell.CurrentPage);
        for (var i = 0; i < 200 && (performance.IsLoading || performance.Entries.Count == 0); i++)
        {
            ShellFixture.Pump();
            await Task.Delay(10);
        }

        Assert.Equal(["Litware Chat"], performance.Entries.Select(e => e.Name));
    }

    [AvaloniaFact]
    public async Task Discard_returns_every_switch_to_the_live_state()
    {
        var (app, page, _, _) = await OpenAsync();
        await using var _app = app;

        page.ApplyPresetCommand.Execute(page.Presets.Single(p => p.Preset == DebloatPreset.Gaming));
        Assert.True(page.HasPending);
        page.DiscardCommand.Execute(null);
        Assert.False(page.HasPending);
    }

    [AvaloniaFact]
    public async Task Strict_preset_ticks_only_safe_apps_and_removal_marks_them_removed()
    {
        var (app, page, service, restorePoints) = await OpenAsync("en-US");
        await using var _app = app;

        page.ApplyPresetCommand.Execute(page.Presets.Single(p => p.Preset == DebloatPreset.Strict));
        Assert.Equal(["Microsoft Clipchamp", "Microsoft News"], page.VisibleApps.Where(a => a.IsChecked).Select(a => a.DisplayName).Order());
        Assert.False(page.VisibleApps.Single(a => a.Package.Category == AppxBloatCategory.Caution).IsChecked);

        await page.RemoveAppsCommand.ExecuteAsync(null);

        Assert.Equal(1, restorePoints.Calls);
        Assert.True(service.Deprovisioned);
        Assert.Equal(2, service.RemovedFamilies.Count);
        Assert.All(page.VisibleApps.Where(a => a.Package.Category == AppxBloatCategory.SafeToRemove), a => Assert.True(a.IsRemoved));
        Assert.False(page.RemoveAppsCommand.CanExecute(null));

        page.SelectedTab = 0;
        app.Capture("debloat-apps-en");
    }
}
