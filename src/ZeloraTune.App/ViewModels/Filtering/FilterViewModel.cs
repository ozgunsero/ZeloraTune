// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.ViewModels.Filtering;

public enum DatePreset
{
    Any,
    Last7Days,
    Last30Days,
    OlderThan30Days,
    OlderThan90Days,
    OlderThan180Days,
    OlderThan365Days,
    Custom,
}

public enum CheckStateFilter
{
    All,
    Checked,
    Unchecked,
}

public enum SizeUnit
{
    KB,
    MB,
    GB,
}

/// <summary>What one list item looks like to the filter.</summary>
/// <param name="Text">Searchable text (name, path, publisher, reason…).</param>
/// <param name="Size">Size in bytes, if the item has one.</param>
/// <param name="DateUtc">The date the date filter applies to (modified, last used, installed…).</param>
/// <param name="Tags">Chip ids the item carries (one per chip group at most, usually).</param>
/// <param name="IsChecked">Selection state, for lists where the user ticks items.</param>
public readonly record struct FilterItem(string Text, long? Size = null, DateTime? DateUtc = null, IReadOnlyCollection<string>? Tags = null, bool? IsChecked = null);

/// <summary>A chip: <paramref name="Id"/> is matched against <see cref="FilterItem.Tags"/>; the label is a localization key.</summary>
public sealed record FilterChipSpec(string Id, string LabelKey, params object?[] LabelArgs);

public sealed record FilterChipGroupSpec(string LabelKey, IReadOnlyList<FilterChipSpec> Chips);

public sealed record FilterSortSpec(string Id, string LabelKey);

/// <summary>Which parts of the filter a list offers.</summary>
public sealed record FilterSpec
{
    public bool Search { get; init; } = true;

    public bool Size { get; init; }

    /// <summary>Label of the date filter (e.g. "Filter.Date.LastUsed"); <c>null</c> = no date filter.</summary>
    public string? DateLabelKey { get; init; }

    public bool CheckState { get; init; }

    public IReadOnlyList<FilterChipGroupSpec> ChipGroups { get; init; } = [];

    public IReadOnlyList<FilterSortSpec> Sorts { get; init; } = [];

    public bool DefaultDescending { get; init; } = true;
}

