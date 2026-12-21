// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Performance;

/// <summary>Speed &amp; startup page: startup manager (reversible toggles, quarantined removal) and the live booster.</summary>
public sealed partial class PerformanceViewModel : LocalizedViewModelBase, IActivatable, INavigationTarget
{
    private const int ProcessLimit = 25;

    private readonly IPlatformStartupManager _startup;
    private readonly IPlatformPerformanceBooster _booster;
    private readonly ISafetyEngine _safety;
    private readonly ISettingsService _settings;
    private readonly IExclusionPolicy _exclusions;
    private readonly IDialogService _dialogs;
    private bool _restorePointTaken;
    private readonly BoostModeController _modes;
    private bool _loaded;
    private LocalizedMessage? _startupStatus;
    private LocalizedMessage? _boostStatus;

    public PerformanceViewModel(
        IPlatformStartupManager startup,
        IPlatformPerformanceBooster booster,
        ISafetyEngine safety,
        ISettingsService settings,
        IExclusionPolicy exclusions,
        IDialogService dialogs,
        BoostModeController modes,
        ILocalizationService localization)
        : base(localization)
    {
        _modes = modes;
        _modes.PropertyChanged += OnModesChanged;
        _startup = startup;
        _booster = booster;
        _safety = safety;
        _settings = settings;
        _exclusions = exclusions;
        _dialogs = dialogs;
        Filter = new FilterViewModel(new FilterSpec
        {
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Impact", [.. new[] { StartupImpact.High, StartupImpact.Medium, StartupImpact.Low, StartupImpact.NotMeasured }
                    .Select(i => new FilterChipSpec(i.ToString(), $"Enums.StartupImpact.{i}"))]),
                new("Filter.Group.Location", [.. ShownKinds.Select(k => new FilterChipSpec(k.ToString(), $"Performance.LocationKind.{k}"))]),
                new("Filter.Group.Scope", [.. Enum.GetValues<StartupScope>().Select(s => new FilterChipSpec(s.ToString(), $"Performance.Scope.{s}"))]),
            ],
            Sorts =
            [
                new(ImpactSort, "Filter.Sort.Impact"), new(StatusSort, "Filter.Sort.Status"), new(NameSort, "Filter.Sort.Name"),
                new("publisher", "Filter.Sort.Publisher"), new("delay", "Filter.Sort.Delay"),
            ],
        }, localization);
        Filter.Changed += (_, _) =>
        {
            ApplyFilter();
            OnPropertyChanged(nameof(StatusSortText));
            OnPropertyChanged(nameof(NameSortText));
            OnPropertyChanged(nameof(ImpactSortText));
        };
    }

    /// <summary>Sort ids of the clickable column headers above the startup list.</summary>
    public const string StatusSort = "status";

    /// <inheritdoc cref="StatusSort"/>
    public const string NameSort = "name";

    /// <inheritdoc cref="StatusSort"/>
    public const string ImpactSort = "impact";

    /// <summary>
    /// A column header was clicked: sort by it, or flip the direction when it is already the sort. A new column starts
    /// in its natural direction: enabled first, A → Z, highest impact first.
    /// </summary>
    [RelayCommand]
    private void SortBy(string? id)
    {
        if (Filter.Sorts.FirstOrDefault(s => Equals(s.Value, id)) is not { } sort)
            return;
        if (Equals(Filter.SelectedSort?.Value, id))
        {
            Filter.Descending = !Filter.Descending;
            return;
        }
        Filter.Descending = id != NameSort;
        Filter.SelectedSort = sort;
    }

    /// <summary>Direction shown next to the Status header while it is the sort, else null.</summary>
    public string? StatusSortText => SortText(StatusSort, "Performance.Sort.EnabledFirst", "Performance.Sort.DisabledFirst");

    /// <summary>Direction shown next to the Name header while it is the sort, else null.</summary>
    public string? NameSortText => SortText(NameSort, "Performance.Sort.ZToA", "Performance.Sort.AToZ");

    /// <summary>Direction shown next to the Impact header while it is the sort, else null.</summary>
    public string? ImpactSortText => SortText(ImpactSort, "Performance.Sort.HighFirst", "Performance.Sort.LowFirst");

    private string? SortText(string id, string descendingKey, string ascendingKey) =>
        Equals(Filter.SelectedSort?.Value, id) ? T(Filter.Descending ? descendingKey : ascendingKey) : null;

    /// <summary>
    /// What the page lists: on Windows exactly Task Manager's "Startup apps" (Run keys, Startup folders, Store apps).
    /// Services and scheduled tasks that start hidden are managed on the debloat page.
    /// </summary>
    internal static IReadOnlyList<StartupLocationKind> ShownKinds { get; } = OperatingSystem.IsLinux()
        ? [StartupLocationKind.XdgAutostart, StartupLocationKind.SystemdUnit]
        : [StartupLocationKind.RegistryRun, StartupLocationKind.StartupFolder, StartupLocationKind.StoreApp];

    /// <summary>Search (name, publisher, command), on/off, impact, location and scope; sort order.</summary>
    public FilterViewModel Filter { get; }

    public ObservableCollection<StartupEntryViewModel> Entries { get; } = [];

    public ObservableCollection<StartupEntryViewModel> VisibleEntries { get; } = [];

    public ObservableCollection<ProcessViewModel> Processes { get; } = [];

    [ObservableProperty]
    public partial int SelectedTab { get; set; }

    [ObservableProperty]
    public partial bool ShowOsComponents { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BoostNowCommand), nameof(StartWorkModeCommand), nameof(StopModeCommand))]
    public partial bool IsBoosting { get; private set; }

    /// <summary>Game mode is switched from Settings; this page only shows it and runs work mode.</summary>
    public BoostProfile? ActiveMode => _modes.ActiveMode;

    public string StartupSummary
    {
        get
        {
            var enabled = Entries.Where(e => e.IsEnabled).ToList();
            var seconds = enabled.Sum(e => e.Entry.EstimatedBootDelay?.TotalSeconds ?? 0);
            return Localization.Format("Performance.StartupSummary", enabled.Count, Entries.Count, seconds);
        }
    }

    public string? StartupStatus => _startupStatus is null ? null : Localization.Render(_startupStatus);

    public string? BoostStatus => _boostStatus is null ? null : Localization.Render(_boostStatus);

    public string ModeText => ActiveMode switch
    {
        BoostProfile.Game => T("Performance.GameModeFromSettings"),
        { } mode => Localization.Format("Performance.ModeActive", T($"Performance.Mode.{mode}"), _modes.LastResult?.SuspendedServices.Count ?? 0),
        _ => T("Performance.ModeInactive"),
    };

    public bool ShowImpact => _settings.Current.Booster.ShowStartupImpact;

    public void Activate()
    {
        if (_loaded)
            return;
        _loaded = true;
        _ = RefreshAsync();
    }

    public void Deactivate()
    {
    }

    public void OnNavigatedWithAction(string action)
    {
        if (action != "boost")
            return;
        SelectedTab = 1;
        if (BoostNowCommand.CanExecute(null))
            BoostNowCommand.Execute(null);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var entries = await _startup.GetEntriesAsync(ShowOsComponents);
            Entries.Clear();
            foreach (var entry in entries.Where(e => ShownKinds.Contains(e.Location)))
                Entries.Add(new StartupEntryViewModel(entry, Localization, ToggleAsync));
            ApplyFilter();
            await RefreshProcessesAsync();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(StartupSummary));
        }
    }

    partial void OnShowOsComponentsChanged(bool value) => _ = RefreshAsync();

    private async Task<bool> ToggleAsync(StartupEntryViewModel item, bool enabled)
    {
        try
        {
            await EnsureRestorePointAsync();
            var updated = await _startup.SetEnabledAsync(item.Entry, enabled);
            item.Update(updated);
            _startupStatus = new LocalizedMessage(enabled ? "Performance.Enabled" : "Performance.Disabled", item.Name);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Even administrators are refused: the owning program protects the entry (e.g. antivirus self-protection).
            _startupStatus = new LocalizedMessage("Performance.ToggleProtected", item.Name);
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException)
        {
            _startupStatus = new LocalizedMessage("Common.ErrorDetail", ex.Message);
            return false;
        }
        finally
        {
            OnPropertyChanged(nameof(StartupStatus));
            OnPropertyChanged(nameof(StartupSummary));
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(StartupEntryViewModel? item)
    {
        if (item is null || !item.Entry.CanRemove)
            return;
        if (!await _dialogs.ConfirmAsync(T("Common.Remove"), Localization.Format("Performance.RemoveConfirm", item.Name)))
            return;

        await EnsureRestorePointAsync();
        var (entry, result) = await _safety.QuarantineAndDeleteAsync(SafetyOperation.StartupChange, item.Name, _startup.GetArtifacts(item.Entry));
        if (result.HasFailures || result.Count(ItemOutcome.Excluded) > 0)
        {
            _startupStatus = result.Items.FirstOrDefault(i => i.Outcome != ItemOutcome.Succeeded)?.Message ?? new LocalizedMessage("Performance.RemoveFailed", item.Name);
        }
        else
        {
            Entries.Remove(item);
            VisibleEntries.Remove(item);
            _startupStatus = new LocalizedMessage(entry is null ? "Performance.Removed" : "Performance.RemovedQuarantined", item.Name);
        }

        OnPropertyChanged(nameof(StartupStatus));
        OnPropertyChanged(nameof(StartupSummary));
    }

    private bool CanBoost() => !IsBoosting;

    [RelayCommand(CanExecute = nameof(CanBoost))]
    private async Task BoostNowAsync()
    {
        IsBoosting = true;
        try
        {
            await using var session = await _booster.BoostAsync(_modes.Options(BoostProfile.Quick));
            _boostStatus = new LocalizedMessage("Performance.BoostResult", Localization.FormatBytes(session.Result.BytesReleased), session.Result.ProcessesTrimmed);
            await RefreshProcessesAsync();
        }
        finally
        {
            IsBoosting = false;
            OnPropertyChanged(nameof(BoostStatus));
        }
    }

    private bool CanStartMode() => !IsBoosting && ActiveMode is null;

    [RelayCommand(CanExecute = nameof(CanStartMode))]
    private async Task StartWorkModeAsync()
    {
        IsBoosting = true;
        try
        {
            await _modes.StartAsync(BoostProfile.Work);
            if (_modes.LastResult is { } result)
                _boostStatus = new LocalizedMessage("Performance.BoostResult", Localization.FormatBytes(result.BytesReleased), result.ProcessesTrimmed);
        }
        finally
        {
            IsBoosting = false;
            OnPropertyChanged(nameof(BoostStatus));
            OnPropertyChanged(nameof(ModeText));
        }
    }

    private bool CanStopMode() => !IsBoosting && ActiveMode == BoostProfile.Work;

    [RelayCommand(CanExecute = nameof(CanStopMode))]
    private async Task StopModeAsync()
    {
        IsBoosting = true;
        try
        {
            await _modes.StopAsync();
            _boostStatus = new LocalizedMessage("Performance.ModeStopped");
        }
        finally
        {
            IsBoosting = false;
            OnPropertyChanged(nameof(BoostStatus));
        }
    }

    private void OnModesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ActiveMode));
        OnPropertyChanged(nameof(ModeText));
        StartWorkModeCommand.NotifyCanExecuteChanged();
        StopModeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task RefreshProcessesAsync()
    {
        var processes = await _booster.GetProcessesAsync();
        Processes.Clear();
        foreach (var process in processes.Take(ProcessLimit))
            Processes.Add(new ProcessViewModel(process, Localization));
    }

    private async Task EnsureRestorePointAsync()
    {
        if (_restorePointTaken)
            return;
        _restorePointTaken = true;
        await _safety.PrepareAsync(SafetyOperation.StartupChange, T("Performance.RestorePointDescription"));
    }

    /// <summary>
    /// Filters and sorts the list. Entries are first put in name order, so rows that tie on the chosen key (same
    /// status, same impact) stay alphabetical; the sort is stable.
    /// </summary>
    private void ApplyFilter() =>
        Filter.ApplyTo(
            VisibleEntries,
            Entries.OrderBy(e => e.Name, StringComparer.Create(Localization.CurrentCulture, ignoreCase: true)).ToList(),
            e => new FilterItem($"{e.Name} {e.Entry.Publisher} {e.Entry.Command}", null, null, [e.Entry.Impact.ToString(), e.Entry.Location.ToString(), e.Entry.Scope.ToString()], e.IsEnabled),
            static (e, sort) => sort switch
            {
                NameSort => e.Name,
                StatusSort => e.IsEnabled ? 1 : 0,
                "publisher" => e.Entry.Publisher,
                "delay" => e.Entry.EstimatedBootDelay,
                _ => (int)e.Entry.Impact,
            });

    protected override void OnLanguageChanged()
    {
        Filter.Refresh();
        OnPropertyChanged(nameof(StatusSortText));
        OnPropertyChanged(nameof(NameSortText));
        OnPropertyChanged(nameof(ImpactSortText));
        foreach (var entry in Entries)
            entry.Refresh();
        foreach (var process in Processes)
            process.Refresh();
        OnPropertyChanged(nameof(StartupSummary));
        OnPropertyChanged(nameof(StartupStatus));
        OnPropertyChanged(nameof(BoostStatus));
        OnPropertyChanged(nameof(ModeText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _modes.PropertyChanged -= OnModesChanged;
        base.Dispose(disposing);
    }
}

public sealed partial class StartupEntryViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Func<StartupEntryViewModel, bool, Task<bool>> _toggle;
    private bool _updating;

    public StartupEntryViewModel(StartupEntry entry, ILocalizationService localization, Func<StartupEntryViewModel, bool, Task<bool>> toggle)
    {
        Entry = entry;
        _localization = localization;
        _toggle = toggle;
        IsEnabled = entry.IsEnabled;
    }

    public StartupEntry Entry { get; private set; }

    public string Name => Entry.Name;

    public string Publisher => Entry.Publisher ?? _localization["Performance.UnknownPublisher"];

    /// <summary>Kind and scope; services and Store apps also name the service or package, so a service whose display name
    /// matches an app (e.g. "ChatGPT") is not mistaken for the app itself.</summary>
    public string LocationText => _localization.Format(
        "Performance.Location",
        Entry.Location is StartupLocationKind.Service or StartupLocationKind.StoreApp
            ? $"{_localization[$"Performance.LocationKind.{Entry.Location}"]} ({Entry.LocationDetail})"
            : _localization[$"Performance.LocationKind.{Entry.Location}"],
        _localization[$"Performance.Scope.{Entry.Scope}"]);

    public string ImpactText => _localization[$"Enums.StartupImpact.{Entry.Impact}"];

    public bool IsHighImpact => Entry.Impact == StartupImpact.High;

    public bool IsMediumImpact => Entry.Impact == StartupImpact.Medium;

    public string DelayText => Entry.EstimatedBootDelay is { } delay ? _localization.Format("Performance.Delay", delay.TotalSeconds) : string.Empty;

    public bool CanToggle => Entry.CanToggle;

    /// <summary>The owning program blocks changes (shown as a badge; change it from that program's own settings).</summary>
    public bool IsProtected => Entry.IsProtected;

    public bool CanRemove => Entry.CanRemove;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_updating || value == Entry.IsEnabled)
            return;
        _ = ApplyAsync(value);
    }

    private async Task ApplyAsync(bool value)
    {
        if (!await _toggle(this, value))
        {
            _updating = true;
            IsEnabled = Entry.IsEnabled; // revert the switch
            _updating = false;
        }
    }

    public void Update(StartupEntry entry)
    {
        Entry = entry;
        _updating = true;
        IsEnabled = entry.IsEnabled;
        _updating = false;
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class ProcessViewModel(ProcessSnapshot process, ILocalizationService localization) : ObservableObject
{
    public ProcessSnapshot Process { get; } = process;

    public string Name => Process.Name;

    public string MemoryText => localization.FormatBytes(Process.WorkingSetBytes);

    public string CpuText => (Process.CpuPercent / 100).ToString("P1", localization.CurrentCulture);

    public bool IsProtected => Process.IsCritical;

    public void Refresh() => OnPropertyChanged(string.Empty);
}
