// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.ViewModels.Uninstaller;

public enum AppSortOrder
{
    Name,
    Size,
    InstallDate,
    Publisher,
}

/// <summary>
/// Uninstaller page: batch uninstall through each app's own uninstaller, optional force removal of a broken
/// registration (restore point + quarantined registry key), then a leftover review where only high-confidence
/// remnants are pre-checked. Every removal goes through the safety engine, so it is restorable from the Backups page.
/// </summary>
public sealed partial class UninstallerViewModel : LocalizedViewModelBase, IActivatable
{
    private static readonly TimeSpan UninstallerTimeout = TimeSpan.FromMinutes(15);

    private readonly IPlatformUninstaller _uninstaller;
    private readonly IPlatformLeftoverScanner _leftovers;
    private readonly ISafetyEngine _safety;
    private readonly IExclusionPolicy _exclusions;
    private readonly IDialogService _dialogs;
    private readonly RestartBannerViewModel _restart;
    private readonly IShellService _shell;
    private readonly ICleanupHistory _history;
    private readonly ForceUninstallServices _force;
    private readonly List<InstalledAppViewModel> _all = [];
    private LocalizedMessage? _status;
    private bool _loaded;

    public UninstallerViewModel(
        IPlatformUninstaller uninstaller,
        IPlatformLeftoverScanner leftovers,
        IPlatformForceUninstaller forceUninstaller,
        IPlatformFileOperations files,
        IPlatformRegistryBrowser registry,
        ISafetyEngine safety,
        IExclusionPolicy exclusions,
        IDialogService dialogs,
        IShellService shell,
        ICleanupHistory history,
        RestartBannerViewModel restart,
        ILocalizationService localization)
        : base(localization)
    {
        _restart = restart;
        _force = new ForceUninstallServices(uninstaller, forceUninstaller, safety, files, registry, exclusions, dialogs, shell, history, restart);
        _uninstaller = uninstaller;
        _leftovers = leftovers;
        _safety = safety;
        _exclusions = exclusions;
        _dialogs = dialogs;
        _shell = shell;
        _history = history;

        AppFilter = new FilterViewModel(new FilterSpec
        {
            Search = false, // the page's own search box (name, publisher)
            Size = true,
            DateLabelKey = "Filter.Date.Installed",
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.AppKind", [new FilterChipSpec("Desktop", "Uninstaller.Kind.Desktop"), new FilterChipSpec("Store", "Uninstaller.Kind.Store")]),
                new("Filter.Group.Architecture", [.. new[] { AppArchitecture.X64, AppArchitecture.X86, AppArchitecture.Arm64 }.Select(a => new FilterChipSpec(a.ToString(), $"Filter.Arch.{a}"))]),
            ],
        }, localization);
        AppFilter.Changed += (_, _) => ApplyFilter();
        LeftoverFilter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Confidence", [.. Enum.GetValues<LeftoverConfidence>().Reverse().Select(c => new FilterChipSpec(c.ToString(), $"Uninstaller.Confidence.{c}"))]),
                new("Filter.Group.Kind", [.. new[] { ArtifactKind.File, ArtifactKind.Directory, ArtifactKind.RegistryKey, ArtifactKind.RegistryValue, ArtifactKind.Service, ArtifactKind.ScheduledTask }
                    .Select(k => new FilterChipSpec(k.ToString(), $"Uninstaller.ArtifactKind.{k}"))]),
            ],
            Sorts = [new("confidence", "Filter.Sort.Confidence"), new("size", "Filter.Sort.Size"), new("location", "Filter.Sort.Location")],
        }, localization);
        LeftoverFilter.Changed += (_, _) => ApplyLeftoverFilter();
        Leftovers.CollectionChanged += (_, _) => ApplyLeftoverFilter();

        SortOrders = Enum.GetValues<AppSortOrder>().Select(s => new Choice(s, () => T($"Uninstaller.Sort.{s}"))).ToArray();
        SelectedSort = SortOrders[0];
    }

    /// <summary>Size, install date, desktop/Store, architecture, ticked (search and sort are the page's own controls).</summary>
    public FilterViewModel AppFilter { get; }

    /// <summary>Search, size, confidence, kind, ticked; sort order of the leftover review.</summary>
    public FilterViewModel LeftoverFilter { get; }

    public ObservableCollection<LeftoverItemViewModel> VisibleLeftovers { get; } = [];

    private void ApplyLeftoverFilter() =>
        LeftoverFilter.ApplyTo(
            VisibleLeftovers,
            Leftovers,
            static l => new FilterItem($"{l.Location} {l.AppName} {l.ReasonText}", l.Leftover.SizeBytes, null,
                [l.Leftover.Confidence.ToString(), l.Leftover.Artifact.Kind.ToString()], l.IsChecked),
            static (l, sort) => sort switch
            {
                "size" => l.Leftover.SizeBytes,
                "location" => l.Location,
                _ => (int)l.Leftover.Confidence,
            });

    private static FilterItem Describe(InstalledAppViewModel app) => new(
        app.Name,
        app.App.EstimatedSizeBytes is > 0 ? app.App.EstimatedSizeBytes : null,
        app.App.InstallDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime(),
        [app.IsStoreApp ? "Store" : "Desktop", app.App.Architecture.ToString()],
        app.IsSelected);

    public ObservableCollection<InstalledAppViewModel> VisibleApps { get; } = [];

    public ObservableCollection<LeftoverItemViewModel> Leftovers { get; } = [];

    public IReadOnlyList<Choice> SortOrders { get; }

    [ObservableProperty]
    public partial string? SearchText { get; set; }

    [ObservableProperty]
    public partial Choice SelectedSort { get; set; }

    [ObservableProperty]
    public partial bool ShowSystemComponents { get; set; }

    [ObservableProperty]
    public partial bool SilentUninstall { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand), nameof(ForceUninstallSelectedCommand), nameof(RemoveLeftoversCommand), nameof(RefreshCommand))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand), nameof(ForceUninstallSelectedCommand), nameof(RemoveLeftoversCommand), nameof(RefreshCommand))]
    public partial bool IsWorking { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    public bool IsBusy => IsLoading || IsWorking;

    public bool HasLeftovers => Leftovers.Count > 0;

    public string SummaryText => Localization.Format(
        "Uninstaller.Summary",
        _all.Count,
        Localization.FormatBytes(_all.Sum(a => a.App.EstimatedSizeBytes ?? 0)));

    public string SelectionText
    {
        get
        {
            var selected = _all.Where(a => a.IsSelected).ToList();
            return Localization.Format("Uninstaller.Selected", selected.Count, Localization.FormatBytes(selected.Sum(a => a.App.EstimatedSizeBytes ?? 0)));
        }
    }

    public string LeftoverSummary
    {
        get
        {
            var marked = Leftovers.Where(l => l.IsChecked).ToList();
            return Localization.Format("Uninstaller.LeftoverSummary", Leftovers.Count, marked.Count, Localization.FormatBytes(marked.Sum(l => l.Leftover.SizeBytes)));
        }
    }

    public string? StatusText => _status is null ? null : Localization.Render(_status);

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

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var apps = await _uninstaller.GetInstalledAppsAsync(ShowSystemComponents);
            _all.Clear();
            _all.AddRange(apps.Select(a => new InstalledAppViewModel(a, Localization, OnSelectionChanged)));
            ApplyFilter();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsLoading = false;
            RaiseSummary();
        }
    }

    [RelayCommand]
    private void SelectAllVisible()
    {
        foreach (var app in VisibleApps)
            app.SetSelectedSilently(true);
        OnSelectionChanged();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var app in _all)
            app.SetSelectedSilently(false);
        OnSelectionChanged();
    }

    [RelayCommand]
    private void Reveal(string? path)
    {
        if (!string.IsNullOrEmpty(path))
            _shell.Reveal(path);
    }

    private bool CanUninstall() => !IsBusy && ForceUninstall is null && _all.Any(a => a.IsSelected);

    [RelayCommand(CanExecute = nameof(CanUninstall), IncludeCancelCommand = true)]
    private async Task UninstallAsync(CancellationToken cancellationToken)
    {
        var selected = _all.Where(a => a.IsSelected).ToList();
        var message = selected.Count == 1
            ? Localization.Format("Uninstaller.ConfirmOne", selected[0].Name)
            : Localization.Format("Uninstaller.ConfirmMany", selected.Count);
        if (await _dialogs.ConfirmAsync(T("Uninstaller.Uninstall"), message))
            await RunAsync(selected, cancellationToken);
    }

    /// <summary>Exactly one program at a time: every forced removal gets its own review.</summary>
    private bool CanForceUninstall() => !IsBusy && ForceUninstall is null && _all.Count(a => a.IsSelected) == 1;

    /// <summary>Opens the force-uninstall wizard for the selected program (nothing happens before its review).</summary>
    [RelayCommand(CanExecute = nameof(CanForceUninstall))]
    private void ForceUninstallSelected()
    {
        var item = _all.Single(a => a.IsSelected);
        SetStatus(null);
        ForceUninstall = new ForceUninstallViewModel(item.App, _force, Localization, SilentUninstall, removed => OnForceClosed(item, removed));
    }

    /// <summary>The open force-uninstall wizard, shown instead of the program list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForceMode))]
    [NotifyCanExecuteChangedFor(nameof(ForceUninstallSelectedCommand), nameof(UninstallCommand))]
    public partial ForceUninstallViewModel? ForceUninstall { get; private set; }

    public bool IsForceMode => ForceUninstall is not null;

    /// <summary>A normal uninstall failed: point at "Force uninstall".</summary>
    [ObservableProperty]
    public partial bool ShowForceHint { get; private set; }

    private void OnForceClosed(InstalledAppViewModel item, bool removed)
    {
        ForceUninstall?.Dispose();
        ForceUninstall = null;
        if (removed)
        {
            _all.Remove(item);
            VisibleApps.Remove(item);
            SetStatus(new LocalizedMessage("Uninstaller.ForceDone", item.Name));
        }

        RaiseSummary();
        _ = RefreshAsync();
    }

    private async Task RunAsync(List<InstalledAppViewModel> apps, CancellationToken cancellationToken)
    {
        IsWorking = true;
        SetStatus(null);
        var removed = 0;
        var failed = new List<LocalizedMessage>();
        var progress = new Progress<OperationProgress>(p => ProgressText = Localization.Format(p.StageKey, p.CurrentItem));
        try
        {
            foreach (var item in apps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var options = new UninstallOptions(SilentUninstall, ForceRemoval: false, ScanLeftoversAfterwards: true, UninstallerTimeout);
                var result = await _uninstaller.UninstallAsync(item.App, options, progress, cancellationToken);
                if (!result.RegistrationRemoved)
                {
                    failed.Add(result.Message ?? new LocalizedMessage("Uninstaller.Failed", item.Name));
                    continue;
                }

                removed++;
                _all.Remove(item);
                VisibleApps.Remove(item);
                if (result.RegistrationRemoved && result.Message is { } note)
                {
                    SetStatus(note); // e.g. reboot required
                    if (note.Key == "Uninstaller.RebootRequired")
                        _restart.Request(RestartReason.Uninstall);
                }

                ProgressText = T("Progress.Stage.SearchingLeftovers");
                foreach (var leftover in await _leftovers.ScanAsync(item.App, _exclusions, cancellationToken: cancellationToken))
                    Leftovers.Add(new LeftoverItemViewModel(leftover, item.Name, Localization, OnLeftoverChanged));
                RaiseSummary();
            }

            ShowForceHint = failed.Count > 0;
            SetStatus(failed.Count switch
            {
                0 => _status ?? new LocalizedMessage("Uninstaller.Done", removed),
                1 when removed == 0 => failed[0],
                _ => new LocalizedMessage("Uninstaller.DonePartial", removed, failed.Count),
            });
        }
        catch (OperationCanceledException)
        {
            SetStatus(new LocalizedMessage("Messages.OperationCancelled"));
        }
        finally
        {
            IsWorking = false;
            ProgressText = null;
            RaiseSummary();
        }
    }

    private bool CanRemoveLeftovers() => !IsBusy && Leftovers.Any(l => l.IsChecked);

    [RelayCommand(CanExecute = nameof(CanRemoveLeftovers))]
    private async Task RemoveLeftoversAsync()
    {
        var marked = Leftovers.Where(l => l.IsChecked).ToList();
        if (!await _dialogs.ConfirmAsync(
                T("Uninstaller.RemoveLeftovers"),
                Localization.Format("Uninstaller.RemoveLeftoversConfirm", marked.Count, Localization.FormatBytes(marked.Sum(l => l.Leftover.SizeBytes)))))
            return;

        IsWorking = true;
        try
        {
            var description = Localization.Format("Uninstaller.LeftoversOf", string.Join(", ", marked.Select(l => l.AppName).Distinct()));
            if (marked.Any(l => l.Leftover.Artifact.Kind is not (ArtifactKind.File or ArtifactKind.Directory)))
            {
                ProgressText = T("Progress.Stage.CreatingRestorePoint");
                await _safety.PrepareAsync(SafetyOperation.LeftoverRemoval, description);
            }

            var progress = new Progress<OperationProgress>(p => ProgressText = Localization.Format(p.StageKey, p.CurrentItem));
            var (entry, result) = await _safety.QuarantineAndDeleteAsync(
                SafetyOperation.LeftoverRemoval, description, marked.Select(l => l.Leftover.Artifact).ToArray(), progress);

            var succeeded = result.Items.Where(i => i.Outcome == ItemOutcome.Succeeded).Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in marked.Where(l => succeeded.Contains(l.Leftover.Artifact.Location)))
                Leftovers.Remove(item);

            var skipped = result.Items.Count - succeeded.Count;
            var bytes = marked.Where(l => succeeded.Contains(l.Leftover.Artifact.Location)).Sum(l => l.Leftover.SizeBytes);
            SetStatus(skipped == 0
                ? new LocalizedMessage(entry is null ? "Uninstaller.LeftoversRemoved" : "Uninstaller.LeftoversQuarantined", succeeded.Count, Localization.FormatBytes(bytes))
                : new LocalizedMessage("Uninstaller.LeftoversPartial", succeeded.Count, skipped));
            await _history.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.Uninstaller, bytes, succeeded.Count, skipped));
        }
        finally
        {
            IsWorking = false;
            ProgressText = null;
            RaiseSummary();
        }
    }

    [RelayCommand]
    private void DismissLeftovers()
    {
        Leftovers.Clear();
        RaiseSummary();
    }

    partial void OnSearchTextChanged(string? value) => ApplyFilter();

    partial void OnSelectedSortChanged(Choice value) => ApplyFilter();

    partial void OnShowSystemComponentsChanged(bool value)
    {
        if (_loaded)
            _ = RefreshAsync();
    }

    private void ApplyFilter()
    {
        var query = SearchText?.Trim();
        IEnumerable<InstalledAppViewModel> apps = _all;
        if (!string.IsNullOrEmpty(query))
        {
            apps = apps.Where(a =>
                a.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                (a.App.Publisher?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false));
        }

        apps = (SelectedSort.Value as AppSortOrder? ?? AppSortOrder.Name) switch
        {
            AppSortOrder.Size => apps.OrderByDescending(a => a.App.EstimatedSizeBytes ?? -1),
            AppSortOrder.InstallDate => apps.OrderByDescending(a => a.App.InstallDate ?? DateOnly.MinValue),
            AppSortOrder.Publisher => apps.OrderBy(a => a.App.Publisher ?? "￿", StringComparer.CurrentCultureIgnoreCase),
            _ => apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        var visible = apps.Where(a => AppFilter.Matches(Describe(a))).ToList();
        AppFilter.SetCounts(visible.Count, _all.Count);
        VisibleApps.Clear();
        foreach (var app in visible)
            VisibleApps.Add(app);
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        UninstallCommand.NotifyCanExecuteChanged();
        ForceUninstallSelectedCommand.NotifyCanExecuteChanged();
    }

    private void OnLeftoverChanged()
    {
        OnPropertyChanged(nameof(LeftoverSummary));
        RemoveLeftoversCommand.NotifyCanExecuteChanged();
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HasLeftovers));
        OnSelectionChanged();
        OnLeftoverChanged();
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void OnLanguageChanged()
    {
        AppFilter.Refresh();
        LeftoverFilter.Refresh();
        Choice.RefreshAll(SortOrders);
        foreach (var app in _all)
            app.Refresh();
        foreach (var leftover in Leftovers)
            leftover.Refresh();
        ForceUninstall?.Refresh();
        RaiseSummary();
        OnPropertyChanged(nameof(StatusText));
    }
}

