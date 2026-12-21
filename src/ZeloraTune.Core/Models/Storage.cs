// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>Physical media behind a volume. Drives the SSD-vs-HDD optimization policy.</summary>
public enum DriveMediaType
{
    Unknown,
    Hdd,
    Ssd,
    Nvme,
    Removable,
    Network,
    Virtual,
}

/// <summary>Optimization operation applicable to a volume.</summary>
public enum DriveOptimizationKind
{
    None,

    /// <summary>Re-send TRIM/UNMAP hints for free space (SSD/NVMe).</summary>
    Retrim,

    /// <summary>Consolidate file fragments and free space (rotational media only).</summary>
    Defragment,
}

/// <summary>Mounted volume plus the physical-disk facts needed to choose an optimization strategy.</summary>
public sealed record VolumeInfo(
    string RootPath,
    string Label,
    string FileSystem,
    long TotalBytes,
    long FreeBytes,
    DriveMediaType MediaType,
    bool IsSystemVolume,
    string? PhysicalDiskModel = null,
    string? BusType = null)
{
    public long UsedBytes => TotalBytes - FreeBytes;

    public double UsedFraction => TotalBytes > 0 ? (double)UsedBytes / TotalBytes : 0;
}

/// <summary>Fragmentation analysis for a volume.</summary>
public sealed record FragmentationReport(
    string RootPath,
    double FragmentedPercent,
    long FragmentedFileCount,
    long TotalFileCount,
    long? MftSizeBytes,
    long? MftFragmentCount,
    DriveOptimizationKind Recommendation);

/// <summary>Result of a TRIM or defragmentation pass.</summary>
public sealed record DriveOptimizationResult(
    string RootPath,
    DriveOptimizationKind Kind,
    bool Succeeded,
    TimeSpan Duration,
    double? FragmentedPercentBefore,
    double? FragmentedPercentAfter,
    LocalizedMessage? Message = null);

/// <summary>Node of the storage analyzer tree (treemap / sunburst / tree-grid source).</summary>
public sealed class StorageNode
{
    public StorageNode(string name, string fullPath, bool isDirectory, StorageNode? parent)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Parent = parent;
    }

    public string Name { get; }

    public string FullPath { get; }

    public bool IsDirectory { get; }

    public StorageNode? Parent { get; }

    /// <summary>Cumulative size including all descendants.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Cumulative number of files including all descendants.</summary>
    public long FileCount { get; set; }

    public DateTimeOffset LastWriteUtc { get; set; }

    public IList<StorageNode> Children { get; } = [];

    /// <summary>Set when the directory could not be read (access denied, transient I/O error).</summary>
    public bool IsInaccessible { get; set; }

    /// <summary>
    /// Synthetic node aggregating a directory's files that are below the large-file threshold, so that a node's
    /// children always add up to its size (needed for the treemap). <see cref="FullPath"/> is the owning directory.
    /// </summary>
    public bool IsFileGroup { get; init; }
}

/// <summary>Directory holding an unusually high number of tiny files (MFT/inode pressure).</summary>
public sealed record MicroFileHotspot(string DirectoryPath, long FileCount, long TotalBytes)
{
    public double AverageFileSize => FileCount > 0 ? (double)TotalBytes / FileCount : 0;
}

/// <summary>Options for a deep storage analysis.</summary>
public sealed record StorageScanOptions(
    string RootPath,
    long LargeFileThresholdBytes,
    long MicroFileMaxBytes,
    int MicroFileHotspotMinCount,
    bool IncludeHidden,
    bool FollowReparsePoints);

/// <summary>Output of a storage analysis.</summary>
public sealed record StorageScanResult(
    StorageNode Root,
    IReadOnlyList<StorageNode> LargeFiles,
    IReadOnlyList<MicroFileHotspot> MicroFileHotspots,
    long InaccessibleDirectoryCount,
    TimeSpan Duration);
