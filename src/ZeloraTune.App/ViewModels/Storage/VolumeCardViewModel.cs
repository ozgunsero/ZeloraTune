// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.ViewModels.Storage;

/// <summary>A drive card: capacity, media type and the hardware-appropriate optimization action.</summary>
public sealed partial class VolumeCardViewModel : ObservableObject
{
    private readonly IPlatformDiskService _disks;
    private readonly IDialogService _dialogs;
    private readonly ILocalizationService _localization;
    private LocalizedMessage? _status;

    public VolumeCardViewModel(VolumeInfo info, IPlatformDiskService disks, IDialogService dialogs, ILocalizationService localization)
    {
        Info = info;
        _disks = disks;
        _dialogs = dialogs;
        _localization = localization;
        IsOptimizableFileSystem = OperatingSystem.IsLinux()
            ? info.FileSystem is "ext4" or "btrfs" or "xfs" or "f2fs"
            : info.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || info.FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
        Recommended = IsOptimizableFileSystem ? DriveOptimizationPolicy.Recommend(info.MediaType, null) : DriveOptimizationKind.None;
    }

    /// <summary>
    /// The Windows optimizer (defrag.exe) handles NTFS and ReFS only; on Linux fstrim/e4defrag/btrfs/xfs_fsr cover the
    /// native file systems. exFAT/FAT/NTFS-on-Linux volumes are left alone.
    /// </summary>
    public bool IsOptimizableFileSystem { get; }

    public VolumeInfo Info { get; }

    public DriveOptimizationKind Recommended { get; private set; }

    public string Root => Info.RootPath;

    public string Title
    {
        get
        {
            var letter = Info.RootPath.TrimEnd('\\');
            var label = string.IsNullOrWhiteSpace(Info.Label) ? _localization["Storage.LocalDisk"] : Info.Label;
            return $"{label} ({letter})";
        }
    }

    public string MediaText => _localization[$"Enums.DriveMediaType.{Info.MediaType}"];

    public string Hardware => string.Join(" · ", new[] { Info.PhysicalDiskModel, Info.BusType, Info.FileSystem }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public double UsedPercent => Info.UsedFraction * 100;

    public string CapacityText => _localization.Format("Dashboard.DiskFree", _localization.FormatBytes(Info.FreeBytes), _localization.FormatBytes(Info.TotalBytes));

    public string RecommendationText => IsOptimizableFileSystem
        ? _localization[$"Storage.Recommendation.{Recommended}"]
        : _localization.Format("Storage.Recommendation.UnsupportedFileSystem", Info.FileSystem);

    public bool CanOptimize => Recommended != DriveOptimizationKind.None && !IsBusy;

    public bool CanAnalyze => Info.MediaType == DriveMediaType.Hdd && IsOptimizableFileSystem && !IsBusy;

    public string OptimizeText => _localization[$"Storage.Optimize.{(Recommended == DriveOptimizationKind.None ? DriveOptimizationKind.Retrim : Recommended)}"];

    public string? StatusText => _status is null ? null : _localization.Render(_status);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOptimize), nameof(CanAnalyze))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    [RelayCommand]
    private async Task OptimizeAsync()
    {
        if (Recommended == DriveOptimizationKind.Defragment
            && !await _dialogs.ConfirmAsync(OptimizeText, _localization["Storage.DefragConfirm"]))
            return;

        await RunAsync(async progress =>
        {
            var result = await _disks.OptimizeAsync(Info.RootPath, Recommended, progress);
            return !result.Succeeded
                ? result.Message ?? new LocalizedMessage("Storage.OptimizeFailed", -1)
                : result is { Kind: DriveOptimizationKind.Defragment, FragmentedPercentBefore: { } before, FragmentedPercentAfter: { } after }
                    ? new LocalizedMessage("Storage.DefragDone", before / 100, after / 100)
                    : new LocalizedMessage("Storage.OptimizeDone", FormatDuration(result.Duration));
        });
    }

    [RelayCommand]
    private Task AnalyzeAsync() => RunAsync(async progress =>
    {
        var report = await _disks.AnalyzeAsync(Info.RootPath, progress);
        Recommended = IsOptimizableFileSystem ? report.Recommendation : DriveOptimizationKind.None;
        OnPropertyChanged(nameof(Recommended));
        OnPropertyChanged(nameof(RecommendationText));
        OnPropertyChanged(nameof(OptimizeText));
        return new LocalizedMessage("Storage.FragmentationResult", report.FragmentedPercent / 100, report.FragmentedFileCount);
    });

    private async Task RunAsync(Func<IProgress<OperationProgress>, Task<LocalizedMessage>> operation)
    {
        IsBusy = true;
        ProgressPercent = null;
        SetStatus(null);
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressPercent = p.Fraction * 100;
            SetStatus(new LocalizedMessage(p.StageKey));
        });
        try
        {
            SetStatus(await operation(progress));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException
#if !ZELORA_LINUX
                                       or System.Management.ManagementException
#endif
                                   )
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsBusy = false;
            ProgressPercent = null;
        }
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private string FormatDuration(TimeSpan duration) =>
        duration.TotalMinutes >= 1
            ? _localization.Format("Common.DurationMinutes", (int)duration.TotalMinutes, duration.Seconds)
            : _localization.Format("Common.DurationSeconds", Math.Max(1, (int)duration.TotalSeconds));

    public void Refresh() => OnPropertyChanged(string.Empty);
}
