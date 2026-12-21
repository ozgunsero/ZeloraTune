// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.DiskDoctor;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

/// <summary>The Disk Doctor page end to end with an in-memory service (the scanner itself is tested in the core tests).</summary>
public sealed class DiskDoctorPageTests
{
    private static readonly DoctorVolume SystemVolume = new(@"C:\", "Windows", "NTFS", 1L << 20, 500L << 30, 4096, true);
    private static readonly DoctorVolume DataVolume = new(@"D:\", "Data", "NTFS", 1L << 20, 1000L << 30, 4096, false);

    internal static readonly DoctorDisk Nvme = new(0, "Contoso NVMe 1TB", "CN0001", 1000L << 30, DiskMediaKind.Nvme, "NVMe", 512, true, [SystemVolume]);
    internal static readonly DoctorDisk Hdd = new(1, "Fabrikam Archive HDD 2TB", "FB0002", 2000L << 30, DiskMediaKind.Hdd, "SATA", 512, false, [DataVolume]);

    internal sealed class FakeDoctor : IDiskDoctorService
    {
        public List<(DoctorVolume Volume, VolumeCheckMode Mode)> Checks { get; } = [];

        public HashSet<string> Scheduled { get; } = [];

        public bool IsSupported => true;

        public Task<IReadOnlyList<DoctorDisk>> GetDisksAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DoctorDisk>>([Nvme, Hdd]);

        public List<int> SmartReads { get; } = [];

        /// <summary>When set for a disk number, its scan stops half-way until the gate opens.</summary>
        public Dictionary<int, TaskCompletionSource> Gates { get; } = [];

        public Task<SmartReport> ReadSmartAsync(DoctorDisk disk, CancellationToken cancellationToken = default) => Task.FromResult(Record(disk) && disk.Media == DiskMediaKind.Hdd
            ? new SmartReport(DiskVerdict.Caution,
            [
                new SmartAttributeModel(0x05, 100, 100, 36, 0, SmartStatus.Ok),
                new SmartAttributeModel(0x09, 87, 87, 0, 23_874, SmartStatus.Info),
                new SmartAttributeModel(0xC2, 113, 98, 0, 37, SmartStatus.Info),
                new SmartAttributeModel(0xC5, 100, 100, 0, 8, SmartStatus.Warning),
                new SmartAttributeModel(0xC7, 200, 200, 0, 0, SmartStatus.Ok),
            ], null, 37, 23_874, null, [new LocalizedMessage("Disk.Finding.Pending", 8L)])
            : new SmartReport(DiskVerdict.Good, [], new NvmeHealth(0, 41, 100, 10, 4, 18e12m, 11e12m, 512, 2_668, 53, 0, 0), 41, 2_668, 4, [new LocalizedMessage("Disk.Finding.AllGood")]));

        private bool Record(DoctorDisk disk)
        {
            SmartReads.Add(disk.Number);
            return true;
        }

        public Task<int?> ReadTemperatureAsync(DoctorDisk disk, CancellationToken cancellationToken = default) => Task.FromResult<int?>(disk.Media == DiskMediaKind.Hdd ? 37 : 41);

        public Task<bool?> IsVolumeDirtyAsync(DoctorVolume volume, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(false);

        public async Task<SurfaceScanResult> ScanSurfaceAsync(DoctorDisk disk, SurfaceScanOptions options, IProgress<SurfaceScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var blocks = Demo(disk, options.BlockCount).ToArray();
            for (var i = 0; i < blocks.Length; i++)
            {
                if (i == blocks.Length / 2 && Gates.TryGetValue(disk.Number, out var gate))
                    await gate.Task.WaitAsync(cancellationToken);
                progress?.Report(new SurfaceScanProgress(blocks[i], (i + 1) * 4L << 20, 150 + i % 40, TimeSpan.FromSeconds(i / 10.0), TimeSpan.FromSeconds((blocks.Length - i) / 10.0), i + 1, blocks.Length));
            }

            return new SurfaceScanResult(blocks, blocks.Length * 4L << 20, TimeSpan.FromSeconds(blocks.Length / 10.0), false);
        }

        /// <summary>Mostly healthy, a slow region and a few bad cells.</summary>
        internal static IEnumerable<SectorBlockModel> Demo(DoctorDisk disk, int count)
        {
            var length = disk.SizeBytes / count / 4096 * 4096;
            for (var i = 0; i < count; i++)
            {
                var (state, latency) = i switch
                {
                    1337 or 1338 or 1702 => (SectorState.Bad, 1800.0),
                    >= 1500 and < 1530 => (SectorState.Slow, 85.0),
                    1531 or 1700 => (SectorState.Degraded, 240.0),
                    _ => (SectorState.Optimal, 7.0 + i % 9),
                };
                var first = i * length / disk.SectorSize;
                yield return new SectorBlockModel(i, first, length / disk.SectorSize, i * length, length, state, latency, 160 - i % 30,
                    state == SectorState.Bad ? [first + 4093] : null);
            }
        }

        public Task<SectorFileInfo> FindFileAsync(DoctorDisk disk, long byteOffset, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SectorFileInfo(disk.Volumes[0], 123_456, Path.Combine(disk.Volumes[0].Root, "Photos", "2019", "IMG_0412.JPG")));

        public Task<SalvageResult> SalvageFileAsync(string path, string destinationFolder, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SalvageResult(Path.Combine(destinationFolder, "IMG_0412 (recovered).JPG"), 4_000_000, 4096, 1));

        public Task<VolumeCheckResult> CheckVolumeAsync(DoctorVolume volume, DiskMediaKind media, VolumeCheckMode mode, IProgress<string>? output = null, CancellationToken cancellationToken = default)
        {
            Checks.Add((volume, mode));
            if (mode == VolumeCheckMode.RepairBadSectors && media != DiskMediaKind.Hdd)
                return Task.FromResult(new VolumeCheckResult(-1, false, new LocalizedMessage("Disk.Check.RepairLocked")));
            if (mode == VolumeCheckMode.RepairBadSectors && volume.IsSystem)
            {
                Scheduled.Add(volume.Letter);
                return Task.FromResult(new VolumeCheckResult(0, true, new LocalizedMessage("Disk.Check.Scheduled", volume.Letter)));
            }

            output?.Report("Stage 1: Examining basic file system structure ...");
            output?.Report("Progress: 10 of 100 done; Stage: 10%; Total: 5%");
            output?.Report("Progress: 100 of 100 done; Stage: 100%; Total: 100%");
            output?.Report("Windows has scanned the file system and found no problems.");
            return Task.FromResult(new VolumeCheckResult(0, false, new LocalizedMessage("Disk.Check.Clean")));
        }

        public List<(DoctorVolume Volume, long Bytes)> Benchmarks { get; } = [];

        public Task<BenchmarkResult> BenchmarkAsync(DoctorVolume volume, BenchmarkOptions options, IProgress<BenchmarkProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Benchmarks.Add((volume, options.FileBytes));
            foreach (var stage in Enum.GetValues<BenchmarkStage>())
                progress?.Report(new BenchmarkProgress(stage, 1));
            return Task.FromResult(volume.Letter == "C:"
                ? new BenchmarkResult(volume.Letter, options.FileBytes, 3412.6, 2874.3, 68.4, 152.9, 17_510, 39_142)
                : new BenchmarkResult(volume.Letter, options.FileBytes, 182.4, 176.9, 0.9, 1.6, 230, 410));
        }

        public Task<bool> CancelScheduledCheckAsync(DoctorVolume volume, CancellationToken cancellationToken = default) => Task.FromResult(Scheduled.Remove(volume.Letter));

        public bool IsCheckScheduled(DoctorVolume volume) => Scheduled.Contains(volume.Letter);
    }

    private static async Task<(ShellFixture App, DiskDoctorViewModel Page, FakeDoctor Doctor)> OpenAsync(string language = "tr-TR")
    {
        var doctor = new FakeDoctor();
        var app = await ShellFixture.StartAsync(language, configure: s => s.AddSingleton<IDiskDoctorService>(doctor));
        app.Window.Width = 1400;
        app.Window.Height = 950;
        app.Shell.Navigate("DiskDoctor");
        var page = Assert.IsType<DiskDoctorViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => page.Smart is not null && page.IsIdle);
        return (app, page, doctor);
    }

    [AvaloniaFact]
    public async Task Quick_check_shows_the_nvme_health_and_locks_repair_on_flash()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        Assert.Equal(Nvme, page.SelectedDisk!.Disk);
        Assert.True(page.IsGood);
        Assert.False(page.HasSmartTable);
        Assert.Contains(page.HealthValues, v => v.Label == app.Localization["Disk.Value.UnsafeShutdowns"] && v.Value == "53");
        Assert.False(page.CanRepair);
        Assert.False(page.RepairCommand.CanExecute(null));
        Assert.NotNull(page.RepairLockedText);
        app.Capture("disk-doctor-health-nvme-tr");

        page.SelectedDisk = page.Disks.Single(d => d.Disk == Hdd);
        await ShellTests.WaitUntilAsync(app, () => page.Smart?.Verdict == DiskVerdict.Caution && page.IsIdle);
        Assert.Equal(5, page.SmartRows.Count);
        Assert.Equal(app.Localization["Disk.Smart.C5.Name"], page.SmartRows.Single(r => r.Attribute.Id == 0xC5).Name);
        Assert.True(page.SmartRows.Single(r => r.Attribute.Id == 0xC5).IsWarning);
        Assert.True(page.CanRepair);
        Assert.Empty(doctor.Checks);
    }

    [AvaloniaFact]
    public async Task Speed_test_shows_read_and_write_speed_on_the_health_tab_and_in_the_report()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        Assert.False(page.HasBenchmark);
        page.SelectedBenchmarkSize = 256L << 20;
        await page.BenchmarkCommand.ExecuteAsync(null);

        Assert.Equal((SystemVolume, 256L << 20), Assert.Single(doctor.Benchmarks));
        Assert.True(page.HasBenchmark);
        Assert.Equal(app.Localization.Format("Disk.Speed", 3412.6), page.SequentialReadText);
        Assert.Equal(app.Localization.Format("Disk.Speed", 2874.3), page.SequentialWriteText);
        Assert.Equal(app.Localization.Format("Disk.Benchmark.Random", 68.4, 17_510.0), page.RandomReadText);
        Assert.False(page.IsBenchmarking);
        app.Capture("disk-doctor-speed-tr");

        var report = new DiskReport(Nvme, page.Smart, [], null, DateTimeOffset.Now, page.Benchmark);
        using var json = new MemoryStream();
        DiskReportWriter.WriteJson(json, report);
        using var document = JsonDocument.Parse(json.ToArray());
        Assert.Equal(2874.3, document.RootElement.GetProperty("speedTest").GetProperty("sequentialWriteMBps").GetDouble());
    }

