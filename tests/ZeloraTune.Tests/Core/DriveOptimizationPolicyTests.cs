// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Tests.Core;

public class DriveOptimizationPolicyTests
{
    [Theory]
    [InlineData(DriveMediaType.Ssd, null, DriveOptimizationKind.Retrim)]
    [InlineData(DriveMediaType.Nvme, 80d, DriveOptimizationKind.Retrim)]
    [InlineData(DriveMediaType.Hdd, null, DriveOptimizationKind.Defragment)]
    [InlineData(DriveMediaType.Hdd, 25d, DriveOptimizationKind.Defragment)]
    [InlineData(DriveMediaType.Hdd, 3d, DriveOptimizationKind.None)]
    [InlineData(DriveMediaType.Removable, 50d, DriveOptimizationKind.None)]
    [InlineData(DriveMediaType.Unknown, 50d, DriveOptimizationKind.None)]
    public void Recommend(DriveMediaType media, double? fragmentation, DriveOptimizationKind expected)
    {
        Assert.Equal(expected, DriveOptimizationPolicy.Recommend(media, fragmentation));
    }

    [Theory]
    [InlineData(DriveMediaType.Ssd)]
    [InlineData(DriveMediaType.Nvme)]
    public void Defragmenting_solid_state_media_is_blocked(DriveMediaType media)
    {
        Assert.False(DriveOptimizationPolicy.IsAllowed(media, DriveOptimizationKind.Defragment));
        Assert.Throws<InvalidOperationException>(() => DriveOptimizationPolicy.EnsureAllowed(media, DriveOptimizationKind.Defragment));
    }

    [Fact]
    public void Retrim_is_only_for_solid_state()
    {
        Assert.True(DriveOptimizationPolicy.IsAllowed(DriveMediaType.Ssd, DriveOptimizationKind.Retrim));
        Assert.False(DriveOptimizationPolicy.IsAllowed(DriveMediaType.Hdd, DriveOptimizationKind.Retrim));
    }
}
