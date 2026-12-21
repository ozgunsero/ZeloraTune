// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;

namespace ZeloraTune.App.ViewModels.Smart;

public sealed partial class SimilarGroupViewModel(SimilarImageGroup group, ILocalizationService localization) : ObservableObject
{
    public SimilarImageGroup Group { get; } = group;

    public ObservableCollection<SmartImageViewModel> Images { get; } = [];

    public string Header => localization.Format("Smart.GroupHeader", Images.Count);

    /// <summary>Space freed by keeping only the best picture.</summary>
    public long Reclaimable => Images.Where(i => !i.IsBest).Sum(i => i.Image.SizeBytes);

    public string ReclaimText => localization.Format("Smart.GroupReclaim", localization.FormatBytes(Reclaimable));

    public void Refresh()
    {
        OnPropertyChanged(nameof(Header));
        OnPropertyChanged(nameof(ReclaimText));
    }
}

/// <summary>
/// One picture, shared by every list it appears in (a group, the blurry list, the screenshot list), so a mark set on
/// one tab shows on the others. The thumbnail is decoded on first use — i.e. only for rows the list realizes.
/// </summary>
public sealed partial class SmartImageViewModel : ObservableObject, IDisposable
{
    private const int ThumbnailWidth = 176;
    private static readonly SemaphoreSlim Decoders = new(4);

    private readonly ILocalizationService _localization;
    private readonly Func<SmartImageViewModel, bool> _canMark;
    private readonly Action _changed;
    private Bitmap? _thumbnail;
    private bool _thumbnailRequested;
    private bool _disposed;
    private bool _isMarked;

    public SmartImageViewModel(ImageInfo image, ILocalizationService localization, Func<SmartImageViewModel, bool> canMark, Action changed)
    {
        Image = image;
        _localization = localization;
        _canMark = canMark;
        _changed = changed;
    }

    public ImageInfo Image { get; }

    public List<FlaggedImage> Flags { get; } = [];

    public SimilarGroupViewModel? Group { get; set; }

    [ObservableProperty]
    public partial bool IsBest { get; set; }

    public string Name => Path.GetFileName(Image.Path);

    public string Folder => Path.GetDirectoryName(Image.Path) ?? string.Empty;

    public string SizeText => _localization.FormatBytes(Image.SizeBytes);

    public string DetailsText => $"{Image.Width} × {Image.Height} · {SizeText}";

    public string ModifiedText => Image.LastWriteUtc.ToLocalTime().ToString("d", _localization.CurrentCulture);

    /// <summary>Why the picture is suggested, e.g. "Blurry · 92% sure".</summary>
    public string ReasonText => string.Join(" · ", Flags.Select(f =>
        _localization.Format($"Smart.Flag.{f.Flag}", Math.Round(f.Confidence * 100))));

    public bool IsMarked
    {
        get => _isMarked;
        set
        {
            if (value == _isMarked)
                return;
            if (value && !_canMark(this))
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

    public Bitmap? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested)
            {
                _thumbnailRequested = true;
                _ = LoadThumbnailAsync();
            }

            return _thumbnail;
        }
    }

    public void SetMarkSilently(bool marked)
    {
        if (_isMarked == marked)
            return;
        _isMarked = marked;
        OnPropertyChanged(nameof(IsMarked));
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(DetailsText));
        OnPropertyChanged(nameof(ModifiedText));
        OnPropertyChanged(nameof(ReasonText));
    }

    private async Task LoadThumbnailAsync()
    {
        await Decoders.WaitAsync().ConfigureAwait(false);
        Bitmap? bitmap = null;
        try
        {
            if (!_disposed)
            {
                using var stream = File.OpenRead(Image.Path);
                bitmap = Bitmap.DecodeToWidth(stream, ThumbnailWidth, BitmapInterpolationMode.MediumQuality);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Unsupported (e.g. HEIC without a codec) or removed meanwhile: the row shows its icon instead.
        }
        finally
        {
            Decoders.Release();
        }

        if (bitmap is null)
            return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed)
            {
                bitmap.Dispose();
                return;
            }

            _thumbnail = bitmap;
            OnPropertyChanged(nameof(Thumbnail));
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _thumbnail?.Dispose();
        _thumbnail = null;
    }
}

public sealed partial class ForgottenItemViewModel(ForgottenItem item, ILocalizationService localization, Action changed, SmartScanOptions options, DateTime nowUtc) : ObservableObject
{
    public ForgottenItem Item { get; } = item;

    public string Name => Path.GetFileName(Item.Path);

    public string Folder => Path.GetDirectoryName(Item.Path) ?? string.Empty;

    public string SizeText => localization.FormatBytes(Item.SizeBytes);

    public string ReasonText => localization[$"Smart.Reason.{Item.Reason}"];

    public string LastUsedText => localization.Format("Smart.LastUsed", Item.LastUsedUtc.ToLocalTime().ToString("d", localization.CurrentCulture));

    /// <summary>Days since the file was last changed or opened (for a build folder: since its project last changed).</summary>
    public int DaysUnused => Math.Max(0, (int)(nowUtc - Item.LastUsedUtc).TotalDays);

    /// <summary>Why exactly this item matched: its own age/size next to the criterion it exceeded.</summary>
    public string RuleText => Item.Reason switch
    {
        ForgottenReason.OldInstaller => localization.Format("Smart.Rule.OldInstaller", DaysUnused, (int)options.InstallerAge.TotalDays),
        ForgottenReason.OldArchive => localization.Format("Smart.Rule.OldArchive", DaysUnused, (int)options.ArchiveAge.TotalDays),
        ForgottenReason.PartialDownload => localization.Format("Smart.Rule.PartialDownload", DaysUnused, (int)options.PartialDownloadAge.TotalDays),
        ForgottenReason.LargeUnused => localization.Format("Smart.Rule.LargeUnused", DaysUnused, (int)options.UnusedAge.TotalDays, localization.FormatBytes(options.LargeFileBytes)),
        ForgottenReason.StaleBuildOutput => localization.Format("Smart.Rule.StaleBuildOutput", DaysUnused, (int)options.BuildOutputAge.TotalDays),
        _ => localization["Smart.Rule.DuplicateDownload"],
    };

    public Geometry Icon => Item.IsDirectory ? FolderIcon : FileIcon;

    private static readonly Geometry FolderIcon = StreamGeometry.Parse(IconData.Folder);
    private static readonly Geometry FileIcon = StreamGeometry.Parse(IconData.File);

    [ObservableProperty]
    public partial bool IsMarked { get; set; }

    partial void OnIsMarkedChanged(bool value) => changed();

    public void Refresh()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ReasonText));
        OnPropertyChanged(nameof(LastUsedText));
        OnPropertyChanged(nameof(RuleText));
    }
}
