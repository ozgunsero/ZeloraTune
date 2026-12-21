// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Infrastructure.Duplicates;

/// <summary>Extension-based media classification for grouping and preview.</summary>
public static class FileKinds
{
    private static readonly Dictionary<string, FileKind> Map = Build();

    public static FileKind Classify(string path) =>
        Map.TryGetValue(Path.GetExtension(path).ToLowerInvariant(), out var kind) ? kind : FileKind.Other;

    private static Dictionary<string, FileKind> Build()
    {
        var map = new Dictionary<string, FileKind>(StringComparer.Ordinal);
        void Add(FileKind kind, params string[] extensions)
        {
            foreach (var e in extensions)
                map[e] = kind;
        }

        Add(FileKind.Photo, ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".svg", ".ico", ".avif", ".jxl");
        Add(FileKind.Video, ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".3gp", ".ts", ".mts", ".m2ts", ".vob");
        Add(FileKind.Audio, ".mp3", ".flac", ".wav", ".aac", ".ogg", ".opus", ".m4a", ".wma", ".aiff", ".alac", ".ape", ".mid", ".midi");
        Add(FileKind.Document, ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".txt", ".md", ".csv", ".epub", ".mobi", ".pages", ".numbers", ".key", ".xps", ".one");
        Add(FileKind.Archive, ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".iso", ".img", ".cab", ".dmg", ".vhd", ".vhdx", ".wim");
        return map;
    }
}

/// <summary>Volume serial + file index: identifies hard links to the same data (Windows).</summary>
internal static partial class FileIdentity
{
    public static (ulong Volume, ulong Index)? TryGet(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info)
                ? (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        // FILETIME is two DWORDs (4-byte aligned) — modelled as uint pairs so no padding is introduced.
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
}
