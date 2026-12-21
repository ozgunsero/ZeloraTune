// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Duplicates;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.App.ViewModels.Setup;
using ZeloraTune.App.ViewModels.Smart;
using ZeloraTune.App.ViewModels.Storage;
using ZeloraTune.App.ViewModels.Uninstaller;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Tests;

/// <summary>
/// Screenshots of every screen for the product website, at 2× (Retina) resolution, with fictional demo data — no real
/// program list, user name or file of this PC appears. Opt-in: set <c>ZELORA_SCREENSHOTS</c> to the output folder.
/// Large demo files are sparse, so they take no disk space.
/// </summary>
public sealed partial class WebsiteScreenshots
{
    private const double Scale = 2;
    private const int Width = 1440;
    private const int Height = 900;
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024 * Mb;

    /// <summary>A folder without the user's name in its path (shown on several pages).</summary>
    private static readonly string DemoRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Zelora Tune Demo");

    private static readonly string? Output = Environment.GetEnvironmentVariable("ZELORA_SCREENSHOTS");
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [AvaloniaTheory]
    [InlineData("tr-TR", "tr")]
    [InlineData("en-US", "en")]
    public async Task Every_screen(string culture, string folder)
    {
        Assert.SkipUnless(Output is not null, "Set ZELORA_SCREENSHOTS to the output folder to create the website screenshots.");
        var tr = culture == "tr-TR";
        string L(string turkish, string english) => tr ? turkish : english;

        await using var app = await StartAsync(culture, AppTheme.Dark);
        var shot = 0;
        void Capture(string name, TopLevel? window = null) => Save(window ?? app.Window, Path.Combine(folder, $"{++shot:00}-{name}.png"));

        // Setup screen (first start of the downloaded exe).
        var themes = app.Services.GetRequiredService<ThemeController>();
        var setup = new SetupViewModel(new DemoInstallation(), app.Localization, _ => "x", (_, _) => { }, app.Dialogs, themes.Preview);
        var setupWindow = new SetupWindow { DataContext = setup };
        setupWindow.Show();
        setupWindow.SetRenderScaling(Scale);
        Capture("setup", setupWindow);
        setupWindow.Close();
        themes.Preview(AppTheme.Dark);

        // Dashboard.
        await SeedHistoryAsync(app);
        var dashboard = app.Services.GetRequiredService<DashboardViewModel>();
        app.Shell.Navigate("Dashboard");
        app.FeedDashboard();
        await ShellTests.WaitUntilAsync(app, () => dashboard.HasHealth && dashboard.HardwareRows.Count > 0 && dashboard.Temperatures.Count > 0, TimeSpan.FromSeconds(15));
        await Task.Delay(4500); // two network samples for the rate charts
        Capture("dashboard");
        app.Window.Height = 2250;
        Capture("dashboard-full");
        app.Window.Height = Height;

        // Storage.
        var disk = Path.Combine(app.Root, L("Belgelerim", "My Files"));
        SeedStorage(disk, tr);
        app.Shell.Navigate("Storage");
        var storage = Assert.IsType<StorageViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => storage.Volumes.Count > 0, TimeSpan.FromSeconds(10));
        storage.CustomFolder = disk;
        await storage.ScanCommand.ExecuteAsync(null);
        Capture("storage");

