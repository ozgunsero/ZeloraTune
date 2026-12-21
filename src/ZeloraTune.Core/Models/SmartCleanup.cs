// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Models;

/// <summary>What on-device image analysis learned about one picture.</summary>
/// <param name="Path">Full path.</param>
/// <param name="SizeBytes">File size.</param>
/// <param name="Width">Pixel width.</param>
/// <param name="Height">Pixel height.</param>
/// <param name="Hash">64-bit perceptual difference hash (dHash): near-identical pictures differ in few bits.</param>
/// <param name="Sharpness">Variance of the Laplacian on a normalized-size grayscale copy; low = blurry.</param>
/// <param name="HasCameraMetadata">EXIF camera make/model present (photos have it, screenshots do not).</param>
/// <param name="ScreenshotScore">0–1 confidence that this is a screenshot.</param>
/// <param name="LastWriteUtc">Last modification.</param>
public sealed record ImageInfo(
    string Path,
    long SizeBytes,
    int Width,
    int Height,
    ulong Hash,
    double Sharpness,
    bool HasCameraMetadata,
    double ScreenshotScore,
    DateTime LastWriteUtc)
{
    public long Pixels => (long)Width * Height;
}

/// <summary>Pictures that look the same (bursts, resized or lightly edited copies) and the one worth keeping.</summary>
public sealed record SimilarImageGroup(IReadOnlyList<ImageInfo> Images, ImageInfo Best)
{
    /// <summary>Space freed by keeping only <see cref="Best"/>.</summary>
    public long ReclaimableBytes => Images.Where(i => !ReferenceEquals(i, Best)).Sum(i => i.SizeBytes);
}

public enum ImageIssue
{
    Blurry,
    Screenshot,
}

/// <summary>A picture that is probably not worth keeping, and how sure the analysis is (0–1).</summary>
public sealed record FlaggedImage(ImageInfo Image, ImageIssue Flag, double Confidence);

public sealed record ImageReport(
    IReadOnlyList<SimilarImageGroup> SimilarGroups,
    IReadOnlyList<FlaggedImage> Blurry,
    IReadOnlyList<FlaggedImage> Screenshots,
    int ImagesAnalyzed);

/// <summary>Why a file or folder is suggested as forgotten.</summary>
public enum ForgottenReason
{
    /// <summary>Setup files (.exe/.msi/.iso…) downloaded long ago — the program is installed or no longer wanted.</summary>
    OldInstaller,

    /// <summary>Unfinished browser downloads (.crdownload, .part…).</summary>
    PartialDownload,

    /// <summary>"name (1).ext" next to an identical "name.ext".</summary>
    DuplicateDownload,

    /// <summary>Large file nobody opened or changed for a long time.</summary>
    LargeUnused,

    /// <summary>Build output / dependency cache of a project that has not been touched for months.</summary>
    StaleBuildOutput,

    /// <summary>Archive downloaded long ago (usually already extracted).</summary>
    OldArchive,
}

public sealed record ForgottenItem(string Path, bool IsDirectory, long SizeBytes, ForgottenReason Reason, DateTime LastUsedUtc);

/// <summary>Thresholds for the suggestions (defaults are deliberately conservative).</summary>
public sealed record SmartScanOptions
{
    /// <summary>Maximum differing hash bits (of 64) for two pictures to count as similar.</summary>
    public int SimilarityThreshold { get; init; } = 8;

    /// <summary>Laplacian variance below which a picture is considered blurry.</summary>
    public double BlurThreshold { get; init; } = 60;

    /// <summary>Screenshot confidence needed to suggest a picture.</summary>
    public double ScreenshotThreshold { get; init; } = 0.6;

    public TimeSpan InstallerAge { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan ArchiveAge { get; init; } = TimeSpan.FromDays(90);

    public TimeSpan UnusedAge { get; init; } = TimeSpan.FromDays(180);

    public long LargeFileBytes { get; init; } = 500L * 1024 * 1024;

    public TimeSpan BuildOutputAge { get; init; } = TimeSpan.FromDays(90);

    /// <summary>Unfinished downloads untouched for this long.</summary>
    public TimeSpan PartialDownloadAge { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Smaller build/dependency folders are not worth suggesting.</summary>
    public long BuildOutputMinimumBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>
    /// Folders treated as "Downloads" (installers and archives are only suggested there), in addition to any folder
    /// named Downloads / İndirilenler — so a Downloads folder moved to another drive or into OneDrive still counts.
    /// </summary>
    public IReadOnlyList<string> DownloadFolders { get; init; } = [];

    /// <summary>Pictures smaller than this (either side) are icons/thumbnails and skipped.</summary>
    public int MinimumImageSide { get; init; } = 320;

    /// <summary>The user's criteria from the settings.</summary>
    public static SmartScanOptions From(Settings.SmartCleanupSettings settings, IReadOnlyList<string>? downloadFolders = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        const long Mb = 1024 * 1024;
        return new SmartScanOptions
        {
            InstallerAge = TimeSpan.FromDays(settings.InstallerAgeDays),
            ArchiveAge = TimeSpan.FromDays(settings.ArchiveAgeDays),
            PartialDownloadAge = TimeSpan.FromDays(settings.PartialDownloadAgeDays),
            UnusedAge = TimeSpan.FromDays(settings.UnusedAgeDays),
            LargeFileBytes = settings.LargeFileMinimumMb * Mb,
            BuildOutputAge = TimeSpan.FromDays(settings.BuildOutputAgeDays),
            BuildOutputMinimumBytes = settings.BuildOutputMinimumMb * Mb,
            SimilarityThreshold = settings.SimilarityThreshold,
            BlurThreshold = settings.BlurThreshold,
            ScreenshotThreshold = settings.ScreenshotConfidencePercent / 100.0,
            DownloadFolders = downloadFolders ?? [],
        };
    }
}
