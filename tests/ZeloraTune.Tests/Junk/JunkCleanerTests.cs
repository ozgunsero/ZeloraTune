// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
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

public sealed class JunkCleanerTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private JsonSettingsService _settings = null!;
    private SettingsExclusionPolicy _exclusions = null!;
    private JunkCleanerService _cleaner = null!;
    private JunkLocations _at = null!;
    private string _chromeProfile = null!;

    public async Task InitializeAsync()
    {
        _at = JunkLocations.Sandbox(_dir.Combine("sandbox"));
        Seed();

        _settings = TestFactory.CreateSettings(_dir);
        await _settings.LoadAsync();
        var paths = new DefaultAppPaths(_dir.Combine("roaming"), _dir.Combine("local"), _dir.Combine("locales"));
        var protection = new WindowsProtectionPolicy(paths);
        _exclusions = new SettingsExclusionPolicy(_settings, [protection]);
        var scanner = new WindowsJunkScanner(_at, new WindowsPlatformInfo(), TimeProvider.System, NullLogger<WindowsJunkScanner>.Instance);
        var files = new WindowsFileOperations(protection, NullLogger<WindowsFileOperations>.Instance);
        _cleaner = new JunkCleanerService(scanner, files, _settings, _exclusions, new JsonCleanupHistory(paths, NullLogger<JsonCleanupHistory>.Instance), TimeProvider.System);
    }

    private void Seed()
    {
        var old = DateTime.UtcNow.AddDays(-10);
        Write(Path.Combine(_at.UserTemp, "old-installer.tmp"), 4000, old);
        Write(Path.Combine(_at.UserTemp, "nested", "deeper", "old.log"), 1000, old);
        Write(Path.Combine(_at.UserTemp, "fresh.tmp"), 500, DateTime.UtcNow);            // too new: in use by a running installer?
        Write(Path.Combine(_at.LocalAppData, "CrashDumps", "app.exe.1234.dmp"), 9000, old);

        var userData = Path.Combine(_at.LocalAppData, "Google", "Chrome", "User Data");
        _chromeProfile = Path.Combine(userData, "Default");
        Write(Path.Combine(_chromeProfile, "Preferences"), 10, old);
        Write(Path.Combine(_chromeProfile, "Cache", "Cache_Data", "f_000001"), 7000, old);
        Write(Path.Combine(_chromeProfile, "Code Cache", "js", "abc"), 3000, old);
        Write(Path.Combine(_chromeProfile, "Network", "Cookies"), 2000, old);
        Write(Path.Combine(_chromeProfile, "Login Data"), 1500, old);
        Write(Path.Combine(_chromeProfile, "Bookmarks"), 800, old);
        Write(Path.Combine(_chromeProfile, "History"), 5000, old);

        Write(Path.Combine(_at.LocalAppData, "SomeVendor", "SomeApp", "logs", "old.log"), 300, old);
        Write(Path.Combine(_at.LocalAppData, "SomeVendor", "SomeApp", "logs", "today.log"), 300, DateTime.UtcNow);
        Write(Path.Combine(_at.LocalAppData, "Microsoft", "Edge", "logs", "old.log"), 300, old); // Microsoft trees are never touched
    }

    private static void Write(string path, int size, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    [Fact]
    public void Sensitive_and_optional_categories_are_hidden_by_default()
    {
        var ids = _cleaner.Categories.Select(c => c.Id).ToList();

        Assert.Contains("system.user-temp", ids);
        Assert.Contains("browser.chrome.cache", ids);
        Assert.Contains("browser.chrome.code-cache", ids);
        Assert.DoesNotContain("browser.chrome.cookies", ids);
        Assert.DoesNotContain("browser.chrome.history", ids);
        Assert.DoesNotContain("browser.chrome.passwords", ids);
        Assert.DoesNotContain("browser.chrome.bookmarks", ids);
        Assert.DoesNotContain(ids, id => id.StartsWith("dev.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gates_in_settings_offer_cookies_history_and_developer_caches()
    {
        await _settings.UpdateAsync(s =>
        {
            s.JunkCleaner.CleanBrowserCookies = true;
            s.JunkCleaner.CleanBrowserHistory = true;
            s.JunkCleaner.IncludeDeveloperCaches = true;
        });

        var ids = _cleaner.Categories.Select(c => c.Id).ToList();

        Assert.Contains("browser.chrome.cookies", ids);
        Assert.Contains("browser.chrome.history", ids);
        Assert.Contains("dev.npm", ids);
        Assert.DoesNotContain("browser.chrome.passwords", ids); // still protected
    }

    [Fact]
    public async Task Scan_respects_temp_age_and_finds_browser_and_app_junk()
    {
        var results = await ScanAllAsync();

        var temp = results["system.user-temp"];
        Assert.Equal(2, temp.Items.Count);
        Assert.DoesNotContain(temp.Items, i => i.Path.EndsWith("fresh.tmp", StringComparison.Ordinal));
        Assert.Equal(7000, results["browser.chrome.cache"].TotalBytes);
        Assert.Equal(3000, results["browser.chrome.code-cache"].TotalBytes);
        Assert.Equal(9000, results["app.crash-dumps"].TotalBytes);

        var logs = Assert.Single(results["app.logs"].Items);
        Assert.Contains("SomeVendor", logs.Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excluded_folders_are_never_scanned()
    {
        await _settings.UpdateAsync(s => s.Exclusions.Folders.Add(Path.Combine(_at.UserTemp, "nested")));

        var results = await ScanAllAsync();

        Assert.Single(results["system.user-temp"].Items);
    }

    [Fact]
    public async Task Cleaning_removes_junk_prunes_empty_folders_and_never_touches_passwords_or_bookmarks()
    {
        var results = await ScanAllAsync();
        var items = results.Values.SelectMany(r => r.Items).ToList();

        var batch = await _cleaner.CleanAsync(items);

        Assert.Equal(items.Count, batch.Count(ItemOutcome.Succeeded));
        Assert.Equal(items.Sum(i => i.SizeBytes), batch.BytesFreed);
        Assert.False(Directory.Exists(Path.Combine(_at.UserTemp, "nested")));           // emptied tree pruned
        Assert.True(Directory.Exists(_at.UserTemp));                                       // the category root stays
        Assert.True(File.Exists(Path.Combine(_at.UserTemp, "fresh.tmp")));
        Assert.True(File.Exists(Path.Combine(_chromeProfile, "Login Data")));
        Assert.True(File.Exists(Path.Combine(_chromeProfile, "Bookmarks")));
        Assert.True(File.Exists(Path.Combine(_chromeProfile, "Network", "Cookies")));     // cookies gate is off
        Assert.True(File.Exists(Path.Combine(_chromeProfile, "History")));
        Assert.True(File.Exists(Path.Combine(_chromeProfile, "Preferences")));
    }

    [Fact]
    public async Task Items_excluded_after_the_scan_are_still_protected_at_clean_time()
    {
        var results = await ScanAllAsync();
        var items = results["system.user-temp"].Items;
        await _settings.UpdateAsync(s => s.Exclusions.FileExtensions.Add(".log"));

        var batch = await _cleaner.CleanAsync(items);

        Assert.Equal(1, batch.Count(ItemOutcome.Excluded));
        Assert.True(File.Exists(Path.Combine(_at.UserTemp, "nested", "deeper", "old.log")));
    }

    private async Task<Dictionary<string, JunkCategoryResult>> ScanAllAsync()
    {
        var ids = _cleaner.Categories.Select(c => c.Id).ToHashSet();
        var results = new Dictionary<string, JunkCategoryResult>();
        await foreach (var result in _cleaner.ScanAsync(ids))
            results[result.Category.Id] = result;
        return results;
    }

    public Task DisposeAsync()
    {
        _exclusions.Dispose();
        _settings.Dispose();
        _dir.Dispose();
        return Task.CompletedTask;
    }
}
