// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Junk;

/// <summary>Pages that react to an action requested together with navigation (e.g. dashboard "Quick scan").</summary>
public interface INavigationTarget
{
    void OnNavigatedWithAction(string action);
}

/// <summary>Junk cleaner: grouped, risk-labelled categories → scan (streamed) → review → clean → automatic rescan.</summary>
public sealed partial class JunkViewModel : LocalizedViewModelBase, IActivatable, INavigationTarget
{
    private const int ProblemLimit = 100;

    private readonly IJunkCleanerService _cleaner;
    private readonly ISettingsService _settings;
    private readonly SettingsEditor _editor;
    private readonly IDialogService _dialogs;
    private readonly RestartBannerViewModel _restart;
    private readonly ICleanupHistory _history;
    private HashSet<string> _offeredIds = [];
    private LocalizedMessage? _result;

    public JunkViewModel(
        IJunkCleanerService cleaner,
        ISettingsService settings,
        SettingsEditor editor,
        IDialogService dialogs,
        ICleanupHistory history,
        RestartBannerViewModel restart,
        ILocalizationService localization)
        : base(localization)
    {
        _restart = restart;
        _cleaner = cleaner;
        _settings = settings;
        _editor = editor;
        _dialogs = dialogs;
        _history = history;
        _settings.SettingsChanged += OnSettingsChanged;
        Filter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Risk", [.. Enum.GetValues<JunkRisk>().Select(r => new FilterChipSpec(r.ToString(), $"Enums.JunkRisk.{r}"))]),
                new("Filter.Group.Findings", [new FilterChipSpec("found", "Filter.Findings.Found"), new FilterChipSpec("empty", "Filter.Findings.Empty")]),
            ],
            Sorts = [new("default", "Filter.Sort.Default"), new("size", "Filter.Sort.Size"), new("name", "Filter.Sort.Name"), new("risk", "Filter.Sort.Risk")],
        }, localization);
        Filter.Changed += (_, _) => ApplyFilter();
        BuildCategories();
    }

    /// <summary>Search (name, description), size found, risk, findings, ticked; sort order within each group.</summary>
    public FilterViewModel Filter { get; }

    public ObservableCollection<JunkGroupViewModel> Groups { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(CleanCommand))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(CleanCommand), nameof(ScanCommand))]
    public partial bool IsCleaning { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedText))]
    [NotifyCanExecuteChangedFor(nameof(CleanCommand))]
    public partial bool HasScanned { get; private set; }

    public bool IsBusy => IsScanning || IsCleaning;

    public IEnumerable<JunkCategoryViewModel> AllCategories => Groups.SelectMany(g => g.Categories);

    public long SelectedBytes => AllCategories.Where(c => c.IsChecked).Sum(c => c.SizeBytes);

    public string SelectedText => HasScanned
        ? Localization.Format("Junk.SelectedSummary", Localization.FormatBytes(SelectedBytes), AllCategories.Count(c => c.IsChecked && c.SizeBytes > 0))
        : T("Junk.NotScanned");

    public string? ResultText => _result is null ? null : Localization.Render(_result);

    public bool HasProblems => Problems.Count > 0;

    public void Activate()
    {
    }

    public void Deactivate()
    {
    }

    public void OnNavigatedWithAction(string action)
    {
        if (action == "scan" && !IsBusy && ScanCommand.CanExecute(null))
            ScanCommand.Execute(null);
    }

    private bool CanScan() => !IsCleaning;

    [RelayCommand(CanExecute = nameof(CanScan), IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        IsScanning = true;
        foreach (var category in AllCategories)
            category.Reset();
        var categories = AllCategories.ToDictionary(c => c.Id);
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = Localization.Format("Junk.ScanProgress", p.ItemsProcessed, p.ItemsTotal ?? 0);
        });

        try
        {
            await foreach (var result in _cleaner.ScanAsync(categories.Keys.ToHashSet(), progress, cancellationToken))
            {
                if (categories.TryGetValue(result.Category.Id, out var vm))
                    vm.SetResult(result);
                RefreshTotals();
            }

            HasScanned = true;
        }
        catch (OperationCanceledException)
        {
            _result = new LocalizedMessage("Messages.OperationCancelled");
        }
        finally
        {
            IsScanning = false;
            ProgressText = null;
            ProgressPercent = null;
            RefreshTotals();
            ApplyFilter();
        }
    }

    private bool CanClean() => HasScanned && !IsBusy && SelectedBytes > 0;

    [RelayCommand(CanExecute = nameof(CanClean))]
    private async Task CleanAsync()
    {
        var selected = AllCategories.Where(c => c.IsChecked && c.Result is not null).ToList();
        var items = selected.SelectMany(c => c.Result!.Items).ToList();
        if (items.Count == 0)
            return;

        if (_settings.Current.JunkCleaner.ConfirmBeforeCleaning
            && !await _dialogs.ConfirmAsync(T("Common.Clean"), Localization.Format("Junk.CleanConfirm", Localization.FormatBytes(items.Sum(i => i.SizeBytes)), selected.Count)))
            return;

        IsCleaning = true;
        Problems.Clear();
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = Localization.Format("Junk.CleanProgress", p.ItemsProcessed, p.ItemsTotal ?? 0, Localization.FormatBytes(p.BytesProcessed));
        });

        try
        {
            var batch = await _cleaner.CleanAsync(items, progress);
            var skipped = batch.Items.Count - batch.Count(ItemOutcome.Succeeded) - batch.Count(ItemOutcome.ScheduledForReboot);
            if (batch.Count(ItemOutcome.ScheduledForReboot) > 0)
                _restart.Request(RestartReason.PendingDeletes);
            _result = skipped == 0
                ? new LocalizedMessage("Messages.CleanCompleted", Localization.FormatBytes(batch.BytesFreed))
                : new LocalizedMessage("Messages.CleanPartial", Localization.FormatBytes(batch.BytesFreed), skipped);

            foreach (var problem in batch.Items.Where(i => i.Outcome is not (ItemOutcome.Succeeded or ItemOutcome.NotFound)).Take(ProblemLimit))
                Problems.Add($"{problem.Target} — {(problem.Message is { } m ? Localization.Render(m) : T($"Files.Outcome.{problem.Outcome}"))}");
        }
        finally
        {
            IsCleaning = false;
            ProgressText = null;
            ProgressPercent = null;
            OnPropertyChanged(nameof(ResultText));
            OnPropertyChanged(nameof(HasProblems));
        }

        // Show what is left (locked files, items created meanwhile).
        await ScanCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void SelectAll() => SetAll(_ => true);

    [RelayCommand]
    private void SelectNone() => SetAll(_ => false);

    [RelayCommand]
    private void SelectRecommended() => SetAll(c => c.Category.EnabledByDefault);

    private void SetAll(Func<JunkCategoryViewModel, bool> rule)
    {
        foreach (var category in AllCategories)
            category.IsChecked = rule(category);
    }

    private void BuildCategories()
    {
        var categories = _cleaner.Categories;
        _offeredIds = categories.Select(c => c.Id).ToHashSet();
        Groups.Clear();
        foreach (var group in categories.GroupBy(c => c.Group).OrderBy(g => g.Key))
        {
            var groupVm = new JunkGroupViewModel(group.Key, Localization);
            foreach (var category in group)
                groupVm.Categories.Add(new JunkCategoryViewModel(category, _cleaner.IsEnabled(category), Localization, OnCategoryToggled));
            Groups.Add(groupVm);
        }

        HasScanned = false;
        RefreshTotals();
        ApplyFilter();
    }

    /// <summary>Filters every group's categories; a group with nothing left is hidden.</summary>
    private void ApplyFilter()
    {
        var order = AllCategories.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        int visible = 0, total = 0;
        foreach (var group in Groups)
        {
            Filter.ApplyTo(
                group.VisibleCategories,
                group.Categories,
                c => new FilterItem($"{c.Name} {c.Description}", c.IsScanned ? c.SizeBytes : null, null,
                    [c.Category.Risk.ToString(), .. c.IsScanned ? [c.HasItems ? "found" : "empty"] : Array.Empty<string>()], c.IsChecked),
                (c, sort) => sort switch
                {
                    "size" => c.SizeBytes,
                    "name" => c.Name,
                    "risk" => (int)c.Category.Risk,
                    _ => -order[c], // descending by default: catalog order
                });
            group.RaiseVisibility();
            visible += group.VisibleCategories.Count;
            total += group.Categories.Count;
        }

        Filter.SetCounts(visible, total);
    }

    private void OnCategoryToggled(JunkCategoryViewModel category)
    {
        _editor.Enqueue(SettingsSection.JunkCleaner, s => s.JunkCleaner.CategoryOverrides[category.Id] = category.IsChecked);
        RefreshTotals();
    }

    private void RefreshTotals()
    {
        foreach (var group in Groups)
            group.Refresh();
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SelectedText));
        CleanCommand.NotifyCanExecuteChanged();
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        // Rebuild only when the offered set changes (gates toggled), so scan results survive checkbox edits.
        if (!e.Changed(SettingsSection.JunkCleaner) || IsBusy)
            return;
        var ids = _cleaner.Categories.Select(c => c.Id).ToHashSet();
        if (!ids.SetEquals(_offeredIds))
            BuildCategories();
    }

    protected override void OnLanguageChanged()
    {
        Filter.Refresh();
        foreach (var group in Groups)
        {
            group.Refresh();
            foreach (var category in group.Categories)
                category.Refresh();
        }

        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(ResultText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _settings.SettingsChanged -= OnSettingsChanged;
        base.Dispose(disposing);
    }
}

