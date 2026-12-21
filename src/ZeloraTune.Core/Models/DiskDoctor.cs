// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

public enum DiskMediaKind
{
    Unknown,
    Hdd,
    Ssd,
    Nvme,
}

/// <summary>A volume on a disk, with where it lies on the disk (to map a disk offset to a file).</summary>
/// <param name="Root">Drive root (<c>C:\</c>).</param>
/// <param name="Label">Volume label.</param>
/// <param name="FileSystem">NTFS, ReFS, FAT32, exFAT…</param>
/// <param name="DiskOffset">Byte offset of the volume on its disk.</param>
/// <param name="Length">Volume length in bytes.</param>
/// <param name="ClusterSize">Allocation unit in bytes.</param>
/// <param name="IsSystem">The Windows volume (locked while Windows runs; repairs run at the next start).</param>
public sealed record DoctorVolume(string Root, string? Label, string FileSystem, long DiskOffset, long Length, int ClusterSize, bool IsSystem)
{
    public string Letter => Root.TrimEnd('\\');

    public bool IsNtfs => string.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A physical disk.</summary>
/// <param name="Number">Windows disk number (<c>\\.\PhysicalDrive{Number}</c>).</param>
/// <param name="Model">Model name.</param>
/// <param name="Serial">Serial number, when reported.</param>
/// <param name="SizeBytes">Capacity.</param>
/// <param name="Media">Rotational or flash; decides which tools are allowed.</param>
/// <param name="Bus">Bus type (SATA, NVMe, USB…).</param>
/// <param name="SectorSize">Logical sector size (LBA unit).</param>
/// <param name="IsSystemDisk">Holds the Windows volume.</param>
/// <param name="Volumes">Volumes on the disk.</param>
public sealed record DoctorDisk(
    int Number,
    string Model,
    string? Serial,
    long SizeBytes,
    DiskMediaKind Media,
    string Bus,
    int SectorSize,
    bool IsSystemDisk,
    IReadOnlyList<DoctorVolume> Volumes)
{
    /// <summary>Write-based bad sector repair is allowed on rotational disks only (flash would only wear).</summary>
    public bool CanRepair => Media == DiskMediaKind.Hdd;

    public long SectorCount => SectorSize > 0 ? SizeBytes / SectorSize : 0;
}

public enum SmartStatus
{
    Ok,
    Warning,
    Failing,

    /// <summary>A value that is informative only (temperature, hours, counters).</summary>
    Info,
}

/// <summary>One ATA S.M.A.R.T. attribute; the name and explanation come from <c>Disk.Smart.{Id:X2}</c>.</summary>
public sealed record SmartAttributeModel(int Id, int Current, int Worst, int Threshold, long Raw, SmartStatus Status);

/// <summary>The NVMe "SMART / Health Information" log page (02h).</summary>
public sealed record NvmeHealth(
    int CriticalWarning,
    int? TemperatureC,
    int AvailableSpare,
    int AvailableSpareThreshold,
    int PercentageUsed,
    decimal BytesRead,
    decimal BytesWritten,
    long PowerCycles,
    long PowerOnHours,
    long UnsafeShutdowns,
    long MediaErrors,
    long ErrorLogEntries);

public enum DiskVerdict
{
    Unknown,
    Good,
    Caution,
    Bad,
}

/// <summary>What the drive reports about itself.</summary>
/// <param name="Verdict">Overall health from the attributes, the NVMe log and Windows' own health status.</param>
/// <param name="Attributes">ATA attributes (empty for NVMe and drives that do not report them).</param>
/// <param name="Nvme">NVMe health log, when available.</param>
/// <param name="TemperatureC">Current temperature.</param>
/// <param name="PowerOnHours">Hours powered on.</param>
/// <param name="WearPercent">Flash wear (percentage of rated endurance used).</param>
/// <param name="Findings">Plain-language findings (each a localization key with arguments).</param>
public sealed record SmartReport(
    DiskVerdict Verdict,
    IReadOnlyList<SmartAttributeModel> Attributes,
    NvmeHealth? Nvme,
    int? TemperatureC,
    long? PowerOnHours,
    int? WearPercent,
    IReadOnlyList<LocalizedMessage> Findings);

public enum SectorState
{
    Pending,
    Optimal,
    Slow,
    Degraded,
    Bad,
    Repaired,
}

/// <summary>Read response time thresholds of the sector map.</summary>
public static class SectorLatency
{
    public const double SlowMs = 50;
    public const double DegradedMs = 150;
    public const double VerySlowMs = 500;

