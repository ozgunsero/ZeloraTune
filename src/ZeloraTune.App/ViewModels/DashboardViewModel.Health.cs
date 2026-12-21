// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.ViewModels;

/// <summary>
/// Dashboard sections beyond the live gauges: health score with fixes, disk health, boot/uptime, temperatures,
/// network, hardware, security and cleanup summary. Slow sources are refreshed rarely; temperatures every 10 s and
/// network throughput every 2 s, both only while the dashboard is visible.
/// </summary>
public sealed partial class DashboardViewModel
{
    private const int NetworkHistoryLength = 60;
    private static readonly TimeSpan HealthMaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NetworkInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TemperatureInterval = TimeSpan.FromSeconds(10);

    private ISystemHealthService? _healthService;
    private IPlatformHealthProbe? _probe;
    private SystemHealthSnapshot? _snapshot;
    private DateTimeOffset _snapshotAt;
    private HardwareSummary? _hardware;
    private IReadOnlyList<CleanupRecord> _cleanups = [];
    private (long Received, long Sent, DateTimeOffset At)? _network;
    private readonly Queue<double> _downloadRates = new(NetworkHistoryLength);
    private readonly Queue<double> _uploadRates = new(NetworkHistoryLength);
    private NetworkAdapterInfo? _adapter;
    private double _download;
    private double _upload;

    public ObservableCollection<HealthIssueItemViewModel> HealthIssues { get; } = [];

    public ObservableCollection<DiskHealthItemViewModel> DiskHealthItems { get; } = [];

    public ObservableCollection<TemperatureItemViewModel> Temperatures { get; } = [];

    public ObservableCollection<InfoRowViewModel> HardwareRows { get; } = [];

    public ObservableCollection<StatusRowViewModel> SecurityRows { get; } = [];

    public ObservableCollection<CleanupItemViewModel> RecentCleanups { get; } = [];

