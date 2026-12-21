// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.ViewModels.DiskDoctor;

/// <summary>
/// Disk Doctor page. Three modes: a quick health check (S.M.A.R.T. / NVMe log, dirty bits), a read-only surface scan
/// drawn live on the sector map, and — on hard disks only — the file system's bad sector repair. Clicking a map cell
/// shows its LBA range and the file stored there, which can be salvaged before a repair.
/// </summary>
public sealed partial class DiskDoctorViewModel : LocalizedViewModelBase, IActivatable
{
    private const int SpeedHistory = 120;
    private const int LogLimit = 400;
    private const int ProblemLimit = 500;
    private static readonly TimeSpan MapRefresh = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan TemperaturePoll = TimeSpan.FromSeconds(15);

    private readonly IDiskDoctorService _doctor;
    private readonly IDialogService _dialogs;
    private readonly RestartBannerViewModel _restart;

    /// <summary>Everything found for each disk, by disk number: switching disks never forgets a scan.</summary>
    private readonly Dictionary<int, DiskSession> _sessions = [];
    private readonly List<LocalizedMessage> _findings = [];
    private DiskSession? _current;
    private LocalizedMessage? _status;
    private LocalizedMessage? _checkStatus;
    private SurfaceScanResult? _lastScan;
    private bool _loaded;

    public DiskDoctorViewModel(IDiskDoctorService doctor, IDialogService dialogs, RestartBannerViewModel restart, ILocalizationService localization)
        : base(localization)
    {
        _doctor = doctor;
        _dialogs = dialogs;
        _restart = restart;
    }

    public ObservableCollection<DiskItemViewModel> Disks { get; } = [];

    public ObservableCollection<SmartRowViewModel> SmartRows { get; } = [];

    public ObservableCollection<string> Findings { get; } = [];

    public ObservableCollection<HealthValueViewModel> HealthValues { get; } = [];

    public ObservableCollection<string> CheckLog { get; } = [];

    /// <summary>Bad, degraded and slow cells of the last scan (worst first), each with its own salvage button.</summary>
    public ObservableCollection<ProblemCellViewModel> ProblemCells { get; } = [];

    public bool HasProblems => ProblemCells.Count > 0;

    public bool NoProblems => _lastScan is not null && ProblemCells.Count == 0;

    public string? ProblemSummaryText => _lastScan is null ? null : Localization.Format(
        "Disk.Problems.Summary",
        ProblemCells.Count(c => c.Block.State == SectorState.Bad),
        ProblemCells.Count(c => c.Block.State == SectorState.Degraded),
        ProblemCells.Count(c => c.Block.State == SectorState.Slow));

