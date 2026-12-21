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

namespace ZeloraTune.App.ViewModels.RegistryCare;

/// <summary>
/// Registry cleaner page: scan the ticked categories, review every invalid entry (with the key's contents), fix the
/// ticked ones. Fixing creates a restore point (per the safety settings) and backs every entry up first, so the whole
/// cleanup can be undone from the Backups page. Advanced categories start unticked.
/// </summary>
public sealed partial class RegistryCleanerViewModel : LocalizedViewModelBase
{
    private readonly IPlatformRegistryCleaner _cleaner;
    private readonly ISafetyEngine _safety;
    private readonly IExclusionPolicy _exclusions;
    private readonly IDialogService _dialogs;
    private readonly ICleanupHistory _history;
    private readonly List<RegistryIssueViewModel> _issues = [];
    private LocalizedMessage? _status;

    private static readonly string[] Hives = ["HKLM", "HKCU", "HKCR", "HKU", "SVC"];

    public RegistryCleanerViewModel(
        IPlatformRegistryCleaner cleaner,
        IPlatformRegistryBrowser browser,
        ISafetyEngine safety,
        IExclusionPolicy exclusions,
        IDialogService dialogs,
        ICleanupHistory history,
        ILocalizationService localization)
        : base(localization)
    {
        _cleaner = cleaner;
        _safety = safety;
        _exclusions = exclusions;
        _dialogs = dialogs;
        _history = history;
        Preview = new RegistryPreviewViewModel(browser, localization);
        Categories = [new RegistryCategoryViewModel(null, localization, OnCategoryToggled), .. cleaner.Categories.Select(c => new RegistryCategoryViewModel(c, localization, OnCategoryToggled))];
        Filter = new FilterViewModel(new FilterSpec
        {
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Hive", [.. Hives.Select(h => new FilterChipSpec(h, "Filter.Hive." + h))]),
                new("Filter.Group.Kind", [.. new[] { ArtifactKind.RegistryKey, ArtifactKind.RegistryValue, ArtifactKind.Service }
                    .Select(k => new FilterChipSpec(k.ToString(), $"Uninstaller.ArtifactKind.{k}"))]),
            ],
            Sorts = [new("category", "Filter.Sort.Category"), new("location", "Filter.Sort.Location"), new("problem", "Filter.Sort.Problem")],
            DefaultDescending = false,
        }, localization);
        Filter.Changed += (_, _) => ApplyFilter();
        SelectedCategory = Categories[0];
    }

    /// <summary>Search (location, problem), hive, entry kind, ticked; sort order. Works within the selected category.</summary>
    public FilterViewModel Filter { get; }

    /// <summary>"All" first, then one entry per category (its checkbox decides whether it is scanned).</summary>
    public IReadOnlyList<RegistryCategoryViewModel> Categories { get; }

    public ObservableCollection<RegistryIssueViewModel> VisibleIssues { get; } = [];

    public RegistryPreviewViewModel Preview { get; }

    [ObservableProperty]
    public partial RegistryCategoryViewModel SelectedCategory { get; set; }

    [ObservableProperty]
    public partial RegistryIssueViewModel? SelectedIssue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ShowIntro))]
    [NotifyCanExecuteChangedFor(nameof(FixCommand))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(FixCommand), nameof(ScanCommand))]
    public partial bool IsFixing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIntro))]
    public partial bool HasScanned { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    public bool IsBusy => IsScanning || IsFixing;

    public bool ShowIntro => !HasScanned && !IsScanning;

    public bool HasIssues => _issues.Count > 0;

    public bool NoIssuesFound => HasScanned && _issues.Count == 0;

    public string SummaryText => !HasScanned
        ? T("Registry.NotScanned")
        : _issues.Count == 0
            ? T("Registry.Clean")
            : Localization.Format("Registry.Summary", _issues.Count, _issues.Count(i => i.IsChecked));

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    private bool CanScan() => !IsFixing && Categories.Any(c => c.Info is not null && c.IsChecked);

    [RelayCommand(CanExecute = nameof(CanScan), IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        _issues.Clear();
        VisibleIssues.Clear();
        SelectedIssue = null;
        SetStatus(null);
        IsScanning = true;
        var categories = Categories.Where(c => c.Info is not null && c.IsChecked).Select(c => c.Info!.Category).ToHashSet();
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = p.CurrentItem is { } item && Enum.TryParse<RegistryIssueCategory>(item, out var category)
                ? Localization.Format("Registry.Stage.Scanning", T($"Registry.Category.{category}.Name"))
                : null;
        });

        try
        {
            var issues = await _cleaner.ScanAsync(categories, _exclusions, progress, cancellationToken);
            _issues.AddRange(issues.Select(i => new RegistryIssueViewModel(i, Localization, OnIssueToggled)));
            HasScanned = true;
        }
        catch (OperationCanceledException)
        {
            SetStatus(new LocalizedMessage("Messages.OperationCancelled"));
        }
        finally
        {
            IsScanning = false;
            ProgressText = null;
            ProgressPercent = null;
            ApplyFilter();
            RaiseSummary();
        }
    }

    private bool CanFix() => !IsBusy && _issues.Any(i => i.IsChecked);

    [RelayCommand(CanExecute = nameof(CanFix))]
    private async Task FixAsync()
    {
        var marked = _issues.Where(i => i.IsChecked).ToList();
        var unmarked = _issues.Where(i => !i.IsChecked).Select(i => i.Issue.Artifact).ToList();

        // Deleting a key deletes everything inside it: a ticked key that holds an unticked entry is kept, so an
        // unticked entry is never removed, not even indirectly.
        var protectsUnticked = marked.Where(i => i.Issue.Artifact.Kind == ArtifactKind.RegistryKey
                                                 && unmarked.Any(u => Contains(i.Issue.Artifact.Location, u))).ToList();
        marked = marked.Except(protectsUnticked).ToList();
        if (marked.Count == 0)
        {
            SetStatus(new LocalizedMessage("Registry.KeptForUnticked", protectsUnticked.Count));
            return;
        }

        var message = Localization.Format("Registry.FixConfirm", marked.Count);
        var hidden = marked.Count(i => !VisibleIssues.Contains(i));
        if (hidden > 0)
            message += "\n\n" + Localization.Format("Registry.FixConfirmHidden", hidden);
        if (protectsUnticked.Count > 0)
            message += "\n\n" + Localization.Format("Registry.KeptForUnticked", protectsUnticked.Count);
        if (!await _dialogs.ConfirmAsync(T("Registry.Fix"), message))
            return;

        IsFixing = true;
        SetStatus(null);
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = Localization.Format(p.StageKey, p.CurrentItem);
        });
        try
        {
            ProgressText = T("Progress.Stage.CreatingRestorePoint");
            await _safety.PrepareAsync(SafetyOperation.RegistryCleanup, T("Registry.RestorePointDescription"));

            var artifacts = ArtifactSet.WithoutNested(marked.Select(i => i.Issue.Artifact));
            var (_, result) = await _safety.QuarantineAndDeleteAsync(
                SafetyOperation.RegistryCleanup, Localization.Format("Registry.BackupDescription", marked.Count), artifacts, progress);

            var done = result.Items.Where(i => i.Outcome is ItemOutcome.Succeeded or ItemOutcome.NotFound or ItemOutcome.ScheduledForReboot)
                .Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removedKeys = artifacts.Where(a => a.Kind == ArtifactKind.RegistryKey && done.Contains(a.Location)).Select(a => a.Location).ToList();
            var fixedIssues = marked.Where(i => IsFixed(i.Issue.Artifact, done, removedKeys)).ToList();
            foreach (var issue in fixedIssues)
                _issues.Remove(issue);

            var failed = marked.Count - fixedIssues.Count;
            SetStatus(failed == 0 && protectsUnticked.Count == 0
                ? new LocalizedMessage("Registry.Fixed", fixedIssues.Count)
                : failed == 0
                    ? new LocalizedMessage("Registry.FixedKept", fixedIssues.Count, protectsUnticked.Count)
                    : new LocalizedMessage("Registry.FixedPartial", fixedIssues.Count, failed + protectsUnticked.Count));
            await _history.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.RegistryCleaner, 0, fixedIssues.Count, failed));
        }
        finally
        {
            IsFixing = false;
            ProgressText = null;
            ProgressPercent = null;
            SelectedIssue = null;
            ApplyFilter();
            RaiseSummary();
        }
    }

    [RelayCommand]
    private void SelectAllIssues() => SetIssueChecks(true);

    [RelayCommand]
    private void SelectNoIssues() => SetIssueChecks(false);

    partial void OnSelectedCategoryChanged(RegistryCategoryViewModel value) => ApplyFilter();

    partial void OnSelectedIssueChanged(RegistryIssueViewModel? value) => Preview.Show(value?.Issue.Artifact);

    /// <summary>Removed directly, or gone with a removed parent key.</summary>
    private static bool IsFixed(ArtifactReference artifact, HashSet<string> done, List<string> removedKeys) =>
        done.Contains(artifact.Location) || done.Contains(artifact.ToString())
        || removedKeys.Any(k => artifact.Location.StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase)
                                || (artifact.Kind != ArtifactKind.RegistryKey && string.Equals(artifact.Location, k, StringComparison.OrdinalIgnoreCase)));

    private void SetIssueChecks(bool value)
    {
        foreach (var issue in VisibleIssues)
            issue.SetCheckedSilently(value);
        RaiseSummary();
    }

    private void ApplyFilter()
    {
        Filter.ApplyTo(
            VisibleIssues,
            _issues.Where(i => SelectedCategory.Info is not { } info || i.Issue.Category == info.Category).ToList(),
            i => new FilterItem($"{i.Location} {i.ProblemText} {i.CategoryText}", null, null, [i.Hive, i.Issue.Artifact.Kind.ToString()], i.IsChecked),
            static (i, sort) => sort switch
            {
                "location" => i.Location,
                "problem" => i.ProblemText,
                _ => i.CategoryText,
            });
        if (SelectedIssue is not null && !VisibleIssues.Contains(SelectedIssue))
            SelectedIssue = null;
    }

    /// <summary>A category's tick also ticks/unticks the issues already found in it (what is fixed matches what is ticked).</summary>
    private void OnCategoryToggled(RegistryCategoryViewModel category)
    {
        if (category.Info is { } info)
        {
            foreach (var issue in _issues.Where(i => i.Issue.Category == info.Category))
                issue.SetCheckedSilently(category.IsChecked);
            RaiseSummary();
        }

        ScanCommand.NotifyCanExecuteChanged();
    }

    /// <summary><paramref name="artifact"/> is the key at <paramref name="keyPath"/>, or lies inside it.</summary>
    internal static bool Contains(string keyPath, ArtifactReference artifact) =>
        artifact.Kind is ArtifactKind.RegistryKey or ArtifactKind.RegistryValue
        && (string.Equals(artifact.Location, keyPath, StringComparison.OrdinalIgnoreCase)
            || artifact.Location.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase));

    private void OnIssueToggled() => RaiseSummary();

    private void RaiseSummary()
    {
        foreach (var category in Categories)
            category.Count = category.Info is { } info ? _issues.Count(i => i.Issue.Category == info.Category) : _issues.Count;
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(NoIssuesFound));
        FixCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void OnLanguageChanged()
    {
        Filter.Refresh();
        foreach (var category in Categories)
            category.Refresh();
        foreach (var issue in _issues)
            issue.Refresh();
        Preview.Show(SelectedIssue?.Issue.Artifact);
        RaiseSummary();
        OnPropertyChanged(nameof(StatusText));
    }
}

