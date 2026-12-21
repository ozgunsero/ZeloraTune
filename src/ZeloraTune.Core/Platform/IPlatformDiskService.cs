// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Volume enumeration, media detection and native optimization.
/// Windows: MSFT_PhysicalDisk / MSFT_Volume (WMI Storage API) and <c>defrag.exe</c>/<c>Optimize</c> method.
/// Linux: <c>/sys/block/*/queue/rotational</c> + <c>fstrim</c>. macOS: IOKit + <c>trimforce</c> state.
/// </summary>
public interface IPlatformDiskService
{
    Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken cancellationToken = default);

    /// <summary>Analyzes fragmentation without modifying the volume.</summary>
    Task<FragmentationReport> AnalyzeAsync(
        string rootPath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a native optimization pass. Implementations MUST reject
    /// <see cref="DriveOptimizationKind.Defragment"/> on solid-state media
    /// (see <see cref="Services.DriveOptimizationPolicy"/>) and throw <see cref="InvalidOperationException"/>.
    /// </summary>
    Task<DriveOptimizationResult> OptimizeAsync(
        string rootPath,
        DriveOptimizationKind kind,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
