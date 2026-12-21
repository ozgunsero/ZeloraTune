// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;
using ZeloraTune.Core.Threading;

namespace ZeloraTune.App.ViewModels;

/// <summary>
/// System health dashboard. Telemetry is sampled off the UI thread by <see cref="IPlatformSystemMonitor"/>;
/// each snapshot is applied on the UI thread. Sampling runs only while the page is visible.
/// </summary>
public sealed partial class DashboardViewModel : LocalizedViewModelBase, IActivatable
{
    public const int HistoryLength = 60;

    private readonly IPlatformSystemMonitor _monitor;
    private readonly ISettingsService _settings;
    private readonly ILogger<DashboardViewModel> _logger;
    private readonly ICleanupHistory _history;
    private readonly IUiDispatcher _dispatcher;
    private readonly Queue<double> _cpuHistory = new(HistoryLength);
    private readonly Queue<double> _gpuHistory = new(HistoryLength);
    private readonly Queue<double> _memoryHistory = new(HistoryLength);
    private readonly string _systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    private CancellationTokenSource? _sampling;
    private SystemSnapshot? _last;
    private CleanupRecord? _lastCleanup;

    public DashboardViewModel(
        IPlatformSystemMonitor monitor,
        IPlatformInfo platform,
        ISettingsService settings,
        ICleanupHistory history,
        IUiDispatcher dispatcher,
        ISystemHealthService health,
        IPlatformHealthProbe probe,
        ILocalizationService localization,
        ILogger<DashboardViewModel> logger)
        : base(localization)
    {
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(probe);
        InitializeHealth(health, probe);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        _monitor = monitor;
        _settings = settings;
        _logger = logger;
        Platform = platform;
        _settings.SettingsChanged += OnSettingsChanged;
        _history = history;
        _dispatcher = dispatcher;
        _history.Recorded += OnCleanupRecorded;
    }

    public IPlatformInfo Platform { get; }

    /// <summary>Set by the shell; lets quick actions jump to a module.</summary>
    public Action<string, string?>? NavigateRequested { get; set; }

    public Geometry ScanIcon { get; } = StreamGeometry.Parse(IconData.Scan);

    public Geometry BoostIcon { get; } = StreamGeometry.Parse(IconData.Performance);

    public Geometry DriveIcon { get; } = StreamGeometry.Parse(IconData.Drive);

    public Geometry InfoIcon { get; } = StreamGeometry.Parse(IconData.Info);

    public ObservableCollection<VolumeItemViewModel> Volumes { get; } = [];

    [ObservableProperty]
    public partial double CpuPercent { get; set; }

    [ObservableProperty]
    public partial double MemoryPercent { get; set; }

    [ObservableProperty]
    public partial double DiskPercent { get; set; }

    [ObservableProperty]
    public partial double GpuPercent { get; set; }

