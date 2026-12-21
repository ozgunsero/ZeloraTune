// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Disk Doctor: S.M.A.R.T. / NVMe health, a read-only surface scan of the physical disk that bypasses the cache,
/// mapping a disk location to the file that uses it, salvaging readable data from a damaged file, and the operating
/// system's volume check. Nothing here writes to raw sectors: bad sector repair is the file system's own
/// <c>chkdsk /r</c>, and only on rotational disks.
/// </summary>
public interface IDiskDoctorService
{
    bool IsSupported { get; }

    Task<IReadOnlyList<DoctorDisk>> GetDisksAsync(CancellationToken cancellationToken = default);

    Task<SmartReport> ReadSmartAsync(DoctorDisk disk, CancellationToken cancellationToken = default);

    /// <summary>Current temperature, for polling during a scan; <c>null</c> when the drive does not report it.</summary>
    Task<int?> ReadTemperatureAsync(DoctorDisk disk, CancellationToken cancellationToken = default);

    /// <summary>The volume's "dirty" bit: Windows will check it at the next start. <c>null</c> when unknown.</summary>
    Task<bool?> IsVolumeDirtyAsync(DoctorVolume volume, CancellationToken cancellationToken = default);

    /// <summary>Reads the disk (never writes) and reports each map cell as it completes.</summary>
    Task<SurfaceScanResult> ScanSurfaceAsync(
        DoctorDisk disk,
        SurfaceScanOptions options,
        IProgress<SurfaceScanProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>The volume, cluster and file at a byte offset of the disk (NTFS).</summary>
    Task<SectorFileInfo> FindFileAsync(DoctorDisk disk, long byteOffset, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies every readable byte of a damaged file into <paramref name="destinationFolder"/> (several read passes,
    /// sector by sector around errors; unreadable sectors become zeros and are listed in a log). The source is only read.
    /// </summary>
    Task<SalvageResult> SalvageFileAsync(string path, string destinationFolder, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the operating system's volume check and streams its output. A repair of a volume Windows is using is
    /// scheduled for the next start instead. Repairs are refused on flash drives.
    /// </summary>
    Task<VolumeCheckResult> CheckVolumeAsync(
        DoctorVolume volume,
        DiskMediaKind media,
        VolumeCheckMode mode,
        IProgress<string>? output = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Measures sequential and 4 KiB random read/write speed with a temporary file on the volume (cache bypassed). Only
    /// that file is written; it is deleted afterwards, also when the test is cancelled or fails.
    /// </summary>
    /// <exception cref="IOException">Not enough free space, or the volume refused the test file.</exception>
    Task<BenchmarkResult> BenchmarkAsync(
        DoctorVolume volume,
        BenchmarkOptions options,
        IProgress<BenchmarkProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a repair scheduled for the next start; <c>false</c> when none was scheduled.</summary>
    Task<bool> CancelScheduledCheckAsync(DoctorVolume volume, CancellationToken cancellationToken = default);

    /// <summary>A repair of the volume is scheduled for the next start.</summary>
    bool IsCheckScheduled(DoctorVolume volume);
}
