// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.App.ViewModels.Uninstaller;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.Tests;

/// <summary>
/// Uninstaller → leftover review → quarantine → Backups page restore, end to end through the real safety engine and
/// vault. The uninstaller, leftover scanner and restore points are fakes; every artifact lives in the sandbox or in a
/// throwaway HKCU key, so nothing real is uninstalled, deleted or snapshotted.
/// </summary>
public sealed class UninstallAndBackupTests : IDisposable
{
    private readonly string _registryKey = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";

    private static InstalledApp App(string id, string name, string? publisher, long size, string? registryKey = null) => new(
        id, name, publisher, "1.0", new DateOnly(2025, 3, 14), size, null, null, AppPackageKind.Win32, AppArchitecture.X64, false,
        registryKey is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["RegistryKey"] = registryKey });

    [AvaloniaFact]
    public async Task Uninstall_review_leftovers_then_restore_them_from_the_backups_page()
    {
        var uninstaller = new FakeUninstaller(
            App("a", "Contoso Photo Studio", "Contoso", 850L << 20),
            App("b", "Fabrikam Player", "Fabrikam", 120L << 20),
            App("c", "Broken Tool", "Tailspin", 5L << 20, $@"HKCU\{_registryKey}"));
        var leftovers = new FakeLeftoverScanner();
        var restorePoints = new FakeRestorePoints();
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s =>
        {
            s.AddSingleton<IPlatformUninstaller>(uninstaller);
            s.AddSingleton<IPlatformLeftoverScanner>(leftovers);
            s.AddSingleton<IPlatformRestorePointService>(restorePoints);
        });
        app.Window.Height = 900;

        using (var registered = Registry.CurrentUser.CreateSubKey(_registryKey))
            registered.SetValue("DisplayName", "Broken Tool"); // installed until force-uninstalled below

        // Leftovers of Photo Studio in the sandbox: a high-confidence folder (pre-checked) and a low-confidence file (not).
        var appData = Path.Combine(app.Scratch, "AppData", "Photo Studio");
        Directory.CreateDirectory(Path.Combine(appData, "cache"));
        await File.WriteAllBytesAsync(Path.Combine(appData, "cache", "thumbs.db"), new byte[40_000]);
        await File.WriteAllTextAsync(Path.Combine(appData, "settings.json"), "{\"theme\":\"dark\"}");
        var lowConfidence = Path.Combine(app.Scratch, "Documents", "photo-notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(lowConfidence)!);
        await File.WriteAllTextAsync(lowConfidence, "keep me");
        leftovers.Results["a"] =
        [
            new Leftover(new ArtifactReference(ArtifactKind.Directory, appData), 40_016, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", "Photo Studio")),
            new Leftover(new ArtifactReference(ArtifactKind.File, lowConfidence), 7, LeftoverConfidence.Low, new LocalizedMessage("Leftover.Reason.SimilarName", "photo-notes.txt")),
        ];

        app.Shell.Navigate("Uninstaller");
        var page = Assert.IsType<UninstallerViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !page.IsLoading && page.VisibleApps.Count == 3, TimeSpan.FromSeconds(10));

        // Search and sort.
        page.SearchText = "fabrikam";
        Assert.Equal("Fabrikam Player", Assert.Single(page.VisibleApps).Name);
        page.SearchText = null;
        page.SelectedSort = page.SortOrders.First(o => Equals(o.Value, AppSortOrder.Size));
        Assert.Equal("Contoso Photo Studio", page.VisibleApps[0].Name);

        // Normal uninstall of Photo Studio → leftovers are offered, only the high-confidence one checked.
        page.VisibleApps[0].IsSelected = true;
        Assert.True(page.UninstallCommand.CanExecute(null));
        await page.UninstallCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Equal(["a"], uninstaller.Uninstalled);
        Assert.Equal(2, page.VisibleApps.Count);
        Assert.Equal(2, page.Leftovers.Count);
        Assert.True(page.Leftovers.Single(l => l.IsHighConfidence).IsChecked);
        Assert.False(page.Leftovers.Single(l => l.IsLowConfidence).IsChecked);
        Assert.Equal(0, restorePoints.Calls); // normal uninstall: no restore point
        app.Capture("uninstaller-leftovers-tr");

        await page.RemoveLeftoversCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.False(Directory.Exists(appData));
        Assert.True(File.Exists(lowConfidence));
        Assert.Single(page.Leftovers);
        var history = await app.Services.GetRequiredService<ICleanupHistory>().GetRecentAsync(1);
        Assert.Equal(CleanupSource.Uninstaller, Assert.Single(history).Source);

        // Force uninstall of a broken app through the wizard: analysis → registry review (with the key's contents) →
        // restore point, backup, removal.
        using (var key = Registry.CurrentUser.CreateSubKey(_registryKey))
        {
            key.SetValue("DisplayName", "Broken Tool");
            key.SetValue("EstimatedSize", 5120);
        }

        page.DismissLeftoversCommand.Execute(null);
        page.VisibleApps.Single(a => a.Name == "Broken Tool").IsSelected = true;
        page.ForceUninstallSelectedCommand.Execute(null);
        var wizard = Assert.IsType<ForceUninstallViewModel>(page.ForceUninstall);
        Assert.True(wizard.IsIntro);
        Assert.False(wizard.CanRunUninstaller); // no uninstaller registered
        app.Capture("force-uninstall-intro-tr");

        await wizard.StartCommand.ExecuteAsync(null);
        ShellFixture.Pump();
        Assert.True(wizard.IsReview);
        var registration = Assert.Single(wizard.RegistryItems);
        Assert.Equal($@"HKCU\{_registryKey}", registration.Location);
        Assert.True(registration.IsChecked);
        Assert.Same(registration, wizard.SelectedRegistryItem);
        Assert.Contains(wizard.Preview.Values, v => v is { Name: "DisplayName", Data: "Broken Tool", IsRemoved: true });
        Assert.Equal("Anahtarın tamamı silinecek.", wizard.Preview.ScopeText);
        app.Capture("force-uninstall-registry-tr");

        await wizard.RemoveCommand.ExecuteAsync(null);
        ShellFixture.Pump();
        Assert.True(wizard.IsDone);
        Assert.True(wizard.Succeeded);
        Assert.Equal(1, restorePoints.Calls);
        Assert.Null(Registry.CurrentUser.OpenSubKey(_registryKey));
        app.Capture("force-uninstall-done-tr");

        wizard.CloseCommand.Execute(null);
        await ShellTests.WaitUntilAsync(app, () => !page.IsBusy, TimeSpan.FromSeconds(10));
        Assert.Null(page.ForceUninstall);
        Assert.DoesNotContain(page.VisibleApps, a => a.Name == "Broken Tool");

        // Dashboard shows the last cleanup.
        var dashboard = app.Services.GetRequiredService<DashboardViewModel>();
        Assert.StartsWith("Son temizlik:", dashboard.LastCleanupText, StringComparison.Ordinal);

        // Backups page: both operations are listed; restoring brings the folder and the registry key back.
        app.Shell.Navigate("Safety");
        var backups = Assert.IsType<SafetyViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => backups.Entries.Count == 2, TimeSpan.FromSeconds(10));
        app.Capture("backups-tr");

        await backups.RestoreCommand.ExecuteAsync(backups.Entries.Single(e => e.Entry.Operation == SafetyOperation.LeftoverRemoval));
        await backups.RestoreCommand.ExecuteAsync(backups.Entries.Single(e => e.Entry.Operation == SafetyOperation.ForceUninstall));
        ShellFixture.Pump();

        Assert.True(File.Exists(Path.Combine(appData, "cache", "thumbs.db")));
        Assert.Equal("{\"theme\":\"dark\"}", await File.ReadAllTextAsync(Path.Combine(appData, "settings.json")));
        using (var restored = Registry.CurrentUser.OpenSubKey(_registryKey))
            Assert.Equal("Broken Tool", restored?.GetValue("DisplayName"));
        Assert.Empty(backups.Entries); // fully restored entries are removed from the vault
    }

    [AvaloniaFact]
    public async Task Backups_page_creates_a_restore_point_through_the_platform_service()
    {
        var restorePoints = new FakeRestorePoints();
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformRestorePointService>(restorePoints));

        app.Shell.Navigate("Safety");
        var page = Assert.IsType<SafetyViewModel>(app.Shell.CurrentPage);
        await page.CreateRestorePointCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Equal(1, restorePoints.Calls);
        Assert.Single(page.RestorePoints);
        Assert.Equal("Restore point created.", page.StatusText);
        Assert.Contains("No backups yet.", string.Join('\n', app.VisibleTexts()), StringComparison.Ordinal);
        app.Capture("backups-empty-en");
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_registryKey, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(@"Software\ZeloraTune.Tests", writable: true);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
            Registry.CurrentUser.DeleteSubKey(@"Software\ZeloraTune.Tests", throwOnMissingSubKey: false);
    }

    private sealed class FakeUninstaller(params InstalledApp[] apps) : IPlatformUninstaller
    {
        private readonly List<InstalledApp> _installed = [.. apps];

        public List<string> Uninstalled { get; } = [];

        /// <summary>Like Windows: a program whose registration key was deleted is no longer installed.</summary>
        public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledApp>>(_installed.Where(a => !a.PlatformData.TryGetValue("RegistryKey", out var key) || Exists(key)).ToArray());

        private static bool Exists(string key)
        {
            using var open = Registry.CurrentUser.OpenSubKey(key[@"HKCU\".Length..]);
            return open is not null;
        }

        public Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            // "Broken Tool" has a registration but no working uninstaller.
            if (app.Id == "c")
                return Task.FromResult(new UninstallResult(app, false, null, false, new LocalizedMessage("Uninstaller.NoUninstaller")));
            _installed.Remove(app);
            Uninstalled.Add(app.Id);
            return Task.FromResult(new UninstallResult(app, true, 0, true, null));
        }

        public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app) =>
            app.PlatformData.TryGetValue("RegistryKey", out var key) ? [new ArtifactReference(ArtifactKind.RegistryKey, key)] : [];
    }

    private sealed class FakeLeftoverScanner : IPlatformLeftoverScanner
    {
        public Dictionary<string, IReadOnlyList<Leftover>> Results { get; } = [];

        public Task<IReadOnlyList<Leftover>> ScanAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Results.TryGetValue(app.Id, out var found) ? found : []);
    }

    private sealed class FakeRestorePoints : IPlatformRestorePointService
    {
        private readonly List<RestorePointEntry> _points = [];

        public int Calls { get; private set; }

        public bool IsSupported => true;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            Calls++;
            _points.Insert(0, new RestorePointEntry(Calls, DateTimeOffset.UtcNow, description));
            return Task.FromResult(new RestorePointResult(true, Calls, new LocalizedMessage("Messages.RestorePointCreated")));
        }

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>(_points.ToArray());
    }
}
