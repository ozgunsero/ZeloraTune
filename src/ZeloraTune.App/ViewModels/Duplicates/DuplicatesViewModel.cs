// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Duplicates;

/// <summary>
/// Duplicate finder page. The view model enforces the core safety rule: in every group at least one copy stays
/// unmarked, both when the user ticks boxes and when removal starts.
/// </summary>
public sealed partial class DuplicatesViewModel : LocalizedViewModelBase
{
    private const int PreviewWidth = 520;
    private static readonly HashSet<string> PreviewableImages = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".ico" };

    private readonly IDuplicateFinder _finder;
    private readonly IPlatformFileOperations _files;
    private readonly ISettingsService _settings;
    private readonly IExclusionPolicy _exclusions;
    private readonly IDialogService _dialogs;
    private readonly IShellService _shell;
    private readonly ICleanupHistory _history;
    private readonly List<DuplicateGroupViewModel> _all = [];
    private LocalizedMessage? _status;

    public DuplicatesViewModel(
        IDuplicateFinder finder,
        IPlatformFileOperations files,
        ISettingsService settings,
        IExclusionPolicy exclusions,
        IDialogService dialogs,
        IShellService shell,
        ICleanupHistory history,
        ILocalizationService localization)
        : base(localization)
    {
        _finder = finder;
        _files = files;
        _settings = settings;
        _exclusions = exclusions;
        _dialogs = dialogs;
        _shell = shell;
        _history = history;

        foreach (var folder in DefaultRoots())
            Roots.Add(folder);

        KindFilters = [new KindFilterViewModel(null, localization), .. Enum.GetValues<FileKind>().Select(k => new KindFilterViewModel(k, localization))];
        Filter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            DateLabelKey = "Filter.Date.Modified",
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Copies",
                [
                    new FilterChipSpec("2", "Filter.Copies.Two"),
                    new FilterChipSpec("3-5", "Filter.Copies.Few"),
                    new FilterChipSpec("6+", "Filter.Copies.Many"),
                ]),
            ],
            Sorts =
            [
                new("wasted", "Filter.Sort.Wasted"), new("size", "Filter.Sort.FileSize"), new("count", "Filter.Sort.Copies"),
                new("date", "Filter.Sort.Date"), new("name", "Filter.Sort.Name"),
            ],
        }, localization);
        Filter.Changed += (_, _) => ApplyFilter();
        SelectedKindFilter = KindFilters[0];
        SmartRules = Choice.ForEnum<SmartSelectRule>(localization);
        SelectedRule = Choice.Find(SmartRules, settings.Current.DuplicateFinder.DefaultSmartSelectRule);
    }

    /// <summary>Search (any copy's name or folder), file size, newest change, copy count, marked state and sort order.</summary>
    public FilterViewModel Filter { get; }

    public ObservableCollection<string> Roots { get; } = [];

    public ObservableCollection<DuplicateGroupViewModel> VisibleGroups { get; } = [];

    public IReadOnlyList<KindFilterViewModel> KindFilters { get; }

    public IReadOnlyList<Choice> SmartRules { get; }

    [ObservableProperty]
    public partial KindFilterViewModel SelectedKindFilter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsPreferredFolder))]
    public partial Choice? SelectedRule { get; set; }

    [ObservableProperty]
    public partial string? PreferredFolder { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(ScanCommand))]
    public partial bool IsRemoving { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    [ObservableProperty]
    public partial DuplicateFileViewModel? PreviewFile { get; set; }

    [ObservableProperty]
    public partial Bitmap? PreviewImage { get; private set; }

    public bool NeedsPreferredFolder => SelectedRule?.Value is SmartSelectRule.KeepFirstInPreferredFolder;

    public bool HasResults => _all.Count > 0;

    public bool IsBusy => IsScanning || IsRemoving;

    public string SummaryText => _all.Count == 0
        ? T("Duplicates.NoResults")
        : Localization.Format("Duplicates.Summary", _all.Count, Localization.FormatBytes(_all.Sum(g => g.Group.WastedBytes)));

    public string MarkedText
    {
        get
        {
            var marked = _all.SelectMany(g => g.Files).Where(f => f.IsMarked).ToList();
            return Localization.Format("Duplicates.Marked", marked.Count, Localization.FormatBytes(marked.Sum(f => f.File.SizeBytes)));
        }
    }

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public string RemovalMethodText => T($"Enums.DeletionMethod.{_settings.Current.DuplicateFinder.DeletionMethod}");

    [RelayCommand]
    private async Task AddRootAsync()
    {
        var folder = await _dialogs.PickFolderAsync(T("Duplicates.AddFolder"));
        if (folder is not null && !Roots.Contains(folder, StringComparer.OrdinalIgnoreCase))
            Roots.Add(folder);
        ScanCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void RemoveRoot(string? root)
    {
        if (root is not null)
            Roots.Remove(root);
        ScanCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task ChoosePreferredFolderAsync() =>
        PreferredFolder = await _dialogs.PickFolderAsync(T("Duplicates.PreferredFolder")) ?? PreferredFolder;

    private bool CanScan() => Roots.Count > 0 && !IsRemoving;

    [RelayCommand(CanExecute = nameof(CanScan), IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var d = _settings.Current.DuplicateFinder;
        var options = new DuplicateScanOptions(
            Roots.ToArray(),
            d.MinimumFileSizeBytes,
            d.MaximumFileSizeBytes,
            d.FullHashAlgorithm,
            d.IgnoredExtensions.ToHashSet(StringComparer.OrdinalIgnoreCase),
            d.IncludeHiddenFiles,
            d.FollowReparsePoints,
            d.MaxDegreeOfParallelism,
            d.PartialHashBlockSize);

        _all.Clear();
        VisibleGroups.Clear();
        PreviewFile = null;
        SetStatus(null);
        IsScanning = true;
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = p.ItemsTotal is { } total
                ? Localization.Format("Duplicates.StageProgress", T(p.StageKey), p.ItemsProcessed, total)
                : Localization.Format("Duplicates.StageCount", T(p.StageKey), p.ItemsProcessed);
        });

        try
        {
            await foreach (var group in _finder.FindAsync(options, _exclusions, progress, cancellationToken))
            {
                var vm = new DuplicateGroupViewModel(group, Localization, OnMarkChanging, OnMarkChanged, f => PreviewFile = f);
                _all.Add(vm);
                if (MatchesKind(vm) && Filter.Matches(Describe(vm)))
                    VisibleGroups.Add(vm);
                RaiseSummary();
            }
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

    [RelayCommand]
    private void ApplySmartSelect()
    {
        if (SelectedRule?.Value is not SmartSelectRule rule)
            return;
        foreach (var group in _all)
        {
            var remove = _finder.SelectForRemoval(group.Group, rule, PreferredFolder).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            group.SetMarks(remove);
        }

        RaiseSummary();
    }

    [RelayCommand]
    private void ClearMarks()
    {
        foreach (var group in _all)
            group.SetMarks(new HashSet<string>());
        RaiseSummary();
    }

    [RelayCommand]
    private void Reveal(string? path)
    {
        if (path is not null)
            _shell.Reveal(path);
    }

    private bool CanRemove() => !IsBusy && _all.Any(g => g.Files.Any(f => f.IsMarked));

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        // Final guard: never remove every copy of a group.
        if (_all.Any(g => g.Files.All(f => f.IsMarked)))
        {
            SetStatus(new LocalizedMessage("Duplicates.KeepOne"));
            return;
        }

        var marked = _all.SelectMany(g => g.Files).Where(f => f.IsMarked).ToList();
        var d = _settings.Current.DuplicateFinder;
        if (!await _dialogs.ConfirmAsync(
                T("Duplicates.Remove"),
                Localization.Format("Duplicates.RemoveConfirm", marked.Count, Localization.FormatBytes(marked.Sum(f => f.File.SizeBytes)), RemovalMethodText)))
            return;

        IsRemoving = true;
        try
        {
            var request = new DeletionRequest(marked.Select(f => f.File.Path).ToArray(), d.DeletionMethod, LockedFilePolicy.Skip, _settings.Current.Safety.ShredAlgorithm, d.BackupFolder);
            var result = await _files.DeleteAsync(request, new Progress<OperationProgress>(p => ProgressPercent = p.Fraction * 100));
            var removed = result.Items.Where(i => i.Outcome == ItemOutcome.Succeeded).Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var group in _all.ToList())
            {
                group.RemoveFiles(removed);
                if (group.Files.Count < 2)
                {
                    _all.Remove(group);
                    VisibleGroups.Remove(group);
                }
            }

            var failed = result.Items.Count - removed.Count;
            SetStatus(failed == 0
                ? new LocalizedMessage("Duplicates.Removed", removed.Count, Localization.FormatBytes(result.BytesFreed))
                : new LocalizedMessage("Duplicates.RemovedPartial", removed.Count, Localization.FormatBytes(result.BytesFreed), failed));
            await _history.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.DuplicateFinder, result.BytesFreed, removed.Count, failed));
        }
        catch (ArgumentException)
        {
            SetStatus(new LocalizedMessage("Duplicates.BackupFolderMissing"));
        }
        finally
        {
            IsRemoving = false;
            ProgressPercent = null;
            PreviewFile = null;
            RaiseSummary();
        }
    }

    partial void OnSelectedKindFilterChanged(KindFilterViewModel value) => ApplyFilter();

    partial void OnPreviewFileChanged(DuplicateFileViewModel? value) => _ = LoadPreviewAsync(value);

    private async Task LoadPreviewAsync(DuplicateFileViewModel? file)
    {
        PreviewImage?.Dispose();
        PreviewImage = null;
        if (file is null || !PreviewableImages.Contains(Path.GetExtension(file.File.Path)))
            return;
        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(file.File.Path);
                return Bitmap.DecodeToWidth(stream, PreviewWidth, BitmapInterpolationMode.HighQuality);
            });
            if (ReferenceEquals(PreviewFile, file))
                PreviewImage = bitmap;
            else
                bitmap.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // Unsupported/corrupt image: the info panel is still shown.
        }
    }

    /// <summary>Blocks marking the last unmarked copy of a group.</summary>
    private bool OnMarkChanging(DuplicateGroupViewModel group, DuplicateFileViewModel file, bool marking)
    {
        if (marking && !group.Files.Any(f => !f.IsMarked && !ReferenceEquals(f, file)))
        {
            SetStatus(new LocalizedMessage("Duplicates.KeepOne"));
            return false;
        }

        return true;
    }

    private void OnMarkChanged() => RaiseSummary();

    private bool MatchesKind(DuplicateGroupViewModel group) => SelectedKindFilter.Kind is not { } kind || group.Group.Kind == kind;

    private static FilterItem Describe(DuplicateGroupViewModel group)
    {
        var copies = group.Files.Count switch { <= 2 => "2", <= 5 => "3-5", _ => "6+" };
        return new FilterItem(
            string.Join(' ', group.Files.Select(f => f.File.Path)),
            group.Group.FileSizeBytes,
            group.Files.Count > 0 ? group.Files.Max(f => f.File.LastWriteUtc).UtcDateTime : null,
            [copies],
            group.Files.Any(f => f.IsMarked));
    }

    private void ApplyFilter() =>
        Filter.ApplyTo(VisibleGroups, _all.Where(MatchesKind).ToList(), Describe, static (g, sort) => sort switch
        {
            "size" => g.Group.FileSizeBytes,
            "count" => g.Files.Count,
            "date" => g.Files.Count > 0 ? g.Files.Max(f => f.File.LastWriteUtc) : null,
            "name" => g.Files.Count > 0 ? g.Files[0].Name : null,
            _ => g.Group.FileSizeBytes * Math.Max(0, g.Files.Count - 1),
        });

    private void RaiseSummary()
    {
        foreach (var filter in KindFilters)
            filter.Count = filter.Kind is { } kind ? _all.Count(g => g.Group.Kind == kind) : _all.Count;
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(MarkedText));
        RemoveCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private static IEnumerable<string> DefaultRoots() =>
        new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        }.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase);

    protected override void OnLanguageChanged()
    {
        Choice.RefreshAll(SmartRules);
        foreach (var filter in KindFilters)
            filter.Refresh();
        Filter.Refresh();
        foreach (var group in _all)
            group.Refresh();
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(MarkedText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(RemovalMethodText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            PreviewImage?.Dispose();
        base.Dispose(disposing);
    }
}

public sealed partial class KindFilterViewModel(FileKind? kind, ILocalizationService localization) : ObservableObject
{
    public FileKind? Kind { get; } = kind;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial int Count { get; set; }

    public string Label => $"{(Kind is { } k ? localization[$"Duplicates.Kind.{k}"] : localization["Duplicates.Kind.All"])} ({Count.ToString("N0", localization.CurrentCulture)})";

    public void Refresh() => OnPropertyChanged(nameof(Label));
}

public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;

    public DuplicateGroupViewModel(
        DuplicateGroup group,
        ILocalizationService localization,
        Func<DuplicateGroupViewModel, DuplicateFileViewModel, bool, bool> canChange,
        Action changed,
        Action<DuplicateFileViewModel> preview)
    {
        Group = group;
        _localization = localization;
        foreach (var file in group.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            Files.Add(new DuplicateFileViewModel(file, localization, (vm, marking) => canChange(this, vm, marking), changed, preview));
    }

    public DuplicateGroup Group { get; private set; }

    public ObservableCollection<DuplicateFileViewModel> Files { get; } = [];

    public string Header => _localization.Format("Duplicates.GroupHeader", Files.Count, _localization.FormatBytes(Group.FileSizeBytes), _localization[$"Duplicates.Kind.{Group.Kind}"]);

    public string WastedText => _localization.Format("Duplicates.Wasted", _localization.FormatBytes(Group.FileSizeBytes * Math.Max(0, Files.Count - 1)));

    public void SetMarks(IReadOnlySet<string> paths)
    {
        foreach (var file in Files)
            file.SetMarkSilently(paths.Contains(file.File.Path));
    }

    public void RemoveFiles(IReadOnlySet<string> removed)
    {
        foreach (var file in Files.Where(f => removed.Contains(f.File.Path)).ToList())
            Files.Remove(file);
        Group = Group with { Files = Files.Select(f => f.File).ToArray() };
        Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Header));
        OnPropertyChanged(nameof(WastedText));
        foreach (var file in Files)
            file.Refresh();
    }
}