/// <summary>A category in the side list: its tick decides whether it is scanned; selecting it filters the results.</summary>
public sealed partial class RegistryCategoryViewModel(RegistryCategoryInfo? info, ILocalizationService localization, Action<RegistryCategoryViewModel> toggled) : ObservableObject
{
    private bool _isChecked = info?.EnabledByDefault ?? true;

    public RegistryCategoryInfo? Info { get; } = info;

    public bool IsAll => Info is null;

    public string Name => Info is { } i ? localization[$"Registry.Category.{i.Category}.Name"] : localization["Registry.AllIssues"];

    public string Description => Info is { } i ? localization[$"Registry.Category.{i.Category}.Description"] : string.Empty;

    public string RiskText => Info is { } i ? localization[$"Registry.Risk.{i.Risk}"] : string.Empty;

    public bool IsModerateRisk => Info?.Risk == RegistryRisk.Moderate;

    public bool IsHighRisk => Info?.Risk == RegistryRisk.High;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int Count { get; set; }

    public string CountText => Count.ToString("N0", localization.CurrentCulture);

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
                toggled(this);
        }
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>One invalid entry in the results list.</summary>
public sealed partial class RegistryIssueViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _toggled;
    private bool _isChecked = true;

    public RegistryIssueViewModel(RegistryIssue issue, ILocalizationService localization, Action toggled)
    {
        Issue = issue;
        _localization = localization;
        _toggled = toggled;
    }

    public RegistryIssue Issue { get; }

    public string Location => Issue.Artifact switch
    {
        { Kind: ArtifactKind.Service } service => service.Location,
        { ValueName: { } value } artifact => $@"{artifact.Location}\{(value.Length == 0 ? _localization["Registry.Preview.Default"] : value)}",
        var artifact => artifact.Location,
    };

    public string ProblemText => _localization.Render(Issue.Problem);

    public string CategoryText => _localization[$"Registry.Category.{Issue.Category}.Name"];

    public string KindText => _localization[$"Uninstaller.ArtifactKind.{Issue.Artifact.Kind}"];

    public string Hive => Issue.Artifact.Kind == ArtifactKind.Service ? "SVC" : Issue.Artifact.Location.Split('\\')[0].ToUpperInvariant();

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
                _toggled();
        }
    }

    public void SetCheckedSilently(bool value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}