    [AvaloniaFact]
    public async Task Surface_scan_fills_the_map_and_a_bad_cell_leads_to_its_file()
    {
        var (app, page, _) = await OpenAsync();
        await using var _app = app;

        await page.ScanCommand.ExecuteAsync(null);

        Assert.Equal(2000, page.Blocks!.Count);
        Assert.NotNull(page.ScanSummaryText);
        Assert.Equal(app.Localization.Format("Disk.ScanBadFlash", 3), page.StatusText);
        page.SelectedBlockIndex = 1337;
        Assert.Equal(SectorState.Bad, page.SelectedBlock!.State);
        Assert.NotNull(page.BlockBadLbasText);
        await page.FindFileCommand.ExecuteAsync(null);
        Assert.EndsWith("IMG_0412.JPG", page.BlockFileText, StringComparison.Ordinal);
        Assert.True(page.SalvageCommand.CanExecute(null));

        app.Shell.Navigate("DiskDoctor");
        var tabs = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(app.Window).OfType<Avalonia.Controls.TabControl>().First();
        tabs.SelectedIndex = 1;
        app.Capture("disk-doctor-surface-tr");
    }

    [AvaloniaFact]
    public async Task Online_scan_streams_chkdsk_and_a_system_volume_repair_is_scheduled_with_a_restart_prompt()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        await page.OnlineScanCommand.ExecuteAsync(null);
        Assert.Equal((SystemVolume, VolumeCheckMode.OnlineScan), Assert.Single(doctor.Checks));
        await ShellTests.WaitUntilAsync(app, () => page.CheckLog.Count == 3); // output lines arrive through the UI dispatcher
        Assert.Equal(100, page.CheckPercent);
        Assert.Equal(3, page.CheckLog.Count); // the progress line is redrawn in place
        Assert.Equal(app.Localization["Disk.Check.Clean"], page.CheckStatusText);

