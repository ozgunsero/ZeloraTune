// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Globalization;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.Tests;

/// <summary>The shared filter/sort engine every selectable list uses.</summary>
public class FilterTests
{
    /// <summary>Returns keys as text; enough for logic tests.</summary>
    private sealed class KeyLocalization : ILocalizationService
    {
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }

        public event EventHandler<LanguageChangedEventArgs>? LanguageChanged { add { } remove { } }

        public LanguageInfo CurrentLanguage { get; } = new("tr-TR", "Turkish", "Türkçe", false);

        public int Revision => 0;

        public CultureInfo CurrentCulture { get; } = CultureInfo.GetCultureInfo("tr-TR");

        public bool IsRightToLeft => false;

        public IReadOnlyList<LanguageInfo> AvailableLanguages => [CurrentLanguage];

        public string this[string key] => key;

        public bool TryGet(string key, out string value)
        {
            value = key;
            return true;
        }

        public string Format(string key, params object?[] args) => $"{key}({string.Join(",", args)})";

        public string Render(LocalizedMessage message) => message.Key;

        public string Plural(string key, long count) => $"{key}({count})";

        public string FormatBytes(long bytes) => bytes.ToString(CultureInfo.InvariantCulture);

        public Task InitializeAsync(string? preferredCulture, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetLanguageAsync(string cultureName, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ReloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed record Row(string Name, long Size, DateTime ModifiedUtc, string Kind, bool Ticked);

    private static readonly DateTime Now = DateTime.UtcNow;

    private static readonly Row[] Rows =
    [
        new("Kurulum.exe", 50L << 20, Now.AddDays(-100), "installer", true),
        new("Tatil fotoğrafı.jpg", 3L << 20, Now.AddDays(-2), "picture", false),
        new("Yedek arşivi.zip", 2L << 30, Now.AddDays(-400), "archive", true),
        new("notlar.txt", 2L << 10, Now.AddDays(-40), "other", false),
    ];

    private static FilterViewModel Create() => new(new FilterSpec
    {
        Size = true,
        DateLabelKey = "Filter.Date.Modified",
        CheckState = true,
        ChipGroups =
        [
            new("Filter.Group.Kind", [new FilterChipSpec("installer", "k.i"), new FilterChipSpec("archive", "k.a"), new FilterChipSpec("picture", "k.p"), new FilterChipSpec("other", "k.o")]),
        ],
        Sorts = [new("size", "Filter.Sort.Size"), new("name", "Filter.Sort.Name"), new("date", "Filter.Sort.Date")],
    }, new KeyLocalization());

    private static List<string> Names(FilterViewModel filter) =>
        filter.Apply(Rows, r => new FilterItem(r.Name, r.Size, r.ModifiedUtc, [r.Kind], r.Ticked), (r, sort) => sort switch
        {
            "name" => r.Name,
            "date" => r.ModifiedUtc,
            _ => r.Size,
        }).Select(r => r.Name).ToList();

    [Fact]
    public void Without_filters_everything_is_shown_sorted_by_the_first_sort_descending()
    {
        var filter = Create();
        Assert.Equal(["Yedek arşivi.zip", "Kurulum.exe", "Tatil fotoğrafı.jpg", "notlar.txt"], Names(filter));
        Assert.False(filter.IsActive);
        Assert.Null(filter.ResultText);
    }

    [Fact]
    public void Search_matches_every_term_ignoring_case_and_accents()
    {
        var filter = Create();
        filter.SearchText = "FOTOGRAF tatil";
        Assert.Equal(["Tatil fotoğrafı.jpg"], Names(filter));
        Assert.Equal(1, filter.ActiveCount);
        Assert.Equal("Filter.Result(1,4)", filter.ResultText);
    }

    [Fact]
    public void Size_range_uses_the_chosen_unit()
    {
        var filter = Create();
        filter.MinSize = 10; // MB by default
        Assert.Equal(["Yedek arşivi.zip", "Kurulum.exe"], Names(filter));

        filter.SelectedSizeUnit = filter.SizeUnits.Single(u => Equals(u.Value, SizeUnit.GB));
        filter.MinSize = null;
        filter.MaxSize = 1;
        Assert.Equal(["Kurulum.exe", "Tatil fotoğrafı.jpg", "notlar.txt"], Names(filter));
    }

    [Fact]
    public void Date_presets_and_custom_ranges_filter_by_age()
    {
        var filter = Create();
        filter.SelectedDatePreset = filter.DatePresets.Single(p => Equals(p.Value, DatePreset.OlderThan90Days));
        Assert.Equal(["Yedek arşivi.zip", "Kurulum.exe"], Names(filter));

        filter.SelectedDatePreset = filter.DatePresets.Single(p => Equals(p.Value, DatePreset.Last7Days));
        Assert.Equal(["Tatil fotoğrafı.jpg"], Names(filter));

        filter.SelectedDatePreset = filter.DatePresets.Single(p => Equals(p.Value, DatePreset.Custom));
        Assert.True(filter.IsCustomDate);
        filter.DateFrom = Now.ToLocalTime().AddDays(-50).Date;
        filter.DateTo = Now.ToLocalTime().AddDays(-30).Date;
        Assert.Equal(["notlar.txt"], Names(filter));
    }

    [Fact]
    public void Chips_in_one_group_are_alternatives_and_check_state_narrows_further()
    {
        var filter = Create();
        var chips = filter.ChipGroups[0].Chips;
        chips.Single(c => c.Id == "installer").IsSelected = true;
        chips.Single(c => c.Id == "other").IsSelected = true;
        Assert.Equal(["Kurulum.exe", "notlar.txt"], Names(filter));

        filter.SelectedCheckState = filter.CheckStates.Single(c => Equals(c.Value, CheckStateFilter.Checked));
        Assert.Equal(["Kurulum.exe"], Names(filter));
        Assert.Equal(2, filter.ActiveCount);
        Assert.Equal("Filter.FiltersActive(2)", filter.FiltersText);
    }

    [Fact]
    public void Sorting_follows_the_choice_and_direction()
    {
        var filter = Create();
        filter.SelectedSort = filter.Sorts.Single(s => Equals(s.Value, "name"));
        filter.ToggleDirectionCommand.Execute(null);
        Assert.False(filter.Descending);
        Assert.Equal(["Kurulum.exe", "notlar.txt", "Tatil fotoğrafı.jpg", "Yedek arşivi.zip"], Names(filter));

        filter.SelectedSort = filter.Sorts.Single(s => Equals(s.Value, "date"));
        Assert.Equal(["Yedek arşivi.zip", "Kurulum.exe", "notlar.txt", "Tatil fotoğrafı.jpg"], Names(filter));
    }

    [Fact]
    public void Reset_clears_every_filter_but_keeps_the_sort_and_raises_changed_once()
    {
        var filter = Create();
        filter.SearchText = "x";
        filter.MinSize = 5;
        filter.ChipGroups[0].Chips[0].IsSelected = true;
        filter.SelectedSort = filter.Sorts[1];
        var changes = 0;
        filter.Changed += (_, _) => changes++;

        filter.ResetCommand.Execute(null);

        Assert.Equal(1, changes);
        Assert.False(filter.IsActive);
        Assert.Same(filter.Sorts[1], filter.SelectedSort);
        Assert.Equal(4, Names(filter).Count);
    }

    [Fact]
    public void ApplyTo_leaves_an_unchanged_list_alone()
    {
        var filter = Create();
        var target = new System.Collections.ObjectModel.ObservableCollection<Row>();
        filter.ApplyTo(target, Rows, r => new FilterItem(r.Name, r.Size));
        var resets = 0;
        target.CollectionChanged += (_, _) => resets++;

        filter.ApplyTo(target, Rows, r => new FilterItem(r.Name, r.Size));
        Assert.Equal(0, resets);

        filter.SearchText = "zip";
        filter.ApplyTo(target, Rows, r => new FilterItem(r.Name, r.Size));
        Assert.Single(target);
    }
}
