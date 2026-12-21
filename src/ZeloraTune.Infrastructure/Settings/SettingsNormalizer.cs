// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Settings;

/// <summary>
/// Repairs and canonicalizes settings after every load, import and update: missing sections are recreated,
/// numbers are clamped to safe ranges, unknown enum values reset, and whitelist entries are de-duplicated and put
/// in canonical form so the exclusion policy can match them with plain prefix comparisons.
/// </summary>
public static class SettingsNormalizer
{
    private static readonly (string Long, string Short)[] RegistryHives =
    [
        ("HKEY_LOCAL_MACHINE", "HKLM"),
        ("HKEY_CURRENT_USER", "HKCU"),
        ("HKEY_CLASSES_ROOT", "HKCR"),
        ("HKEY_USERS", "HKU"),
        ("HKEY_CURRENT_CONFIG", "HKCC"),
    ];

    /// <summary>Path comparer matching the host file system's usual case sensitivity.</summary>
    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static void Normalize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
        settings.General ??= new GeneralSettings();
        settings.JunkCleaner ??= new JunkCleanerSettings();
        settings.DuplicateFinder ??= new DuplicateFinderSettings();
        settings.Storage ??= new StorageSettings();
        settings.Booster ??= new BoosterSettings();
        settings.Exclusions ??= new ExclusionSettings();
        settings.Safety ??= new SafetySettings();
        settings.Automation ??= new AutomationSettings();
        settings.SmartCleanup ??= new SmartCleanupSettings();