/// <summary>
/// The filter and sort state of one list, shared by every page that lets the user choose items: search terms,
/// size range, date range (preset or custom), chip groups (reason, risk, type…), checked/unchecked, sort order.
/// Pages describe their items with <see cref="FilterItem"/> and call <see cref="Apply{T}"/> on every
/// <see cref="Changed"/>. Within a chip group any selected chip matches; different groups must all match.
/// </summary>
public sealed partial class FilterViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private bool _suspended;
    private int _visible;
    private int _total;

    public FilterViewModel(FilterSpec spec, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(localization);
        Spec = spec;
        _localization = localization;
        ChipGroups = spec.ChipGroups.Select(g => new FilterChipGroupViewModel(g, localization, Raise)).ToArray();
        DatePresets = Choice.ForEnum<DatePreset>(localization);
        CheckStates = Choice.ForEnum<CheckStateFilter>(localization);
        SizeUnits = Choice.ForEnum<SizeUnit>(localization);
        Sorts = spec.Sorts.Select(s => new Choice(s.Id, () => localization[s.LabelKey])).ToArray();
        SelectedDatePreset = DatePresets[0];
        SelectedCheckState = CheckStates[0];
        SelectedSizeUnit = SizeUnits[(int)SizeUnit.MB];
        SelectedSort = Sorts.Count > 0 ? Sorts[0] : null;
        Descending = spec.DefaultDescending;
    }

    /// <summary>Raised whenever anything that changes the visible items changes.</summary>
    public event EventHandler? Changed;

    public FilterSpec Spec { get; }

    public IReadOnlyList<FilterChipGroupViewModel> ChipGroups { get; }

    public IReadOnlyList<Choice> DatePresets { get; }

    public IReadOnlyList<Choice> CheckStates { get; }

    public IReadOnlyList<Choice> SizeUnits { get; }

    public IReadOnlyList<Choice> Sorts { get; }

    public bool HasSort => Sorts.Count > 0;

    public bool HasPanel => Spec.Size || Spec.DateLabelKey is not null || Spec.CheckState || ChipGroups.Count > 0;

    public string? DateLabel => Spec.DateLabelKey is { } key ? _localization[key] : null;

    [ObservableProperty]
    public partial string? SearchText { get; set; }

    [ObservableProperty]
    public partial decimal? MinSize { get; set; }

    [ObservableProperty]
    public partial decimal? MaxSize { get; set; }

    [ObservableProperty]
    public partial Choice SelectedSizeUnit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomDate))]
    public partial Choice SelectedDatePreset { get; set; }

    [ObservableProperty]
    public partial DateTime? DateFrom { get; set; }

    [ObservableProperty]
    public partial DateTime? DateTo { get; set; }

    [ObservableProperty]
    public partial Choice SelectedCheckState { get; set; }

    [ObservableProperty]
    public partial Choice? SelectedSort { get; set; }

    [ObservableProperty]
    public partial bool Descending { get; set; }

    public bool IsCustomDate => SelectedDatePreset.Value is DatePreset.Custom;

    /// <summary>Number of active filters (sorting not counted).</summary>
    public int ActiveCount =>
        (string.IsNullOrWhiteSpace(SearchText) ? 0 : 1)
        + (MinSize is > 0 || MaxSize is > 0 ? 1 : 0)
        + (SelectedDatePreset.Value is DatePreset.Any || (IsCustomDate && DateFrom is null && DateTo is null) ? 0 : 1)
        + (SelectedCheckState.Value is CheckStateFilter.All ? 0 : 1)
        + ChipGroups.Count(g => g.HasSelection);

    public bool IsActive => ActiveCount > 0;

    /// <summary>"Filters" or "Filters (2)".</summary>
    public string FiltersText
    {
        get
        {
            var panelFilters = ActiveCount - (string.IsNullOrWhiteSpace(SearchText) ? 0 : 1);
            return panelFilters > 0 ? _localization.Format("Filter.FiltersActive", panelFilters) : _localization["Filter.Filters"];
        }
    }

    /// <summary>"12 / 340 shown" while a filter hides something.</summary>
    public string? ResultText => IsActive || _visible != _total ? _localization.Format("Filter.Result", _visible, _total) : null;

    public void SetCounts(int visible, int total)
    {
        (_visible, _total) = (visible, total);
        OnPropertyChanged(nameof(ResultText));
    }

    public bool Matches(FilterItem item)
    {
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            // Culture rules first (Turkish İ/ı), then culture-neutral so "fotograf" also finds "fotoğraf".
            const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
            var compare = _localization.CurrentCulture.CompareInfo;
            foreach (var term in SearchText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (compare.IndexOf(item.Text, term, Loose) < 0 && CultureInfo.InvariantCulture.CompareInfo.IndexOf(item.Text, term, Loose) < 0)
                    return false;
            }
        }

        if (MinSize is > 0 || MaxSize is > 0)
        {
            if (item.Size is not { } size)
                return false;
            var unit = SelectedSizeUnit.Value switch { SizeUnit.KB => 1024L, SizeUnit.GB => 1024L * 1024 * 1024, _ => 1024L * 1024 };
            if (MinSize is > 0 && size < (long)(MinSize.Value * unit))
                return false;
            if (MaxSize is > 0 && size > (long)(MaxSize.Value * unit))
                return false;
        }

        if (DateRange() is var (from, to) && (from is not null || to is not null))
        {
            if (item.DateUtc is not { } date)
                return false;
            var local = date.ToLocalTime();
            if ((from is not null && local < from) || (to is not null && local > to))
                return false;
        }

        if (SelectedCheckState.Value is CheckStateFilter state && state != CheckStateFilter.All && item.IsChecked is { } isChecked
            && isChecked != (state == CheckStateFilter.Checked))
            return false;

        foreach (var group in ChipGroups.Where(g => g.HasSelection))
        {
            if (item.Tags is null || !group.Chips.Any(c => c.IsSelected && item.Tags.Contains(c.Id)))
                return false;
        }

        return true;
    }

    /// <summary>Filters and sorts <paramref name="items"/>; <paramref name="sortKey"/> gives the key of an item for a sort id.</summary>
    public List<T> Apply<T>(IReadOnlyCollection<T> items, Func<T, FilterItem> describe, Func<T, string, IComparable?>? sortKey = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(describe);
        var visible = items.Where(i => Matches(describe(i))).ToList();
        if (sortKey is not null && SelectedSort?.Value is string sort)
        {
            var comparer = Comparer<IComparable?>.Create((a, b) => (a, b) switch
            {
                (null, null) => 0,
                (null, _) => -1,
                (_, null) => 1,
                (string x, string y) => _localization.CurrentCulture.CompareInfo.Compare(x, y, CompareOptions.IgnoreCase),
                _ => a.CompareTo(b),
            });
            visible = (Descending ? visible.OrderByDescending(i => sortKey(i, sort), comparer) : visible.OrderBy(i => sortKey(i, sort), comparer)).ToList();
        }

        SetCounts(visible.Count, items.Count);
        return visible;
    }

    /// <summary>
    /// <see cref="Apply{T}"/> into <paramref name="target"/>; the collection is left alone when nothing changed, so the
    /// list keeps its scroll position and selection.
    /// </summary>
    public void ApplyTo<T>(ObservableCollection<T> target, IReadOnlyCollection<T> items, Func<T, FilterItem> describe, Func<T, string, IComparable?>? sortKey = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var visible = Apply(items, describe, sortKey);
        if (visible.Count == target.Count && visible.SequenceEqual(target))
            return;
        target.Clear();
        foreach (var item in visible)
            target.Add(item);
    }

    [RelayCommand]
    private void ToggleDirection() => Descending = !Descending;

    [RelayCommand]
    private void Reset()
    {
        _suspended = true;
        SearchText = null;
        MinSize = null;
        MaxSize = null;
        SelectedDatePreset = DatePresets[0];
        DateFrom = null;
        DateTo = null;
        SelectedCheckState = CheckStates[0];
        foreach (var group in ChipGroups)
            group.Clear();
        _suspended = false;
        Raise();
    }

    /// <summary>Local-time range of the date filter.</summary>
    private (DateTime? From, DateTime? To) DateRange()
    {
        var today = DateTime.Today;
        return SelectedDatePreset.Value switch
        {
            DatePreset.Last7Days => (today.AddDays(-7), null),
            DatePreset.Last30Days => (today.AddDays(-30), null),
            DatePreset.OlderThan30Days => (null, today.AddDays(-30)),
            DatePreset.OlderThan90Days => (null, today.AddDays(-90)),
            DatePreset.OlderThan180Days => (null, today.AddDays(-180)),
            DatePreset.OlderThan365Days => (null, today.AddDays(-365)),
            DatePreset.Custom => (DateFrom?.Date, DateTo?.Date.AddDays(1).AddTicks(-1)),
            _ => (null, null),
        };
    }

    partial void OnSearchTextChanged(string? value) => Raise();

    partial void OnMinSizeChanged(decimal? value) => Raise();

    partial void OnMaxSizeChanged(decimal? value) => Raise();

    partial void OnSelectedSizeUnitChanged(Choice value) => Raise();

    partial void OnSelectedDatePresetChanged(Choice value) => Raise();

    partial void OnDateFromChanged(DateTime? value) => Raise();

    partial void OnDateToChanged(DateTime? value) => Raise();

    partial void OnSelectedCheckStateChanged(Choice value) => Raise();

    partial void OnSelectedSortChanged(Choice? value) => Raise();

    partial void OnDescendingChanged(bool value) => Raise();

    private void Raise()
    {
        if (_suspended)
            return;
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(FiltersText));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Refresh()
    {
        Choice.RefreshAll(DatePresets);
        Choice.RefreshAll(CheckStates);
        Choice.RefreshAll(SizeUnits);
        Choice.RefreshAll(Sorts);
        foreach (var group in ChipGroups)
            group.Refresh();
        OnPropertyChanged(nameof(DateLabel));
        OnPropertyChanged(nameof(FiltersText));
        OnPropertyChanged(nameof(ResultText));
    }
}

