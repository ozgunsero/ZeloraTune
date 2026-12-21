// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Services;

/// <summary>
/// Hardware-aware optimization rules shared by every platform implementation:
/// solid-state media only ever receives TRIM (defragmentation wastes NAND write cycles),
/// rotational media is defragmented only when fragmentation is worth the I/O.
/// </summary>
public static class DriveOptimizationPolicy
{
    /// <summary>Fragmentation level from which an HDD defrag is recommended (matches the Windows scheduler default).</summary>
    public const double DefragmentThresholdPercent = 10d;

    public static bool IsSolidState(DriveMediaType media) => media is DriveMediaType.Ssd or DriveMediaType.Nvme;

    public static bool IsAllowed(DriveMediaType media, DriveOptimizationKind kind) => kind switch
    {
        DriveOptimizationKind.None => true,
        DriveOptimizationKind.Retrim => IsSolidState(media),
        DriveOptimizationKind.Defragment => media == DriveMediaType.Hdd,
        _ => false,
    };

    /// <param name="media">Detected media type.</param>
    /// <param name="fragmentedPercent">Result of a prior analysis, or <c>null</c> if not analyzed yet.</param>
    public static DriveOptimizationKind Recommend(DriveMediaType media, double? fragmentedPercent) => media switch
    {
        DriveMediaType.Ssd or DriveMediaType.Nvme => DriveOptimizationKind.Retrim,
        DriveMediaType.Hdd when fragmentedPercent is null or >= DefragmentThresholdPercent => DriveOptimizationKind.Defragment,
        _ => DriveOptimizationKind.None,
    };

    /// <summary>Throws when a caller requests an operation that would harm the media.</summary>
    public static void EnsureAllowed(DriveMediaType media, DriveOptimizationKind kind)
    {
        if (!IsAllowed(media, kind))
            throw new InvalidOperationException($"{kind} is not permitted on {media} media.");
    }
}
