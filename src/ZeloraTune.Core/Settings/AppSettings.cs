// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Settings;

/// <summary>
/// Root of the persisted configuration. Every operational parameter of the application lives here.
/// Instances published by <see cref="ISettingsService.Current"/> are treated as immutable snapshots;
/// modify settings only through <see cref="ISettingsService.UpdateAsync"/>.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public GeneralSettings General { get; set; } = new();

    public JunkCleanerSettings JunkCleaner { get; set; } = new();

    public DuplicateFinderSettings DuplicateFinder { get; set; } = new();

    public StorageSettings Storage { get; set; } = new();

    public BoosterSettings Booster { get; set; } = new();

    public ExclusionSettings Exclusions { get; set; } = new();

    public SafetySettings Safety { get; set; } = new();

    public AutomationSettings Automation { get; set; } = new();

    public SmartCleanupSettings SmartCleanup { get; set; } = new();
}

/// <summary>Top-level sections; used to tell subscribers which part of the settings changed.</summary>
public enum SettingsSection
{
    General,
    JunkCleaner,
    DuplicateFinder,
    Storage,
    Booster,
    Exclusions,
    Safety,
    Automation,
    SmartCleanup,
}

/// <summary>UI theme: the system/light/dark base themes and five designed color themes.</summary>
public enum AppTheme
{
    System,
    Light,
    Dark,

    /// <summary>Orange · ocean blue · gray (dark).</summary>
    SunsetOcean,

    /// <summary>Deep green · emerald · amber (dark).</summary>
    Forest,

    /// <summary>Violet-black · neon pink · purple (dark).</summary>
    NeonNight,

    /// <summary>Blush · rose · plum (light).</summary>
    Sakura,

    /// <summary>Snow gray · steel blue · frost (light).</summary>
    Nordic,
}

public sealed class GeneralSettings
{
    /// <summary>IETF culture tag; <c>null</c> follows the OS display language.</summary>
    public string? Language { get; set; }

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Translucent acrylic/mica surfaces. Falls back to solid surfaces when unsupported.</summary>
    public bool EnableGlassEffects { get; set; } = true;

    /// <summary>
    /// See-through window background by the app's own means, whether or not Windows' "Transparency effects" are on.
    /// While on, it takes the place of the glass effect.
    /// </summary>
    public bool EnableWindowTransparency { get; set; }

    /// <summary>Opacity of the window background while <see cref="EnableWindowTransparency"/> is on, 40–100 %.</summary>
    public int WindowOpacityPercent { get; set; } = 80;

    public bool EnableAnimations { get; set; } = true;

    public bool StartMinimizedToTray { get; set; }

    public bool MinimizeToTrayOnClose { get; set; } = true;

    public bool LaunchAtStartup { get; set; }

    /// <summary>GPU rendering. Applied at next launch.</summary>
    public bool HardwareAcceleration { get; set; } = true;

    public bool ShowNotifications { get; set; } = true;

    /// <summary>Look for a newer release on GitHub shortly after start (nothing is installed without asking).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Dashboard telemetry sampling interval in milliseconds.</summary>
    public int MonitorRefreshIntervalMs { get; set; } = 1000;
}

public sealed class JunkCleanerSettings
{
    /// <summary>
    /// Per-category enable state keyed by <see cref="JunkCategory.Id"/>. Categories not listed use their
    /// platform default (<see cref="JunkCategory.EnabledByDefault"/>), so new categories appear without migration.
    /// </summary>
    public Dictionary<string, bool> CategoryOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Temp files newer than this are left alone (they may belong to running installers).</summary>
    public int TempFileMinimumAgeHours { get; set; } = 24;

    public long TempFileMinimumSizeBytes { get; set; }

    public bool IncludeDeveloperCaches { get; set; }

    public bool CleanBrowserCookies { get; set; }

    public bool CleanBrowserHistory { get; set; }

    /// <summary>Passwords/autofill are never touched unless explicitly turned off here.</summary>
    public bool PreserveBrowserPasswords { get; set; } = true;

    public bool PreserveBrowserBookmarks { get; set; } = true;

    public LockedFilePolicy LockedFilePolicy { get; set; } = LockedFilePolicy.Skip;

    public DeletionMethod DeletionMethod { get; set; } = DeletionMethod.Permanent;

    public bool ConfirmBeforeCleaning { get; set; } = true;

    public bool IsCategoryEnabled(JunkCategory category)
    {
        ArgumentNullException.ThrowIfNull(category);
        return CategoryOverrides.TryGetValue(category.Id, out var enabled) ? enabled : category.EnabledByDefault;
    }
}

public sealed class DuplicateFinderSettings
{
    /// <summary>Stage-3 confirmation hash. SHA-256 is hardware-accelerated (SHA-NI / ARMv8 crypto) on modern CPUs.</summary>
    public HashAlgorithmKind FullHashAlgorithm { get; set; } = HashAlgorithmKind.Sha256;

    /// <summary>Zero-byte files are always ignored; this raises the lower bound further.</summary>
    public long MinimumFileSizeBytes { get; set; } = 1;

    public long? MaximumFileSizeBytes { get; set; }

    /// <summary>Block size for the stage-2 partial hash (first N + last N bytes).</summary>
    public int PartialHashBlockSize { get; set; } = 4096;

    public List<string> IgnoredExtensions { get; set; } = [];

