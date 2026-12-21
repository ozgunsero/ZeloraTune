// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.RegistryCare;

namespace ZeloraTune.App.Tests;

/// <summary>
/// The registry cleaner end to end on a throwaway HKCU key: scan → review (key contents) → fix through the safety
/// engine (real registry backup and deletion) → restore from the Backups page. Restore points are faked.
/// </summary>
public sealed class RegistryCleanerPageTests : IDisposable
{
    private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly string _missing = Path.Combine(Path.GetTempPath(), "ZeloraTune.App.Tests", Guid.NewGuid().ToString("N"));

    private sealed class FakeRestorePoints : IPlatformRestorePointService
    {
        public int Calls { get; private set; }

        public bool IsSupported => true;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new RestorePointResult(true, Calls, new LocalizedMessage("Messages.RestorePointCreated")));
        }

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>([]);
    }

    private string Key(string relative) => $@"HKCU\{_root}\{relative}";

    private void Set(string relative, string name, object value)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{relative}");
        key.SetValue(name, value);
    }

    private static string? Read(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(name) as string;
    }

    [AvaloniaFact]
    public async Task Scan_review_fix_and_restore_invalid_entries()
    {
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        Set("Run", "Gone Tray", $"\"{_missing}\\tray.exe\" /background");
        Set("Run", "Notepad", $"\"{notepad}\"");
        Set("App Paths\\gone.exe", string.Empty, $@"{_missing}\gone.exe");
        Set("App Paths\\gone.exe", "Path", _missing);
        Set("Uninstall\\Broken", "DisplayName", "Broken Viewer");
        Set("Uninstall\\Broken", "UninstallString", $"\"{_missing}\\unins000.exe\"");

        var locations = new RegistryCleanerLocations(
            [], [Key("Uninstall")], [Key("App Paths")], [Key("Run")], [], [], [], [], [], null, null);
        var restorePoints = new FakeRestorePoints();
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s =>
        {
            s.AddSingleton<IPlatformRegistryCleaner>(new WindowsRegistryCleaner(locations));
            s.AddSingleton<IPlatformRestorePointService>(restorePoints);
        });
        app.Window.Width = 1400;
        app.Window.Height = 950;

        app.Shell.Navigate("Registry");
        var page = Assert.IsType<RegistryCleanerViewModel>(app.Shell.CurrentPage);
        Assert.True(page.ShowIntro);
        Assert.Equal(7, page.Categories.Count(c => c.Info is not null && c.IsChecked)); // advanced categories start unticked
        app.Capture("registry-intro-tr");

        await page.ScanCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Equal(3, page.VisibleIssues.Count);
        Assert.Equal("3 sorun bulundu · 3 seçili", page.SummaryText);
        Assert.Equal(1, page.Categories.Single(c => c.Info?.Category == RegistryIssueCategory.AppPaths).Count);
        Assert.Contains(page.VisibleIssues, i => i.ProblemText == "Artık yüklü olmayan program: Broken Viewer");

        // Review: the App Paths key with both of its values, deleted as a whole.
        page.SelectedIssue = page.VisibleIssues.Single(i => i.Issue.Category == RegistryIssueCategory.AppPaths);
        Assert.Equal(2, page.Preview.Values.Count);
        Assert.Equal("(Varsayılan)", page.Preview.Values[0].Name);
        Assert.All(page.Preview.Values, v => Assert.True(v.IsRemoved));
        app.Capture("registry-review-tr");

        // Keep the uninstall entry; fix the other two.
        page.SelectedCategory = page.Categories.Single(c => c.Info?.Category == RegistryIssueCategory.ObsoleteSoftware);
        Assert.Single(page.VisibleIssues).IsChecked = false;
        page.SelectedCategory = page.Categories[0];
        await page.FixCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Single(app.Dialogs.Confirmations);
        Assert.Equal(1, restorePoints.Calls);
        Assert.Null(Read($@"{_root}\Run", "Gone Tray"));
        Assert.NotNull(Read($@"{_root}\Run", "Notepad"));
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{_root}\App Paths\gone.exe"));
        Assert.NotNull(Read($@"{_root}\Uninstall\Broken", "DisplayName"));
        Assert.Single(page.VisibleIssues);
        Assert.Equal("2 girdi onarıldı. Yedekler ve Geri Yükleme sayfasından geri alabilirsiniz.", page.StatusText);
        var history = await app.Services.GetRequiredService<ICleanupHistory>().GetRecentAsync(1);
        Assert.Equal(CleanupSource.RegistryCleaner, Assert.Single(history).Source);

        // Everything comes back from the Backups page.
        app.Shell.Navigate("Safety");
        var backups = Assert.IsType<SafetyViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => backups.Entries.Count == 1, TimeSpan.FromSeconds(10));
        await backups.RestoreCommand.ExecuteAsync(backups.Entries.Single(e => e.Entry.Operation == SafetyOperation.RegistryCleanup));

        Assert.Equal($"\"{_missing}\\tray.exe\" /background", Read($@"{_root}\Run", "Gone Tray"));
        Assert.Equal($@"{_missing}\gone.exe", Read($@"{_root}\App Paths\gone.exe", string.Empty));
        Assert.Equal(_missing, Read($@"{_root}\App Paths\gone.exe", "Path"));
    }

    /// <summary>Reports fixed issues: a key and a value inside it, in different categories.</summary>
    private sealed class FixedIssues(IReadOnlyList<RegistryIssue> issues) : IPlatformRegistryCleaner
    {
        public IReadOnlyList<RegistryCategoryInfo> Categories { get; } =
        [
            new(RegistryIssueCategory.AppPaths, RegistryRisk.Safe, true),
            new(RegistryIssueCategory.StartupEntries, RegistryRisk.Safe, true),
        ];

        public Task<IReadOnlyList<RegistryIssue>> ScanAsync(IReadOnlySet<RegistryIssueCategory> categories, IExclusionPolicy exclusions,
            IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RegistryIssue>>(issues.Where(i => categories.Contains(i.Category)).ToArray());
    }

    [AvaloniaFact]
    public async Task Unticked_entries_are_never_removed_not_even_with_a_ticked_parent_key()
    {
        Set("Parent", "Keep me", "value");
        Set("Parent", "Other", "value");
        Set("Separate", "Gone", "value");
        var problem = new LocalizedMessage("Registry.Problem.MissingProgram", "x");
        var cleaner = new FixedIssues(
        [
            new(RegistryIssueCategory.AppPaths, new ArtifactReference(ArtifactKind.RegistryKey, Key("Parent")), problem),
            new(RegistryIssueCategory.StartupEntries, new ArtifactReference(ArtifactKind.RegistryValue, Key("Parent"), "Keep me"), problem),
            new(RegistryIssueCategory.StartupEntries, new ArtifactReference(ArtifactKind.RegistryValue, Key("Separate"), "Gone"), problem),
        ]);
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s =>
        {
            s.AddSingleton<IPlatformRegistryCleaner>(cleaner);
            s.AddSingleton<IPlatformRestorePointService>(new FakeRestorePoints());
        });

        app.Shell.Navigate("Registry");
        var page = Assert.IsType<RegistryCleanerViewModel>(app.Shell.CurrentPage);
        await page.ScanCommand.ExecuteAsync(null);
        ShellFixture.Pump();
        Assert.Equal(3, page.VisibleIssues.Count);

        // Untick only the value; its parent key stays ticked.
        page.VisibleIssues.Single(i => i.Issue.Artifact.ValueName == "Keep me").IsChecked = false;
        await page.FixCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Equal("value", Read($@"{_root}\Parent", "Keep me"));   // unticked: kept
        Assert.Equal("value", Read($@"{_root}\Parent", "Other"));     // the key holding it was kept too
        Assert.Null(Read($@"{_root}\Separate", "Gone"));              // ticked: removed
        Assert.Equal(2, page.VisibleIssues.Count);

        // Unticking a category unticks the issues already found in it.
        var startup = page.Categories.Single(c => c.Info?.Category == RegistryIssueCategory.StartupEntries);
        startup.IsChecked = false;
        Assert.All(page.VisibleIssues.Where(i => i.Issue.Category == RegistryIssueCategory.StartupEntries), i => Assert.False(i.IsChecked));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(@"Software\ZeloraTune.Tests", writable: true);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
            Registry.CurrentUser.DeleteSubKey(@"Software\ZeloraTune.Tests", throwOnMissingSubKey: false);
    }
}