public sealed partial class FilterChipGroupViewModel : ObservableObject
{
    private readonly FilterChipGroupSpec _spec;
    private readonly ILocalizationService _localization;

    public FilterChipGroupViewModel(FilterChipGroupSpec spec, ILocalizationService localization, Action changed)
    {
        _spec = spec;
        _localization = localization;
        Chips = new ObservableCollection<FilterChipViewModel>(spec.Chips.Select(c => new FilterChipViewModel(c, localization, changed)));
    }

    public string Label => _localization[_spec.LabelKey];

    public ObservableCollection<FilterChipViewModel> Chips { get; }

    public bool HasSelection => Chips.Any(c => c.IsSelected);

    public void Clear()
    {
        foreach (var chip in Chips)
            chip.SetSelectedSilently(false);
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Label));
        foreach (var chip in Chips)
            chip.Refresh();
    }
}

public sealed partial class FilterChipViewModel(FilterChipSpec spec, ILocalizationService localization, Action changed) : ObservableObject
{
    private bool _isSelected;

    public string Id => spec.Id;

    public string Label => spec.LabelArgs.Length == 0 ? localization[spec.LabelKey] : localization.Format(spec.LabelKey, spec.LabelArgs);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                changed();
        }
    }

    public void SetSelectedSilently(bool value)
    {
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }

    public void Refresh() => OnPropertyChanged(nameof(Label));
}
