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
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Smart;

/// <summary>
/// "Smart cleanup" page: on-device analysis suggests similar, blurry and screenshot pictures and forgotten files.
/// Nothing is marked or removed automatically — the user reviews the suggestions, and removal always goes to the
/// Recycle Bin after a confirmation. In a group of similar pictures at least one stays unmarked.
/// </summary>
public sealed partial class SmartCleanupViewModel : LocalizedViewModelBase
{
    public const int SimilarTab = 0;
    public const int ForgottenTab = 1;
    public const int BlurryTab = 2;
    public const int ScreenshotsTab = 3;

    private readonly ISmartCleanupService _smart;
    private readonly IPlatformFileOperations _files;
    private readonly IExclusionPolicy _exclusions;
    private readonly IDialogService _dialogs;
    private readonly IShellService _shell;
    private readonly ICleanupHistory _history;
    private readonly ISettingsService _settings;
    private readonly SettingsEditor _editor;
    private readonly Dictionary<string, SmartImageViewModel> _images = new(StringComparer.OrdinalIgnoreCase);
    private LocalizedMessage? _status;
    private int _analyzed;

    public SmartCleanupViewModel(
        ISmartCleanupService smart,
        IPlatformFileOperations files,
        IExclusionPolicy exclusions,
        IDialogService dialogs,
        IShellService shell,
        ICleanupHistory history,
        ISettingsService settings,
        SettingsEditor editor,
        ILocalizationService localization)
        : base(localization)
    {
        _smart = smart;
        _files = files;
        _exclusions = exclusions;
        _dialogs = dialogs;
        _shell = shell;
        _history = history;
        _settings = settings;
        _editor = editor;
        foreach (var folder in DefaultRoots())
            Roots.Add(folder);

        Criteria = new SmartCleanupSettingsViewModel(editor, localization);
        Criteria.Load(settings.Current);
        settings.SettingsChanged += OnSettingsChanged;

        FilterSortSpec Sort(string id, string key) => new(id, key);
        SimilarFilter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            DateLabelKey = "Filter.Date.Modified",
            Sorts = [Sort("reclaim", "Filter.Sort.Reclaimable"), Sort("count", "Filter.Sort.Count"), Sort("date", "Filter.Sort.Date"), Sort("name", "Filter.Sort.Name")],
        }, localization);
        ForgottenFilter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            DateLabelKey = "Filter.Date.LastUsed",
            CheckState = true,
            ChipGroups = [new("Filter.Group.Reason", Enum.GetValues<ForgottenReason>().Select(r => new FilterChipSpec(r.ToString(), $"Smart.Reason.{r}")).ToArray())],
            Sorts = [Sort("size", "Filter.Sort.Size"), Sort("date", "Filter.Sort.LastUsed"), Sort("name", "Filter.Sort.Name"), Sort("reason", "Filter.Sort.Reason")],
        }, localization);
        FilterSpec Pictures() => new()
        {
            Size = true,
            DateLabelKey = "Filter.Date.Modified",
            CheckState = true,
            Sorts = [Sort("confidence", "Filter.Sort.Confidence"), Sort("size", "Filter.Sort.Size"), Sort("date", "Filter.Sort.Date"), Sort("name", "Filter.Sort.Name")],
        };
        BlurryFilter = new FilterViewModel(Pictures(), localization);
        ScreenshotFilter = new FilterViewModel(Pictures(), localization);
        foreach (var filter in new[] { SimilarFilter, ForgottenFilter, BlurryFilter, ScreenshotFilter })
            filter.Changed += (_, _) => ApplyFilters();
    }

    /// <summary>The user's criteria (same card as in Settings); a change applies to the next scan.</summary>
    public SmartCleanupSettingsViewModel Criteria { get; }

    public FilterViewModel SimilarFilter { get; }

    public FilterViewModel ForgottenFilter { get; }

    public FilterViewModel BlurryFilter { get; }

    public FilterViewModel ScreenshotFilter { get; }

    public ObservableCollection<SimilarGroupViewModel> VisibleSimilarGroups { get; } = [];

    public ObservableCollection<ForgottenItemViewModel> VisibleForgotten { get; } = [];

    public ObservableCollection<SmartImageViewModel> VisibleBlurry { get; } = [];

    public ObservableCollection<SmartImageViewModel> VisibleScreenshots { get; } = [];

    /// <summary>The criteria the current results were found with.</summary>
    public SmartScanOptions LastScanOptions { get; private set; } = new();

    public ObservableCollection<string> Roots { get; } = [];

    public ObservableCollection<SimilarGroupViewModel> SimilarGroups { get; } = [];

    public ObservableCollection<ForgottenItemViewModel> Forgotten { get; } = [];

    public ObservableCollection<SmartImageViewModel> Blurry { get; } = [];

    public ObservableCollection<SmartImageViewModel> Screenshots { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(ScanCommand))]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial bool IsRemoving { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIntro))]
    public partial bool HasScanned { get; private set; }

    [ObservableProperty]
    public partial int SelectedTab { get; set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    public bool IsBusy => IsScanning || IsRemoving;

    public bool ShowIntro => !HasScanned && !IsScanning;

    public string SimilarTileText => Localization.Format("Smart.Tile.Similar", SimilarGroups.Count, Localization.FormatBytes(SimilarGroups.Sum(g => g.Group.ReclaimableBytes)));

    public string ForgottenTileText => Localization.Format("Smart.Tile.Files", Forgotten.Count, Localization.FormatBytes(Forgotten.Sum(f => f.Item.SizeBytes)));

    public string BlurryTileText => Localization.Format("Smart.Tile.Files", Blurry.Count, Localization.FormatBytes(Blurry.Sum(i => i.Image.SizeBytes)));

    public string ScreenshotsTileText => Localization.Format("Smart.Tile.Files", Screenshots.Count, Localization.FormatBytes(Screenshots.Sum(i => i.Image.SizeBytes)));

    public string SummaryText => !HasScanned
        ? T("Smart.NotScanned")
        : Localization.Format("Smart.Summary", _analyzed, Localization.FormatBytes(PotentialBytes()));

    public string MarkedText
    {
        get
        {
            var (count, bytes) = Marked();
            return Localization.Format("Smart.Marked", count, Localization.FormatBytes(bytes));
        }
    }

    public string? StatusText => _status is null ? null : Localization.Render(_status);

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
    private void SelectTab(string? index)
    {
        if (int.TryParse(index, System.Globalization.CultureInfo.InvariantCulture, out var tab))
            SelectedTab = tab;
    }

    private bool CanScan() => Roots.Count > 0 && !IsRemoving;

    [RelayCommand(CanExecute = nameof(CanScan), IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        Clear();
        SetStatus(null);
        IsScanning = true;
        OnPropertyChanged(nameof(ShowIntro));
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            ProgressText = p.ItemsTotal is { } total
                ? Localization.Format("Duplicates.StageProgress", T(p.StageKey), p.ItemsProcessed, total)
                : Localization.Format("Duplicates.StageCount", T(p.StageKey), p.ItemsProcessed);
        });

        try
        {
            var roots = Roots.ToArray();
            var options = SmartScanOptions.From(_settings.Current.SmartCleanup, DownloadsFolder() is { } downloads ? [downloads] : []);
            LastScanOptions = options;
            var report = await _smart.AnalyzeImagesAsync(roots, options, _exclusions, progress, cancellationToken);
            var forgotten = await _smart.FindForgottenAsync(roots, options, _exclusions, progress, cancellationToken);
            Load(report, forgotten);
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
            OnPropertyChanged(nameof(ShowIntro));
            RaiseSummary();
        }
    }

    /// <summary>Marks the suggestions of the current tab (in similar groups: everything except the best picture).</summary>
    [RelayCommand]
    private void MarkSuggestions()
    {
        switch (SelectedTab)
        {
            case SimilarTab:
                foreach (var group in VisibleSimilarGroups)
                {
                    foreach (var image in group.Images)
                        image.SetMarkSilently(!image.IsBest);
                }

                break;
            case ForgottenTab:
                foreach (var item in VisibleForgotten)
                    item.IsMarked = true;
                break;
            case BlurryTab:
            case ScreenshotsTab:
                foreach (var image in SelectedTab == BlurryTab ? VisibleBlurry : VisibleScreenshots)
                {
                    if (CanMark(image))
                        image.SetMarkSilently(true);
                }

                break;
        }

        RaiseSummary();
    }

    [RelayCommand]
    private void ClearMarks()
    {
        foreach (var image in _images.Values)
            image.SetMarkSilently(false);
        foreach (var item in Forgotten)
            item.IsMarked = false;
        RaiseSummary();
    }

    [RelayCommand]
    private void Reveal(string? path)
    {
        if (path is not null)
            _shell.Reveal(path);
    }

    private bool CanRemove() => !IsBusy && Marked().Count > 0;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (SimilarGroups.Any(g => g.Images.All(i => i.IsMarked)))
        {
            SetStatus(new LocalizedMessage("Duplicates.KeepOne"));
            return;
        }

        var paths = MarkedPaths();
        var (count, bytes) = Marked();
        if (!await _dialogs.ConfirmAsync(T("Smart.Remove"), Localization.Format("Smart.RemoveConfirm", count, Localization.FormatBytes(bytes))))
            return;

        IsRemoving = true;
        try
        {
            // Always the Recycle Bin: suggestions come from heuristics, so everything must be easy to restore.
            var result = await _files.DeleteAsync(
                new DeletionRequest(paths, DeletionMethod.RecycleBin, LockedFilePolicy.Skip),
                new Progress<OperationProgress>(p => ProgressPercent = p.Fraction * 100));
            var removed = result.Items.Where(i => i.Outcome == ItemOutcome.Succeeded).Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Forget(removed);

            var failed = result.Items.Count - removed.Count;
            SetStatus(failed == 0
                ? new LocalizedMessage("Smart.Removed", removed.Count, Localization.FormatBytes(result.BytesFreed))
                : new LocalizedMessage("Duplicates.RemovedPartial", removed.Count, Localization.FormatBytes(result.BytesFreed), failed));
            await _history.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.SmartCleanup, result.BytesFreed, removed.Count, failed));
        }
        finally
        {
            IsRemoving = false;
            ProgressPercent = null;
            RaiseSummary();
        }
    }

    private void Load(ImageReport report, IReadOnlyList<ForgottenItem> forgotten)
    {
        _analyzed = report.ImagesAnalyzed;
        foreach (var group in report.SimilarGroups.OrderByDescending(g => g.ReclaimableBytes))
        {
            var vm = new SimilarGroupViewModel(group, Localization);
            foreach (var image in group.Images.OrderByDescending(i => ReferenceEquals(i, group.Best)).ThenByDescending(i => i.Pixels))
            {
                var item = Image(image);
                item.Group = vm;
                item.IsBest = ReferenceEquals(image, group.Best);
                vm.Images.Add(item);
            }

            SimilarGroups.Add(vm);
        }

        foreach (var flagged in report.Blurry)
            Blurry.Add(Image(flagged.Image, flagged));
        foreach (var flagged in report.Screenshots)
            Screenshots.Add(Image(flagged.Image, flagged));
        foreach (var item in forgotten.OrderByDescending(f => f.SizeBytes))
            Forgotten.Add(new ForgottenItemViewModel(item, Localization, RaiseSummary, LastScanOptions, DateTime.UtcNow));
        ApplyFilters();

        SelectedTab = SimilarGroups.Count > 0 ? SimilarTab
            : Forgotten.Count > 0 ? ForgottenTab
            : Blurry.Count > 0 ? BlurryTab
            : Screenshots.Count > 0 ? ScreenshotsTab
            : SimilarTab;
    }

    private SmartImageViewModel Image(ImageInfo image, FlaggedImage? flag = null)
    {
        if (!_images.TryGetValue(image.Path, out var vm))
        {
            vm = new SmartImageViewModel(image, Localization, CanMark, RaiseSummary);
            _images[image.Path] = vm;
        }

        if (flag is not null)
            vm.Flags.Add(flag);
        return vm;
    }

    /// <summary>Blocks marking the last unmarked picture of a similar group.</summary>
    private bool CanMark(SmartImageViewModel image)
    {
        if (image.Group is null || image.Group.Images.Any(i => !i.IsMarked && !ReferenceEquals(i, image)))
            return true;
        SetStatus(new LocalizedMessage("Duplicates.KeepOne"));
        return false;
    }

    private string[] MarkedPaths() =>
        _images.Values.Where(i => i.IsMarked).Select(i => i.Image.Path)
            .Concat(Forgotten.Where(f => f.IsMarked).Select(f => f.Item.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private (int Count, long Bytes) Marked()
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in _images.Values.Where(i => i.IsMarked))
            sizes[image.Image.Path] = image.Image.SizeBytes;
        foreach (var item in Forgotten.Where(f => f.IsMarked))
            sizes[item.Item.Path] = item.Item.SizeBytes;
        return (sizes.Count, sizes.Values.Sum());
    }

    private long PotentialBytes()
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in SimilarGroups.SelectMany(g => g.Images).Where(i => !i.IsBest).Concat(Blurry).Concat(Screenshots))
            sizes[image.Image.Path] = image.Image.SizeBytes;
        foreach (var item in Forgotten)
            sizes[item.Item.Path] = item.Item.SizeBytes;
        return sizes.Values.Sum();
    }

    /// <summary>Drops removed paths from every list; a similar group with one picture left is no longer a group.</summary>
    private void Forget(HashSet<string> removed)
    {
        bool Gone(string path) => removed.Contains(path) || removed.Any(r => path.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        foreach (var group in SimilarGroups.ToList())
        {
            foreach (var image in group.Images.Where(i => Gone(i.Image.Path)).ToList())
                group.Images.Remove(image);
            if (group.Images.Count < 2)
            {
                SimilarGroups.Remove(group);
                foreach (var image in group.Images)
                    image.Group = null;
            }
            else
            {
                group.Refresh();
            }
        }

        foreach (var image in Blurry.Where(i => Gone(i.Image.Path)).ToList())
            Blurry.Remove(image);
        foreach (var image in Screenshots.Where(i => Gone(i.Image.Path)).ToList())
            Screenshots.Remove(image);
        foreach (var item in Forgotten.Where(f => Gone(f.Item.Path)).ToList())
            Forgotten.Remove(item);
        foreach (var path in _images.Keys.Where(Gone).ToList())
        {
            _images[path].Dispose();
            _images.Remove(path);
        }

        ApplyFilters();
    }

    private void ApplyFilters()
    {
        static FilterItem Picture(SmartImageViewModel i) =>
            new(i.Image.Path, i.Image.SizeBytes, i.Image.LastWriteUtc, null, i.IsMarked);
        static IComparable? PictureKey(SmartImageViewModel i, string sort) => sort switch
        {
            "confidence" => i.Flags.Count > 0 ? i.Flags.Max(f => f.Confidence) : 0,
            "size" => i.Image.SizeBytes,
            "date" => i.Image.LastWriteUtc,
            _ => i.Name,
        };

        SimilarFilter.ApplyTo(
            VisibleSimilarGroups,
            SimilarGroups,
            g => new FilterItem(string.Join(' ', g.Images.Select(i => i.Image.Path)), g.Reclaimable, g.Images.Max(i => i.Image.LastWriteUtc)),
            (g, sort) => sort switch
            {
                "reclaim" => g.Reclaimable,
                "count" => g.Images.Count,
                "date" => g.Images.Max(i => i.Image.LastWriteUtc),
                _ => g.Images[0].Name,
            });
        ForgottenFilter.ApplyTo(
            VisibleForgotten,
            Forgotten,
            f => new FilterItem($"{f.Item.Path} {f.ReasonText}", f.Item.SizeBytes, f.Item.LastUsedUtc, [f.Item.Reason.ToString()], f.IsMarked),
            (f, sort) => sort switch
            {
                "size" => f.Item.SizeBytes,
                "date" => f.Item.LastUsedUtc,
                "reason" => f.ReasonText,
                _ => f.Name,
            });
        BlurryFilter.ApplyTo(VisibleBlurry, Blurry, Picture, PictureKey);
        ScreenshotFilter.ApplyTo(VisibleScreenshots, Screenshots, Picture, PictureKey);
    }

    private void Clear()
    {
        SimilarGroups.Clear();
        Blurry.Clear();
        Screenshots.Clear();
        Forgotten.Clear();
        foreach (var image in _images.Values)
            image.Dispose();
        _images.Clear();
        _analyzed = 0;
        HasScanned = false;
        ApplyFilters();
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Changed(SettingsSection.SmartCleanup) && !_editor.HasPending(SettingsSection.SmartCleanup))
            Criteria.Load(e.Current);
    }

    /// <summary>The user's Downloads folder, wherever it is (it may have been moved to another drive or into OneDrive).</summary>
    private static string? DownloadsFolder()
    {
#if ZELORA_LINUX
        // XDG user dirs follow the desktop language ("İndirilenler", "Téléchargements"…).
        if (Platform.Linux.Common.XdgDirectories.Current.UserDirectory("DOWNLOAD") is { } xdg && Directory.Exists(xdg))
            return xdg;
#else
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string path)
            {
                var expanded = Environment.ExpandEnvironmentVariables(path);
                if (Directory.Exists(expanded))
                    return expanded;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
#endif

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(fallback) ? fallback : null;
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(SimilarTileText));
        OnPropertyChanged(nameof(ForgottenTileText));
        OnPropertyChanged(nameof(BlurryTileText));
        OnPropertyChanged(nameof(ScreenshotsTileText));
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
            DownloadsFolder() ?? string.Empty,
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        }.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase);

    protected override void OnLanguageChanged()
    {
        foreach (var group in SimilarGroups)
            group.Refresh();
        foreach (var image in _images.Values)
            image.Refresh();
        foreach (var item in Forgotten)
            item.Refresh();
        foreach (var filter in new[] { SimilarFilter, ForgottenFilter, BlurryFilter, ScreenshotFilter })
            filter.Refresh();
        RaiseSummary();
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _settings.SettingsChanged -= OnSettingsChanged;
            Criteria.Dispose();
            foreach (var image in _images.Values)
                image.Dispose();
        }

        base.Dispose(disposing);
    }
}