        // A hard disk's system-like volume: the fake schedules it like Windows would for a volume in use.
        var hddSystem = Hdd with { Volumes = [DataVolume with { IsSystem = true }] };
        page.Disks.Add(new DiskItemViewModel(hddSystem, app.Localization));
        page.SelectedDisk = page.Disks[^1];
        await ShellTests.WaitUntilAsync(app, () => page.IsIdle && page.Smart is not null);
        await page.RepairCommand.ExecuteAsync(null);

        Assert.True(page.IsRepairScheduled);
        Assert.Contains(RestartReason.DiskCheck, app.Shell.Restart.Reasons);
        await page.CancelScheduledCommand.ExecuteAsync(null);
        Assert.False(page.IsRepairScheduled);
    }

    [AvaloniaFact]
    public async Task Problem_areas_are_listed_on_the_scan_tab_with_salvage_and_repair_right_there()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        // A hard disk whose data volume covers the whole disk.
        var hdd = Hdd with { Volumes = [DataVolume with { Length = 1999L << 30 }] };
        page.Disks.Add(new DiskItemViewModel(hdd, app.Localization));
        page.SelectedDisk = page.Disks[^1];
        await ShellTests.WaitUntilAsync(app, () => page.IsIdle && page.Smart is not null);
        await page.ScanCommand.ExecuteAsync(null);

        // Worst first: 3 bad, 2 degraded, then the slow region.
        Assert.Equal(35, page.ProblemCells.Count);
        Assert.Equal([SectorState.Bad, SectorState.Bad, SectorState.Bad, SectorState.Degraded, SectorState.Degraded], page.ProblemCells.Take(5).Select(c => c.Block.State));
        Assert.Equal(app.Localization.Format("Disk.Problems.Summary", 3, 2, 30), page.ProblemSummaryText);
        Assert.True(page.RepairProblemsCommand.CanExecute(null));

        // Salvage straight from a row: the file is found and copied to the chosen folder.
        app.Dialogs.FolderToPick = Path.Combine(Path.GetTempPath(), "ZeloraTune.App.Tests", "salvage");
        await page.SalvageCellCommand.ExecuteAsync(page.ProblemCells[0]);
        Assert.EndsWith("IMG_0412.JPG", page.ProblemCells[0].FileText, StringComparison.Ordinal);
        Assert.StartsWith(app.Localization.Format("Disk.Salvage.Partial", "x", "y", "z")[..12], page.StatusText, StringComparison.Ordinal);

        // Repair from the same screen: the bad and degraded areas become "repaired" on the map.
        await page.RepairProblemsCommand.ExecuteAsync(null);
        Assert.Equal((hdd.Volumes[0], VolumeCheckMode.RepairBadSectors), doctor.Checks[^1]);
        Assert.Equal(0, page.Blocks!.Count(b => b.State is SectorState.Bad or SectorState.Degraded));
        Assert.Equal(5, page.Blocks!.Count(b => b.State == SectorState.Repaired));
        Assert.All(page.ProblemCells, c => Assert.Equal(SectorState.Slow, c.Block.State));
        Assert.Equal(app.Localization.Format("Disk.Problems.Repaired", "D:"), page.StatusText);

        var tabs = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(app.Window).OfType<Avalonia.Controls.TabControl>().First();
        tabs.SelectedIndex = 1;
        app.Capture("disk-doctor-problems-tr");
    }

    [AvaloniaFact]
    public async Task Repair_from_the_scan_tab_stays_locked_on_flash()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        await page.ScanCommand.ExecuteAsync(null);
        Assert.True(page.HasProblems);
        Assert.False(page.RepairProblemsCommand.CanExecute(null));
        page.SelectedBlockIndex = 1337;
        Assert.False(page.RepairBlockCommand.CanExecute(null));
        Assert.Empty(doctor.Checks);
    }

    [AvaloniaFact]
    public async Task Switching_disks_keeps_each_disk_s_scan_and_health_data()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;

        page.SelectedDisk = page.Disks.Single(d => d.Disk == Hdd);
        await ShellTests.WaitUntilAsync(app, () => page.Smart?.Verdict == DiskVerdict.Caution && page.IsIdle);
        await page.ScanCommand.ExecuteAsync(null);
        page.SelectedBlockIndex = 1337;
        var summary = page.ScanSummaryText;
        Assert.Equal(35, page.ProblemCells.Count);

        page.SelectedDisk = page.Disks.Single(d => d.Disk == Nvme);
        Assert.Null(page.Blocks);           // the NVMe disk has not been scanned
        Assert.True(page.IsGood);           // its own health data, kept from the first visit

        page.SelectedDisk = page.Disks.Single(d => d.Disk == Hdd);
        Assert.Equal(2000, page.Blocks!.Count);
        Assert.Equal(summary, page.ScanSummaryText);
        Assert.Equal(35, page.ProblemCells.Count);
        Assert.Equal(1337, page.SelectedBlockIndex);
        Assert.True(page.IsCaution);
        Assert.Equal(5, page.SmartRows.Count);
        Assert.Equal(1, doctor.SmartReads.Count(n => n == Hdd.Number)); // not read again
        Assert.Equal(app.Localization["Disk.Item.Scanned"], page.SelectedDisk!.ScanState);
    }

    [AvaloniaFact]
    public async Task A_scan_goes_on_in_the_background_while_another_disk_is_scanned()
    {
        var (app, page, doctor) = await OpenAsync();
        await using var _app = app;
        var gate = new TaskCompletionSource();
        doctor.Gates[Nvme.Number] = gate;

        var first = page.ScanCommand.ExecuteAsync(null); // NVMe: stops half-way
        await ShellTests.WaitUntilAsync(app, () => page.SelectedDisk!.ScanState?.Contains("50", StringComparison.Ordinal) == true);
        Assert.True(page.IsScanning);
        Assert.True(page.CanChangeDisk);

        // Another disk while the first scan runs: it can be scanned right away.
        page.SelectedDisk = page.Disks.Single(d => d.Disk == Hdd);
        Assert.False(page.IsScanning);
        Assert.True(page.ScanCommand.CanExecute(null));
        await page.ScanCommand.ExecuteAsync(null);
        Assert.Equal(2000, page.Blocks!.Count(b => b is not null));

        // The first scan finishes in the background and keeps its own results.
        gate.SetResult();
        await first;
        Assert.Equal(35, page.ProblemCells.Count); // still the hard disk's list on screen
        page.SelectedDisk = page.Disks.Single(d => d.Disk == Nvme);
        Assert.Equal(2000, page.Blocks!.Count(b => b is not null));
        Assert.Equal(app.Localization.Format("Disk.ScanBadFlash", 3), page.StatusText);
        Assert.False(page.IsScanning);
    }

    /// <summary>During a real scan the map is drawn while most cells are still empty (it once crashed the app).</summary>
    [AvaloniaFact]
    public async Task The_map_draws_a_partly_scanned_disk()
    {
        await using var app = await ShellFixture.StartAsync();
        var cells = new SectorBlockModel?[2000];
        foreach (var block in FakeDoctor.Demo(Hdd, 2000).Take(700))
            cells[block.Index] = block;
        var map = new ZeloraTune.App.Controls.SectorMap { Blocks = cells!, Width = 1000 };
        var window = new Avalonia.Controls.Window { Content = map, Width = 1000, Height = 600 };
        window.Show();
        ShellFixture.Pump();

        Assert.NotNull(window.CaptureRenderedFrame());
        map.SelectedIndex = 1500; // an empty cell
        ShellFixture.Pump();
        Assert.NotNull(window.CaptureRenderedFrame());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Reports_are_written_as_json_html_and_pdf()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var blocks = FakeDoctor.Demo(Hdd, 2000).ToArray();
        var smart = await new FakeDoctor().ReadSmartAsync(Hdd);
        var report = new DiskReport(Hdd, smart, ["8 okunamayan sektör"], new SurfaceScanResult(blocks, 1L << 30, TimeSpan.FromMinutes(3), false), DateTimeOffset.Now);

        using var json = new MemoryStream();
        DiskReportWriter.WriteJson(json, report);
        using var document = JsonDocument.Parse(json.ToArray());
        Assert.Equal("Hdd", document.RootElement.GetProperty("disk").GetProperty("media").GetString());
        Assert.Equal(5, document.RootElement.GetProperty("health").GetProperty("smart").GetArrayLength());
        Assert.Equal(2000, document.RootElement.GetProperty("surfaceScan").GetProperty("blocks").GetArrayLength());
        Assert.Equal(3, document.RootElement.GetProperty("surfaceScan").GetProperty("blocks").EnumerateArray().Count(b => b.TryGetProperty("badLbas", out _)));

        using var html = new MemoryStream();
        DiskReportWriter.WriteHtml(html, report, app.Localization);
        var text = Encoding.UTF8.GetString(html.ToArray());
        Assert.Contains(app.Localization["Disk.Report.Title"], text, StringComparison.Ordinal);
        Assert.Contains("#EF4444", text, StringComparison.Ordinal);
        Assert.Contains(app.Localization["Disk.Smart.C5.Name"], text, StringComparison.Ordinal);

        using var pdf = new MemoryStream();
        DiskReportWriter.WritePdf(pdf, report, app.Localization);
        Assert.True(pdf.Length > 2000);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf.ToArray(), 0, 4));
    }
}