    public static SectorState Classify(double latencyMs) => latencyMs switch
    {
        < SlowMs => SectorState.Optimal,
        < DegradedMs => SectorState.Slow,
        _ => SectorState.Degraded,
    };
}

/// <summary>One cell of the sector map: an LBA range and how reading it went.</summary>
/// <param name="Index">Cell number.</param>
/// <param name="FirstLba">First logical block address.</param>
/// <param name="LbaCount">Number of logical blocks.</param>
/// <param name="ByteOffset">Byte offset on the disk.</param>
/// <param name="Length">Length in bytes.</param>
/// <param name="State">Read result.</param>
/// <param name="LatencyMs">Slowest read response in the range.</param>
/// <param name="SpeedMBps">Read speed over the range.</param>
/// <param name="BadLbas">Unreadable LBAs found in the range (up to a limit).</param>
public sealed record SectorBlockModel(
    int Index,
    long FirstLba,
    long LbaCount,
    long ByteOffset,
    long Length,
    SectorState State = SectorState.Pending,
    double? LatencyMs = null,
    double? SpeedMBps = null,
    IReadOnlyList<long>? BadLbas = null)
{
    public long LastLba => FirstLba + LbaCount - 1;
}

public enum SurfaceScanMode
{
    /// <summary>A few reads spread over every cell: the whole map in minutes.</summary>
    Sampled,

    /// <summary>Every sector of the disk: hours on large hard disks.</summary>
    Full,
}

public sealed record SurfaceScanOptions(int BlockCount = 2000, SurfaceScanMode Mode = SurfaceScanMode.Sampled, int SamplesPerBlock = 4, int ChunkBytes = 1 << 20);

public sealed record SurfaceScanProgress(
    SectorBlockModel Block,
    long BytesRead,
    double SpeedMBps,
    TimeSpan Elapsed,
    TimeSpan? Remaining,
    int BlocksDone,
    int BlockCount);

public sealed record SurfaceScanResult(IReadOnlyList<SectorBlockModel> Blocks, long BytesRead, TimeSpan Elapsed, bool Cancelled);

/// <summary>What occupies a disk location.</summary>
/// <param name="Volume">The volume it lies in, or <c>null</c> outside every volume (partition table, gaps).</param>
/// <param name="Cluster">Cluster number in the volume.</param>
/// <param name="Path">The file using it, or <c>null</c> for free space and file-system metadata.</param>
/// <param name="IsSystemFile">A file-system or paging file.</param>
public sealed record SectorFileInfo(DoctorVolume? Volume, long? Cluster, string? Path, bool IsSystemFile = false);

public sealed record SalvageResult(string Destination, long BytesRecovered, long BytesUnreadable, int UnreadableRanges);

public enum VolumeCheckMode
{
    /// <summary><c>chkdsk /scan</c>: online, read-only, any drive.</summary>
    OnlineScan,

    /// <summary><c>chkdsk /r</c>: finds bad sectors, moves readable data, marks bad clusters (hard disks only).</summary>
    RepairBadSectors,
}

/// <param name="ExitCode">chkdsk exit code (0 clean, 1 errors fixed, 2 cleanup done, 3 could not run/errors remain).</param>
/// <param name="ScheduledAtStart">The repair runs at the next start (the volume is in use by Windows).</param>
/// <param name="Message">Plain-language outcome.</param>
public sealed record VolumeCheckResult(int ExitCode, bool ScheduledAtStart, LocalizedMessage Message)
{
    public bool Succeeded => ScheduledAtStart || ExitCode is 0 or 1 or 2;
}

/// <summary>Size of the speed test file and how long each random phase runs.</summary>
public sealed record BenchmarkOptions(long FileBytes = 1L << 30, int SequentialBlockBytes = 1 << 20, int RandomBlockBytes = 4096, double RandomSeconds = 5);

public enum BenchmarkStage
{
    SequentialWrite,
    SequentialRead,
    RandomWrite,
    RandomRead,
}

public sealed record BenchmarkProgress(BenchmarkStage Stage, double Fraction);

/// <summary>Speed test result. Random results are 4 KiB at queue depth 1 (one request at a time).</summary>
public sealed record BenchmarkResult(
    string Volume,
    long FileBytes,
    double SequentialReadMBps,
    double SequentialWriteMBps,
    double RandomReadMBps,
    double RandomWriteMBps,
    double RandomReadIops,
    double RandomWriteIops);

/// <summary>Reading chkdsk's console output.</summary>
public static partial class VolumeCheckOutput
{
    /// <summary>The overall percentage in a progress line ("… Total: 42% …"): the last percentage on the line.</summary>
    public static int? Percent(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var matches = PercentPattern().Matches(line);
        return matches.Count > 0 && int.TryParse(matches[^1].Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 100
            ? value
            : null;
    }

    [GeneratedRegex(@"(\d{1,3})\s?%")]
    private static partial Regex PercentPattern();
}