public sealed partial class JunkGroupViewModel(JunkGroup group, ILocalizationService localization) : ObservableObject
{
    public JunkGroup Group { get; } = group;

    public ObservableCollection<JunkCategoryViewModel> Categories { get; } = [];

    /// <summary><see cref="Categories"/> that pass the page filter.</summary>
    public ObservableCollection<JunkCategoryViewModel> VisibleCategories { get; } = [];

    public bool HasVisibleCategories => VisibleCategories.Count > 0;

    public void RaiseVisibility() => OnPropertyChanged(nameof(HasVisibleCategories));

    public string Title => localization[$"Junk.Groups.{Group}"];

    public string TotalText => Categories.Any(c => c.IsScanned) ? localization.FormatBytes(Categories.Sum(c => c.SizeBytes)) : string.Empty;

    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TotalText));
    }
}

public sealed partial class JunkCategoryViewModel : ObservableObject
{
    private const int ItemPreviewLimit = 200;

    private readonly ILocalizationService _localization;
    private readonly Action<JunkCategoryViewModel> _toggled;
    private bool _initializing = true;

    public JunkCategoryViewModel(JunkCategory category, bool isChecked, ILocalizationService localization, Action<JunkCategoryViewModel> toggled)
    {
        Category = category;
        _localization = localization;
        _toggled = toggled;
        IsChecked = isChecked;
        _initializing = false;
    }