    [ObservableProperty]
    public partial double HealthScore { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshHealthCommand))]
    public partial bool IsEvaluating { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<double> BootHistory { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> DownloadHistory { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> UploadHistory { get; private set; } = [];

    public bool HasHealth => _snapshot is not null;

    public string HealthScoreText => _snapshot is { } s ? s.Report.Score.ToString(Localization.CurrentCulture) : "–";

    public string HealthGradeText => _snapshot is { } s ? T($"Health.Grade.{s.Report.Grade}") : T("Health.Evaluating");

    public string HealthSummaryText => _snapshot is not { } s
        ? T("Health.Evaluating")
        : s.Report.Issues.Count == 0 ? T("Health.AllGood") : Localization.Format("Health.IssueCount", s.Report.Issues.Count);

    public bool IsHealthGood => _snapshot?.Report.Grade is HealthGrade.Excellent or HealthGrade.Good;

    public bool IsHealthFair => _snapshot?.Report.Grade is HealthGrade.Fair;

    public bool IsHealthPoor => _snapshot?.Report.Grade is HealthGrade.Poor;

    // ---- boot / uptime ----

    public string LastBootDurationText => _snapshot?.Boot.RecentBoots is { Count: > 0 } boots
        ? Localization.Format("Dashboard.Boot.Seconds", boots[0].Duration.TotalSeconds)
        : "–";

    public string UptimeText
    {
        get
        {
            var uptime = _snapshot?.Boot.Uptime ?? TimeSpan.FromMilliseconds(Environment.TickCount64);
            return Localization.Format("Dashboard.Boot.UptimeValue", (int)uptime.TotalDays, uptime.Hours, uptime.Minutes);
        }
    }

    public string BootSinceText => _snapshot is { } s
        ? Localization.Format("Dashboard.Boot.Since", s.Boot.LastBoot.ToLocalTime().ToString("g", Localization.CurrentCulture))
        : string.Empty;

    public string BootHistoryText => _snapshot?.Boot.RecentBoots is { Count: > 1 } boots
        ? Localization.Format("Dashboard.Boot.History", boots.Count, boots.Average(b => b.Duration.TotalSeconds))
        : string.Empty;

    public bool BootUnavailable => _snapshot is { Boot.RecentBoots.Count: 0 };

    public bool ShowRestartHint => (_snapshot?.Boot.Uptime ?? TimeSpan.Zero) > TimeSpan.FromDays(7);

    // ---- temperatures / network / cleanup ----

    public bool NoTemperatures => Temperatures.Count == 0;

    public bool CpuTemperatureMissing => Temperatures.Count > 0 && Temperatures.All(t => t.Reading.Source != TemperatureSource.Cpu);

    public bool HasNetwork => _adapter is not null;

    public string NetworkConnectionText => _adapter is not { } a
        ? T("Dashboard.Network.None")
        : string.Join(" · ", new[]
        {
            T($"Dashboard.Network.Kind.{a.Kind}"),
            a.IPv4Address,
            a.LinkSpeedBitsPerSecond > 0 ? Localization.Format("Dashboard.Network.LinkSpeed", Bits(a.LinkSpeedBitsPerSecond)) : null,
        }.Where(s => !string.IsNullOrEmpty(s)));

    public string DownloadText => Bits(_download * 8) + "/s";

    public string UploadText => Bits(_upload * 8) + "/s";

    public bool HasCleanups => _cleanups.Count > 0;

    public string CleanupTotalText => Localization.Format("Dashboard.Cleanup.Total", Localization.FormatBytes(_cleanups.Sum(c => c.BytesFreed)));

    public string CleanupCountText => Localization.Format("Dashboard.Cleanup.Count", _cleanups.Count, _cleanups.Sum(c => c.ItemsRemoved));

    private bool CanRefreshHealth() => !IsEvaluating;

    [RelayCommand(CanExecute = nameof(CanRefreshHealth))]
    private Task RefreshHealthAsync() => EvaluateHealthAsync(refreshJunk: true);

    /// <summary>Wires the health sources; called from the constructor.</summary>
    private void InitializeHealth(ISystemHealthService health, IPlatformHealthProbe probe)
    {
        _healthService = health;
        _probe = probe;
    }

    private void ActivateHealth(CancellationToken cancellationToken)
    {
        if (_snapshot is null || DateTimeOffset.UtcNow - _snapshotAt > HealthMaxAge)
            _ = EvaluateHealthAsync(refreshJunk: false);
        if (_hardware is null)
            _ = LoadHardwareAsync();
        _ = LoadCleanupsAsync();
        _ = RunLiveSectionsAsync(cancellationToken);
    }

    private async Task EvaluateHealthAsync(bool refreshJunk)
    {
        if (_healthService is null || IsEvaluating)
            return;
        IsEvaluating = true;
        try
        {
            _snapshot = await _healthService.EvaluateAsync(refreshJunk);
            _snapshotAt = DateTimeOffset.UtcNow;
            HealthScore = _snapshot.Report.Score;
            SyncIssues();
            SyncDisks();
            SyncSecurity();
            BootHistory = NormalizeBoots(_snapshot.Boot.RecentBoots);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogMonitorFailed(ex);
        }
        finally
        {
            IsEvaluating = false;
            RaiseHealthTexts();
        }
    }

    private async Task LoadHardwareAsync()
    {
        if (_probe is null)
            return;
        try
        {
            _hardware = await _probe.GetHardwareAsync();
            SyncHardware();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogMonitorFailed(ex);
        }
    }

    private async Task LoadCleanupsAsync()
    {
        _cleanups = await _history.GetRecentAsync(50);
        RecentCleanups.Clear();
        foreach (var record in _cleanups.Take(5))
            RecentCleanups.Add(new CleanupItemViewModel(record, Localization));
        OnPropertyChanged(nameof(HasCleanups));
        OnPropertyChanged(nameof(CleanupTotalText));
        OnPropertyChanged(nameof(CleanupCountText));
    }

    /// <summary>Network throughput every 2 s, temperatures every 10 s — only while the dashboard is visible.</summary>
    private async Task RunLiveSectionsAsync(CancellationToken cancellationToken)
    {
        if (_probe is null)
            return;
        using var timer = new PeriodicTimer(NetworkInterval);
        var lastTemperatures = DateTimeOffset.MinValue;
        try
        {
            do
            {
                SampleNetwork();
                if (DateTimeOffset.UtcNow - lastTemperatures >= TemperatureInterval)
                {
                    lastTemperatures = DateTimeOffset.UtcNow;
                    SyncTemperatures(await _probe.GetTemperaturesAsync(cancellationToken));
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogMonitorFailed(ex);
        }
    }

    internal void SampleNetwork()
    {
        var adapters = _probe!.GetNetworkAdapters();
        _adapter = adapters.OrderByDescending(a => a.BytesReceived + a.BytesSent).FirstOrDefault();
        var now = DateTimeOffset.UtcNow;
        var received = adapters.Sum(a => a.BytesReceived);
        var sent = adapters.Sum(a => a.BytesSent);
        if (_network is { } previous && now > previous.At)
        {
            var seconds = (now - previous.At).TotalSeconds;
            _download = Math.Max(0, (received - previous.Received) / seconds);
            _upload = Math.Max(0, (sent - previous.Sent) / seconds);
            DownloadHistory = PushScaled(_downloadRates, _download);
            UploadHistory = PushScaled(_uploadRates, _upload);
        }

        _network = (received, sent, now);
        OnPropertyChanged(nameof(HasNetwork));
        OnPropertyChanged(nameof(NetworkConnectionText));
        OnPropertyChanged(nameof(DownloadText));
        OnPropertyChanged(nameof(UploadText));
    }

    /// <summary>Raw rates are kept; the chart shows them relative to the window's peak (sparklines are 0–100).</summary>
    private static double[] PushScaled(Queue<double> history, double value)
    {
        if (history.Count == NetworkHistoryLength)
            history.Dequeue();
        history.Enqueue(value);
        var peak = Math.Max(history.Max(), 125_000); // at least 1 Mbit/s full scale, so idle noise stays flat
        return history.Select(v => v / peak * 100).ToArray();
    }

    private static double[] NormalizeBoots(IReadOnlyList<BootRecord> boots)
    {
        if (boots.Count == 0)
            return [];
        var peak = Math.Max(boots.Max(b => b.Duration.TotalSeconds), 1);
        return boots.Reverse().Select(b => b.Duration.TotalSeconds / peak * 100).ToArray();
    }

    private void SyncIssues()
    {
        HealthIssues.Clear();
        foreach (var issue in _snapshot!.Report.Issues)
            HealthIssues.Add(new HealthIssueItemViewModel(issue, Localization, fix => NavigateRequested?.Invoke(fix.Page, fix.Action)));
    }

    private void SyncDisks()
    {
        DiskHealthItems.Clear();
        foreach (var disk in _snapshot!.Disks)
            DiskHealthItems.Add(new DiskHealthItemViewModel(disk, Localization));
    }

    private void SyncTemperatures(IReadOnlyList<TemperatureReading> readings)
    {
        Temperatures.Clear();
        foreach (var reading in readings.OrderBy(r => r.Source).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            Temperatures.Add(new TemperatureItemViewModel(reading, Localization));
        OnPropertyChanged(nameof(NoTemperatures));
        OnPropertyChanged(nameof(CpuTemperatureMissing));
    }

    private void SyncSecurity()
    {
        var s = _snapshot!.Security;
        var now = DateTimeOffset.Now;
        SecurityRows.Clear();

        var av = s.Antivirus.FirstOrDefault(a => a.Enabled) ?? (s.Antivirus.Count > 0 ? s.Antivirus[0] : null);
        SecurityRows.Add(new StatusRowViewModel("Dashboard.Security.Antivirus", Localization,
            av is null ? new LocalizedMessage("Dashboard.Security.AvNone")
            : !av.Enabled ? new LocalizedMessage("Dashboard.Security.AvOff", av.Name)
            : av.UpToDate ? new LocalizedMessage("Dashboard.Security.AvActive", av.Name)
            : new LocalizedMessage("Dashboard.Security.AvOutdated", av.Name),
            av is null || !av.Enabled ? StatusLevel.Bad : av.UpToDate ? StatusLevel.Good : StatusLevel.Warning));
        SecurityRows.Add(OnOff("Dashboard.Security.Firewall", s.FirewallEnabled, StatusLevel.Bad));
        SecurityRows.Add(OnOff("Dashboard.Security.Uac", s.UacEnabled, StatusLevel.Bad));
        SecurityRows.Add(OnOff("Dashboard.Security.SecureBoot", s.SecureBoot, StatusLevel.Warning));

        var updates = s.LastUpdateInstalled is { } u
            ? new LocalizedMessage("Dashboard.Security.UpdatesDaysAgo", Math.Max(0, (int)(now - u).TotalDays))
            : new LocalizedMessage("Dashboard.Security.Unknown");
        if (s.RebootPending)
            updates = new LocalizedMessage("Dashboard.Security.RebootPending");
        SecurityRows.Add(new StatusRowViewModel("Dashboard.Security.Updates", Localization, updates,
            s.RebootPending ? StatusLevel.Warning : s.LastUpdateInstalled is { } last && now - last > TimeSpan.FromDays(45) ? StatusLevel.Warning
            : s.LastUpdateInstalled is null ? StatusLevel.Unknown : StatusLevel.Good));

        SecurityRows.Add(new StatusRowViewModel("Dashboard.Security.RestorePoint", Localization,
            s.LastRestorePoint is { } point ? new LocalizedMessage("Dashboard.Security.DaysAgo", Math.Max(0, (int)(now - point).TotalDays)) : new LocalizedMessage("Dashboard.Security.None"),
            s.LastRestorePoint is { } p && now - p < TimeSpan.FromDays(30) ? StatusLevel.Good : StatusLevel.Warning));

        StatusRowViewModel OnOff(string label, bool? value, StatusLevel whenOff) => new(label, Localization,
            new LocalizedMessage(value switch { true => "Dashboard.Security.On", false => "Dashboard.Security.Off", _ => "Dashboard.Security.Unknown" }),
            value switch { true => StatusLevel.Good, false => whenOff, _ => StatusLevel.Unknown });
    }

    private void SyncHardware()
    {
        var h = _hardware!;
        OnPropertyChanged(nameof(GpuDetail));
        HardwareRows.Clear();
        if (string.Join(' ', new[] { h.Manufacturer, h.Model }.Where(x => x is not null)) is { Length: > 0 } device)
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Device", Localization, new LocalizedMessage("Dashboard.Hardware.Plain", device)));
        HardwareRows.Add(new InfoRowViewModel("Dashboard.Os", Localization, new LocalizedMessage("Dashboard.Hardware.Plain", $"{Platform.OsDescription} · {Platform.OsArchitecture.ToString().ToUpperInvariant()}")));
        if (h.Cpu is { } cpu)
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Cpu", Localization, new LocalizedMessage("Dashboard.Hardware.CpuValue", cpu.Name, cpu.Cores, cpu.LogicalProcessors)));
        foreach (var gpu in h.Gpus)
        {
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Gpu", Localization, gpu.MemoryBytes is { } vram
                ? new LocalizedMessage("Dashboard.Hardware.GpuValue", gpu.Name, new ByteSize(vram), gpu.DriverVersion ?? "–")
                : new LocalizedMessage("Dashboard.Hardware.GpuValueNoMemory", gpu.Name, gpu.DriverVersion ?? "–")));
        }

        if (h.Memory is { } memory)
        {
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Memory", Localization, memory.Slots > 0
                ? new LocalizedMessage("Dashboard.Hardware.MemoryValue", new ByteSize(memory.TotalBytes), memory.Modules, memory.Slots, memory.SpeedMhz ?? 0)
                : new LocalizedMessage("Dashboard.Hardware.MemoryValueNoSlots", new ByteSize(memory.TotalBytes), memory.Modules, memory.SpeedMhz ?? 0)));
        }

        if (h.Motherboard is { } board)
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Board", Localization, new LocalizedMessage("Dashboard.Hardware.Plain", board)));
        if (h.BiosVersion is { } bios)
        {
            HardwareRows.Add(new InfoRowViewModel("Dashboard.Hardware.Bios", Localization, h.BiosDate is { } date
                ? new LocalizedMessage("Dashboard.Hardware.BiosValue", bios, date.ToDateTime(TimeOnly.MinValue))
                : new LocalizedMessage("Dashboard.Hardware.Plain", bios)));
        }

        HardwareRows.Add(new InfoRowViewModel("Dashboard.Privileges", Localization, new LocalizedMessage(Platform.IsElevated ? "Dashboard.Elevated" : "Dashboard.NotElevated")));
    }

    /// <summary>Bits per second with SI units (network speeds are decimal).</summary>
    private string Bits(double bitsPerSecond)
    {
        string[] units = ["bit", "kbit", "Mbit", "Gbit"];
        var value = bitsPerSecond;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return value.ToString(value >= 100 || unit == 0 ? "N0" : "N1", Localization.CurrentCulture) + " " + units[unit];
    }

    private void RaiseHealthTexts()
    {
        foreach (var name in new[]
                 {
                     nameof(HasHealth), nameof(HealthScoreText), nameof(HealthGradeText), nameof(HealthSummaryText), nameof(IsHealthGood),
                     nameof(IsHealthFair), nameof(IsHealthPoor), nameof(LastBootDurationText), nameof(UptimeText), nameof(BootSinceText),
                     nameof(BootHistoryText), nameof(BootUnavailable), nameof(ShowRestartHint), nameof(NetworkConnectionText),
                     nameof(DownloadText), nameof(UploadText), nameof(CleanupTotalText), nameof(CleanupCountText),
                 })
            OnPropertyChanged(name);
    }

    private void RefreshHealthLanguage()
    {
        RaiseHealthTexts();
        foreach (var item in HealthIssues)
            item.Refresh();
        foreach (var item in DiskHealthItems)
            item.Refresh();
        foreach (var item in Temperatures)
            item.Refresh();
        foreach (var item in HardwareRows)
            item.Refresh();
        foreach (var item in SecurityRows)
            item.Refresh();
        foreach (var item in RecentCleanups)
            item.Refresh();
    }
}

public enum StatusLevel
{
    Unknown,
    Good,
    Warning,
    Bad,
}

public sealed class HealthIssueItemViewModel(HealthIssue issue, ILocalizationService localization, Action<HealthAction> fix) : ObservableObject
{
    public HealthIssue Issue { get; } = issue;

    public string Text => localization.Render(Issue.Message);

    public string PenaltyText => "−" + Issue.Penalty.ToString(localization.CurrentCulture);

    public bool HasFix => Issue.Fix is not null;

    public ICommand FixCommand { get; } = new RelayCommand(() =>
    {
        if (issue.Fix is { } action)
            fix(action);
    });

    public bool IsSevere => Issue.Penalty >= 15;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class DiskHealthItemViewModel(DiskHealth disk, ILocalizationService localization) : ObservableObject
{
    public DiskHealth Disk { get; } = disk;

    public string Name => Disk.Name;

    public string TypeText => localization[$"Dashboard.Disks.Type.{Disk.MediaType}"] + " · " + localization.FormatBytes(Disk.SizeBytes) +
                              (Disk.IsExternal ? " · " + localization["Dashboard.Disks.External"] : string.Empty);

    public string StatusText => localization[$"Dashboard.Disks.Status.{Disk.Status}"];

    public bool IsHealthy => Disk.Status == DiskHealthStatus.Healthy && Disk.UncorrectedErrors is null or 0;

    public bool IsWarning => Disk.Status == DiskHealthStatus.Warning || Disk.UncorrectedErrors > 0 || Disk.LifeRemainingPercent <= 30;

    public bool IsCritical => Disk.Status == DiskHealthStatus.Unhealthy || Disk.LifeRemainingPercent <= 10;

    public bool HasLife => Disk.LifeRemainingPercent is not null;

    public double LifePercent => Disk.LifeRemainingPercent ?? 0;

    public string LifeText => Disk.LifeRemainingPercent is { } life ? localization.Format("Dashboard.Disks.Life", life / 100.0) : string.Empty;

    public string DetailsText
    {
        get
        {
            var parts = new List<string>();
            if (Disk.TemperatureCelsius is { } t)
                parts.Add(localization.Format("Dashboard.Temps.Value", t));
            if (Disk.PowerOnHours is { } hours)
                parts.Add(localization.Format("Dashboard.Disks.PowerOn", hours));
            if (Disk.UncorrectedErrors is > 0 and var errors)
                parts.Add(localization.Format("Dashboard.Disks.Errors", errors));
            return parts.Count > 0 ? string.Join(" · ", parts) : localization["Dashboard.Disks.NoCounters"];
        }
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class TemperatureItemViewModel(TemperatureReading reading, ILocalizationService localization) : ObservableObject
{
    public TemperatureReading Reading { get; } = reading;

    public string Name => Reading.Name;

    public string SourceText => localization[$"Dashboard.Temps.Source.{Reading.Source}"];

    public string ValueText => localization.Format("Dashboard.Temps.Value", Reading.Celsius);

    /// <summary>Per-source thresholds: drives run cooler than GPUs and CPUs.</summary>
    private (double Warm, double Hot) Limits => Reading.Source switch
    {
        TemperatureSource.Disk => (50, 60),
        TemperatureSource.Gpu => (75, 85),
        _ => (80, 90),
    };

    public bool IsWarm => Reading.Celsius >= Limits.Warm && Reading.Celsius < Limits.Hot;

    public bool IsHot => Reading.Celsius >= Limits.Hot;

    public double Gauge => Math.Clamp(Reading.Celsius / Limits.Hot * 100, 0, 100);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class InfoRowViewModel(string labelKey, ILocalizationService localization, LocalizedMessage value) : ObservableObject
{
    public string Label => localization[labelKey];

    public string Value => localization.Render(value);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class StatusRowViewModel(string labelKey, ILocalizationService localization, LocalizedMessage value, StatusLevel level) : ObservableObject
{
    public string Label => localization[labelKey];

    public string Value => localization.Render(value);

    public StatusLevel Level { get; } = level;

    public bool IsGood => Level == StatusLevel.Good;

    public bool IsWarning => Level == StatusLevel.Warning;

    public bool IsBad => Level == StatusLevel.Bad;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class CleanupItemViewModel(CleanupRecord record, ILocalizationService localization) : ObservableObject
{
    public string DateText => record.CompletedUtc.ToLocalTime().ToString("g", localization.CurrentCulture);

    public string SourceText => localization[$"Dashboard.Source.{record.Source}"];

    public string BytesText => localization.FormatBytes(record.BytesFreed);

    public void Refresh() => OnPropertyChanged(string.Empty);
}