    /// <summary>The last line chkdsk wrote, shown under the repair button on the scan tab.</summary>
    public string? LastCheckLine => CheckLog.Count > 0 ? CheckLog[^1] : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Volumes), nameof(CanRepair), nameof(RepairLockedText), nameof(HasDisk))]
    [NotifyCanExecuteChangedFor(nameof(QuickCheckCommand), nameof(ScanCommand))]
    public partial DiskItemViewModel? SelectedDisk { get; set; }

    public IReadOnlyList<DoctorVolume> Volumes => SelectedDisk?.Disk.Volumes ?? [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRepairScheduled))]
    [NotifyCanExecuteChangedFor(nameof(OnlineScanCommand), nameof(RepairCommand), nameof(CancelScheduledCommand), nameof(BenchmarkCommand))]
    public partial DoctorVolume? SelectedVolume { get; set; }

    public bool HasDisk => SelectedDisk is not null;

    /// <summary>Write-based repair only on rotational disks (flash would only wear).</summary>
    public bool CanRepair => SelectedDisk?.Disk.CanRepair == true;

    public string? RepairLockedText => SelectedDisk is { Disk.CanRepair: false } disk
        ? Localization.Format("Disk.RepairLocked", T($"Disk.Media.{disk.Disk.Media}"))
        : null;

    // ---------- health ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerdictText), nameof(IsGood), nameof(IsCaution), nameof(IsBad), nameof(HasSmart), nameof(HasSmartTable))]
    public partial SmartReport? Smart { get; private set; }

    public bool HasSmart => Smart is not null;

    public bool HasSmartTable => SmartRows.Count > 0;

    public string VerdictText => Smart is null ? T("Disk.NotChecked") : T($"Disk.Verdict.{Smart.Verdict}");

    public bool IsGood => Smart?.Verdict == DiskVerdict.Good;

    public bool IsCaution => Smart?.Verdict == DiskVerdict.Caution;

    public bool IsBad => Smart?.Verdict == DiskVerdict.Bad;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TemperatureText), nameof(IsHot))]
    public partial int? Temperature { get; private set; }

    public string TemperatureText => Temperature is { } t ? Localization.Format("Disk.Temperature", t) : "—";

    public bool IsHot => Temperature is { } t && SelectedDisk is { } disk && t > (disk.Disk.Media == DiskMediaKind.Hdd ? 55 : 70);

    // ---------- surface scan ----------

    [ObservableProperty]
    public partial bool FullScan { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<SectorBlockModel>? Blocks { get; private set; }

    [ObservableProperty]
    public partial int MapVersion { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedBlock), nameof(HasSelectedBlock), nameof(BlockRangeText), nameof(BlockOffsetText), nameof(BlockLatencyText), nameof(BlockStateText), nameof(BlockBadLbasText))]
    [NotifyCanExecuteChangedFor(nameof(FindFileCommand))]
    public partial int SelectedBlockIndex { get; set; } = -1;

    public SectorBlockModel? SelectedBlock => Blocks is { } blocks && SelectedBlockIndex >= 0 && SelectedBlockIndex < blocks.Count ? blocks[SelectedBlockIndex] : null;

    public bool HasSelectedBlock => SelectedBlock is not null;

    public string? BlockRangeText => SelectedBlock is { } b ? Localization.Format("Disk.Block.Range", b.FirstLba, b.LastLba, b.LbaCount) : null;

    public string? BlockOffsetText => SelectedBlock is { } b ? Localization.Format("Disk.Block.Offset", b.ByteOffset, Localization.FormatBytes(b.Length)) : null;

    public string? BlockLatencyText => SelectedBlock is { LatencyMs: { } ms } b
        ? Localization.Format("Disk.Block.Latency", ms, b.SpeedMBps ?? 0)
        : SelectedBlock is not null ? T("Disk.Block.NotRead") : null;

    public string? BlockStateText => SelectedBlock is { } b ? T($"Disk.State.{b.State}") : null;

    public string? BlockBadLbasText => SelectedBlock is { BadLbas.Count: > 0 } b
        ? Localization.Format("Disk.Block.BadLbas", string.Join(", ", b.BadLbas!.Select(l => l.ToString("N0", Localization.CurrentCulture))))
        : null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SalvageCommand))]
    public partial SectorFileInfo? BlockFile { get; private set; }

    [ObservableProperty]
    public partial string? BlockFileText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(QuickCheckCommand), nameof(OnlineScanCommand), nameof(RepairCommand), nameof(RefreshCommand))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<double>? SpeedSeries { get; private set; }

    [ObservableProperty]
    public partial string? SpeedText { get; private set; }

    [ObservableProperty]
    public partial string? LbaText { get; private set; }

    [ObservableProperty]
    public partial string? ElapsedText { get; private set; }

    [ObservableProperty]
    public partial string? EtaText { get; private set; }

    [ObservableProperty]
    public partial double ScanPercent { get; private set; }

    [ObservableProperty]
    public partial string? ScanSummaryText { get; private set; }

    // ---------- speed test ----------

    /// <summary>Test file sizes: larger files measure sustained speed past the drive's cache.</summary>
    public IReadOnlyList<long> BenchmarkSizes { get; } = [256L << 20, 1L << 30, 4L << 30];

    [ObservableProperty]
    public partial long SelectedBenchmarkSize { get; set; } = 1L << 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(QuickCheckCommand), nameof(ScanCommand), nameof(OnlineScanCommand), nameof(RepairCommand), nameof(RefreshCommand), nameof(BenchmarkCommand))]
    public partial bool IsBenchmarking { get; private set; }

    [ObservableProperty]
    public partial double BenchmarkPercent { get; private set; }

    [ObservableProperty]
    public partial string? BenchmarkStageText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBenchmark), nameof(SequentialReadText), nameof(SequentialWriteText), nameof(RandomReadText), nameof(RandomWriteText), nameof(BenchmarkInfoText))]
    public partial BenchmarkResult? Benchmark { get; private set; }

    public bool HasBenchmark => Benchmark is not null;

    public string? SequentialReadText => Benchmark is { } b ? Localization.Format("Disk.Speed", b.SequentialReadMBps) : null;

    public string? SequentialWriteText => Benchmark is { } b ? Localization.Format("Disk.Speed", b.SequentialWriteMBps) : null;

    public string? RandomReadText => Benchmark is { } b ? Localization.Format("Disk.Benchmark.Random", b.RandomReadMBps, b.RandomReadIops) : null;

    public string? RandomWriteText => Benchmark is { } b ? Localization.Format("Disk.Benchmark.Random", b.RandomWriteMBps, b.RandomWriteIops) : null;

    public string? BenchmarkInfoText => Benchmark is { } b ? Localization.Format("Disk.Benchmark.Info", b.Volume, Localization.FormatBytes(b.FileBytes)) : null;

    [ObservableProperty]
    public partial string? BenchmarkStatusText { get; private set; }

    private bool CanBenchmark() => SelectedVolume is not null && IsIdle;

    /// <summary>Read and write speed with a temporary file on the selected volume (deleted afterwards).</summary>
    [RelayCommand(CanExecute = nameof(CanBenchmark), IncludeCancelCommand = true)]
    private async Task BenchmarkAsync(CancellationToken cancellationToken)
    {
        if (SelectedVolume is not { } volume || SelectedDisk is not { } item)
            return;
        var session = SessionOf(item);
        IsBenchmarking = true;
        BenchmarkStatusText = null;
        BenchmarkPercent = 0;
        var progress = new Progress<BenchmarkProgress>(p =>
        {
            BenchmarkPercent = ((int)p.Stage + p.Fraction) * 25;
            BenchmarkStageText = T($"Disk.Benchmark.Stage.{p.Stage}");
        });
        try
        {
            Benchmark = session.Benchmark = await _doctor.BenchmarkAsync(volume, new BenchmarkOptions(SelectedBenchmarkSize), progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            BenchmarkStatusText = T("Messages.OperationCancelled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BenchmarkStatusText = Localization.Format("Disk.Benchmark.Failed", volume.Letter, ex.Message);
        }
        finally
        {
            IsBenchmarking = false;
            BenchmarkStageText = null;
        }
    }

    // ---------- volume check ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(QuickCheckCommand), nameof(ScanCommand), nameof(OnlineScanCommand), nameof(RepairCommand), nameof(RefreshCommand))]
    public partial bool IsChecking { get; private set; }

    [ObservableProperty]
    public partial double? CheckPercent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(QuickCheckCommand), nameof(ScanCommand), nameof(OnlineScanCommand), nameof(RepairCommand), nameof(RefreshCommand))]
    public partial bool IsWorking { get; private set; }

    public bool IsBusy => IsScanning || IsChecking || IsWorking || IsBenchmarking;

    public bool IsIdle => !IsBusy;

    public bool IsRepairScheduled => SelectedVolume is { } volume && _doctor.IsCheckScheduled(volume);

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public string? CheckStatusText => _checkStatus is null ? null : Localization.Render(_checkStatus);

    public void Activate()
    {
        if (!_loaded)
            _ = RefreshAsync();
    }

    public void Deactivate()
    {
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task RefreshAsync()
    {
        var previous = SelectedDisk?.Disk.Number;
        IsWorking = true;
        try
        {
            var disks = await _doctor.GetDisksAsync();
            Disks.Clear();
            foreach (var disk in disks)
                Disks.Add(new DiskItemViewModel(disk, Localization));
            _loaded = true;
        }
        finally
        {
            IsWorking = false;
        }

        // Selected once idle, so the selection starts the quick check.
        SelectedDisk = Disks.FirstOrDefault(d => d.Disk.Number == previous) ?? Disks.FirstOrDefault();
    }

    /// <summary>The disk list stays usable during a surface scan (scans go on in the background); only work that cannot be interrupted locks it.</summary>
    public bool CanChangeDisk => !IsChecking && !IsWorking && !IsBenchmarking;

    partial void OnSelectedDiskChanged(DiskItemViewModel? oldValue, DiskItemViewModel? newValue)
    {
        if (oldValue is not null && _current is { } previous)
            Save(previous);
        Load(newValue);
    }

    private DiskSession SessionOf(DiskItemViewModel item)
    {
        if (!_sessions.TryGetValue(item.Disk.Number, out var session))
            _sessions[item.Disk.Number] = session = new DiskSession();
        session.Item = item; // a refresh creates new items for the same disks
        return session;
    }

    /// <summary>Keeps what is on screen for the disk being left (scan data is already in its session).</summary>
    private void Save(DiskSession session)
    {
        session.Smart = Smart;
        session.Findings = [.. _findings];
        session.Temperature = Temperature;
        session.Benchmark = Benchmark;
        session.BenchmarkStatus = BenchmarkStatusText;
        session.Status = _status;
        session.SelectedBlockIndex = SelectedBlockIndex;
    }

    /// <summary>Shows a disk: its own scan, health data and results, or a fresh page (and a quick check) the first time.</summary>
    private void Load(DiskItemViewModel? item)
    {
        _current = item is null ? null : SessionOf(item);
        var session = _current ?? new DiskSession();

        Smart = session.Smart;
        _findings.Clear();
        _findings.AddRange(session.Findings);
        SmartRows.Clear();
        Findings.Clear();
        HealthValues.Clear();
        if (session.Smart is { } report)
        {
            foreach (var attribute in report.Attributes)
                SmartRows.Add(new SmartRowViewModel(attribute, Localization));
            RenderFindings();
            FillHealthValues(report);
        }

        Temperature = session.Temperature;
        Benchmark = session.Benchmark;
        BenchmarkStatusText = session.BenchmarkStatus;
        ShowScan(session);
        SelectedBlockIndex = session.SelectedBlockIndex;
        IsScanning = session.IsScanning;

        // The volume list must change before the selection, or the combo box drops a selection it cannot find yet.
        OnPropertyChanged(nameof(Volumes));
        SelectedVolume = item is { Disk.Volumes.Count: > 0 } disk ? disk.Disk.Volumes[0] : null;
        SetStatus(session.Status);
        OnPropertyChanged(nameof(HasSmartTable));
        ScanCommand.NotifyCanExecuteChanged();
        if (item is not null && session.Smart is null && QuickCheckCommand.CanExecute(null))
            _ = QuickCheckCommand.ExecuteAsync(null);
    }

    /// <summary>Puts a session's scan (finished, running or none) on screen.</summary>
    private void ShowScan(DiskSession session)
    {
        _lastScan = session.LastScan;
        Blocks = session.Blocks;
        SpeedSeries = session.Speeds.Count > 0 ? [.. session.Speeds] : null;
        SpeedText = session.SpeedText;
        LbaText = session.LbaText;
        ElapsedText = session.ElapsedText;
        EtaText = session.EtaText;
        ScanPercent = session.ScanPercent;
        ScanSummaryText = session.LastScan is { } scan ? Summary(scan) : null;
        MapVersion++;
        FillProblems();
    }

    private void RenderFindings()
    {
        Findings.Clear();
        foreach (var finding in _findings)
            Findings.Add(Localization.Render(finding));
    }

    private bool CanQuickCheck() => SelectedDisk is not null && IsIdle;

    /// <summary>Mode 1: what the drive says about itself, plus the dirty bit of its volumes.</summary>
    [RelayCommand(CanExecute = nameof(CanQuickCheck))]
    private async Task QuickCheckAsync()
    {
        if (SelectedDisk is not { } item)
            return;
        var session = SessionOf(item);
        IsWorking = true;
        try
        {
            var report = await _doctor.ReadSmartAsync(item.Disk);
            List<LocalizedMessage> findings = [.. report.Findings];
            foreach (var volume in item.Disk.Volumes)
            {
                if (await _doctor.IsVolumeDirtyAsync(volume) == true)
                    findings.Add(new LocalizedMessage("Disk.Finding.Dirty", volume.Letter));
                if (_doctor.IsCheckScheduled(volume))
                    findings.Add(new LocalizedMessage("Disk.Finding.CheckScheduled", volume.Letter));
            }

            session.Smart = report;
            session.Findings = findings;
            session.Temperature ??= report.TemperatureC;
            if (_current != session)
                return;

            SmartRows.Clear();
            foreach (var attribute in report.Attributes)
                SmartRows.Add(new SmartRowViewModel(attribute, Localization));
            _findings.Clear();
            _findings.AddRange(findings);
            RenderFindings();
            Temperature = report.TemperatureC;
            Smart = report;
            FillHealthValues(report);
            OnPropertyChanged(nameof(HasSmartTable));
        }
        finally
        {
            IsWorking = false;
        }
    }

    private void FillHealthValues(SmartReport report)
    {
        HealthValues.Clear();
        void Add(string key, string value) => HealthValues.Add(new HealthValueViewModel(T(key), value));
        if (report.PowerOnHours is { } hours)
            Add("Disk.Value.PowerOn", Localization.Format("Disk.Value.Hours", hours));
        if (report.WearPercent is { } wear)
            Add("Disk.Value.Wear", Localization.Format("Disk.Value.Percent", wear));
        if (report.Nvme is { } nvme)
        {
            Add("Disk.Value.Written", Localization.FormatBytes((long)Math.Min(long.MaxValue, nvme.BytesWritten)));
            Add("Disk.Value.Read", Localization.FormatBytes((long)Math.Min(long.MaxValue, nvme.BytesRead)));
            Add("Disk.Value.Spare", Localization.Format("Disk.Value.SpareOf", nvme.AvailableSpare, nvme.AvailableSpareThreshold));
            Add("Disk.Value.UnsafeShutdowns", nvme.UnsafeShutdowns.ToString("N0", Localization.CurrentCulture));
            Add("Disk.Value.MediaErrors", nvme.MediaErrors.ToString("N0", Localization.CurrentCulture));
            Add("Disk.Value.PowerCycles", nvme.PowerCycles.ToString("N0", Localization.CurrentCulture));
        }
    }

    private bool CanScan() => SelectedDisk is not null && _current is not { IsScanning: true } && !IsChecking && !IsWorking && !IsBenchmarking;

    /// <summary>
    /// Mode 2: the read-only surface scan, drawn live on the map. It belongs to its disk: the user can switch to another
    /// disk (and scan it too) while it runs, and come back to it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanScan), AllowConcurrentExecutions = true)]
    private async Task ScanAsync()
    {
        if (SelectedDisk is not { } item)
            return;
        var session = SessionOf(item);
        using var cts = new CancellationTokenSource();
        var options = new SurfaceScanOptions(Mode: FullScan ? SurfaceScanMode.Full : SurfaceScanMode.Sampled);
        var lastLba = item.Disk.SectorCount;
        var mapClock = Stopwatch.StartNew();

        session.Start(cts);
        session.Status = null;
        if (_current == session)
        {
            SelectedBlockIndex = -1;
            BlockFile = null;
            BlockFileText = null;
            SetStatus(null);
            ShowScan(session);
            IsScanning = true;
            ScanCommand.NotifyCanExecuteChanged();
        }

        RefreshScanState(session);
        using var polling = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var temperatures = PollTemperatureAsync(session, polling.Token);
        var flushPending = false;
        var progress = new Progress<SurfaceScanProgress>(p =>
        {
            session.Record(p, Localization.Format("Disk.Speed", p.SpeedMBps), Localization.Format("Disk.Lba", p.Block.LastLba + 1, lastLba),
                Format(p.Elapsed), p.Remaining is { } eta ? Format(eta) : "—", SpeedHistory);
            if (mapClock.Elapsed >= MapRefresh || p.BlocksDone == p.BlockCount)
            {
                mapClock.Restart();
                ShowProgress(session);
            }
            else if (!flushPending)
            {
                // Skipped to keep redraws cheap; shown shortly anyway, in case the scan now pauses on a slow area.
                flushPending = true;
                _ = FlushLaterAsync();
            }
        });

        async Task FlushLaterAsync()
        {
            await Task.Delay(MapRefresh);
            flushPending = false;
            mapClock.Restart();
            ShowProgress(session);
        }

        try
        {
            var result = await _doctor.ScanSurfaceAsync(item.Disk, options, progress, cts.Token);
            session.LastScan = result;
            session.Blocks = result.Blocks is SectorBlockModel[] array ? array : [.. result.Blocks];
            session.Status = Outcome(result, item.Disk.CanRepair);
        }
        catch (IOException ex)
        {
            session.Status = new LocalizedMessage("Disk.ScanFailed", ex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            session.Status = new LocalizedMessage("Disk.ScanDenied");
        }
        finally
        {
            await polling.CancelAsync();
            await temperatures;
            session.Stop();
            RefreshScanState(session);
            if (_current == session)
            {
                ShowScan(session);
                SetStatus(session.Status);
                IsScanning = false;
            }

            ScanCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>A running scan's latest progress: the disk list always, the page when the disk is on screen.</summary>
    private void ShowProgress(DiskSession session)
    {
        RefreshScanState(session);
        if (_current != session || !session.IsScanning)
            return;
        if (!ReferenceEquals(Blocks, session.Blocks))
            Blocks = session.Blocks;
        SpeedSeries = [.. session.Speeds];
        SpeedText = session.SpeedText;
        LbaText = session.LbaText;
        ElapsedText = session.ElapsedText;
        EtaText = session.EtaText;
        ScanPercent = session.ScanPercent;
        MapVersion++;
    }

    /// <summary>Stops the scan of the disk on screen (scans of other disks go on).</summary>
    [RelayCommand]
    private void CancelScan() => _current?.Cancel();

    /// <summary>"scanning 42 %" / "scanned" next to the disk in the list.</summary>
    private void RefreshScanState(DiskSession session)
    {
        if (session.Item is { } item)
        {
            item.ScanState = session.IsScanning
                ? Localization.Format("Disk.Item.Scanning", session.ScanPercent)
                : session.LastScan is not null ? T("Disk.Item.Scanned") : null;
        }
    }

    private string Summary(SurfaceScanResult result)
    {
        int Count(SectorState state) => result.Blocks.Count(b => b?.State == state);
        return Localization.Format("Disk.ScanSummary", Count(SectorState.Optimal), Count(SectorState.Slow), Count(SectorState.Degraded), Count(SectorState.Bad), Localization.FormatBytes(result.BytesRead));
    }

    private static LocalizedMessage Outcome(SurfaceScanResult result, bool canRepair)
    {
        var bad = result.Blocks.Count(b => b?.State == SectorState.Bad);
        return result.Cancelled
            ? new LocalizedMessage("Disk.ScanCancelled")
            : bad > 0
                ? new LocalizedMessage(canRepair ? "Disk.ScanBadHdd" : "Disk.ScanBadFlash", bad)
                : new LocalizedMessage("Disk.ScanClean");
    }

    private async Task PollTemperatureAsync(DiskSession session, CancellationToken cancellationToken)
    {
        if (session.Item?.Disk is not { } disk)
            return;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (await _doctor.ReadTemperatureAsync(disk, cancellationToken) is { } t)
                {
                    session.Temperature = t;
                    if (_current == session)
                        Temperature = t;
                }

                await Task.Delay(TemperaturePoll, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnSelectedBlockIndexChanged(int value)
    {
        BlockFile = null;
        BlockFileText = null;
        RepairBlockCommand.NotifyCanExecuteChanged();
    }

    private bool CanFindFile() => SelectedBlock is not null && SelectedDisk is not null;

    /// <summary>The file at the cell's first unreadable LBA (or at its start).</summary>
    [RelayCommand(CanExecute = nameof(CanFindFile))]
    private async Task FindFileAsync()
    {
        if (SelectedBlock is not { } block)
            return;
        var info = await LocateAsync(block);
        BlockFile = info;
        BlockFileText = info is null ? null : Describe(info);
    }

    private async Task<SectorFileInfo?> LocateAsync(SectorBlockModel block)
    {
        if (SelectedDisk is not { } item)
            return null;
        var offset = block.BadLbas is { Count: > 0 } bad ? bad[0] * item.Disk.SectorSize : block.ByteOffset;
        return await _doctor.FindFileAsync(item.Disk, offset);
    }

    private string? Describe(SectorFileInfo info) => info switch
    {
        { Volume: null } => T("Disk.File.OutsideVolumes"),
        { Path: { } path, IsSystemFile: true } => Localization.Format("Disk.File.System", path),
        { Path: { } path } => path,
        { Volume: { IsNtfs: false } volume } => Localization.Format("Disk.File.NotNtfs", volume.Letter),
        { Volume: { } volume, Cluster: { } cluster } => Localization.Format("Disk.File.Free", volume.Letter, cluster),
        _ => null,
    };

    private bool CanSalvage() => BlockFile is { Path: not null, IsSystemFile: false } && IsIdle;

    /// <summary>Step A: copy every readable byte of the file elsewhere before any repair.</summary>
    [RelayCommand(CanExecute = nameof(CanSalvage))]
    private Task SalvageAsync() => BlockFile?.Path is { } path ? SalvagePathAsync(path) : Task.CompletedTask;

    /// <summary>"Salvage" on a row of the problem list: finds the file stored in that area, then salvages it.</summary>
    [RelayCommand]
    private async Task SalvageCellAsync(ProblemCellViewModel? cell)
    {
        if (cell is null || !IsIdle)
            return;
        var info = await LocateAsync(cell.Block);
        cell.FileText = info is null ? null : Describe(info);
        if (info is { Path: { } path, IsSystemFile: false })
            await SalvagePathAsync(path);
        else
            SetStatus(new LocalizedMessage("Disk.Problems.NoFile", cell.FileText ?? string.Empty));
    }

    private async Task SalvagePathAsync(string path)
    {
        var folder = await _dialogs.PickFolderAsync(T("Disk.Salvage.PickFolder"));
        if (folder is null)
            return;
        if (string.Equals(Path.GetPathRoot(folder), Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase)
            && !await _dialogs.ConfirmAsync(T("Disk.Salvage.Title"), T("Disk.Salvage.SameDrive")))
            return;

        IsWorking = true;
        try
        {
            var result = await _doctor.SalvageFileAsync(path, folder);
            SetStatus(result.BytesUnreadable == 0
                ? new LocalizedMessage("Disk.Salvage.Complete", result.Destination)
                : new LocalizedMessage("Disk.Salvage.Partial", result.Destination, new ByteSize(result.BytesRecovered), new ByteSize(result.BytesUnreadable)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsWorking = false;
        }
    }

    // ---------- mode 3: the operating system's volume check ----------

    private bool CanCheck() => SelectedVolume is not null && IsIdle;

    [RelayCommand(CanExecute = nameof(CanCheck), IncludeCancelCommand = true)]
    private async Task OnlineScanAsync(CancellationToken cancellationToken) => await RunCheckAsync(VolumeCheckMode.OnlineScan, cancellationToken);

    private bool CanRunRepair() => CanCheck() && CanRepair;

    [RelayCommand(CanExecute = nameof(CanRunRepair))]
    private async Task RepairAsync()
    {
        if (SelectedVolume is not { } volume)
            return;
        var message = volume.IsSystem ? Localization.Format("Disk.Repair.ConfirmSystem", volume.Letter) : Localization.Format("Disk.Repair.Confirm", volume.Letter);
        if (!await _dialogs.ConfirmAsync(T("Disk.Repair.Title"), message))
            return;
        await RunCheckAsync(VolumeCheckMode.RepairBadSectors, CancellationToken.None);
    }

    partial void OnIsCheckingChanged(bool value)
    {
        RefreshRepairCommands();
        OnPropertyChanged(nameof(CanChangeDisk));
    }

    partial void OnIsWorkingChanged(bool value)
    {
        RefreshRepairCommands();
        OnPropertyChanged(nameof(CanChangeDisk));
    }

    partial void OnIsBenchmarkingChanged(bool value) => OnPropertyChanged(nameof(CanChangeDisk));

    partial void OnIsScanningChanged(bool value) => RefreshRepairCommands();

    private void RefreshRepairCommands()
    {
        RepairProblemsCommand.NotifyCanExecuteChanged();
        RepairBlockCommand.NotifyCanExecuteChanged();
        SalvageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Volumes that hold a cell in <paramref name="blocks"/>.</summary>
    private List<DoctorVolume> VolumesOf(IEnumerable<SectorBlockModel> blocks) =>
        SelectedDisk is not { } item
            ? []
            : item.Disk.Volumes.Where(v => blocks.Any(b => b.ByteOffset < v.DiskOffset + v.Length && v.DiskOffset < b.ByteOffset + b.Length)).ToList();

    private bool CanRepairProblems() => IsIdle && CanRepair && ProblemCells.Any(c => c.Block.State is SectorState.Bad or SectorState.Degraded);

    /// <summary>"Repair bad sectors" on the scan tab: chkdsk /r on every volume that holds a bad or degraded area.</summary>
    [RelayCommand(CanExecute = nameof(CanRepairProblems))]
    private Task RepairProblemsAsync() =>
        RepairAreasAsync(ProblemCells.Where(c => c.Block.State is SectorState.Bad or SectorState.Degraded).Select(c => c.Block).ToList());

    private bool CanRepairBlock() => IsIdle && CanRepair && SelectedBlock is { State: SectorState.Bad or SectorState.Degraded };

    [RelayCommand(CanExecute = nameof(CanRepairBlock))]
    private Task RepairBlockAsync() => SelectedBlock is { } block ? RepairAreasAsync([block]) : Task.CompletedTask;

    private async Task RepairAreasAsync(List<SectorBlockModel> areas)
    {
        var volumes = VolumesOf(areas);
        if (volumes.Count == 0)
        {
            SetCheckStatus(new LocalizedMessage("Disk.Problems.NoVolume"));
            return;
        }

        foreach (var volume in volumes)
        {
            SelectedVolume = volume;
            var message = volume.IsSystem ? Localization.Format("Disk.Repair.ConfirmSystem", volume.Letter) : Localization.Format("Disk.Repair.Confirm", volume.Letter);
            if (!await _dialogs.ConfirmAsync(T("Disk.Repair.Title"), message))
                return;
            var result = await RunCheckAsync(VolumeCheckMode.RepairBadSectors, CancellationToken.None);
            if (result is { ScheduledAtStart: false, Succeeded: true })
                MarkRepaired(volume);
        }
    }

    /// <summary>After a completed chkdsk /r the bad areas of the volume are relocated and isolated: shown as repaired.</summary>
    private void MarkRepaired(DoctorVolume volume)
    {
        if (Blocks is not SectorBlockModel[] blocks)
            return;
        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is { State: SectorState.Bad or SectorState.Degraded } block
                && block.ByteOffset < volume.DiskOffset + volume.Length && volume.DiskOffset < block.ByteOffset + block.Length)
                blocks[i] = block with { State = SectorState.Repaired };
        }

        MapVersion++;
        FillProblems();
        SetStatus(new LocalizedMessage("Disk.Problems.Repaired", volume.Letter));
        if (_current is { } session)
            session.Status = _status;
    }

    private void FillProblems()
    {
        ProblemCells.Clear();
        if (_lastScan is not null && Blocks is { } blocks)
        {
            foreach (var block in blocks
                         .Where(b => b is { State: SectorState.Bad or SectorState.Degraded or SectorState.Slow })
                         .OrderBy(b => b!.State switch { SectorState.Bad => 0, SectorState.Degraded => 1, _ => 2 })
                         .ThenBy(b => b!.Index)
                         .Take(ProblemLimit))
                ProblemCells.Add(new ProblemCellViewModel(block!, Localization));
        }

        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(NoProblems));
        OnPropertyChanged(nameof(ProblemSummaryText));
        RepairProblemsCommand.NotifyCanExecuteChanged();
    }

    private async Task<VolumeCheckResult?> RunCheckAsync(VolumeCheckMode mode, CancellationToken cancellationToken)
    {
        if (SelectedVolume is not { } volume || SelectedDisk is not { } item)
            return null;
        IsChecking = true;
        CheckLog.Clear();
        CheckPercent = null;
        SetCheckStatus(null);
        var output = new Progress<string>(line =>
        {
            if (VolumeCheckOutput.Percent(line) is { } percent)
            {
                CheckPercent = percent;
                if (CheckLog.Count > 0 && VolumeCheckOutput.Percent(CheckLog[^1]) is not null)
                {
                    CheckLog[^1] = line; // progress redraws the same line
                    return;
                }
            }

            CheckLog.Add(line);
            if (CheckLog.Count > LogLimit)
                CheckLog.RemoveAt(0);
            OnPropertyChanged(nameof(LastCheckLine));
        });

        try
        {
            var result = await _doctor.CheckVolumeAsync(volume, item.Disk.Media, mode, output, cancellationToken);
            SetCheckStatus(result.Message);
            if (result.ScheduledAtStart)
                _restart.Request(RestartReason.DiskCheck);
            return result;
        }
        catch (OperationCanceledException)
        {
            SetCheckStatus(new LocalizedMessage("Messages.OperationCancelled"));
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetCheckStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
            return null;
        }
        finally
        {
            IsChecking = false;
            OnPropertyChanged(nameof(IsRepairScheduled));
            CancelScheduledCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanCancelScheduled() => SelectedVolume is { } volume && _doctor.IsCheckScheduled(volume) && IsIdle;

    [RelayCommand(CanExecute = nameof(CanCancelScheduled))]
    private async Task CancelScheduledAsync()
    {
        if (SelectedVolume is not { } volume)
            return;
        if (await _doctor.CancelScheduledCheckAsync(volume))
            SetCheckStatus(new LocalizedMessage("Disk.Check.Unscheduled", volume.Letter));
        OnPropertyChanged(nameof(IsRepairScheduled));
        CancelScheduledCommand.NotifyCanExecuteChanged();
    }

    // ---------- report ----------

    [RelayCommand]
    private Task ExportAsync(string? format) => ExportReportAsync(format ?? "html");

    private async Task ExportReportAsync(string format)
    {
        if (SelectedDisk is not { } item)
            return;
        var (filter, pattern) = format switch
        {
            "json" => ("JSON", "*.json"),
            "pdf" => ("PDF", "*.pdf"),
            _ => ("HTML", "*.html"),
        };
        var name = $"ZeloraTune-DiskDoctor-{item.Disk.Model.Replace(' ', '-')}-{DateTime.Now:yyyyMMdd-HHmm}.{pattern[2..]}";
        var path = await _dialogs.PickSaveFileAsync(T("Disk.Export.Title"), string.Concat(name.Split(Path.GetInvalidFileNameChars())), filter, pattern);
        if (path is null)
            return;

        var report = new DiskReport(item.Disk, Smart, Findings.ToArray(), _lastScan ?? (Blocks is { } blocks ? new SurfaceScanResult(blocks, 0, TimeSpan.Zero, true) : null), DateTimeOffset.Now, Benchmark);
        try
        {
            await using var stream = File.Create(path);
            switch (format)
            {
                case "json":
                    DiskReportWriter.WriteJson(stream, report);
                    break;
                case "pdf":
                    DiskReportWriter.WritePdf(stream, report, Localization);
                    break;
                default:
                    DiskReportWriter.WriteHtml(stream, report, Localization);
                    break;
            }

            SetStatus(new LocalizedMessage("Disk.Export.Saved", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    // ---------- plumbing ----------

    private string Format(TimeSpan time) => time.TotalHours >= 1
        ? Localization.Format("Disk.TimeHours", (int)time.TotalHours, time.Minutes, time.Seconds)
        : Localization.Format("Disk.TimeMinutes", time.Minutes, time.Seconds);

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetCheckStatus(LocalizedMessage? status)
    {
        _checkStatus = status;
        OnPropertyChanged(nameof(CheckStatusText));
    }

    protected override void OnLanguageChanged()
    {
        foreach (var disk in Disks)
            disk.Refresh();
        foreach (var row in SmartRows)
            row.Refresh();
        RenderFindings();
        if (Smart is { } report)
            FillHealthValues(report);
        if (_lastScan is { } scan)
            ScanSummaryText = Summary(scan);
        foreach (var session in _sessions.Values)
            RefreshScanState(session);
        foreach (var cell in ProblemCells)
            cell.Refresh();
        OnPropertyChanged(string.Empty);
    }
}

public sealed partial class DiskItemViewModel(DoctorDisk disk, ILocalizationService localization) : ObservableObject
{
    public DoctorDisk Disk { get; } = disk;

    /// <summary>"scanning 42 %" or "scanned", or <c>null</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScanState))]
    public partial string? ScanState { get; set; }

    public bool HasScanState => ScanState is not null;

    public string Title => $"{Disk.Model} · {localization.FormatBytes(Disk.SizeBytes)}";

    public string Detail => Disk.Volumes.Count > 0
        ? $"{localization[$"Disk.Media.{Disk.Media}"]} · {Disk.Bus} · {string.Join(" ", Disk.Volumes.Select(v => v.Letter))}"
        : $"{localization[$"Disk.Media.{Disk.Media}"]} · {Disk.Bus}";

    public string MediaText => localization[$"Disk.Media.{Disk.Media}"];

    public bool IsHdd => Disk.Media == DiskMediaKind.Hdd;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class SmartRowViewModel(SmartAttributeModel attribute, ILocalizationService localization) : ObservableObject
{
    public SmartAttributeModel Attribute { get; } = attribute;

    public string IdText => Attribute.Id.ToString("X2", System.Globalization.CultureInfo.InvariantCulture);

    public string Name => localization.TryGet($"Disk.Smart.{IdText}.Name", out var name) ? name : localization.Format("Disk.Smart.Vendor", IdText);

    public string Description => localization.TryGet($"Disk.Smart.{IdText}.Description", out var text) ? text : localization["Disk.Smart.VendorDescription"];

    public string StatusText => localization[$"Disk.SmartStatus.{Attribute.Status}"];

    public bool IsWarning => Attribute.Status == SmartStatus.Warning;

    public bool IsFailing => Attribute.Status == SmartStatus.Failing;

    public bool IsOk => Attribute.Status == SmartStatus.Ok;

    public string RawText => Attribute.Raw.ToString("N0", localization.CurrentCulture);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed record HealthValueViewModel(string Label, string Value);

/// <summary>What the page knows about one disk; the scan of a disk writes here even while another disk is on screen.</summary>
internal sealed class DiskSession
{
    private CancellationTokenSource? _scan;

    public DiskItemViewModel? Item { get; set; }

    public SmartReport? Smart { get; set; }

    public List<LocalizedMessage> Findings { get; set; } = [];

    public int? Temperature { get; set; }

    public BenchmarkResult? Benchmark { get; set; }

    public string? BenchmarkStatus { get; set; }

    public LocalizedMessage? Status { get; set; }

    public int SelectedBlockIndex { get; set; } = -1;

    public SectorBlockModel[]? Blocks { get; set; }

    public SurfaceScanResult? LastScan { get; set; }

    public List<double> Speeds { get; } = [];

    public string? SpeedText { get; private set; }

    public string? LbaText { get; private set; }

    public string? ElapsedText { get; private set; }

    public string? EtaText { get; private set; }

    public double ScanPercent { get; private set; }

    public bool IsScanning => _scan is not null;

    public void Start(CancellationTokenSource scan)
    {
        _scan = scan;
        Blocks = null;
        LastScan = null;
        Speeds.Clear();
        SpeedText = LbaText = ElapsedText = EtaText = null;
        ScanPercent = 0;
        SelectedBlockIndex = -1;
    }

    public void Record(SurfaceScanProgress progress, string speed, string lba, string elapsed, string eta, int history)
    {
        if (Blocks is null || Blocks.Length != progress.BlockCount)
            Blocks = new SectorBlockModel[progress.BlockCount];
        Blocks[progress.Block.Index] = progress.Block;
        Speeds.Add(progress.SpeedMBps);
        if (Speeds.Count > history)
            Speeds.RemoveAt(0);
        SpeedText = speed;
        LbaText = lba;
        ElapsedText = elapsed;
        EtaText = eta;
        ScanPercent = 100d * progress.BlocksDone / progress.BlockCount;
    }

    public void Cancel() => _scan?.Cancel();

    public void Stop() => _scan = null;
}

/// <summary>A bad, degraded or slow area in the problem list of the scan tab.</summary>
public sealed partial class ProblemCellViewModel(SectorBlockModel block, ILocalizationService localization) : ObservableObject
{
    public SectorBlockModel Block { get; } = block;

    public string StateText => localization[$"Disk.Legend.{Block.State}"];

    public bool IsBad => Block.State == SectorState.Bad;

    public bool IsDegraded => Block.State == SectorState.Degraded;

    public bool IsSlow => Block.State == SectorState.Slow;

    public string RangeText => localization.Format("Disk.Block.Range", Block.FirstLba, Block.LastLba, Block.LbaCount);

    public string LatencyText => Block.LatencyMs is { } ms ? localization.Format("Disk.Problems.Latency", ms) : string.Empty;

    /// <summary>The file found in the area, once looked up.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFile))]
    public partial string? FileText { get; set; }

    public bool HasFile => !string.IsNullOrEmpty(FileText);

    public void Refresh() => OnPropertyChanged(string.Empty);
}