        // Disk Doctor: S.M.A.R.T. of a hard disk, the sector map, the repair tab.
        app.Shell.Navigate("DiskDoctor");
        var doctor = Assert.IsType<ZeloraTune.App.ViewModels.DiskDoctor.DiskDoctorViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => doctor.Smart is not null && doctor.IsIdle, TimeSpan.FromSeconds(10));
        doctor.SelectedDisk = doctor.Disks.Single(d => d.IsHdd);
        await ShellTests.WaitUntilAsync(app, () => doctor.HasSmartTable && doctor.IsIdle, TimeSpan.FromSeconds(10));
        var doctorTabs = app.Window.GetVisualDescendants().OfType<TabControl>().First();
        await doctor.BenchmarkCommand.ExecuteAsync(null);
        Capture("disk-doctor-health");
        await doctor.ScanCommand.ExecuteAsync(null);
        doctor.SelectedBlockIndex = 1337;
        await doctor.FindFileCommand.ExecuteAsync(null);
        doctorTabs.SelectedIndex = 1;
        Capture("disk-doctor-surface-scan");
        doctorTabs.SelectedIndex = 2;
        await doctor.OnlineScanCommand.ExecuteAsync(null);
        await ShellTests.WaitUntilAsync(app, () => doctor.CheckLog.Count >= 3, TimeSpan.FromSeconds(5));
        Capture("disk-doctor-repair");

        // Junk cleaner.
        SeedJunk(app);
        await app.Settings.UpdateAsync(s => s.JunkCleaner.IncludeDeveloperCaches = true);
        app.Shell.Navigate("Junk", "scan");
        var junk = Assert.IsType<JunkViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => junk.HasScanned && !junk.IsScanning, TimeSpan.FromSeconds(20));
        Capture("junk-cleaner");
        var browsersTitle = junk.Groups.Single(g => g.Group == JunkGroup.Browser).Title;
        var browsersHeader = app.Window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == browsersTitle && t.IsEffectivelyVisible);
        var junkScroller = browsersHeader.FindAncestorOfType<ScrollViewer>()!;
        junkScroller.Offset = new Avalonia.Vector(0, browsersHeader.TranslatePoint(new Avalonia.Point(0, 0), (Avalonia.Visual)junkScroller.Content!)!.Value.Y - 30);
        Capture("junk-cleaner-browsers");
        junkScroller.Offset = default;

        // Registry cleaner.
        app.Shell.Navigate("Registry");
        var registry = Assert.IsType<RegistryCleanerViewModel>(app.Shell.CurrentPage);
        Capture("registry-cleaner-intro");
        await registry.ScanCommand.ExecuteAsync(null);
        registry.SelectedIssue = registry.VisibleIssues.First(i => i.Issue.Category == RegistryIssueCategory.ObsoleteSoftware);
        Capture("registry-cleaner");

        // Duplicate finder.
        var archive = Path.Combine(app.Root, L("Arşiv", "Archive"));
        SeedDuplicates(archive, tr);
        app.Shell.Navigate("Duplicates");
        var duplicates = Assert.IsType<DuplicatesViewModel>(app.Shell.CurrentPage);
        duplicates.Roots.Clear();
        duplicates.Roots.Add(archive);
        await duplicates.ScanCommand.ExecuteAsync(null);
        duplicates.ApplySmartSelectCommand.Execute(null);
        duplicates.PreviewFile = duplicates.VisibleGroups.First(g => g.Group.Kind == FileKind.Photo).Files[0];
        await Task.Delay(500);
        Capture("duplicate-finder");

        // Smart cleanup (on-device AI).
        app.Shell.Navigate("Smart");
        var smart = Assert.IsType<SmartCleanupViewModel>(app.Shell.CurrentPage);
        var smartRoots = SeedSmart(app.Root, tr);
        smart.Roots.Clear();
        foreach (var root in smartRoots)
            smart.Roots.Add(root);
        Capture("smart-cleanup-intro");
        await smart.ScanCommand.ExecuteAsync(null);
        await ShellTests.WaitUntilAsync(app, () => smart.HasScanned, TimeSpan.FromSeconds(30));
        smart.SelectedTab = SmartCleanupViewModel.SimilarTab;
        smart.MarkSuggestionsCommand.Execute(null);
        await ShellTests.WaitUntilAsync(app, () => smart.SimilarGroups.SelectMany(g => g.Images).All(i => i.Thumbnail is not null), TimeSpan.FromSeconds(10));
        Capture("smart-cleanup-similar-photos");
        smart.SelectedTab = SmartCleanupViewModel.ForgottenTab;
        Capture("smart-cleanup-forgotten-files");
        smart.SelectedTab = SmartCleanupViewModel.BlurryTab;
        await ShellTests.WaitUntilAsync(app, () => smart.Blurry.All(i => i.Thumbnail is not null), TimeSpan.FromSeconds(10));
        Capture("smart-cleanup-blurry-photos");
        smart.SelectedTab = SmartCleanupViewModel.ScreenshotsTab;
        await ShellTests.WaitUntilAsync(app, () => smart.Screenshots.All(i => i.Thumbnail is not null), TimeSpan.FromSeconds(10));
        Capture("smart-cleanup-screenshots");

        // Speed & startup.
        app.Shell.Navigate("Performance");
        var performance = Assert.IsType<PerformanceViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !performance.IsLoading && performance.Entries.Count > 0, TimeSpan.FromSeconds(10));
        Capture("startup-manager");
        performance.SelectedTab = 1;
        await ShellTests.WaitUntilAsync(app, () => performance.Processes.Count > 0, TimeSpan.FromSeconds(10));
        Capture("booster");

        // Debloater & privacy.
        app.Shell.Navigate("Debloat");
        var debloat = Assert.IsType<ZeloraTune.App.ViewModels.Debloat.DebloatViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => debloat.HasApps && !debloat.IsLoading, TimeSpan.FromSeconds(10));
        debloat.SelectedTab = 1;
        debloat.ApplyPresetCommand.Execute(debloat.Presets.Single(p => p.Preset == DebloatPreset.Recommended));
        Capture("debloat-privacy");
        debloat.DiscardCommand.Execute(null);
        debloat.SelectedTab = 0;
        Capture("debloat-apps");
        debloat.SelectedTab = 3;
        Capture("debloat-hidden-startup");

        // The restart banner after system-wide changes (shown above every page).
        debloat.SelectedTab = 1;
        app.Shell.Restart.Request(RestartReason.SystemSettings);
        Capture("restart-needed");
        app.Shell.Restart.LaterCommand.Execute(null);

        // Uninstaller → leftovers.
        app.Shell.Navigate("Uninstaller");
        var uninstaller = Assert.IsType<UninstallerViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !uninstaller.IsLoading && uninstaller.VisibleApps.Count > 0, TimeSpan.FromSeconds(10));
        Capture("uninstaller");

        // Force uninstall wizard: prepare → registry review (key contents) → files.
        uninstaller.VisibleApps.Single(a => a.Name == "Contoso Photo Studio").IsSelected = true;
        uninstaller.ForceUninstallSelectedCommand.Execute(null);
        var force = uninstaller.ForceUninstall!;
        Capture("force-uninstall");
        force.RunUninstallerFirst = false; // the demo program stays installed for the leftover screens below
        await force.StartCommand.ExecuteAsync(null);
        force.SelectedRegistryItem = force.RegistryItems.First(i => i.Location.Contains(@"\Uninstall\", StringComparison.Ordinal));
        Capture("force-uninstall-registry");
        force.SelectedTab = ForceUninstallViewModel.FilesTab;
        Capture("force-uninstall-files");
        force.CloseCommand.Execute(null);
        await ShellTests.WaitUntilAsync(app, () => !uninstaller.IsBusy && uninstaller.VisibleApps.Count > 0, TimeSpan.FromSeconds(10));

        SeedLeftovers(app);
        uninstaller.VisibleApps.Single(a => a.Name == "Contoso Photo Studio").IsSelected = true;
        await uninstaller.UninstallCommand.ExecuteAsync(null);
        Capture("uninstaller-leftovers");
        await uninstaller.RemoveLeftoversCommand.ExecuteAsync(null);

        // Backups & restore.
        app.Shell.Navigate("Safety");
        var safety = Assert.IsType<SafetyViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => safety.Entries.Count > 0 && safety.RestorePoints.Count > 0, TimeSpan.FromSeconds(10));
        Capture("backups-restore");

        // Settings: game mode on, themes, about.
        app.Shell.Navigate("Settings");
        var settings = Assert.IsType<SettingsViewModel>(app.Shell.CurrentPage);
        settings.GameMode.IsOn = true;
        await ShellTests.WaitUntilAsync(app, () => settings.GameMode.IsOn && !settings.GameMode.IsBusy, TimeSpan.FromSeconds(10));
        Capture("settings-game-mode");
        // Scroll so that the automation (scheduled cleanup) card is at the top.
        var automation = app.Window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == settings.Automation.Title && t.IsEffectivelyVisible);
        var scroller = automation.FindAncestorOfType<ScrollViewer>()!;
        var top = automation.TranslatePoint(new Avalonia.Point(0, 0), (Avalonia.Visual)scroller.Content!)!.Value.Y;
        scroller.Offset = new Avalonia.Vector(0, Math.Max(0, top - 40));
        ShellFixture.Pump();
        Capture("settings-automation");
        scroller.Offset = default;
        settings.SelectedTab = 1;
        ShellFixture.Pump();
        Capture("about");
        settings.GameMode.IsOn = false;
        await ShellTests.WaitUntilAsync(app, () => !settings.GameMode.IsBusy, TimeSpan.FromSeconds(10));

        // Tray menu.
        var menu = new TrayMenuWindow { DataContext = app.Services.GetRequiredService<TrayController>().BuildMenu() };
        menu.Show();
        menu.SetRenderScaling(Scale);
        Capture("tray-menu", menu);
        menu.Close();
    }

    [AvaloniaFact]
    public async Task Dashboard_in_every_theme()
    {
        Assert.SkipUnless(Output is not null, "Set ZELORA_SCREENSHOTS to the output folder to create the website screenshots.");
        await using var app = await StartAsync("tr-TR", AppTheme.Dark);
        await SeedHistoryAsync(app);
        var dashboard = app.Services.GetRequiredService<DashboardViewModel>();
        app.FeedDashboard();
        await ShellTests.WaitUntilAsync(app, () => dashboard.HasHealth && dashboard.HardwareRows.Count > 0, TimeSpan.FromSeconds(15));
        await Task.Delay(4500);

        var controller = app.Services.GetRequiredService<ThemeController>();
        foreach (var theme in Enum.GetValues<AppTheme>().Where(t => t != AppTheme.System))
        {
            await app.Settings.UpdateAsync(s => s.General.Theme = theme);
            await ShellTests.WaitUntilAsync(app, () => controller.Current == theme);
            Save(app.Window, Path.Combine("themes", $"dashboard-{theme.ToString().ToLowerInvariant()}.png"));
        }
    }

    // ------------------------------------------------------------------ setup

    private static async Task<ShellFixture> StartAsync(string culture, AppTheme theme)
    {
        if (Directory.Exists(DemoRoot))
            Directory.Delete(DemoRoot, recursive: true);
        var app = await ShellFixture.StartAsync(culture, theme, root: DemoRoot, configure: s =>
        {
            s.AddSingleton<IPlatformHealthProbe>(new DemoProbe());
            s.AddSingleton<ISystemHealthService>(new DemoHealth());
            s.AddSingleton<IPlatformDiskService>(new DemoDisks(culture == "tr-TR"));
            s.AddSingleton<IPlatformStartupManager>(new DemoStartup());
            s.AddSingleton<IDebloatService>(new DemoDebloat());
            s.AddSingleton<IDiskDoctorService>(new DiskDoctorPageTests.FakeDoctor());
            s.AddSingleton<IPlatformPerformanceBooster>(new DemoBooster());
            s.AddSingleton<IPlatformUninstaller>(new DemoUninstaller());
            s.AddSingleton<IPlatformRegistryCleaner>(new DemoRegistryCleaner());
            s.AddSingleton<IPlatformRegistryBrowser>(new DemoRegistryBrowser());
            s.AddSingleton<IPlatformForceUninstaller>(new DemoForceUninstaller());
            s.AddSingleton<IPlatformLeftoverScanner>(new DemoLeftovers());
            s.AddSingleton<IPlatformRestorePointService>(new DemoRestorePoints(culture == "tr-TR"));
            s.AddSingleton<IPlatformInstallation>(new DemoInstallation());
            s.AddSingleton<IPlatformInfo>(new DemoPlatformInfo()); // the real app always runs as administrator
            s.AddSingleton(ZeloraTune.Platform.Windows.Junk.JunkLocations.Sandbox(Path.Combine(DemoRoot, "system")) with { RecycleBin = new DemoRecycleBin() });
        });
        app.Window.Width = Width;
        app.Window.Height = Height;
        app.Window.SetRenderScaling(Scale);
        ShellFixture.Pump();
        return app;
    }

    private static void Save(TopLevel window, string relativePath)
    {
        ShellFixture.Pump();
        var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        var path = Path.Combine(Output!, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        frame.Save(path, PngBitmapEncoderOptions.Default);
    }

    private static async Task SeedHistoryAsync(ShellFixture app)
    {
        var history = app.Services.GetRequiredService<ICleanupHistory>();
        await history.RecordAsync(new CleanupRecord(Now.AddDays(-12), CleanupSource.JunkCleaner, (long)(6.3 * Gb), 18_204, 12));
        await history.RecordAsync(new CleanupRecord(Now.AddDays(-7), CleanupSource.DuplicateFinder, (long)(1.4 * Gb), 312, 0));
        await history.RecordAsync(new CleanupRecord(Now.AddDays(-2), CleanupSource.SmartCleanup, (long)(2.7 * Gb), 146, 0));
        await history.RecordAsync(new CleanupRecord(Now.AddHours(-5), CleanupSource.JunkCleaner, (long)(1.9 * Gb), 4_871, 3));
    }

    // ------------------------------------------------------------------ demo files

    /// <summary>A file of the given length that takes no disk space (NTFS sparse file).</summary>
    private static string Sparse(string path, long length, int ageDays = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            if (length > 64 * 1024)
                DeviceIoControl(stream.SafeFileHandle, 0x000900C4, 0, 0, 0, 0, out _, 0); // FSCTL_SET_SPARSE
            stream.SetLength(length);
        }

        Age(path, ageDays);
        return path;
    }

    private static string Age(string path, int ageDays)
    {
        var time = DateTime.UtcNow.AddDays(-ageDays).AddMinutes(-Random.Shared.Next(600));
        File.SetLastWriteTimeUtc(path, time);
        File.SetLastAccessTimeUtc(path, time);
        return path;
    }

    private static void SeedStorage(string root, bool tr)
    {
        string L(string turkish, string english) => tr ? turkish : english;
        var random = new Random(4);
        void Many(string folder, int count, long average, string pattern)
        {
            for (var i = 1; i <= count; i++)
                Sparse(Path.Combine(root, folder, string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, i)), (long)(average * (0.5 + random.NextDouble())), random.Next(400));
        }

        Many(L("Oyunlar", "Games"), 6, 7 * Gb, "data-{0:00}.pak");
        Many(L("Videolar", "Videos"), 9, 2 * Gb, "video-{0:000}.mp4");
        Many(L("Fotoğraflar", "Photos"), 420, 6 * Mb, "IMG_{0:0000}.jpg");
        Many(L("Müzik", "Music"), 260, 9 * Mb, "track-{0:000}.flac");
        Many(L("Projeler", "Projects"), 900, 300 * 1024, "source-{0:0000}.cs");
        Many(L("İndirilenler", "Downloads"), 14, 700 * Mb, "download-{0:00}.zip");
        Many(L("Belgeler", "Documents"), 180, 2 * Mb, "document-{0:000}.pdf");
    }

    private static void SeedJunk(ShellFixture app)
    {
        var s = app.Sandbox;
        var random = new Random(9);
        void Many(string folder, int count, long average, string pattern = "{0:x8}.tmp")
        {
            for (var i = 0; i < count; i++)
                Sparse(Path.Combine(folder, string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, random.Next())), (long)(average * (0.3 + random.NextDouble())), 5 + random.Next(60));
        }

        Many(s.UserTemp, 160, 9 * Mb);
        Many(Path.Combine(s.WindowsDirectory, "Temp"), 40, 12 * Mb);
        Many(Path.Combine(s.WindowsDirectory, "Prefetch"), 90, 300 * 1024, "APP{0:X8}.pf");
        Many(Path.Combine(s.WindowsDirectory, "SoftwareDistribution", "Download", "a1b2c3"), 14, 110 * Mb, "{0:x16}.cab");
        Many(Path.Combine(s.WindowsDirectory, "Minidump"), 3, 2 * Mb, "{0}.dmp");
        Many(Path.Combine(s.WindowsDirectory, "LiveKernelReports"), 2, 400 * Mb, "WATCHDOG-{0}.dmp");
        Many(Path.Combine(s.WindowsDirectory, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache"), 3, 9 * Mb, "FontCache-{0}.dat");
        Many(Path.Combine(s.WindowsDirectory, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"), 20, 60 * Mb, "{0:x16}");
        Many(Path.Combine(s.UserTemp, "setup-cache"), 12, 120 * Mb);
        Many(Path.Combine(s.LocalAppData, "CrashDumps"), 4, 300 * Mb, "app-{0}.dmp");
        Many(Path.Combine(s.LocalAppData, "Microsoft", "Windows", "WER", "ReportArchive", "Report1"), 6, 20 * Mb, "report-{0}.wer");
        Many(Path.Combine(s.LocalAppData, "Microsoft", "Windows", "Explorer"), 4, 90 * Mb, "thumbcache_{0}.db");
        Many(Path.Combine(s.LocalAppData, "npm-cache", "_cacache"), 80, 6 * Mb, "{0:x8}");
        Many(Path.Combine(s.LocalAppData, "NuGet", "v3-cache"), 60, 9 * Mb, "{0:x8}.dat");
        Many(Path.Combine(s.LocalAppData, "pip", "Cache"), 30, 8 * Mb, "{0:x8}");
        foreach (var browser in new[] { Path.Combine("Google", "Chrome"), Path.Combine("Microsoft", "Edge") })
        {
            var profile = Path.Combine(s.LocalAppData, browser, "User Data", "Default");
            Sparse(Path.Combine(profile, "Preferences"), 2048);
            Sparse(Path.Combine(profile, "Login Data"), 64 * 1024);
            Sparse(Path.Combine(profile, "Bookmarks"), 32 * 1024);
            Many(Path.Combine(profile, "Cache", "Cache_Data"), 120, 4 * Mb, "f_{0:x6}");
            Many(Path.Combine(profile, "Code Cache", "js"), 60, 2 * Mb, "{0:x16}_0");
            Many(Path.Combine(profile, "GPUCache"), 8, 6 * Mb, "data_{0}");
        }

        // Opera GX: settings in %APPDATA%\…\Default, caches split between %LOCALAPPDATA% and %APPDATA%.
        var operaRoaming = Path.Combine(s.RoamingAppData, "Opera Software", "Opera GX Stable", "Default");
        var operaLocal = Path.Combine(s.LocalAppData, "Opera Software", "Opera GX Stable", "Default");
        Sparse(Path.Combine(operaRoaming, "Preferences"), 2048);
        Many(Path.Combine(operaLocal, "Cache", "Cache_Data"), 90, 5 * Mb, "f_{0:x6}");
        Many(Path.Combine(operaRoaming, "Code Cache", "js"), 40, 2 * Mb, "{0:x16}_0");
        Many(Path.Combine(operaRoaming, "GPUCache"), 6, 5 * Mb, "data_{0}");

        // Firefox.
        Directory.CreateDirectory(Path.Combine(s.RoamingAppData, "Mozilla", "Firefox", "Profiles", "k3x9.default-release"));
        Many(Path.Combine(s.LocalAppData, "Mozilla", "Firefox", "Profiles", "k3x9.default-release", "cache2", "entries"), 140, 3 * Mb, "{0:X16}");
    }

    private static void SeedDuplicates(string root, bool tr)
    {
        string L(string turkish, string english) => tr ? turkish : english;
        string Photo(string relative, int seed)
        {
            using var bitmap = DemoImages.Landscape(seed, 1600, 1067);
            return DemoImages.Save(bitmap, Path.Combine(root, relative), ageDays: 30 + seed);
        }

        void Copy(string from, string relative, int ageDays)
        {
            var target = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(from, target, overwrite: true);
            Age(target, ageDays);
        }

        var a = Photo(Path.Combine(L("Fotoğraflar", "Photos"), "2026", "DSC_0412.jpg"), 31);
        Copy(a, Path.Combine(L("Yedek", "Backup"), "DSC_0412.jpg"), 90);
        Copy(a, Path.Combine(L("İndirilenler", "Downloads"), "DSC_0412 (1).jpg"), 3);
        var b = Photo(Path.Combine(L("Fotoğraflar", "Photos"), "2026", "DSC_0518.jpg"), 32);
        Copy(b, Path.Combine(L("Yedek", "Backup"), "DSC_0518.jpg"), 85);
        var c = Photo(Path.Combine(L("Fotoğraflar", "Photos"), "2025", "IMG_7781.jpg"), 33);
        Copy(c, Path.Combine(L("Telefon yedeği", "Phone backup"), "IMG_7781.jpg"), 200);

        var random = new Random(5);
        string Random(string relative, int size)
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return Age(path, 20);
        }

        var deck = Random(Path.Combine(L("Belgeler", "Documents"), L("Yıllık sunum.pptx", "Annual review.pptx")), 2_400_000);
        Copy(deck, Path.Combine(L("Masaüstü", "Desktop"), L("Yıllık sunum - Kopya.pptx", "Annual review - Copy.pptx")), 15);
        var song = Random(Path.Combine(L("Müzik", "Music"), "Night Drive.mp3"), 3_100_000);
        Copy(song, Path.Combine(L("İndirilenler", "Downloads"), "Night Drive.mp3"), 40);
        Copy(song, Path.Combine(L("Yedek", "Backup"), L("Müzik", "Music"), "Night Drive.mp3"), 120);
        var video = Random(Path.Combine(L("Videolar", "Videos"), L("Doğum günü.mp4", "Birthday.mp4")), 4_800_000);
        Copy(video, Path.Combine(L("Telefon yedeği", "Phone backup"), "VID_20260412.mp4"), 160);
    }

    private static string[] SeedSmart(string root, bool tr)
    {
        string L(string turkish, string english) => tr ? turkish : english;
        var pictures = Path.Combine(root, L("Resimler", "Pictures"));
        var downloads = Path.Combine(root, L("İndirilenler", "Downloads"));
        var projects = Path.Combine(root, L("Projeler", "Projects"));

        // Similar shots: a burst of three (one shaky) and an edited copy.
        using (var scene = DemoImages.Landscape(41, 2000, 1333))
        {
            var trip = Path.Combine(pictures, L("Tatil 2026", "Vacation 2026"));
            DemoImages.Save(scene, Path.Combine(trip, "IMG_2041.jpg"), 40);
            using (var burst = DemoImages.Resized(scene, 1900, 1266))
                DemoImages.Save(burst, Path.Combine(trip, "IMG_2042.jpg"), 40, quality: 80);
            using (var shaky = DemoImages.Blurred(scene, 6))
                DemoImages.Save(shaky, Path.Combine(trip, "IMG_2043.jpg"), 40);
        }

        using (var scene = DemoImages.Landscape(42, 1800, 1200))
        {
            var nature = Path.Combine(pictures, L("Doğa", "Nature"));
            DemoImages.Save(scene, Path.Combine(nature, "DSC_0730.jpg"), 75);
            using var edit = DemoImages.Resized(scene, 1200, 800);
            DemoImages.Save(edit, Path.Combine(nature, L("DSC_0730 düzenlenmiş.jpg", "DSC_0730 edited.jpg")), 70, quality: 75);
        }

        for (var i = 0; i < 4; i++)
        {
            using var single = DemoImages.Landscape(50 + i, 1600, 1067);
            DemoImages.Save(single, Path.Combine(pictures, L("Doğa", "Nature"), $"DSC_08{10 + i}.jpg"), 60 + i);
        }

        // Blurry shots.
        for (var i = 0; i < 2; i++)
        {
            using var scene = DemoImages.Landscape(60 + i, 1600, 1067);
            using var blurred = DemoImages.Blurred(scene, 7);
            DemoImages.Save(blurred, Path.Combine(pictures, L("Telefon", "Phone"), $"IMG_31{20 + i}.jpg"), 120);
        }

        // Screenshots.
        var shots = Path.Combine(pictures, L("Ekran görüntüleri", "Screenshots"));
        for (var i = 0; i < 4; i++)
        {
            using var ui = DemoImages.Screenshot(70 + i);
            var name = string.Format(System.Globalization.CultureInfo.InvariantCulture, L("Ekran görüntüsü 2026-09-{0:00} 14{1:00}12.png", "Screenshot 2026-09-{0:00} 14{1:00}12.png"), 3 + (i * 6), 10 + i);
            DemoImages.Save(ui, Path.Combine(shots, name), 30 + i, SKEncodedImageFormat.Png);
        }

        // Forgotten files.
        Sparse(Path.Combine(downloads, "VideoEditor-Setup-2.4.exe"), 186 * Mb, 95);
        Sparse(Path.Combine(downloads, "linux-desktop-24.04-amd64.iso"), (long)(5.8 * Gb), 210);
        Sparse(Path.Combine(downloads, L("fotoğraflar-2025.zip", "photos-2025.zip")), (long)(1.3 * Gb), 160);
        Sparse(Path.Combine(downloads, L("rapor.pdf", "report.pdf")), 3_456_789, 12);
        Sparse(Path.Combine(downloads, L("rapor (1).pdf", "report (1).pdf")), 3_456_789, 12);
        Sparse(Path.Combine(downloads, L("film.mkv.crdownload", "movie.mkv.crdownload")), 740 * Mb, 9);
        Sparse(Path.Combine(downloads, L("Yedek-disk.vhdx", "Old-backup.vhdx")), 22 * Gb, 300);
        var app = Path.Combine(projects, L("eski-web-sitesi", "old-website"));
        Sparse(Path.Combine(app, "package.json"), 1200, 240);
        for (var i = 0; i < 40; i++)
            Sparse(Path.Combine(app, "node_modules", $"package-{i:00}", "index.js"), 9 * Mb, 240);
        Directory.SetLastWriteTimeUtc(app, DateTime.UtcNow.AddDays(-240));
        Directory.SetLastWriteTimeUtc(Path.Combine(app, "node_modules"), DateTime.UtcNow.AddDays(-240));

        return [pictures, downloads, projects];
    }

    private static void SeedLeftovers(ShellFixture app)
    {
        var folder = Path.Combine(app.Root, "AppData", "Local", "Contoso", "Photo Studio");
        Sparse(Path.Combine(folder, "cache", "thumbnails.db"), 380 * Mb);
        Sparse(Path.Combine(folder, "presets.json"), 18_000);
        var roaming = Path.Combine(app.Root, "AppData", "Roaming", "Contoso Photo Studio");
        Sparse(Path.Combine(roaming, "settings.json"), 4_200);
        var notes = Path.Combine(app.Root, "Documents", "photo-studio-notes.txt");
        Sparse(notes, 1_800);
        DemoLeftovers.Results =
        [
            new Leftover(new ArtifactReference(ArtifactKind.Directory, folder), 380 * Mb + 18_000, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", "Photo Studio")),
            new Leftover(new ArtifactReference(ArtifactKind.Directory, roaming), 4_200, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", "Contoso Photo Studio")),
            new Leftover(new ArtifactReference(ArtifactKind.File, notes), 1_800, LeftoverConfidence.Low, new LocalizedMessage("Leftover.Reason.SimilarName", "photo-studio-notes.txt")),
        ];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, nint inBuffer, int inSize, nint outBuffer, int outSize, out int returned, nint overlapped);

    // ------------------------------------------------------------------ fake platform services (demo data)

    private static readonly DiskHealth[] Disks =
    [
        new("Samsung SSD 990 PRO 2TB", DriveMediaType.Nvme, 2000 * Gb, DiskHealthStatus.Healthy, 4, 39, 3120, 0, false),
        new("WD Blue SN580 1TB", DriveMediaType.Nvme, 1000 * Gb, DiskHealthStatus.Healthy, 11, 42, 8410, 0, false),
        new("Seagate BarraCuda 4TB", DriveMediaType.Hdd, 4000 * Gb, DiskHealthStatus.Healthy, null, 35, 12_960, 0, false),
    ];

    private static readonly SecuritySummary Security =
        new([new AntivirusInfo("Windows Defender", true, true)], true, true, true, false, Now.AddDays(-4), Now.AddDays(-2));

    private static readonly BootInfo Boot = new(Now.AddHours(-26), TimeSpan.FromHours(26),
    [
        new(Now.AddHours(-26), TimeSpan.FromSeconds(21.4)),
        new(Now.AddDays(-2), TimeSpan.FromSeconds(24.9)),
        new(Now.AddDays(-3), TimeSpan.FromSeconds(23.1)),
        new(Now.AddDays(-5), TimeSpan.FromSeconds(31.7)),
        new(Now.AddDays(-6), TimeSpan.FromSeconds(22.8)),
        new(Now.AddDays(-8), TimeSpan.FromSeconds(26.0)),
    ]);

    private sealed class DemoProbe : IPlatformHealthProbe
    {
        private long _received = 40 * Gb;
        private int _tick;

        public Task<IReadOnlyList<DiskHealth>> GetDiskHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DiskHealth>>(Disks);

        public Task<BootInfo> GetBootInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(Boot);

        public Task<HardwareSummary> GetHardwareAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HardwareSummary(
            "Zelora", "Gaming Desktop",
            new CpuInfo("AMD Ryzen 7 7800X3D 8-Core Processor", 8, 16, 4200),
            [new GpuInfo("NVIDIA GeForce RTX 4070 SUPER", "32.0.15.6614", 12 * Gb)],
            new MemoryInfo(2, 4, 32 * Gb, 6000),
            "B650 GAMING WIFI", "3.10", new DateOnly(2026, 6, 18)));

        public Task<IReadOnlyList<TemperatureReading>> GetTemperaturesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TemperatureReading>>(
            [
                new(TemperatureSource.Cpu, "CPU", 54),
                new(TemperatureSource.Gpu, "NVIDIA GeForce RTX 4070 SUPER", 61),
                new(TemperatureSource.Disk, "Samsung SSD 990 PRO 2TB", 39),
                new(TemperatureSource.Disk, "Seagate BarraCuda 4TB", 35),
            ]);

        public IReadOnlyList<NetworkAdapterInfo> GetNetworkAdapters()
        {
            _tick++;
            _received += (long)((3.5 + Math.Sin(_tick / 2.0)) * 2 * Mb);
            return [new NetworkAdapterInfo("Wi-Fi", NetworkKind.WiFi, "192.168.1.24", 1_200_000_000, _received, _received / 8)];
        }

        public Task<SecuritySummary> GetSecurityAsync(CancellationToken cancellationToken = default) => Task.FromResult(Security);
    }

    private sealed class DemoHealth : ISystemHealthService
    {
        public Task<SystemHealthSnapshot> EvaluateAsync(bool refreshJunk = false, CancellationToken cancellationToken = default)
        {
            var junk = (long)(3.4 * Gb);
            var inputs = new HealthInputs(1000 * Gb, 412 * Gb, junk, 10, 1, TimeSpan.FromSeconds(21.4), TimeSpan.FromHours(26), Disks, Now.AddHours(-5), Now) { Security = Security };
            return Task.FromResult(new SystemHealthSnapshot(HealthScoring.Compute(inputs), Disks, Boot, Security, junk));
        }
    }

    private sealed class DemoDisks(bool turkish) : IPlatformDiskService
    {
        public Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VolumeInfo>>(
            [
                new(@"C:\", "Windows", "NTFS", 1000 * Gb, 412 * Gb, DriveMediaType.Nvme, true, "WD Blue SN580 1TB", "NVMe"),
                new(@"D:\", L("Oyunlar", "Games"), "NTFS", 2000 * Gb, 736 * Gb, DriveMediaType.Nvme, false, "Samsung SSD 990 PRO 2TB", "NVMe"),
                new(@"E:\", L("Arşiv", "Archive"), "NTFS", 4000 * Gb, 1830 * Gb, DriveMediaType.Hdd, false, "Seagate BarraCuda 4TB", "SATA"),
            ]);

        public Task<FragmentationReport> AnalyzeAsync(string rootPath, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FragmentationReport(rootPath, 0.4, 12, 240_000, null, null, DriveOptimizationKind.Retrim));

        public Task<DriveOptimizationResult> OptimizeAsync(string rootPath, DriveOptimizationKind kind, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveOptimizationResult(rootPath, kind, true, TimeSpan.FromSeconds(8), null, null));

        private string L(string tr, string en) => turkish ? tr : en;
    }

    /// <summary>The real tweak catalog with a believable mix of states and the usual pre-installed apps.</summary>
    private sealed class DemoDebloat : IDebloatService
    {
        private static readonly string[] AlreadyApplied = ["AdvertisingId", "ShowFileExtensions", "LockScreenTips"];

        private readonly Dictionary<string, DebloatState> _states;

        public DemoDebloat()
        {
            Rules = new ZeloraTune.Platform.Windows.Debloat.WindowsDebloatService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ZeloraTune.Platform.Windows.Debloat.WindowsDebloatService>.Instance).Rules;
            _states = Rules.ToDictionary(r => r.Id, r => AlreadyApplied.Contains(r.Id) ? DebloatState.Applied : r.Id == "Suggestions" ? DebloatState.Partial : DebloatState.NotApplied);
        }

        public bool IsSupported => true;

        public IReadOnlyList<DebloatRuleInfo> Rules { get; }

        public Task<IReadOnlyList<DebloatRuleItem>> InspectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DebloatRuleItem>>([.. Rules.Select(r => new DebloatRuleItem(r, _states[r.Id]))]);

        public IReadOnlyList<ArtifactReference> GetBackupArtifacts(IReadOnlyCollection<DebloatChange> changes) => [];

        public Task<IReadOnlyList<DebloatChangeResult>> ApplyAsync(IReadOnlyList<DebloatChange> changes, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DebloatChangeResult>>([.. changes.Select(c => new DebloatChangeResult(c.RuleId, c.Apply, ItemOutcome.Succeeded, c.Apply ? DebloatState.Applied : DebloatState.NotApplied))]);

        public Task<IReadOnlyList<AppxBloatPackage>> FindPackagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AppxBloatPackage>>(
            [
                App("Clipchamp.Clipchamp", "yxz26nhyzhsrt", "Microsoft Clipchamp", AppxBloatCategory.SafeToRemove),
                App("Microsoft.BingNews", "8wekyb3d8bbwe", "Microsoft News", AppxBloatCategory.SafeToRemove),
                App("Microsoft.BingWeather", "8wekyb3d8bbwe", "MSN Weather", AppxBloatCategory.SafeToRemove),
                App("Microsoft.GetHelp", "8wekyb3d8bbwe", "Get Help", AppxBloatCategory.SafeToRemove),
                App("Microsoft.MicrosoftSolitaireCollection", "8wekyb3d8bbwe", "Solitaire & Casual Games", AppxBloatCategory.SafeToRemove),
                App("Microsoft.WindowsFeedbackHub", "8wekyb3d8bbwe", "Feedback Hub", AppxBloatCategory.SafeToRemove),
                App("Microsoft.ZuneMusic", "8wekyb3d8bbwe", "Media Player", AppxBloatCategory.SafeToRemove),
                App("Microsoft.XboxGamingOverlay", "8wekyb3d8bbwe", "Xbox Game Bar", AppxBloatCategory.Caution),
                App("Microsoft.ScreenSketch", "8wekyb3d8bbwe", "Snipping Tool", AppxBloatCategory.Caution),
                App("Microsoft.Windows.Photos", "8wekyb3d8bbwe", "Microsoft Photos", AppxBloatCategory.Caution),
            ]);

        private static AppxBloatPackage App(string name, string publisherId, string display, AppxBloatCategory category) =>
            new(name, $"{name}_{publisherId}", $"{name}_1.0.0.0_x64__{publisherId}", display, "Microsoft Corporation", "1.0.0.0", category, true);

        public Task<IReadOnlyList<ItemResult>> RemovePackagesAsync(IReadOnlyList<AppxBloatPackage> packages, bool deprovision, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ItemResult>>([.. packages.Select(p => new ItemResult(p.FamilyName, ItemOutcome.Succeeded))]);

        public bool OpenStorePage(string familyName) => true;

        public Task<bool> RestartExplorerAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class DemoStartup : IPlatformStartupManager
    {
        private static readonly StartupEntry[] Entries =
        [
            Entry("1", "Fourth Coffee Chat", "Fourth Coffee", StartupImpact.High, 4.8),
            Entry("2", "Contoso Cloud Drive", "Contoso Ltd.", StartupImpact.High, 3.9),
            Entry("3", "Tailspin Game Launcher", "Tailspin Toys", StartupImpact.Medium, 2.2),
            Entry("4", "Northwind Updater", "Northwind Traders", StartupImpact.Medium, 1.6, enabled: false),
            Entry("5", "Fabrikam Music", "Fabrikam, Inc.", StartupImpact.Medium, 1.4),
            Entry("6", "Litware Mouse Center", "Litware", StartupImpact.Low, 0.6),
            Entry("7", "Proseware VPN", "Proseware", StartupImpact.Low, 0.5, enabled: false),
            Entry("8", "Wingtip Screen Recorder", "Wingtip Toys", StartupImpact.Low, 0.4),
            Entry("9", "Adventure Works Maps Helper", "Adventure Works", StartupImpact.None, 0.1, enabled: false),
            Entry("10", "Graphics Driver Tray", "GPU Vendor", StartupImpact.Low, 0.3),
            Hidden("11", "Contoso Cloud Drive Updater", "Contoso Ltd.", StartupLocationKind.ScheduledTask, @"\Contoso\CloudDriveUpdater", true),
            Hidden("12", "Fabrikam Licensing Service", "Fabrikam, Inc.", StartupLocationKind.Service, "FabrikamLicensing", true),
            Hidden("13", "Tailspin Anti-Cheat", "Tailspin Toys", StartupLocationKind.Service, "TailspinAC", false),
            Hidden("14", "Litware Device Helper", "Litware", StartupLocationKind.Service, "LitwareHelper", true),
        ];

        private static StartupEntry Hidden(string id, string name, string publisher, StartupLocationKind kind, string detail, bool enabled) => new(
            id, name, $@"C:\Program Files\{publisher}\{name.Replace(" ", string.Empty, StringComparison.Ordinal)}.exe", null, publisher,
            kind, StartupScope.AllUsers, detail, enabled, false, StartupImpact.Low, TimeSpan.FromSeconds(0.3));

        private static StartupEntry Entry(string id, string name, string publisher, StartupImpact impact, double delay, bool enabled = true) => new(
            id, name, $"\"C:\\Program Files\\{publisher}\\{name}\\{name.Replace(" ", string.Empty, StringComparison.Ordinal)}.exe\" --background",
            $@"C:\Program Files\{publisher}\{name}\{name.Replace(" ", string.Empty, StringComparison.Ordinal)}.exe", publisher,
            id is "3" or "8" ? StartupLocationKind.StartupFolder : StartupLocationKind.RegistryRun, StartupScope.CurrentUser,
            id is "3" or "8" ? "Startup" : @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", enabled, false, impact, TimeSpan.FromSeconds(delay));

        public Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StartupEntry>>(Entries);

        public Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(entry with { IsEnabled = enabled });

        public Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<ArtifactReference> GetArtifacts(StartupEntry entry) => [];
    }

    private sealed class DemoBooster : IPlatformPerformanceBooster
    {
        public Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default)
        {
            ProcessSnapshot P(int id, string name, double workingMb, double cpu, bool foreground = false, bool critical = false) =>
                new(id, name, $@"C:\Program Files\{name}\{name}.exe", (long)(workingMb * Mb), (long)(workingMb * 0.8 * Mb), cpu, foreground, critical);
            return Task.FromResult<IReadOnlyList<ProcessSnapshot>>(
            [
                P(4120, "TailspinRacing", 6_820, 31.5, foreground: true),
                P(2210, "ContosoBrowser", 2_140, 4.2),
                P(3300, "FourthCoffeeChat", 1_180, 1.1),
                P(1880, "explorer", 412, 0.6, critical: true),
                P(2760, "FabrikamMusic", 386, 0.9),
                P(5120, "ContosoCloudDrive", 271, 0.3),
                P(992, "dwm", 248, 2.4, critical: true),
                P(6240, "WingtipRecorder", 196, 0.2),
                P(7010, "LitwareMouseCenter", 141, 0.1),
                P(1440, "svchost", 96, 0.1, critical: true),
                P(8110, "NorthwindUpdater", 72, 0),
            ]);
        }

        public IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile) => ["WSearch", "SysMain", "DiagTrack", "Spooler", "MapsBroker", "PcaSvc"];

        public IReadOnlyList<string> GetDefaultClosableApps() => ["OneDrive", "WhatsApp", "CrossDeviceService", "TeamViewer"];

        public Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default)
        {
            var result = new BoostResult((long)(2.6 * Gb), 38, options.ServicesToSuspend, [])
            {
                ClosedApps = options.Profile == BoostProfile.Game ? ["OneDrive", "WhatsApp", "TeamViewer"] : [],
            };
            return Task.FromResult<IBoostSession>(new Session(result));
        }

        public Task<IReadOnlyList<string>> RecoverInterruptedSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        private sealed class Session(BoostResult result) : IBoostSession
        {
            public BoostResult Result { get; } = result;

            public bool IsActive { get; private set; } = true;

            public ValueTask DisposeAsync()
            {
                IsActive = false;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class DemoUninstaller : IPlatformUninstaller
    {
        private readonly List<InstalledApp> _installed =
        [
            App("a", "Contoso Photo Studio", "Contoso Ltd.", "8.2.1", 2_150, 120),
            App("b", "Tailspin Racing", "Tailspin Toys", "1.14.0", 68_400, 30),
            App("c", "Northwind Office Suite", "Northwind Traders", "2026.3", 3_870, 400),
            App("d", "Fabrikam Music", "Fabrikam, Inc.", "5.0.7", 412, 260),
            App("e", "Fourth Coffee Chat", "Fourth Coffee", "3.9.2", 690, 90, AppPackageKind.Msix),
            App("f", "Adventure Works Maps", "Adventure Works", "12.1", 1_240, 600),
            App("g", "Litware Mouse Center", "Litware", "4.4.0", 310, 520),
            App("h", "Proseware VPN", "Proseware", "7.1.3", 156, 45),
            App("i", "Wingtip Screen Recorder", "Wingtip Toys", "2.8.0", 228, 75),
            App("j", "Coho Vineyard Recipes", "Coho Vineyard", "1.2.0", 96, 700, AppPackageKind.Msix),
            App("k", "Alpine Ski Planner", "Alpine Ski House", "3.0.1", 74, 330),
            App("l", "Lucerne Reader", "Lucerne Publishing", "6.5.0", 188, 210, AppPackageKind.Msi),
            App("m", "Margie's Travel", "Margie's Travel", "2.2.4", 132, 150, AppPackageKind.Msix),
            App("n", "Woodgrove Budget", "Woodgrove Bank", "9.0.0", 210, 800, AppPackageKind.Msi),
        ];

        private static InstalledApp App(string id, string name, string publisher, string version, long sizeMb, int ageDays, AppPackageKind kind = AppPackageKind.Win32) => new(
            id, name, publisher, version, DateOnly.FromDateTime(DateTime.Today.AddDays(-ageDays)), sizeMb * Mb, $@"C:\Program Files\{publisher}\{name}", null, kind,
            AppArchitecture.X64, false, new Dictionary<string, string> { ["UninstallString"] = $"\"C:\\Program Files\\{publisher}\\{name}\\uninstall.exe\"" });

        public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledApp>>(_installed.ToArray());

        public Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            _installed.Remove(app);
            return Task.FromResult(new UninstallResult(app, true, 0, true, null));
        }

        public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app) => [];
    }

    private sealed class DemoLeftovers : IPlatformLeftoverScanner
    {
        public static IReadOnlyList<Leftover> Results { get; set; } = [];

        public Task<IReadOnlyList<Leftover>> ScanAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(app.Id == "a" ? Results : []);
    }

    private sealed class DemoRestorePoints(bool turkish) : IPlatformRestorePointService
    {
        private readonly List<RestorePointEntry> _points =
        [
            new(214, Now.AddDays(-1), "Windows Update"),
            new(213, Now.AddDays(-6), turkish ? "Zelora Tune with AI: elle oluşturulan nokta" : "Zelora Tune with AI: manual restore point"),
            new(212, Now.AddDays(-13), turkish ? "Northwind Office Suite kuruldu" : "Installed Northwind Office Suite"),
        ];

        public bool IsSupported => true;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            _points.Insert(0, new RestorePointEntry(_points[0].SequenceNumber + 1, DateTimeOffset.UtcNow, description));
            return Task.FromResult(new RestorePointResult(true, _points[0].SequenceNumber, new LocalizedMessage("Messages.RestorePointCreated")));
        }

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>(_points.ToArray());
    }

    private const string CurrentVersion = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion";
    private const string PhotoStudioUninstall = CurrentVersion + @"\Uninstall\{8D6F1A42-5B7C-4E21-9A3F-2C61E0B4D7A9}";
    private const string ToolbarUninstall = CurrentVersion + @"\Uninstall\{3F2A7C11-9D4E-4B8A-A1C5-7E0D92B6F433}";

    private sealed class DemoRegistryCleaner : IPlatformRegistryCleaner
    {
        public IReadOnlyList<RegistryCategoryInfo> Categories { get; } =
            new ZeloraTune.Platform.Windows.RegistryCare.WindowsRegistryCleaner(new([], [], [], [], [], [], [], [], [], null, null)).Categories;

        public Task<IReadOnlyList<RegistryIssue>> ScanAsync(IReadOnlySet<RegistryIssueCategory> categories, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            RegistryIssue Key(RegistryIssueCategory category, string key, string problem, params object[] args) =>
                new(category, new ArtifactReference(ArtifactKind.RegistryKey, key), new LocalizedMessage(problem, args));
            RegistryIssue Value(RegistryIssueCategory category, string key, string value, string problem, params object[] args) =>
                new(category, new ArtifactReference(ArtifactKind.RegistryValue, key, value), new LocalizedMessage(problem, args));
            var muiCache = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
            RegistryIssue[] issues =
            [
                Key(RegistryIssueCategory.ObsoleteSoftware, ToolbarUninstall, "Registry.Problem.ObsoleteSoftware", "Northwind Toolbar 2.1"),
                Key(RegistryIssueCategory.ObsoleteSoftware, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\WingtipUpdater", "Registry.Problem.ObsoleteSoftware", "Wingtip Updater"),
                Value(RegistryIssueCategory.SharedDlls, CurrentVersion + @"\SharedDLLs", @"C:\Program Files\Common Files\Fabrikam\fbcore.dll", "Registry.Problem.MissingFile", @"C:\Program Files\Common Files\Fabrikam\fbcore.dll"),
                Value(RegistryIssueCategory.SharedDlls, CurrentVersion + @"\SharedDLLs", @"C:\Program Files\Common Files\Fabrikam\fbcodec64.dll", "Registry.Problem.MissingFile", @"C:\Program Files\Common Files\Fabrikam\fbcodec64.dll"),
                Key(RegistryIssueCategory.AppPaths, CurrentVersion + @"\App Paths\fabrikamplayer.exe", "Registry.Problem.MissingFile", @"C:\Program Files\Fabrikam Player\fabrikamplayer.exe"),
                Value(RegistryIssueCategory.StartupEntries, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Litware Helper", "Registry.Problem.MissingProgram", @"C:\Program Files (x86)\Litware\helper.exe"),
                Value(RegistryIssueCategory.MuiCache, muiCache, @"C:\Program Files\Tailspin\launcher.exe.FriendlyAppName", "Registry.Problem.MissingFile", @"C:\Program Files\Tailspin\launcher.exe"),
                Value(RegistryIssueCategory.MuiCache, muiCache, @"C:\Program Files\Tailspin\launcher.exe.ApplicationCompany", "Registry.Problem.MissingFile", @"C:\Program Files\Tailspin\launcher.exe"),
                Value(RegistryIssueCategory.InstallerFolders, CurrentVersion + @"\Installer\Folders", @"C:\Program Files\Northwind Toolbar\", "Registry.Problem.MissingFolder", @"C:\Program Files\Northwind Toolbar\"),
                new(RegistryIssueCategory.FirewallRules, new ArtifactReference(ArtifactKind.FirewallRule, @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", "{6A1F2E3D-7C44-4B9E-8F10-2D3C4B5A6E7F}"),
                    new LocalizedMessage("Registry.Problem.FirewallRule", "Tailspin Racing Server", @"C:\Program Files\Tailspin\server.exe")),
            ];
            return Task.FromResult<IReadOnlyList<RegistryIssue>>(issues.Where(i => categories.Contains(i.Category)).ToArray());
        }
    }

    private sealed class DemoRegistryBrowser : IPlatformRegistryBrowser
    {
        public RegistryKeyPreview Preview(string keyPath, int maxValues = 64)
        {
            RegistryValueInfo S(string name, string data) => new(name, "REG_SZ", data);
            RegistryValueInfo D(string name, int number) => new(name, "REG_DWORD", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0x{number:X8} ({number})"));
            IReadOnlyList<RegistryValueInfo> values = keyPath switch
            {
                PhotoStudioUninstall =>
                [
                    S("DisplayName", "Contoso Photo Studio"), S("DisplayVersion", "8.2.1"), S("Publisher", "Contoso Ltd."),
                    S("InstallLocation", @"C:\Program Files\Contoso\Photo Studio\"), S("UninstallString", "MsiExec.exe /X{8D6F1A42-5B7C-4E21-9A3F-2C61E0B4D7A9}"),
                    S("DisplayIcon", @"C:\Program Files\Contoso\Photo Studio\photostudio.exe,0"), D("EstimatedSize", 2_201_600), D("WindowsInstaller", 1), D("NoRepair", 1),
                ],
                ToolbarUninstall =>
                [
                    S("DisplayName", "Northwind Toolbar 2.1"), S("DisplayVersion", "2.1.0.418"), S("Publisher", "Northwind Traders"),
                    S("InstallLocation", @"C:\Program Files\Northwind Toolbar\"), S("UninstallString", "\"C:\\Program Files\\Northwind Toolbar\\unins000.exe\""),
                    D("EstimatedSize", 18_432),
                ],
                _ when keyPath.EndsWith("App Paths\\fabrikamplayer.exe", StringComparison.Ordinal) =>
                    [S(string.Empty, @"C:\Program Files\Fabrikam Player\fabrikamplayer.exe"), S("Path", @"C:\Program Files\Fabrikam Player\")],
                _ when keyPath.EndsWith(@"\Run", StringComparison.Ordinal) =>
                    [S("Litware Helper", "\"C:\\Program Files (x86)\\Litware\\helper.exe\" /tray"), S("Fourth Coffee Chat", "\"C:\\Users\\Demo\\AppData\\Local\\FourthCoffee\\chat.exe\" --minimized")],
                _ =>
                [
                    S(string.Empty, "Contoso Photo Studio"), S("InstallPath", @"C:\Program Files\Contoso\Photo Studio"), S("Language", "tr-TR"),
                    D("FirstRun", 0), new RegistryValueInfo("Window", "REG_BINARY", "2C 00 00 00 02 00 00 00 03 00 00 00 FF FF FF FF"),
                ],
            };
            return new RegistryKeyPreview(keyPath, true, keyPath.EndsWith("Photo Studio", StringComparison.Ordinal) ? 4 : 0, values, false);
        }

        public bool OpenInEditor(string keyPath) => true;
    }

    private sealed class DemoForceUninstaller : IPlatformForceUninstaller
    {
        public Task<ForceUninstallAnalysis> AnalyzeAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Leftover Item(ArtifactKind kind, string location, string reason, LeftoverConfidence confidence = LeftoverConfidence.High, long size = 0, string? value = null, object? arg = null) =>
                new(new ArtifactReference(kind, location, value), size, confidence, arg is null ? new LocalizedMessage(reason) : new LocalizedMessage(reason, arg));
            Leftover[] items =
            [
                Item(ArtifactKind.RegistryKey, PhotoStudioUninstall, "Leftover.Reason.Registration"),
                Item(ArtifactKind.RegistryKey, @"HKLM\SOFTWARE\Classes\Installer\Products\24A1F6D8C7B512E4A9F3C2160E4B7D9A", "Leftover.Reason.InstallerRegistration"),
                Item(ArtifactKind.RegistryKey, @"HKLM\SOFTWARE\Contoso\Photo Studio", "Leftover.Reason.NameMatch", arg: "Photo Studio"),
                Item(ArtifactKind.RegistryKey, @"HKCU\Software\Contoso\Photo Studio", "Leftover.Reason.NameMatch", arg: "Photo Studio"),
                Item(ArtifactKind.RegistryKey, @"HKLM\SOFTWARE\Classes\ContosoPhoto.Image", "Leftover.Reason.FileType"),
                Item(ArtifactKind.RegistryKey, @"HKLM\SOFTWARE\Classes\Directory\shell\ContosoPhotoImport", "Leftover.Reason.ContextMenu"),
                Item(ArtifactKind.RegistryKey, CurrentVersion + @"\App Paths\photostudio.exe", "Leftover.Reason.AppPath"),
                Item(ArtifactKind.RegistryValue, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Leftover.Reason.StartupEntry", value: "ContosoPhotoAgent"),
                Item(ArtifactKind.RegistryKey, @"HKLM\SOFTWARE\Classes\CLSID\{6B2C9F14-3A8E-4D21-B7C5-90E1F2A3D4B6}", "Leftover.Reason.ComClass"),
                Item(ArtifactKind.RegistryKey, @"HKCU\Software\Contoso", "Leftover.Reason.PublisherFolder", LeftoverConfidence.Medium, arg: "Contoso"),
                Item(ArtifactKind.Directory, @"C:\Program Files\Contoso\Photo Studio", "Leftover.Reason.InstallFolder", size: 1_934_000_000),
                Item(ArtifactKind.Directory, @"C:\ProgramData\Contoso\Photo Studio", "Leftover.Reason.NameMatch", size: 251_000_000, arg: "Photo Studio"),
                Item(ArtifactKind.Directory, @"C:\Users\Demo\AppData\Roaming\Contoso\Photo Studio", "Leftover.Reason.NameMatch", size: 38_400_000, arg: "Photo Studio"),
                Item(ArtifactKind.File, @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Contoso Photo Studio.lnk", "Leftover.Reason.Shortcut", size: 2_100),
                Item(ArtifactKind.File, @"C:\Users\Demo\Documents\photo-studio-notes.txt", "Leftover.Reason.SimilarName", LeftoverConfidence.Low, 1_800, arg: "photo-studio-notes.txt"),
                Item(ArtifactKind.Service, "ContosoPhotoSync", "Leftover.Reason.PointsToInstallFolder"),
                Item(ArtifactKind.ScheduledTask, @"\Contoso\Photo Studio Update", "Leftover.Reason.PointsToInstallFolder"),
                Item(ArtifactKind.FirewallRule, @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", "Leftover.Reason.FirewallRule", value: "{C1D2E3F4-0000-4A5B-9C8D-112233445566}"),
            ];
            RunningProcessInfo[] processes = [new(7412, "PhotoStudioAgent", @"C:\Program Files\Contoso\Photo Studio\PhotoStudioAgent.exe")];
            return Task.FromResult(new ForceUninstallAnalysis(app, processes, items));
        }

        public Task<IReadOnlyList<ItemResult>> EndProcessesAsync(IReadOnlyList<RunningProcessInfo> processes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ItemResult>>(processes.Select(p => new ItemResult(p.Name, ItemOutcome.Succeeded)).ToArray());
    }

    private sealed class DemoRecycleBin : ZeloraTune.Platform.Windows.Junk.IRecycleBin
    {
        public IReadOnlyList<ZeloraTune.Platform.Windows.Junk.RecycleBinDrive> Query() =>
            [new(@"C:\", (long)(1.6 * Gb), 214), new(@"D:\", 380 * Mb, 37)];

        public bool Empty() => true;
    }

    private sealed class DemoPlatformInfo : IPlatformInfo
    {
        private readonly ZeloraTune.Platform.Windows.WindowsPlatformInfo _real = new();

        public OperatingSystemFamily Family => _real.Family;

        public string OsDescription => _real.OsDescription;

        public Architecture OsArchitecture => _real.OsArchitecture;

        public bool IsElevated => true;
    }

    private sealed class DemoInstallation : IPlatformInstallation
    {
        public InstallationMode Mode => InstallationMode.Installed;

        public string ExecutablePath => @"C:\Program Files\Zelora Tune\ZeloraTune.exe";

        public bool IsExecutableProtected => true;

        public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        public string DefaultInstallDirectory => @"C:\Program Files\Zelora Tune";

        public string? ValidateInstallDirectory(string directory) => null;

        public InstalledCopy? FindInstalled() => null;

        public Task<string> InstallAsync(InstallOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(Path.Combine(options.Directory, "ZeloraTune.exe"));

        public Task UninstallAsync(bool removeUserData, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

/// <summary>Generated, photo-like demo pictures (landscapes) and application screenshots.</summary>
internal static class DemoImages
{
    public static SKBitmap Landscape(int seed, int width, int height)
    {
        var random = new Random(seed);
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        float hue = random.Next(360);
        float W = width, H = height;

        using (var sky = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, H * 0.65f),
                [SKColor.FromHsv(hue, 60, 70), SKColor.FromHsv((hue + 35) % 360, 35, 98)], SKShaderTileMode.Clamp),
        })
            canvas.DrawRect(0, 0, W, H, sky);

        using var paint = new SKPaint { IsAntialias = true };
        paint.Color = SKColor.FromHsv((hue + 40) % 360, 25, 100);
        canvas.DrawCircle(W * (0.2f + (random.NextSingle() * 0.6f)), H * (0.15f + (random.NextSingle() * 0.15f)), H * 0.07f, paint);

        // Clouds.
        paint.Color = new SKColor(255, 255, 255, 150);
        for (var i = 0; i < 7; i++)
        {
            var x = random.NextSingle() * W;
            var y = H * (0.08f + (random.NextSingle() * 0.25f));
            for (var j = 0; j < 4; j++)
                canvas.DrawOval(x + (j * W * 0.025f), y + (random.NextSingle() * H * 0.01f), W * 0.04f, H * 0.018f, paint);
        }

        // Mountain ranges, far to near.
        for (var layer = 0; layer < 4; layer++)
        {
            using var path = new SKPath();
            var baseline = H * (0.42f + (layer * 0.12f));
            path.MoveTo(0, H);
            path.LineTo(0, baseline);
            for (var x = 0f; x <= W; x += W / 40)
                path.LineTo(x, baseline - (random.NextSingle() * H * (0.14f - (layer * 0.02f))));
            path.LineTo(W, H);
            path.Close();
            paint.Color = SKColor.FromHsv((hue + 190 + (layer * 10)) % 360, 25 + (layer * 12), 72 - (layer * 15));
            canvas.DrawPath(path, paint);
        }

        // Trees and grass: fine detail, as in a sharp photo.
        for (var i = 0; i < 2600; i++)
        {
            var x = random.NextSingle() * W;
            var y = H * (0.66f + (random.NextSingle() * 0.34f));
            var size = 2 + (random.NextSingle() * 7);
            paint.Color = SKColor.FromHsv((hue + 120 + random.Next(50)) % 360, 45 + random.Next(30), 18 + random.Next(40));
            using var tree = new SKPath();
            tree.MoveTo(x, y - (size * 3));
            tree.LineTo(x - size, y);
            tree.LineTo(x + size, y);
            tree.Close();
            canvas.DrawPath(tree, paint);
        }

        return bitmap;
    }

    /// <summary>A light application window with a sidebar, toolbar, cards and text — the kind of picture a screenshot is.</summary>
    public static SKBitmap Screenshot(int seed)
    {
        var random = new Random(seed);
        var bitmap = new SKBitmap(1920, 1080);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(243, 244, 247));
        using var paint = new SKPaint { IsAntialias = true };
        var accent = SKColor.FromHsv(random.Next(360), 65, 85);
        paint.Color = new SKColor(255, 255, 255);
        canvas.DrawRect(0, 0, 1920, 56, paint);
        paint.Color = new SKColor(30, 32, 38);
        canvas.DrawRect(0, 56, 300, 1024, paint);
        using var font = new SKFont(SKTypeface.Default, 22);
        using var small = new SKFont(SKTypeface.Default, 18);
        paint.Color = new SKColor(220, 222, 228);
        for (var i = 0; i < 9; i++)
            canvas.DrawText($"Menu item {i + 1}", 40, 120 + (i * 52), font, paint);
        for (var card = 0; card < 6; card++)
        {
            var x = 340 + ((card % 3) * 520);
            var y = 100 + ((card / 3) * 470);
            paint.Color = SKColors.White;
            canvas.DrawRoundRect(x, y, 490, 430, 14, 14, paint);
            paint.Color = accent;
            canvas.DrawRoundRect(x + 24, y + 24, 140 + random.Next(200), 26, 6, 6, paint);
            paint.Color = new SKColor(60, 64, 72);
            for (var line = 0; line < 9; line++)
                canvas.DrawText("Lorem ipsum dolor sit amet, consectetur", x + 24, y + 96 + (line * 34), small, paint);
        }

        return bitmap;
    }

    public static SKBitmap Resized(SKBitmap source, int width, int height)
    {
        var target = new SKBitmap(width, height);
        source.ScalePixels(target, new SKSamplingOptions(SKCubicResampler.Mitchell));
        return target;
    }

    public static SKBitmap Blurred(SKBitmap source, float sigma)
    {
        var target = new SKBitmap(source.Width, source.Height);
        using var canvas = new SKCanvas(target);
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(sigma, sigma) };
        canvas.DrawBitmap(source, 0, 0, paint);
        return target;
    }

    public static string Save(SKBitmap bitmap, string path, int ageDays, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg, int quality = 90)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var data = bitmap.Encode(format, quality))
            File.WriteAllBytes(path, data.ToArray());
        var time = DateTime.UtcNow.AddDays(-ageDays);
        File.SetLastWriteTimeUtc(path, time);
        File.SetLastAccessTimeUtc(path, time);
        return path;
    }
}