    public bool IncludeHiddenFiles { get; set; }

    public bool FollowReparsePoints { get; set; }

    public SmartSelectRule DefaultSmartSelectRule { get; set; } = SmartSelectRule.KeepNewest;

    public DeletionMethod DeletionMethod { get; set; } = DeletionMethod.RecycleBin;

    public string? BackupFolder { get; set; }

    /// <summary>0 = automatic (processor count, halved on rotational media by the engine).</summary>
    public int MaxDegreeOfParallelism { get; set; }
}

public sealed class StorageSettings
{
    public long LargeFileThresholdBytes { get; set; } = 100L * 1024 * 1024;

    public long MicroFileMaxBytes { get; set; } = 4 * 1024;

    /// <summary>A directory with at least this many micro-files is flagged as an MFT/inode hotspot.</summary>
    public int MicroFileHotspotMinCount { get; set; } = 5000;

    public bool IncludeHiddenFiles { get; set; } = true;

    public bool AutoOptimizeDrives { get; set; }
}

public sealed class BoosterSettings
{
    /// <summary>Processes with a smaller working set are not worth trimming.</summary>
    public long MinimumWorkingSetBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Services suspended in game mode. <c>null</c> uses the platform default list.</summary>
    public List<string>? GameModeServices { get; set; }

    /// <summary>Background apps (process names) closed in game mode. <c>null</c> uses the platform default list.</summary>
    public List<string>? GameModeApps { get; set; }

    /// <summary>Services suspended in work mode. <c>null</c> uses the platform default list.</summary>
    public List<string>? WorkModeServices { get; set; }

    public bool ShowStartupImpact { get; set; } = true;

    /// <summary>Lets CommandCenter (local pipe) turn game/work mode on and off and run a quick boost. Off by default.</summary>
    public bool AllowRemoteControl { get; set; }
}

/// <summary>Whitelist: items the cleaner, uninstaller and booster must NEVER touch.</summary>
public sealed class ExclusionSettings
{
    public List<string> Folders { get; set; } = [];

    /// <summary>Extensions with leading dot, lower-case (normalized on save).</summary>
    public List<string> FileExtensions { get; set; } = [];

    public List<string> RegistryKeys { get; set; } = [];

    /// <summary>Process image names without path, e.g. <c>obs64.exe</c>.</summary>
    public List<string> Processes { get; set; } = [];
}

public sealed class SafetySettings
{
    public bool CreateRestorePointBeforeRegistryChanges { get; set; } = true;

    public bool CreateRestorePointBeforeForceUninstall { get; set; } = true;

    public bool QuarantineEnabled { get; set; } = true;

    public int QuarantineRetentionDays { get; set; } = 30;

    public ShredAlgorithm ShredAlgorithm { get; set; } = ShredAlgorithm.ZeroFill;
}

public enum ScheduleFrequency
{
    Daily,
    Weekly,
    Monthly,
}

public sealed class AutomationSettings
{
    public bool ScheduledCleanupEnabled { get; set; }

    public ScheduleFrequency Frequency { get; set; } = ScheduleFrequency.Weekly;

    public TimeOnly TimeOfDay { get; set; } = new(3, 0);

    public DayOfWeek DayOfWeek { get; set; } = DayOfWeek.Sunday;

    /// <summary>1–28 so the schedule exists in every month.</summary>
    public int DayOfMonth { get; set; } = 1;

    public bool LowDiskSpaceTriggerEnabled { get; set; }

    public int LowDiskSpaceThresholdGb { get; set; } = 10;

    public bool OnlyWhenIdle { get; set; } = true;

    public bool OnlyOnAcPower { get; set; } = true;

    public bool NotifyAfterCleanup { get; set; } = true;
}

/// <summary>
/// When Smart cleanup calls a file "forgotten" and how strict its picture analysis is. Every value is the user's to
/// change; the defaults are deliberately conservative. "Last used" is the later of the last change and the last access.
/// </summary>
public sealed class SmartCleanupSettings
{
    /// <summary>Setup files (.exe, .msi, .iso…) in the Downloads folder unused for this long.</summary>
    public int InstallerAgeDays { get; set; } = 30;

    /// <summary>Archives (.zip, .rar, .7z…) in the Downloads folder unused for this long.</summary>
    public int ArchiveAgeDays { get; set; } = 90;

    /// <summary>Unfinished downloads (.crdownload, .part…) untouched for this long.</summary>
    public int PartialDownloadAgeDays { get; set; } = 1;

    /// <summary>Files at least <see cref="LargeFileMinimumMb"/> that nobody opened or changed for this long.</summary>
    public int UnusedAgeDays { get; set; } = 180;

    public int LargeFileMinimumMb { get; set; } = 500;

    /// <summary>Build/dependency folders of projects whose sources were not changed for this long.</summary>
    public int BuildOutputAgeDays { get; set; } = 90;

    public int BuildOutputMinimumMb { get; set; } = 10;

    /// <summary>Maximum differing hash bits (of 64) for "similar" pictures: lower = stricter.</summary>
    public int SimilarityThreshold { get; set; } = 8;

    /// <summary>Sharpness below which a picture is "blurry": higher = more pictures flagged.</summary>
    public int BlurThreshold { get; set; } = 60;

    /// <summary>Confidence (%) needed to call a picture a screenshot.</summary>
    public int ScreenshotConfidencePercent { get; set; } = 60;
}