    public JunkCategory Category { get; }

    public string Id => Category.Id;

    public string Name => _localization.Render(Category.Name);

    public string Description => _localization.Render(Category.Description);

    public string RiskText => _localization[$"Enums.JunkRisk.{Category.Risk}"];

    public bool IsModerateRisk => Category.Risk == JunkRisk.Moderate;

    public bool IsHighRisk => Category.Risk == JunkRisk.High;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(CountText), nameof(WarningText), nameof(IsScanned), nameof(SizeBytes), nameof(HasItems))]
    public partial JunkCategoryResult? Result { get; private set; }

    public bool IsScanned => Result is not null;

    public long SizeBytes => Result?.TotalBytes ?? 0;

    public bool HasItems => Result is { Items.Count: > 0 };

    public string SizeText => Result is null ? "—" : _localization.FormatBytes(Result.TotalBytes);

    public string CountText => Result is null ? string.Empty : _localization.Plural("Plural.Items", Result.Items.Count);

    public string? WarningText => Result is { Warnings.Count: > 0 } r ? string.Join(" ", r.Warnings.Select(_localization.Render)) : null;

    public IReadOnlyList<JunkItemViewModel> Items => Result is null
        ? []
        : Result.Items.OrderByDescending(i => i.SizeBytes).Take(ItemPreviewLimit).Select(i => new JunkItemViewModel(i.Path, _localization.FormatBytes(i.SizeBytes))).ToArray();

    public void SetResult(JunkCategoryResult result)
    {
        Result = result;
        OnPropertyChanged(nameof(Items));
    }

    public void Reset()
    {
        Result = null;
        OnPropertyChanged(nameof(Items));
    }

    partial void OnIsCheckedChanged(bool value)
    {
        if (!_initializing)
            _toggled(this);
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed record JunkItemViewModel(string Path, string SizeText);
