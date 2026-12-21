// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;

namespace ZeloraTune.App.ViewModels.Storage;

/// <summary>Row of the storage tree-grid (one level at a time, drill-down navigation).</summary>
public sealed partial class StorageNodeViewModel(StorageNode node, ILocalizationService localization) : ObservableObject
{
    public StorageNode Node { get; } = node;

    public string Name => Node.IsFileGroup ? localization.Format("Storage.SmallFiles", Node.FileCount) : Node.Name;

    public string FullPath => Node.FullPath;

    public bool IsDirectory => Node.IsDirectory;

    public bool CanDrill => Node.IsDirectory && Node.Children.Count > 0;

    public long SizeBytes => Node.SizeBytes;

    public string SizeText => localization.FormatBytes(Node.SizeBytes);

    public long FileCount => Node.FileCount;

    public string FileCountText => Node.FileCount.ToString("N0", localization.CurrentCulture);

    /// <summary>Share of the parent in percent (0–100).</summary>
    public double Share => Node.Parent is { SizeBytes: > 0 } parent ? 100d * Node.SizeBytes / parent.SizeBytes : 100;

    public string ShareText => (Share / 100).ToString("P1", localization.CurrentCulture);

    public DateTimeOffset Modified => Node.LastWriteUtc;

    public string ModifiedText => Node.LastWriteUtc == default ? string.Empty : Node.LastWriteUtc.ToLocalTime().ToString("g", localization.CurrentCulture);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class LargeFileViewModel(StorageNode file, ILocalizationService localization) : ObservableObject
{
    public StorageNode Node { get; } = file;

    public string Name => Node.Name;

    public string Folder => Path.GetDirectoryName(Node.FullPath) ?? string.Empty;

    public string FullPath => Node.FullPath;

    public long SizeBytes => Node.SizeBytes;

    public string SizeText => localization.FormatBytes(Node.SizeBytes);

    public DateTimeOffset Modified => Node.LastWriteUtc;

    public string ModifiedText => Node.LastWriteUtc.ToLocalTime().ToString("g", localization.CurrentCulture);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class HotspotViewModel(MicroFileHotspot hotspot, ILocalizationService localization) : ObservableObject
{
    public string Path => hotspot.DirectoryPath;

    public long FileCount => hotspot.FileCount;

    public string FileCountText => hotspot.FileCount.ToString("N0", localization.CurrentCulture);

    public string TotalText => localization.FormatBytes(hotspot.TotalBytes);

    public string AverageText => localization.FormatBytes((long)hotspot.AverageFileSize);

    public void Refresh() => OnPropertyChanged(string.Empty);
}
