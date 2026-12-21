// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Interop;

/// <summary>Source-generated (AOT-safe) Win32 imports.</summary>
internal static partial class NativeMethods
{
    private const string Kernel32 = "kernel32.dll";
    private const string Pdh = "pdh.dll";

    public const uint PdhFmtDouble = 0x00000200;
    public const uint PdhFmtNoCap100 = 0x00008000;
    public const uint PdhFmtNoScale = 0x00001000;
    public const uint ErrorSuccess = 0;

    /// <summary>Times are FILETIME values (100 ns units). Kernel time includes idle time.</summary>
    [LibraryImport(Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [LibraryImport(Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [LibraryImport(Pdh, EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

    /// <summary>English counter names work regardless of the OS display language.</summary>
    [LibraryImport(Pdh, EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PdhAddEnglishCounter(nint query, string counterPath, nint userData, out nint counter);

    [LibraryImport(Pdh)]
    public static partial uint PdhCollectQueryData(nint query);

    [LibraryImport(Pdh)]
    public static partial uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out PdhFmtCounterValue value);

    [LibraryImport(Pdh)]
    public static partial uint PdhCloseQuery(nint query);

    public const uint PdhMoreData = 0x800007D2;

    /// <summary>
    /// Every instance of a wildcard counter. <paramref name="itemBuffer"/> receives <c>PDH_FMT_COUNTERVALUE_ITEM_W</c>
    /// entries (name pointer, then a <see cref="PdhFmtCounterValue"/>); call once with 0 to learn the size.
    /// </summary>
    [LibraryImport(Pdh, EntryPoint = "PdhGetFormattedCounterArrayW")]
    public static partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint itemBuffer);

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;

        public static MemoryStatusEx Create() => new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
    }

    /// <summary>PDH_FMT_COUNTERVALUE with the union read as a double (8-byte aligned after CStatus).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct PdhFmtCounterValue
    {
        [FieldOffset(0)]
        public uint CStatus;

        [FieldOffset(8)]
        public double DoubleValue;
    }
}
