// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Junk;

/// <summary>Contents of the Recycle Bin on one drive.</summary>
/// <param name="Root">Drive root, e.g. <c>C:\</c>.</param>
/// <param name="SizeBytes">Total size of the deleted items.</param>
/// <param name="ItemCount">Number of deleted items.</param>
public sealed record RecycleBinDrive(string Root, long SizeBytes, long ItemCount);

/// <summary>
/// The current user's Recycle Bin. Injectable (through <see cref="JunkLocations"/>) so tests never query or empty the
/// real one: the test sandbox has no Recycle Bin at all.
/// </summary>
public interface IRecycleBin
{
    /// <summary>Drives whose Recycle Bin holds something.</summary>
    IReadOnlyList<RecycleBinDrive> Query();

    /// <summary>Empties the Recycle Bin of every drive (no confirmation, no progress window, no sound).</summary>
    bool Empty();
}

/// <summary>
/// Shell implementation: <c>SHQueryRecycleBin</c> per drive and <c>SHEmptyRecycleBin</c> — the same as Explorer's
/// "Empty Recycle Bin", so the shell keeps its own bookkeeping (and the Recycle Bin icon) correct. The files inside
/// <c>$Recycle.Bin</c> are never touched directly.
/// </summary>
internal sealed partial class WindowsRecycleBin : IRecycleBin
{
    private const uint NoConfirmation = 0x1;
    private const uint NoProgressUi = 0x2;
    private const uint NoSound = 0x4;

    public IReadOnlyList<RecycleBinDrive> Query()
    {
        var drives = new List<RecycleBinDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                var info = new QueryInfo { Size = Marshal.SizeOf<QueryInfo>() };
                if (SHQueryRecycleBin(drive.RootDirectory.FullName, ref info) == 0 && info.ItemCount > 0)
                    drives.Add(new RecycleBinDrive(drive.RootDirectory.FullName, info.Bytes, info.ItemCount));
            }
            catch (IOException)
            {
                // Drive went away meanwhile.
            }
        }

        return drives;
    }

    public bool Empty() =>
        // An already empty bin may report E_UNEXPECTED; the caller judges the outcome by querying again.
        SHEmptyRecycleBin(0, null, NoConfirmation | NoProgressUi | NoSound) == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInfo
    {
        public int Size;
        public long Bytes;
        public long ItemCount;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHQueryRecycleBin(string? rootPath, ref QueryInfo info);

    [LibraryImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHEmptyRecycleBin(nint window, string? rootPath, uint flags);
}
