// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.History;
using ZeloraTune.Infrastructure.Junk;
using ZeloraTune.Infrastructure.Settings;
using ZeloraTune.Platform.Windows;
using ZeloraTune.Platform.Windows.Files;
using ZeloraTune.Platform.Windows.Junk;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Junk;

/// <summary>Browser detection for every supported layout, and the Recycle Bin (a fake one — the real bin is never touched).</summary>
public sealed class BrowserAndRecycleBinTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRecycleBin _bin = new();
    private JsonSettingsService _settings = null!;
    private JunkCleanerService _cleaner = null!;
    private JunkLocations _at = null!;

    private sealed class FakeRecycleBin : IRecycleBin
    {
        public List<RecycleBinDrive> Drives { get; } = [new(@"C:\", 750_000_000, 41), new(@"D:\", 120_000_000, 7)];

        public int Emptied { get; private set; }

        public IReadOnlyList<RecycleBinDrive> Query() => Drives.ToArray();

        public bool Empty()
        {
            Emptied++;
            Drives.Clear();
            return true;
        }
    }

    public async Task InitializeAsync()
    {
        _at = JunkLocations.Sandbox(_dir.Combine("sandbox")) with { RecycleBin = _bin };
        _settings = TestFactory.CreateSettings(_dir);
        await _settings.LoadAsync();
        var paths = new DefaultAppPaths(_dir.Combine("roaming"), _dir.Combine("local"), _dir.Combine("locales"));
        var protection = new WindowsProtectionPolicy(paths);
        var exclusions = new SettingsExclusionPolicy(_settings, [protection]);
        var scanner = new WindowsJunkScanner(_at, new WindowsPlatformInfo(), TimeProvider.System, NullLogger<WindowsJunkScanner>.Instance);
        var files = new WindowsFileOperations(protection, NullLogger<WindowsFileOperations>.Instance);
        _cleaner = new JunkCleanerService(scanner, files, _settings, exclusions, new JsonCleanupHistory(paths, NullLogger<JsonCleanupHistory>.Instance), TimeProvider.System);
    }

    private static string Write(string path, int size = 1000)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        return path;
    }

    private async Task<Dictionary<string, List<string>>> ScanAsync(params string[] categoryIds)
    {
        var found = new Dictionary<string, List<string>>();
        await foreach (var result in _cleaner.ScanAsync(categoryIds.ToHashSet()))
            found[result.Category.Id] = result.Items.Select(i => i.Path).ToList();
        return found;
    }

    [Fact]
    public async Task Opera_gx_with_profiles_in_sub_folders_is_found_and_its_split_cache_cleaned()
    {
        // Current Opera layout: settings in %APPDATA%\…\Default, caches in %LOCALAPPDATA% and %APPDATA%.
        var roaming = Path.Combine(_at.RoamingAppData, "Opera Software", "Opera GX Stable");
        var local = Path.Combine(_at.LocalAppData, "Opera Software", "Opera GX Stable");
        Write(Path.Combine(roaming, "Default", "Preferences"), 10);
        Write(Path.Combine(roaming, "Local State"), 10);
        Write(Path.Combine(roaming, "_side_profiles", "1a2b3c", "Preferences"), 10);
        var cached = Write(Path.Combine(local, "Default", "Cache", "Cache_Data", "f_000001"));
        var sideCache = Write(Path.Combine(local, "_side_profiles", "1a2b3c", "Cache", "Cache_Data", "f_000002"));
        var rootCache = Write(Path.Combine(local, "Cache", "Cache_Data", "data_1"));
        var systemCache = Write(Path.Combine(local, "System Cache", "Cache_Data", "data_2"));
        var codeCache = Write(Path.Combine(roaming, "Default", "Code Cache", "js", "index"));
        var gpuCache = Write(Path.Combine(roaming, "Default", "GPUCache", "data_0"));
        var bookmarks = Write(Path.Combine(roaming, "Default", "Bookmarks"));

        var browser = Assert.Single(JunkCatalog.DetectBrowsers(_at));
        Assert.Equal("Opera GX", browser.Name);
        Assert.Equal(["Default", "1a2b3c"], browser.Profiles.Select(p => p.Name));

        var found = await ScanAsync("browser.opera-gx.cache", "browser.opera-gx.code-cache");
        Assert.Equal(new[] { cached, sideCache, rootCache, systemCache }.Order(), found["browser.opera-gx.cache"].Order());
        Assert.Equal(new[] { codeCache, gpuCache }.Order(), found["browser.opera-gx.code-cache"].Order());
        Assert.DoesNotContain(found.Values.SelectMany(v => v), p => p == bookmarks);
    }

    [Fact]
    public void Classic_opera_layout_with_the_profile_in_the_product_folder_still_works()
    {
        Write(Path.Combine(_at.RoamingAppData, "Opera Software", "Opera Stable", "Preferences"), 10);

        var browser = Assert.Single(JunkCatalog.DetectBrowsers(_at));
        Assert.Equal("opera", browser.Id);
        Assert.Equal("Opera Stable", Assert.Single(browser.Profiles).Name);
    }

    [Fact]
    public async Task Chromium_and_gecko_family_browsers_are_recognized()
    {
        Write(Path.Combine(_at.LocalAppData, "Google", "Chrome Beta", "User Data", "Default", "Preferences"), 10);
        Write(Path.Combine(_at.LocalAppData, "Yandex", "YandexBrowser", "User Data", "Profile 1", "Preferences"), 10);
        Write(Path.Combine(_at.LocalAppData, "Vivaldi", "User Data", "Default", "Preferences"), 10);
        Write(Path.Combine(_at.RoamingAppData, "Mozilla", "Firefox", "Profiles", "abcd.default-release", "prefs.js"), 10);
        Directory.CreateDirectory(Path.Combine(_at.RoamingAppData, "Waterfox", "Profiles", "x1.default"));
        Directory.CreateDirectory(Path.Combine(_at.RoamingAppData, "librewolf", "Profiles", "y2.default"));
        var firefoxCache = Write(Path.Combine(_at.LocalAppData, "Mozilla", "Firefox", "Profiles", "abcd.default-release", "cache2", "entries", "E1"));
        var waterfoxCache = Write(Path.Combine(_at.LocalAppData, "Waterfox", "Profiles", "x1.default", "cache2", "entries", "E2"));
        var inet = Write(Path.Combine(_at.LocalAppData, "Microsoft", "Windows", "INetCache", "IE", "ABC123", "page.htm"));

        Assert.Equal(
            ["chrome-beta", "vivaldi", "yandex", "firefox", "waterfox", "librewolf"],
            JunkCatalog.DetectBrowsers(_at).Select(b => b.Id).Order(Comparer<string>.Create((a, b) => Order(a).CompareTo(Order(b)))));

        var found = await ScanAsync("browser.firefox.cache", "browser.waterfox.cache", "browser.ie.cache");
        Assert.Equal([firefoxCache], found["browser.firefox.cache"]);
        Assert.Equal([waterfoxCache], found["browser.waterfox.cache"]);
        Assert.Equal([inet], found["browser.ie.cache"]);

        static int Order(string id) => Array.IndexOf(["chrome-beta", "vivaldi", "yandex", "firefox", "waterfox", "librewolf"], id);
    }

    [Fact]
    public async Task Recycle_bin_is_offered_unticked_scanned_per_drive_and_emptied_through_the_shell()
    {
        var category = Assert.Single(_cleaner.Categories, c => c.Id == "system.recycle-bin");
        Assert.False(category.EnabledByDefault);
        Assert.True(category.SystemManaged);

        var items = new List<ZeloraTune.Core.Models.JunkItem>();
        await foreach (var result in _cleaner.ScanAsync(new HashSet<string> { "system.recycle-bin" }))
            items.AddRange(result.Items);
        Assert.Equal([@"C:\$Recycle.Bin", @"D:\$Recycle.Bin"], items.Select(i => i.Path));
        Assert.Equal(870_000_000, items.Sum(i => i.SizeBytes));

        // $Recycle.Bin is a protected folder for every file deletion — the shell empties it instead.
        var batch = await _cleaner.CleanAsync(items);
        Assert.Equal(1, _bin.Emptied);
        Assert.All(batch.Items, i => Assert.Equal(ItemOutcome.Succeeded, i.Outcome));
        Assert.Equal(870_000_000, batch.BytesFreed);
    }

    [Fact]
    public void Sandbox_without_a_recycle_bin_never_offers_it()
    {
        var scanner = new WindowsJunkScanner(JunkLocations.Sandbox(_dir.Combine("other")), new WindowsPlatformInfo(), TimeProvider.System, NullLogger<WindowsJunkScanner>.Instance);
        Assert.DoesNotContain(scanner.GetCategories(), c => c.Id == "system.recycle-bin");
    }

    public Task DisposeAsync()
    {
        _settings.Dispose();
        _dir.Dispose();
        return Task.CompletedTask;
    }
}
