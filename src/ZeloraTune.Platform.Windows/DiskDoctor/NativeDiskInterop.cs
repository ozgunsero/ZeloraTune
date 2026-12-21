// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>
/// Raw disk and volume access for Disk Doctor. Devices are opened for reading only; <see cref="FileFlagNoBuffering"/>
/// bypasses the Windows cache so every read reaches the drive (buffers and offsets must then be sector-aligned).
/// </summary>
internal static unsafe partial class NativeDiskInterop
{
    public const uint GenericRead = 0x80000000;
    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint OpenExisting = 3;
    public const uint FileFlagNoBuffering = 0x20000000;
    public const uint FileFlagSequentialScan = 0x08000000;
    public const uint FileBegin = 0;

    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    public const uint IoctlStorageQueryProperty = 0x002D1400;
    public const uint FsctlIsVolumeDirty = 0x00090078;
    public const uint FsctlLookupStreamFromCluster = 0x000901FC;

    public const uint VolumeIsDirty = 0x1;

    public const int StorageDeviceProtocolSpecificProperty = 50;
    public const int ProtocolTypeNvme = 3;
    public const int NvmeDataTypeLogPage = 2;
    public const int NvmeLogPageHealthInfo = 2;
    public const int NvmeHealthLogSize = 512;

    // Read errors that mean "this sector cannot be read" (as opposed to "the device went away").
    public const int ErrorCrc = 23;
    public const int ErrorSectorNotFound = 27;
    public const int ErrorReadFault = 30;
    public const int ErrorGenFailure = 31;
    public const int ErrorDeviceHardwareError = 483;
    public const int ErrorIoDevice = 1117;
    public const int ErrorNotReady = 21;
    public const int ErrorDeviceNotConnected = 1167;
    public const int ErrorNoSuchDevice = 433;

    /// <summary>DISK_GEOMETRY_EX up to the disk size (the partition/detection data after it is not needed).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DiskGeometryEx
    {
        public long Cylinders;
        public int MediaType;
        public uint TracksPerCylinder;
        public uint SectorsPerTrack;
        public uint BytesPerSector;
        public long DiskSize;
    }

    /// <summary>STORAGE_PROTOCOL_SPECIFIC_DATA.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StorageProtocolSpecificData
    {
        public int ProtocolType;
        public int DataType;
        public uint ProtocolDataRequestValue;
        public uint ProtocolDataRequestSubValue;
        public uint ProtocolDataOffset;
        public uint ProtocolDataLength;
        public uint FixedProtocolReturnData;
        public uint ProtocolDataRequestSubValue2;
        public uint ProtocolDataRequestSubValue3;
        public uint ProtocolDataRequestSubValue4;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle file, void* buffer, uint bytesToRead, out uint bytesRead, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFilePointerEx(SafeFileHandle file, long distance, out long newPosition, uint moveMethod);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, void* inBuffer, uint inSize, void* outBuffer, uint outSize, out uint bytesReturned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetDiskFreeSpace(string rootPath, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    /// <summary>Opens a device or file for reading (no write access is ever requested).</summary>
    public static SafeFileHandle OpenForRead(string path, bool unbuffered) =>
        CreateFile(path, GenericRead, FileShareRead | FileShareWrite, 0, OpenExisting, unbuffered ? FileFlagNoBuffering : 0, 0);

    /// <summary>Opens a device with no access rights: enough for query IOCTLs.</summary>
    public static SafeFileHandle OpenForQuery(string path) =>
        CreateFile(path, 0, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);

    /// <summary>A read error that marks the sector bad; any other error means the device is gone or the request is wrong.</summary>
    public static bool IsMediaError(int error) =>
        error is ErrorCrc or ErrorSectorNotFound or ErrorReadFault or ErrorGenFailure or ErrorDeviceHardwareError or ErrorIoDevice;

    public static bool IsDeviceGone(int error) => error is ErrorNotReady or ErrorDeviceNotConnected or ErrorNoSuchDevice;
}