public sealed partial class DuplicateFileViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Func<DuplicateFileViewModel, bool, bool> _canChange;
    private readonly Action _changed;
    private readonly Action<DuplicateFileViewModel> _preview;
    private bool _isMarked;

    public DuplicateFileViewModel(DuplicateFile file, ILocalizationService localization, Func<DuplicateFileViewModel, bool, bool> canChange, Action changed, Action<DuplicateFileViewModel> preview)
    {
        File = file;
        _localization = localization;
        _canChange = canChange;
        _changed = changed;
        _preview = preview;
    }

    public DuplicateFile File { get; }

    public string Name => Path.GetFileName(File.Path);

    public string Folder => Path.GetDirectoryName(File.Path) ?? string.Empty;

    public string ModifiedText => File.LastWriteUtc.ToLocalTime().ToString("g", _localization.CurrentCulture);

    public string SizeText => _localization.FormatBytes(File.SizeBytes);

    public bool IsMarked
    {
        get => _isMarked;
        set
        {
            if (value == _isMarked)
                return;
            if (!_canChange(this, value))
            {
                // Re-raise so the checkbox snaps back.
                OnPropertyChanged();
                return;
            }

            _isMarked = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public void SetMarkSilently(bool marked)
    {
        _isMarked = marked;
        OnPropertyChanged(nameof(IsMarked));
    }

    [RelayCommand]
    private void Preview() => _preview(this);

    public void Refresh()
    {
        OnPropertyChanged(nameof(ModifiedText));
        OnPropertyChanged(nameof(SizeText));
    }
}