    /// <summary>False when the platform reports no GPU load (no GPU counters).</summary>
    [ObservableProperty]
    public partial bool HasGpuUsage { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<double> GpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> CpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> MemoryHistory { get; set; } = [];

    [ObservableProperty]
    public partial bool HasData { get; set; }

    public string LastCleanupText => _lastCleanup is { } last
        ? Localization.Format(
            "Dashboard.LastCleanup",
            Localization.Format(
                "Dashboard.LastCleanupDetail",
                last.CompletedUtc.ToLocalTime().ToString("g", Localization.CurrentCulture),
                Localization.FormatBytes(last.BytesFreed),
                T($"Dashboard.Source.{last.Source}")))
        : T("Dashboard.NeverCleaned");

    public string CpuText => Percent(CpuPercent);

    public string MemoryText => Percent(MemoryPercent);

    public string DiskText => Percent(DiskPercent);

    public string GpuText => HasGpuUsage ? Percent(GpuPercent) : "–";

    /// <summary>The first graphics adapter's name once hardware info is in, or why there is no reading.</summary>
    public string GpuDetail => !HasGpuUsage && HasData
        ? T("Dashboard.GpuUnavailable")
        : _hardware is { Gpus.Count: > 0 } h ? h.Gpus[0].Name : string.Empty;

    public string MemoryDetail => _last is null
        ? string.Empty
        : Localization.Format("Dashboard.MemoryUsage", Localization.FormatBytes(_last.MemoryUsedBytes), Localization.FormatBytes(_last.MemoryTotalBytes));

    public string DiskDetail
    {
        get
        {
            var system = _last?.Volumes.FirstOrDefault(IsSystemVolume);
            return system is null
                ? string.Empty
                : Localization.Format("Dashboard.DiskFree", Localization.FormatBytes(system.FreeBytes), Localization.FormatBytes(system.TotalBytes));
        }
    }

    public string CpuDetail => Localization.Format("Dashboard.LogicalProcessors", Environment.ProcessorCount);

    public string OsText => Platform.OsDescription;

    public string ArchitectureText => Platform.OsArchitecture.ToString().ToUpperInvariant();

    public string ElevationText => Platform.IsElevated ? T("Dashboard.Elevated") : T("Dashboard.NotElevated");

    [RelayCommand]
    private void QuickScan() => NavigateRequested?.Invoke("Junk", "scan");

    [RelayCommand]
    private void BoostNow() => NavigateRequested?.Invoke("Performance", "boost");

    public void Activate()
    {
        if (_sampling is not null)
            return;
        _sampling = new CancellationTokenSource();
        _ = LoadLastCleanupAsync();
        _ = RunAsync(TimeSpan.FromMilliseconds(_settings.Current.General.MonitorRefreshIntervalMs), _sampling.Token);
        ActivateHealth(_sampling.Token);
    }

    public void Deactivate()
    {
        _sampling?.Cancel();
        _sampling?.Dispose();
        _sampling = null;
    }

    private async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            // Continuations resume on the UI thread (captured context); sampling itself runs on the pool.
            await foreach (var snapshot in _monitor.WatchAsync(interval, cancellationToken))
                Apply(snapshot);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            LogMonitorFailed(ex);
        }
    }

    internal void Apply(SystemSnapshot snapshot)
    {
        _last = snapshot;
        CpuPercent = Math.Round(snapshot.CpuPercent, 1);
        MemoryPercent = Math.Round(snapshot.MemoryUsedFraction * 100, 1);

        var system = snapshot.Volumes.FirstOrDefault(IsSystemVolume);
        DiskPercent = system is null || system.TotalBytes == 0 ? 0 : Math.Round(100d * (system.TotalBytes - system.FreeBytes) / system.TotalBytes, 1);

        HasGpuUsage = snapshot.GpuPercent is not null;
        GpuPercent = Math.Round(snapshot.GpuPercent ?? 0, 1);

        CpuHistory = Push(_cpuHistory, CpuPercent);
        if (HasGpuUsage)
            GpuHistory = Push(_gpuHistory, GpuPercent);
        MemoryHistory = Push(_memoryHistory, MemoryPercent);
        SyncVolumes(snapshot.Volumes);
        HasData = true;
        RaiseTexts();
    }

    private void SyncVolumes(IReadOnlyList<VolumeUsage> volumes)
    {
        for (var i = Volumes.Count - 1; i >= 0; i--)
        {
            if (!volumes.Any(v => string.Equals(v.RootPath, Volumes[i].RootPath, StringComparison.OrdinalIgnoreCase)))
                Volumes.RemoveAt(i);
        }

        foreach (var usage in volumes.OrderBy(v => v.RootPath, StringComparer.OrdinalIgnoreCase))
        {
            var item = Volumes.FirstOrDefault(v => string.Equals(v.RootPath, usage.RootPath, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new VolumeItemViewModel(usage.RootPath, IsSystemVolume(usage), Localization);
                Volumes.Add(item);
            }

            item.Update(usage);
        }
    }

    private bool IsSystemVolume(VolumeUsage volume) =>
        string.Equals(volume.RootPath, _systemRoot, StringComparison.OrdinalIgnoreCase);

    private static double[] Push(Queue<double> history, double value)
    {
        if (history.Count == HistoryLength)
            history.Dequeue();
        history.Enqueue(value);
        return history.ToArray();
    }

    private string Percent(double value) => (value / 100).ToString("P0", Localization.CurrentCulture);

    private void RaiseTexts()
    {
        OnPropertyChanged(nameof(CpuText));
        OnPropertyChanged(nameof(MemoryText));
        OnPropertyChanged(nameof(DiskText));
        OnPropertyChanged(nameof(MemoryDetail));
        OnPropertyChanged(nameof(DiskDetail));
        OnPropertyChanged(nameof(GpuText));
        OnPropertyChanged(nameof(GpuDetail));
    }

    private async Task LoadLastCleanupAsync()
    {
        // Also picks up cleanups recorded by the scheduled (headless) runs of another process.
        var recent = await _history.GetRecentAsync(1);
        _lastCleanup = recent.Count > 0 ? recent[0] : null;
        OnPropertyChanged(nameof(LastCleanupText));
    }

    private void OnCleanupRecorded(object? sender, CleanupRecord record) => _dispatcher.Post(() =>
    {
        _lastCleanup = record;
        OnPropertyChanged(nameof(LastCleanupText));
        _ = LoadCleanupsAsync();
        _ = EvaluateHealthAsync(refreshJunk: true); // the score and junk estimate changed
    });

    protected override void OnLanguageChanged()
    {
        RaiseTexts();
        OnPropertyChanged(nameof(LastCleanupText));
        OnPropertyChanged(nameof(CpuDetail));
        OnPropertyChanged(nameof(ElevationText));
        foreach (var volume in Volumes)
            volume.Refresh();
        RefreshHealthLanguage();
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (_sampling is null || e.Previous.General.MonitorRefreshIntervalMs == e.Current.General.MonitorRefreshIntervalMs)
            return;
        Deactivate();
        Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Deactivate();
            _settings.SettingsChanged -= OnSettingsChanged;
            _history.Recorded -= OnCleanupRecorded;
        }

        base.Dispose(disposing);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "System monitor stopped unexpectedly.")]
    private partial void LogMonitorFailed(Exception exception);
}

public sealed partial class VolumeItemViewModel(string rootPath, bool isSystem, ILocalizationService localization) : ObservableObject
{
    private VolumeUsage? _usage;

    public string RootPath { get; } = rootPath;

    public bool IsSystem { get; } = isSystem;

    [ObservableProperty]
    public partial double UsedPercent { get; set; }

    [ObservableProperty]
    public partial double ActivePercent { get; set; }

    public string Detail => _usage is null
        ? string.Empty
        : localization.Format("Dashboard.DiskFree", localization.FormatBytes(_usage.FreeBytes), localization.FormatBytes(_usage.TotalBytes));

    public string ActivityText => _usage?.ActiveTimePercent is { } active
        ? localization.Format("Dashboard.DiskActive", active / 100)
        : string.Empty;

    public string SystemBadge => IsSystem ? localization["Dashboard.SystemDrive"] : string.Empty;

    public void Update(VolumeUsage usage)
    {
        _usage = usage;
        UsedPercent = usage.TotalBytes == 0 ? 0 : 100d * (usage.TotalBytes - usage.FreeBytes) / usage.TotalBytes;
        ActivePercent = usage.ActiveTimePercent ?? 0;
        Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(ActivityText));
        OnPropertyChanged(nameof(SystemBadge));
    }
}