public sealed partial class InstalledAppViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _changed;
    private bool _isSelected;

    public InstalledAppViewModel(InstalledApp app, ILocalizationService localization, Action changed)
    {
        App = app;
        _localization = localization;
        _changed = changed;
    }

    public InstalledApp App { get; }

    public string Name => App.DisplayName;

    public string Details
    {
        get
        {
            var parts = new List<string> { App.Publisher ?? _localization["Performance.UnknownPublisher"] };
            if (!string.IsNullOrWhiteSpace(App.Version))
                parts.Add(App.Version);
            if (App.Architecture is AppArchitecture.X86 or AppArchitecture.Arm64)
                parts.Add(App.Architecture.ToString().ToLowerInvariant());
            return string.Join(" · ", parts);
        }
    }

    public string SizeText => App.EstimatedSizeBytes is { } size and > 0 ? _localization.FormatBytes(size) : string.Empty;

    public string DateText => App.InstallDate?.ToString("d", _localization.CurrentCulture) ?? string.Empty;

    public string KindText => _localization[$"Uninstaller.Kind.{App.Kind switch
    {
        AppPackageKind.Msix => "Store",
        AppPackageKind.Deb or AppPackageKind.Rpm or AppPackageKind.Pacman => "Package",
        AppPackageKind.Flatpak => "Flatpak",
        AppPackageKind.Snap => "Snap",
        AppPackageKind.AppImage => "AppImage",
        _ => "Desktop",
    }}"];

    public bool IsStoreApp => App.Kind == AppPackageKind.Msix;

    public string? InstallLocation => App.InstallLocation;

    public bool HasInstallLocation => !string.IsNullOrEmpty(App.InstallLocation);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                _changed();
        }
    }

    public void SetSelectedSilently(bool value)
    {
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class LeftoverItemViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _changed;

    public LeftoverItemViewModel(Leftover leftover, string appName, ILocalizationService localization, Action changed)
    {
        Leftover = leftover;
        AppName = appName;
        _localization = localization;
        _changed = changed;
        IsChecked = leftover.Confidence == LeftoverConfidence.High;
    }

    public Leftover Leftover { get; }

    public string AppName { get; }

    public string Location => Leftover.Artifact.ValueName is { } value ? $@"{Leftover.Artifact.Location}\{value}" : Leftover.Artifact.Location;

    public bool IsPath => Leftover.Artifact.Kind is ArtifactKind.File or ArtifactKind.Directory;

    public string KindText => _localization[$"Uninstaller.ArtifactKind.{Leftover.Artifact.Kind}"];

    public string ReasonText => _localization.Render(Leftover.MatchReason);

    public string ConfidenceText => _localization[$"Uninstaller.Confidence.{Leftover.Confidence}"];

    public bool IsHighConfidence => Leftover.Confidence == LeftoverConfidence.High;

    public bool IsLowConfidence => Leftover.Confidence == LeftoverConfidence.Low;

    public string SizeText => Leftover.SizeBytes > 0 ? _localization.FormatBytes(Leftover.SizeBytes) : string.Empty;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    partial void OnIsCheckedChanged(bool value) => _changed?.Invoke();

    public void Refresh() => OnPropertyChanged(string.Empty);
}
