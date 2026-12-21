// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Storage;
using ZeloraTune.Platform.Windows.Storage;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Storage;

public class StorageAnalyzerTests
{
    private static StorageScanOptions Options(string root, long largeThreshold = 10_000, int hotspot = 50) =>
        new(root, largeThreshold, MicroFileMaxBytes: 64, MicroFileHotspotMinCount: hotspot, IncludeHidden: true, FollowReparsePoints: false);

    [Fact]
    public async Task Sizes_roll_up_and_children_always_sum_to_their_parent()
    {
        using var dir = new TempDirectory();
        var root = Directory.CreateDirectory(dir.Combine("scan")).FullName;
        File.WriteAllBytes(Path.Combine(root, "big.iso"), new byte[50_000]);
        File.WriteAllBytes(Path.Combine(root, "small.txt"), new byte[100]);
        var a = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
        File.WriteAllBytes(Path.Combine(a, "deep.bin"), new byte[3_000]);
        File.WriteAllBytes(Path.Combine(a, "large.mkv"), new byte[20_000]);

        var result = await new StorageAnalyzer().ScanAsync(Options(root));

        Assert.Equal(73_100, result.Root.SizeBytes);
        Assert.Equal(4, result.Root.FileCount);
        AssertChildrenSum(result.Root);
        Assert.Equal(["big.iso", "large.mkv"], result.LargeFiles.Select(f => f.Name));
        Assert.Equal("big.iso", result.Root.Children[0].Name); // sorted by size, descending
        Assert.Contains(result.Root.Children, c => c.IsFileGroup && c.SizeBytes == 100);
    }

    [Fact]
    public async Task Micro_file_hotspots_are_flagged()
    {
        using var dir = new TempDirectory();
        var root = Directory.CreateDirectory(dir.Combine("scan")).FullName;
        var crowded = Directory.CreateDirectory(Path.Combine(root, "node_modules_like")).FullName;
        for (var i = 0; i < 60; i++)
            File.WriteAllBytes(Path.Combine(crowded, $"f{i}.js"), new byte[10]);

        var result = await new StorageAnalyzer().ScanAsync(Options(root, hotspot: 50));

        var hotspot = Assert.Single(result.MicroFileHotspots);
        Assert.Equal(crowded, hotspot.DirectoryPath);
        Assert.Equal(60, hotspot.FileCount);
    }

    [Fact]
    public async Task Junctions_are_not_followed_by_default()
    {
        using var dir = new TempDirectory();
        var outside = Directory.CreateDirectory(dir.Combine("outside")).FullName;
        File.WriteAllBytes(Path.Combine(outside, "huge.bin"), new byte[100_000]);
        var root = Directory.CreateDirectory(dir.Combine("scan")).FullName;
        Safety.FileSystemUtilitiesTests.CreateJunction(Path.Combine(root, "link"), outside);

        var result = await new StorageAnalyzer().ScanAsync(Options(root));

        Assert.Equal(0, result.Root.SizeBytes);
    }

    [Fact]
    public async Task Scan_can_be_cancelled()
    {
        using var dir = new TempDirectory();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new StorageAnalyzer().ScanAsync(Options(dir.Path), null, cts.Token));
    }

    private static void AssertChildrenSum(StorageNode node)
    {
        if (!node.IsDirectory)
            return;
        Assert.Equal(node.SizeBytes, node.Children.Sum(c => c.SizeBytes));
        foreach (var child in node.Children)
            AssertChildrenSum(child);
    }
}

public class WindowsDiskServiceTests
{
    [Fact]
    public async Task System_volume_is_listed_with_a_detected_media_type()
    {
        var service = new WindowsDiskService(NullLogger<WindowsDiskService>.Instance);

        var volumes = await service.GetVolumesAsync();

        var system = Assert.Single(volumes, v => v.IsSystemVolume);
        Assert.True(system.TotalBytes > 0);
        Assert.NotEqual(DriveMediaType.Unknown, system.MediaType);
    }

    [Theory]
    [InlineData("Optimization: 45% complete", true, 45)]
    [InlineData("İyileştirme: %72 tamamlandı", true, 72)]
    [InlineData("Defragmentierung: 100 % abgeschlossen", true, 100)]
    [InlineData("Analyzing volume", false, 0)]
    public void Progress_percent_is_parsed_from_localized_defrag_output(string line, bool ok, long expected)
    {
        Assert.Equal(ok, WindowsDiskService.TryParsePercent(line, out var percent));
        Assert.Equal(expected, percent);
    }

    [Fact]
    public async Task Defragmenting_solid_state_media_is_refused_before_anything_runs()
    {
        var service = new WindowsDiskService(NullLogger<WindowsDiskService>.Instance);
        var ssd = (await service.GetVolumesAsync()).FirstOrDefault(v => v.MediaType is DriveMediaType.Ssd or DriveMediaType.Nvme);
        if (ssd is null)
            return; // no SSD in this machine

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OptimizeAsync(ssd.RootPath, DriveOptimizationKind.Defragment));
    }
}
