// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;
using ZeloraTune.Core.Settings;
using ZeloraTune.Infrastructure.Settings;

namespace ZeloraTune.Tests.Settings;

public class SettingsNormalizerTests
{
    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\Software\Vendor\", @"HKLM\Software\Vendor")]
    [InlineData(@"Computer\HKEY_CURRENT_USER\Software\X", @"HKCU\Software\X")]
    [InlineData("hkcr/CLSID/{abc}", @"HKCR\CLSID\{abc}")]
    [InlineData(@"HKU", "HKU")]
    [InlineData(@"C:\NotARegistryPath", null)]
    [InlineData("  ", null)]
    public void Registry_keys_are_canonicalized(string input, string? expected)
    {
        Assert.Equal(expected, SettingsNormalizer.NormalizeRegistryKey(input));
    }

    [Fact]
    public void Exclusion_lists_are_canonicalized_and_deduplicated()
    {
        var settings = new AppSettings();
        settings.Exclusions.FileExtensions = ["PSD", ".psd", "*.Raw", "", "."];
        settings.Exclusions.Processes = [@"C:\Games\Game.exe", "game.EXE", "  obs64.exe "];
        settings.Exclusions.Folders = [@"C:\Data\", @"c:\data", "relative\\path", @"""C:\Quoted"""];

        SettingsNormalizer.Normalize(settings);

        Assert.Equal([".psd", ".raw"], settings.Exclusions.FileExtensions);
        Assert.Equal(["Game.exe", "obs64.exe"], settings.Exclusions.Processes);
        Assert.Equal(2, settings.Exclusions.Folders.Count);
        Assert.Contains(@"C:\Quoted", settings.Exclusions.Folders);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(70, 70)]
    [InlineData(10, 40)]
    [InlineData(250, 100)]
    public void Window_opacity_stays_between_40_and_100_percent(int stored, int expected)
    {
        var settings = new AppSettings();
        settings.General.WindowOpacityPercent = stored;
        SettingsNormalizer.Normalize(settings);
        Assert.Equal(expected, settings.General.WindowOpacityPercent);
    }

    [Fact]
    public void Smart_cleanup_criteria_are_clamped()
    {
        var settings = new AppSettings { SmartCleanup = null! };
        SettingsNormalizer.Normalize(settings);
        Assert.Equal(30, settings.SmartCleanup.InstallerAgeDays);

        settings.SmartCleanup = new SmartCleanupSettings
        {
            InstallerAgeDays = 0, ArchiveAgeDays = 99999, PartialDownloadAgeDays = -3, UnusedAgeDays = 1, LargeFileMinimumMb = 1,
            BuildOutputAgeDays = 0, BuildOutputMinimumMb = 0, SimilarityThreshold = 64, BlurThreshold = 1, ScreenshotConfidencePercent = 5,
        };
        SettingsNormalizer.Normalize(settings);

        var s = settings.SmartCleanup;
        Assert.Equal(1, s.InstallerAgeDays);
        Assert.Equal(3650, s.ArchiveAgeDays);
        Assert.Equal(0, s.PartialDownloadAgeDays);
        Assert.Equal(7, s.UnusedAgeDays);
        Assert.Equal(10, s.LargeFileMinimumMb);
        Assert.Equal(7, s.BuildOutputAgeDays);
        Assert.Equal(1, s.BuildOutputMinimumMb);
        Assert.Equal(20, s.SimilarityThreshold);
        Assert.Equal(5, s.BlurThreshold);
        Assert.Equal(30, s.ScreenshotConfidencePercent);
    }

    [Fact]
    public void Drive_roots_keep_their_separator()
    {
        Assert.Equal(@"D:\", SettingsNormalizer.NormalizeFolder(@"D:\"));
    }

    [Fact]
    public void Null_sections_are_recreated_and_undefined_enums_reset()
    {
        var settings = new AppSettings { Safety = null!, General = new GeneralSettings { Theme = (AppTheme)42 } };
        settings.DuplicateFinder.DeletionMethod = DeletionMethod.MoveToFolder; // no backup folder → invalid

        SettingsNormalizer.Normalize(settings);

        Assert.NotNull(settings.Safety);
        Assert.Equal(AppTheme.System, settings.General.Theme);
        Assert.Equal(DeletionMethod.RecycleBin, settings.DuplicateFinder.DeletionMethod);
    }

    [Fact]
    public void Junk_cleaner_never_shreds_temp_files()
    {
        var settings = new AppSettings();
        settings.JunkCleaner.DeletionMethod = DeletionMethod.Shred;

        SettingsNormalizer.Normalize(settings);

        Assert.Equal(DeletionMethod.Permanent, settings.JunkCleaner.DeletionMethod);
    }
}