        NormalizeGeneral(settings.General);
        NormalizeJunk(settings.JunkCleaner);
        NormalizeDuplicates(settings.DuplicateFinder);
        NormalizeStorage(settings.Storage);
        NormalizeBooster(settings.Booster);
        NormalizeExclusions(settings.Exclusions);
        NormalizeSafety(settings.Safety);
        NormalizeAutomation(settings.Automation);
        NormalizeSmartCleanup(settings.SmartCleanup);
    }

    private static void NormalizeGeneral(GeneralSettings g)
    {
        g.Language = NormalizeCultureName(g.Language);
        g.Theme = Defined(g.Theme, AppTheme.System);
        g.MonitorRefreshIntervalMs = Math.Clamp(g.MonitorRefreshIntervalMs, 250, 10_000);
        g.WindowOpacityPercent = Math.Clamp(g.WindowOpacityPercent, 40, 100);
    }

    private static void NormalizeJunk(JunkCleanerSettings j)
    {
        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, enabled) in j.CategoryOverrides ?? [])
        {
            if (!string.IsNullOrWhiteSpace(id))
                overrides[id.Trim()] = enabled;
        }

        j.CategoryOverrides = overrides;
        j.TempFileMinimumAgeHours = Math.Clamp(j.TempFileMinimumAgeHours, 0, 24 * 365);
        j.TempFileMinimumSizeBytes = Math.Max(0, j.TempFileMinimumSizeBytes);
        j.LockedFilePolicy = Defined(j.LockedFilePolicy, LockedFilePolicy.Skip);
        // Shredding junk/temp data is pointless wear; MoveToFolder has no destination here.
        var junkMethod = Defined(j.DeletionMethod, DeletionMethod.Permanent);
        j.DeletionMethod = junkMethod is DeletionMethod.RecycleBin or DeletionMethod.Permanent ? junkMethod : DeletionMethod.Permanent;
    }

    private static void NormalizeDuplicates(DuplicateFinderSettings d)
    {
        d.FullHashAlgorithm = Defined(d.FullHashAlgorithm, HashAlgorithmKind.Sha256);
        d.MinimumFileSizeBytes = Math.Max(1, d.MinimumFileSizeBytes);
        if (d.MaximumFileSizeBytes is { } max && max < d.MinimumFileSizeBytes)
            d.MaximumFileSizeBytes = null;
        d.PartialHashBlockSize = Math.Clamp(d.PartialHashBlockSize, 512, 1024 * 1024);
        d.IgnoredExtensions = NormalizeExtensions(d.IgnoredExtensions);
        d.DefaultSmartSelectRule = Defined(d.DefaultSmartSelectRule, SmartSelectRule.KeepNewest);
        d.DeletionMethod = Defined(d.DeletionMethod, DeletionMethod.RecycleBin);
        d.BackupFolder = NormalizeFolder(d.BackupFolder);
        if (d.DeletionMethod == DeletionMethod.MoveToFolder && d.BackupFolder is null)
            d.DeletionMethod = DeletionMethod.RecycleBin;
        d.MaxDegreeOfParallelism = Math.Clamp(d.MaxDegreeOfParallelism, 0, 256);
    }

    private static void NormalizeStorage(StorageSettings s)
    {
        s.LargeFileThresholdBytes = Math.Max(1024 * 1024, s.LargeFileThresholdBytes);
        s.MicroFileMaxBytes = Math.Clamp(s.MicroFileMaxBytes, 1, 1024 * 1024);
        s.MicroFileHotspotMinCount = Math.Clamp(s.MicroFileHotspotMinCount, 100, 10_000_000);
    }

    private static void NormalizeBooster(BoosterSettings b)
    {
        b.MinimumWorkingSetBytes = Math.Max(0, b.MinimumWorkingSetBytes);
        b.GameModeServices = b.GameModeServices is null ? null : DistinctTrimmed(b.GameModeServices, StringComparer.OrdinalIgnoreCase);
        b.WorkModeServices = b.WorkModeServices is null ? null : DistinctTrimmed(b.WorkModeServices, StringComparer.OrdinalIgnoreCase);
        b.GameModeApps = b.GameModeApps is null ? null : DistinctTrimmed(b.GameModeApps.Select(a => a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? a[..^4] : a), StringComparer.OrdinalIgnoreCase);
    }

    private static void NormalizeExclusions(ExclusionSettings e)
    {
        e.Folders = DistinctTrimmed((e.Folders ?? []).Select(NormalizeFolder).OfType<string>(), PathComparer);
        e.FileExtensions = NormalizeExtensions(e.FileExtensions);
        e.RegistryKeys = DistinctTrimmed((e.RegistryKeys ?? []).Select(NormalizeRegistryKey).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        e.Processes = DistinctTrimmed((e.Processes ?? []).Select(NormalizeProcessName).OfType<string>(), StringComparer.OrdinalIgnoreCase);
    }

    private static void NormalizeSafety(SafetySettings s)
    {
        s.QuarantineRetentionDays = Math.Clamp(s.QuarantineRetentionDays, 1, 3650);
        s.ShredAlgorithm = Defined(s.ShredAlgorithm, ShredAlgorithm.ZeroFill);
    }

    private static void NormalizeSmartCleanup(SmartCleanupSettings s)
    {
        s.InstallerAgeDays = Math.Clamp(s.InstallerAgeDays, 1, 3650);
        s.ArchiveAgeDays = Math.Clamp(s.ArchiveAgeDays, 1, 3650);
        s.PartialDownloadAgeDays = Math.Clamp(s.PartialDownloadAgeDays, 0, 365);
        s.UnusedAgeDays = Math.Clamp(s.UnusedAgeDays, 7, 3650);
        s.LargeFileMinimumMb = Math.Clamp(s.LargeFileMinimumMb, 10, 1_000_000);
        s.BuildOutputAgeDays = Math.Clamp(s.BuildOutputAgeDays, 7, 3650);
        s.BuildOutputMinimumMb = Math.Clamp(s.BuildOutputMinimumMb, 1, 100_000);
        s.SimilarityThreshold = Math.Clamp(s.SimilarityThreshold, 1, 20);
        s.BlurThreshold = Math.Clamp(s.BlurThreshold, 5, 500);
        s.ScreenshotConfidencePercent = Math.Clamp(s.ScreenshotConfidencePercent, 30, 100);
    }

    private static void NormalizeAutomation(AutomationSettings a)
    {
        a.Frequency = Defined(a.Frequency, ScheduleFrequency.Weekly);
        a.DayOfWeek = Defined(a.DayOfWeek, DayOfWeek.Sunday);
        a.DayOfMonth = Math.Clamp(a.DayOfMonth, 1, 28);
        a.LowDiskSpaceThresholdGb = Math.Clamp(a.LowDiskSpaceThresholdGb, 1, 100_000);
    }

    /// <summary>Returns the canonical culture name, or <c>null</c> for empty/unknown names (= follow OS).</summary>
    public static string? NormalizeCultureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        try
        {
            var culture = CultureInfo.GetCultureInfo(name.Trim(), predefinedOnly: true);
            return string.IsNullOrEmpty(culture.Name) ? null : culture.Name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Absolute path without trailing separator (roots keep theirs); <c>null</c> if empty or not absolute.</summary>
    public static string? NormalizeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(expanded))
            return null;

        string full;
        try
        {
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var root = Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    /// <summary><c>HKEY_LOCAL_MACHINE\Software\X\</c> → <c>HKLM\Software\X</c>; <c>null</c> if not a registry path.</summary>
    public static string? NormalizeRegistryKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var trimmed = key.Trim().Replace('/', '\\').TrimEnd('\\');
        if (trimmed.StartsWith(@"Computer\", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[@"Computer\".Length..];

        var separator = trimmed.IndexOf('\\', StringComparison.Ordinal);
        var hive = separator < 0 ? trimmed : trimmed[..separator];
        var rest = separator < 0 ? string.Empty : trimmed[separator..];

        foreach (var (longName, shortName) in RegistryHives)
        {
            if (hive.Equals(longName, StringComparison.OrdinalIgnoreCase) || hive.Equals(shortName, StringComparison.OrdinalIgnoreCase))
                return shortName + rest;
        }

        return null;
    }

    /// <summary>File name only, e.g. <c>C:\Apps\obs64.exe</c> → <c>obs64.exe</c>.</summary>
    public static string? NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var fileName = Path.GetFileName(name.Trim().Trim('"'));
        return string.IsNullOrWhiteSpace(fileName) ? null : fileName;
    }

    private static List<string> NormalizeExtensions(IEnumerable<string>? extensions) =>
        DistinctTrimmed(
            (extensions ?? [])
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.Trim().TrimStart('*').ToLowerInvariant())
                .Select(e => e.StartsWith('.') ? e : "." + e)
                .Where(e => e.Length > 1),
            StringComparer.Ordinal);

    private static List<string> DistinctTrimmed(IEnumerable<string> values, StringComparer comparer) =>
        values.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(comparer).ToList();

    private static T Defined<T>(T value, T fallback)
        where T : struct, Enum => Enum.IsDefined(value) ? value : fallback;
}
