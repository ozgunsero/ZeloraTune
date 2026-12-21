// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.Infrastructure.Duplicates;
using Microsoft.Extensions.Logging;
using ZeloraTune.App.Controls;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Storage;

/// <summary>
/// Storage optimizer page: drive cards with SSD/HDD-aware optimization, and a deep space analyzer with a treemap,
/// a drill-down tree-grid, a large-file list and micro-file hotspots.
/// </summary>
public sealed partial class StorageViewModel : LocalizedViewModelBase, IActivatable
{
    private const int TreemapLimit = 300;

    private readonly IPlatformDiskService _disks;
    private readonly IStorageAnalyzer _analyzer;
    private readonly IPlatformFileOperations _files;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly IShellService _shell;
    private readonly ICleanupHistory _history;
    private readonly ILogger<StorageViewModel> _logger;
    private StorageScanResult? _result;
    private LocalizedMessage? _status;
    private bool _volumesLoaded;

    public StorageViewModel(
        IPlatformDiskService disks,
        IStorageAnalyzer analyzer,
        IPlatformFileOperations files,
        ISettingsService settings,
        IDialogService dialogs,
        IShellService shell,
        ICleanupHistory history,
        ILocalizationService localization,
        ILogger<StorageViewModel> logger)
        : base(localization)
    {
        _disks = disks;
        _analyzer = analyzer;
        _files = files;
        _settings = settings;
        _dialogs = dialogs;
        _shell = shell;
        _history = history;
        _logger = logger;
        LargeFileFilter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            DateLabelKey = "Filter.Date.Modified",
            ChipGroups = [new("Filter.Group.FileType", [.. Enum.GetValues<FileKind>().Select(k => new FilterChipSpec(k.ToString(), $"Duplicates.Kind.{k}"))])],
        }, localization);
        LargeFileFilter.Changed += (_, _) => ApplyLargeFileFilter();
    }

    /// <summary>Search (name, folder), size, modified date, file type. The columns sort the list.</summary>
    public FilterViewModel LargeFileFilter { get; }

    public ObservableCollection<LargeFileViewModel> VisibleLargeFiles { get; } = [];

    private void ApplyLargeFileFilter() =>
        LargeFileFilter.ApplyTo(
            VisibleLargeFiles,
            LargeFiles,
            static f => new FilterItem(f.FullPath, f.SizeBytes, f.Modified.UtcDateTime, [FileKinds.Classify(f.FullPath).ToString()]));

    public ObservableCollection<VolumeCardViewModel> Volumes { get; } = [];

    public ObservableCollection<StorageNodeViewModel> Children { get; } = [];

    public ObservableCollection<StorageNodeViewModel> Breadcrumbs { get; } = [];

    public ObservableCollection<LargeFileViewModel> LargeFiles { get; } = [];

    public ObservableCollection<HotspotViewModel> Hotspots { get; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<TreemapItem> TreemapItems { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanRoot))]
    public partial VolumeCardViewModel? SelectedVolume { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    public partial string? CustomFolder { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingVolumes { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult), nameof(ShowEmptyState))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoUp))]
    public partial StorageNodeViewModel? CurrentNode { get; private set; }

    public string? ScanRoot => CustomFolder ?? SelectedVolume?.Root;

    public bool HasResult => _result is not null && !IsScanning;

    public bool ShowEmptyState => _result is null && !IsScanning;

    public bool CanGoUp => CurrentNode?.Node.Parent is not null;

    public string? SummaryText => _result is null
        ? null
        : Localization.Format("Storage.ScanSummary", Localization.FormatBytes(_result.Root.SizeBytes), _result.Root.FileCount, _result.Duration.TotalSeconds);

    public string? InaccessibleText => _result is { InaccessibleDirectoryCount: > 0 } r
        ? Localization.Format("Storage.Inaccessible", r.InaccessibleDirectoryCount)
        : null;

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public void Activate()
    {
        if (!_volumesLoaded)
            _ = RefreshVolumesAsync();
    }

    public void Deactivate()
    {
    }

    [RelayCommand]
    private async Task RefreshVolumesAsync()
    {
        IsLoadingVolumes = true;
        try
        {
            var volumes = await _disks.GetVolumesAsync();
            var previous = ScanRoot;
            Volumes.Clear();
            foreach (var volume in volumes.OrderByDescending(v => v.IsSystemVolume).ThenBy(v => v.RootPath, StringComparer.OrdinalIgnoreCase))
                Volumes.Add(new VolumeCardViewModel(volume, _disks, _dialogs, Localization));
            SelectedVolume = Volumes.FirstOrDefault(v => string.Equals(v.Root, previous, StringComparison.OrdinalIgnoreCase)) ?? Volumes.FirstOrDefault();
            _volumesLoaded = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogVolumesFailed(ex);
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsLoadingVolumes = false;
        }
    }

    [RelayCommand]
    private async Task ChooseFolderAsync()
    {
        var folder = await _dialogs.PickFolderAsync(T("Storage.ChooseFolder"));
        if (folder is not null)
            CustomFolder = folder;
    }

    partial void OnSelectedVolumeChanged(VolumeCardViewModel? value)
    {
        if (value is not null)
            CustomFolder = null;
        ScanCommand.NotifyCanExecuteChanged();
    }

    private bool CanScan() => ScanRoot is not null;

    [RelayCommand(CanExecute = nameof(CanScan), IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var root = ScanRoot!;
        var storage = _settings.Current.Storage;
        IsScanning = true;
        SetStatus(null);
        var progress = new Progress<OperationProgress>(p =>
            ProgressText = Localization.Format("Storage.Scanning", p.ItemsProcessed, Localization.FormatBytes(p.BytesProcessed)));
        try
        {
            _result = await _analyzer.ScanAsync(
                new StorageScanOptions(root, storage.LargeFileThresholdBytes, storage.MicroFileMaxBytes, storage.MicroFileHotspotMinCount, storage.IncludeHiddenFiles, FollowReparsePoints: false),
                progress,
                cancellationToken);

            LargeFiles.Clear();
            foreach (var file in _result.LargeFiles.Take(500))
                LargeFiles.Add(new LargeFileViewModel(file, Localization));
            ApplyLargeFileFilter();
            Hotspots.Clear();
            foreach (var hotspot in _result.MicroFileHotspots)
                Hotspots.Add(new HotspotViewModel(hotspot, Localization));
            NavigateTo(_result.Root);
        }
        catch (OperationCanceledException)
        {
            SetStatus(new LocalizedMessage("Messages.OperationCancelled"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsScanning = false;
            ProgressText = null;
            RaiseResultTexts();
        }
    }

    [RelayCommand]
    private void Open(object? target)
    {
        var node = target switch
        {
            StorageNodeViewModel vm => vm.Node,
            StorageNode n => n,
            _ => null,
        };
        if (node is { IsDirectory: true, Children.Count: > 0 })
            NavigateTo(node);
        else if (node is not null && !node.IsFileGroup)
            _shell.Reveal(node.FullPath);
    }

    [RelayCommand]
    private void Up()
    {
        if (CurrentNode?.Node.Parent is { } parent)
            NavigateTo(parent);
    }

    [RelayCommand]
    private void Reveal(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _shell.Reveal(path);
    }

    [RelayCommand]
    private async Task DeleteLargeFileAsync(LargeFileViewModel? file)
    {
        if (file is null)
            return;
        if (!await _dialogs.ConfirmAsync(T("Storage.DeleteToRecycleBin"), Localization.Format("Storage.DeleteConfirm", file.Name, file.SizeText)))
            return;

        var result = await _files.DeleteAsync(new DeletionRequest([file.FullPath], DeletionMethod.RecycleBin));
        var item = result.Items[0];
        if (item.Outcome == ItemOutcome.Succeeded)
        {
            LargeFiles.Remove(file);
            VisibleLargeFiles.Remove(file);
            SetStatus(new LocalizedMessage("Storage.Deleted", file.Name));
            await _history.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.StorageAnalyzer, item.BytesAffected, 1, 0));
        }
        else
        {
            SetStatus(item.Message ?? new LocalizedMessage($"Files.Outcome.{item.Outcome}"));
        }
    }

    private void NavigateTo(StorageNode node)
    {
        CurrentNode = new StorageNodeViewModel(node, Localization);

        Breadcrumbs.Clear();
        for (var n = node; n is not null; n = n.Parent)
            Breadcrumbs.Insert(0, new StorageNodeViewModel(n, Localization));

        Children.Clear();
        foreach (var child in node.Children)
            Children.Add(new StorageNodeViewModel(child, Localization));

        TreemapItems = BuildTreemap(node);
    }

    private TreemapItem[] BuildTreemap(StorageNode node)
    {
        var items = node.Children.Take(TreemapLimit)
            .Select(c => new TreemapItem(
                c.IsFileGroup ? Localization.Format("Storage.SmallFiles", c.FileCount) : c.Name,
                Localization.FormatBytes(c.SizeBytes),
                c.SizeBytes,
                c.IsFileGroup ? 2 : c.IsDirectory ? 0 : 1,
                c))
            .ToList();

        var rest = node.Children.Skip(TreemapLimit).ToList();
        if (rest.Count > 0)
        {
            var size = rest.Sum(c => c.SizeBytes);
            items.Add(new TreemapItem(Localization.Format("Storage.MoreItems", rest.Count), Localization.FormatBytes(size), size, 2, null));
        }

        return [.. items];
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void RaiseResultTexts()
    {
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(InaccessibleText));
    }

    protected override void OnLanguageChanged()
    {
        LargeFileFilter.Refresh();
        foreach (var volume in Volumes)
            volume.Refresh();
        foreach (var child in Children)
            child.Refresh();
        foreach (var crumb in Breadcrumbs)
            crumb.Refresh();
        foreach (var file in LargeFiles)
            file.Refresh();
        foreach (var hotspot in Hotspots)
            hotspot.Refresh();
        if (CurrentNode is not null)
            TreemapItems = BuildTreemap(CurrentNode.Node);
        RaiseResultTexts();
        OnPropertyChanged(nameof(StatusText));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Enumerating volumes failed.")]
    private partial void LogVolumesFailed(Exception exception);
}
