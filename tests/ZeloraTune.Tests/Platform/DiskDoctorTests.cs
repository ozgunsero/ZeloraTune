// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Platform.Windows.DiskDoctor;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// Disk Doctor logic against fakes: a simulated disk with bad and slow areas, crafted S.M.A.R.T. and NVMe data, a
/// salvage source with unreadable sectors and a throwaway registry key. No real disk is read or written.
/// </summary>
public sealed class DiskDoctorTests : IDisposable
{
    private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";

    /// <summary>A disk of <see cref="Length"/> bytes where reads touching <see cref="BadSectors"/> fail and <see cref="SlowFrom"/> onward answer slowly.</summary>
    private sealed class FakeDisk(long length, int sectorSize = 512) : IRawDisk
    {
        public long Length { get; } = length;

        public int SectorSize { get; } = sectorSize;

        public HashSet<long> BadSectors { get; } = [];

        public long SlowFrom { get; set; } = long.MaxValue;

        public int SlowMs { get; set; } = 80;

        public List<(long Offset, int Length)> Reads { get; } = [];

        public int GoneAfter { get; set; } = int.MaxValue;

        public int Read(long offset, int length)
        {
            Reads.Add((offset, length));
            if (Reads.Count > GoneAfter)
                return NativeDiskInterop.ErrorDeviceNotConnected;
            if (offset % SectorSize != 0 || length % SectorSize != 0 || offset + length > Length)
                return 87;
            if (offset + length > SlowFrom)
                Thread.Sleep(SlowMs);
            for (var lba = offset / SectorSize; lba < (offset + length) / SectorSize; lba++)
            {
                if (BadSectors.Contains(lba))
                    return NativeDiskInterop.ErrorCrc;
            }

            return 0;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Plan_covers_the_whole_disk_in_aligned_cells_without_gaps()
    {
        var length = 1_000_204_886_016L;
        var blocks = SurfaceScanner.Plan(length, 512, 2000);

        Assert.InRange(blocks.Length, 1900, 2000);
        Assert.Equal(0, blocks[0].ByteOffset);
        Assert.Equal(length, blocks[^1].ByteOffset + blocks[^1].Length);
        for (var i = 1; i < blocks.Length; i++)
        {
            Assert.Equal(blocks[i - 1].ByteOffset + blocks[i - 1].Length, blocks[i].ByteOffset);
            Assert.Equal(0, blocks[i].ByteOffset % 4096);
            Assert.Equal(blocks[i].ByteOffset / 512, blocks[i].FirstLba);
        }
    }

    [Fact]
    public void Sampled_scan_reads_every_cell_finds_exact_bad_lbas_and_classifies_latency()
    {
        const long MiB = 1 << 20;
        var disk = new FakeDisk(200 * MiB) { SlowFrom = 180 * MiB };
        // Two unreadable sectors inside the first sample of cell 50 (cells are 2 MiB).
        var cell50 = 50 * 2 * MiB / 512;
        disk.BadSectors.Add(cell50 + 3);
        disk.BadSectors.Add(cell50 + 700);
        var reports = new List<SurfaceScanProgress>();

        var result = SurfaceScanner.Scan(disk, new SurfaceScanOptions(100, SurfaceScanMode.Sampled, 2, 1 << 20), new SyncProgress<SurfaceScanProgress>(reports.Add), CancellationToken.None);

        Assert.False(result.Cancelled);
        Assert.Equal(100, result.Blocks.Count);
        Assert.Equal(100, reports.Count);
        Assert.Equal(100, reports[^1].BlocksDone);
        var bad = Assert.Single(result.Blocks, b => b.State == SectorState.Bad);
        Assert.Equal(50, bad.Index);
        Assert.Equal([cell50 + 3, cell50 + 700], bad.BadLbas);
        Assert.All(result.Blocks.Where(b => b.ByteOffset + b.Length > 180 * MiB), b => Assert.Equal(SectorState.Slow, b.State));
        Assert.Equal(SectorState.Optimal, result.Blocks[0].State);
        Assert.DoesNotContain(disk.Reads, r => r.Offset + r.Length > disk.Length);
    }

    [Fact]
    public void Full_scan_reads_every_byte_exactly_once_apart_from_pinpointing()
    {
        var disk = new FakeDisk(64L << 20);
        var result = SurfaceScanner.Scan(disk, new SurfaceScanOptions(100, SurfaceScanMode.Full, ChunkBytes: 1 << 20), null, CancellationToken.None);

        Assert.Equal(disk.Length, result.BytesRead);
        Assert.Equal(disk.Length, disk.Reads.Sum(r => (long)r.Length));
        Assert.All(result.Blocks, b => Assert.Equal(SectorState.Optimal, b.State));
    }

    [Fact]
    public void Cancelling_keeps_the_cells_already_read_and_a_vanished_disk_stops_the_scan()
    {
        var disk = new FakeDisk(100L << 20);
        using var cts = new CancellationTokenSource();
        var done = 0;
        var result = SurfaceScanner.Scan(disk, new SurfaceScanOptions(100), new SyncProgress<SurfaceScanProgress>(_ =>
        {
            if (++done == 10)
                cts.Cancel();
        }), cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(10, result.Blocks.Count(b => b.State != SectorState.Pending));

        var gone = new FakeDisk(100L << 20) { GoneAfter = 5 };
        Assert.Throws<IOException>(() => SurfaceScanner.Scan(gone, new SurfaceScanOptions(100), null, CancellationToken.None));
    }

    [Theory]
    [InlineData(10, SectorState.Optimal)]
    [InlineData(49.9, SectorState.Optimal)]
    [InlineData(50, SectorState.Slow)]
    [InlineData(149, SectorState.Slow)]
    [InlineData(150, SectorState.Degraded)]
    [InlineData(900, SectorState.Degraded)]
    public void Latency_thresholds_follow_the_map_legend(double ms, SectorState state) =>
        Assert.Equal(state, SectorLatency.Classify(ms));

    // ---------- S.M.A.R.T. ----------

    private static byte[] AtaTable(params (int Id, int Current, int Worst, long Raw)[] attributes)
    {
        var data = new byte[512];
        for (var i = 0; i < attributes.Length; i++)
        {
            var at = 2 + i * 12;
            data[at] = (byte)attributes[i].Id;
            data[at + 3] = (byte)attributes[i].Current;
            data[at + 4] = (byte)attributes[i].Worst;
            for (var b = 0; b < 6; b++)
                data[at + 5 + b] = (byte)(attributes[i].Raw >> (8 * b));
        }

        return data;
    }

    private static byte[] Thresholds(params (int Id, int Threshold)[] limits)
    {
        var data = new byte[512];
        for (var i = 0; i < limits.Length; i++)
        {
            data[2 + i * 12] = (byte)limits[i].Id;
            data[2 + i * 12 + 1] = (byte)limits[i].Threshold;
        }

        return data;
    }

    [Fact]
    public void Ata_attributes_are_decoded_with_thresholds_and_rated()
    {
        var attributes = SmartParser.ParseAta(
            AtaTable((0x05, 100, 100, 0), (0x09, 95, 95, 12_345), (0xC2, 64, 40, 0x0000_0012_0026), (0xC5, 100, 100, 8), (0x03, 20, 20, 0)),
            Thresholds((0x05, 36), (0x03, 21), (0xC5, 0)));

        Assert.Equal([0x05, 0x09, 0xC2, 0xC5, 0x03], attributes.Select(a => a.Id));
        Assert.Equal(SmartStatus.Ok, attributes[0].Status);
        Assert.Equal(36, attributes[0].Threshold);
        Assert.Equal(12_345, attributes[1].Raw);
        Assert.Equal(SmartStatus.Info, attributes[1].Status);
        Assert.Equal(38, SmartParser.Temperature(attributes)); // 0x26 in the low byte
        Assert.Equal(SmartStatus.Warning, attributes[3].Status);
        Assert.Equal(SmartStatus.Failing, attributes[4].Status); // current 20 ≤ threshold 21

        var (verdict, findings) = SmartParser.Evaluate(attributes, null, 0, DiskMediaKind.Hdd, 38);
        Assert.Equal(DiskVerdict.Bad, verdict);
        Assert.Contains(findings, f => f.Key == "Disk.Finding.ThresholdExceeded");
        Assert.Contains(findings, f => f.Key == "Disk.Finding.Pending");
    }

    [Fact]
    public void A_healthy_disk_is_good_and_a_hot_one_only_cautioned()
    {
        var attributes = SmartParser.ParseAta(AtaTable((0x05, 100, 100, 0), (0x09, 99, 99, 300)), Thresholds((0x05, 10)));
        Assert.Equal(DiskVerdict.Good, SmartParser.Evaluate(attributes, null, 0, DiskMediaKind.Hdd, 40).Verdict);

        var (hot, findings) = SmartParser.Evaluate(attributes, null, 0, DiskMediaKind.Hdd, 58);
        Assert.Equal(DiskVerdict.Caution, hot);
        Assert.Contains(findings, f => f.Key == "Disk.Finding.Hot");
        Assert.Equal(DiskVerdict.Good, SmartParser.Evaluate(attributes, null, 0, DiskMediaKind.Nvme, 58).Verdict); // 70 °C limit for flash

        var (unknown, none) = SmartParser.Evaluate([], null, null, DiskMediaKind.Ssd, null);
        Assert.Equal(DiskVerdict.Unknown, unknown);
        Assert.Equal("Disk.Finding.NoSmart", Assert.Single(none).Key);
    }

    [Fact]
    public void Nvme_health_log_is_decoded()
    {
        var log = new byte[512];
        log[0] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 273 + 46);
        log[3] = 100;
        log[4] = 10;
        log[5] = 3;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(48), 21_680_000); // data units written
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(128), 2_668);    // power-on hours
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(144), 53);       // unsafe shutdowns
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(160), 9);        // media errors

        var health = SmartParser.ParseNvme(log);

        Assert.Equal(46, health.TemperatureC);
        Assert.Equal(3, health.PercentageUsed);
        Assert.Equal(21_680_000m * 512_000m, health.BytesWritten);
        Assert.Equal(2_668, health.PowerOnHours);
        Assert.Equal(53, health.UnsafeShutdowns);
        Assert.Equal(9, health.MediaErrors);
        var (verdict, findings) = SmartParser.Evaluate([], health, 0, DiskMediaKind.Nvme, 46);
        Assert.Equal(DiskVerdict.Caution, verdict);
        Assert.Contains(findings, f => f.Key == "Disk.Finding.NvmeMediaErrors");

        log[0] = 0x04; // reliability degraded
        Assert.Equal(DiskVerdict.Bad, SmartParser.Evaluate([], SmartParser.ParseNvme(log), 0, DiskMediaKind.Nvme, 46).Verdict);
    }

    // ---------- salvage ----------

    private sealed class FakeSource(byte[] content, Func<long, bool> unreadable, int sectorSize = 512) : ISalvageSource
    {
        public long Length => content.Length;

        public int SectorSize => sectorSize;

        public int Reads { get; private set; }

        public int Read(long offset, Span<byte> destination)
        {
            Reads++;
            for (var at = offset - offset % sectorSize; at < offset + destination.Length; at += sectorSize)
            {
                if (unreadable(at / sectorSize))
                    throw new IOException("CRC error");
            }

            var count = (int)Math.Min(destination.Length, content.Length - offset);
            content.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Salvage_copies_every_readable_byte_and_zero_fills_only_the_bad_sectors()
    {
        var content = new byte[300_000];
        new Random(7).NextBytes(content);
        var weakReads = 0;
        // Sector 10 never reads; sector 200 reads on the second attempt.
        using var source = new FakeSource(content, lba => lba == 10 || (lba == 200 && weakReads++ < 1));
        using var output = new MemoryStream();

        var (recovered, unreadable, ranges) = FileSalvager.Salvage(source, output, null, CancellationToken.None);

        Assert.Equal(512, unreadable);
        Assert.Equal(content.Length - 512, recovered);
        Assert.Equal([(10L * 512, 512L)], ranges);
        var copy = output.ToArray();
        Assert.Equal(content.Length, copy.Length);
        Assert.True(copy.AsSpan(10 * 512, 512).IndexOfAnyExcept((byte)0) < 0);
        Assert.True(copy.AsSpan(0, 10 * 512).SequenceEqual(content.AsSpan(0, 10 * 512)));
        Assert.True(copy.AsSpan(11 * 512).SequenceEqual(content.AsSpan(11 * 512)));
    }

    // ---------- volume check ----------

    [Fact]
    public void Boot_time_repair_is_scheduled_before_the_default_check_and_can_be_cancelled()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(_root))
            key.SetValue("BootExecute", new[] { "autocheck autochk *", "sfc /purgecache" }, RegistryValueKind.MultiString);
        var check = new BootTimeCheck(() => Registry.CurrentUser.OpenSubKey(_root, writable: true));

        check.Schedule("c:");
        check.Schedule(@"C:\"); // once only
        Assert.True(check.IsScheduled("C:"));
        Assert.Equal([@"autocheck autochk /r \??\C:", "autocheck autochk *", "sfc /purgecache"], Read());

        Assert.True(check.Cancel("C:"));
        Assert.False(check.Cancel("C:"));
        Assert.Equal(["autocheck autochk *", "sfc /purgecache"], Read());

        string[] Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(_root);
            return (string[])key!.GetValue("BootExecute")!;
        }
    }

    [Theory]
    [InlineData("Stage 1: Examining basic file system structure ...", null)]
    [InlineData("Progress: 2048 of 524288 done; Stage:  0%; Total:  13%; ETA:   0:41:20 ..", 13)]
    [InlineData("İlerleme: 10 / 600 tamamlandı; Aşama: 50%; Toplam: 42%; Kalan süre: 0:01:12", 42)]
    [InlineData("Avancement : 25 % effectué", 25)]
    public void Chkdsk_progress_is_read_from_any_language(string line, int? percent) =>
        Assert.Equal(percent, VolumeCheckOutput.Percent(line));

    [Theory]
    [InlineData("NTFS", true)]
    [InlineData("exFAT", true)]
    [InlineData("FAT32", true)]
    [InlineData("ReFS", false)]
    public void Only_file_systems_chkdsk_handles_are_checked(string fileSystem, bool checkable) =>
        Assert.Equal(checkable, WindowsDiskDoctorService.IsCheckable(new DoctorVolume(@"E:\", null, fileSystem, 0, 1, 4096, false)));

    // ---------- speed test (a small real file in a temp folder) ----------

    [Fact]
    public void Speed_test_measures_all_four_phases_and_leaves_nothing_behind()
    {
        using var dir = new ZeloraTune.Tests.TestSupport.TempDirectory();
        var folder = dir.Combine(DiskBenchmark.FolderName);
        var stages = new List<BenchmarkStage>();

        var result = DiskBenchmark.Run(folder, "T:", new BenchmarkOptions(16L << 20, 1 << 20, 4096, 0.3),
            new SyncProgress<BenchmarkProgress>(p => stages.Add(p.Stage)), CancellationToken.None);

        Assert.Equal(16L << 20, result.FileBytes);
        Assert.True(result.SequentialWriteMBps > 0);
        Assert.True(result.SequentialReadMBps > 0);
        Assert.True(result.RandomReadIops > 0 && result.RandomReadMBps > 0);
        Assert.True(result.RandomWriteIops > 0 && result.RandomWriteMBps > 0);
        Assert.Equal([BenchmarkStage.SequentialWrite, BenchmarkStage.SequentialRead, BenchmarkStage.RandomWrite, BenchmarkStage.RandomRead], stages.Distinct());
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_cancelled_speed_test_still_removes_its_file()
    {
        using var dir = new ZeloraTune.Tests.TestSupport.TempDirectory();
        var folder = dir.Combine(DiskBenchmark.FolderName);
        using var cts = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(() => DiskBenchmark.Run(folder, "T:", new BenchmarkOptions(64L << 20), new SyncProgress<BenchmarkProgress>(p =>
        {
            if (p.Stage == BenchmarkStage.SequentialRead)
                cts.Cancel();
        }), cts.Token));
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
    }

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);

    /// <summary>Reports synchronously (Progress&lt;T&gt; posts to the thread pool).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
