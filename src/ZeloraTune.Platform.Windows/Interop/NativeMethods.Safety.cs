// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Interop;

internal static unsafe partial class NativeMethods
{
    // ---- System Restore (srrestoreptapi.h; structures are 1-byte packed) ----
    public const int BeginSystemChange = 100;
    public const int EndSystemChange = 101;
    public const int ModifySettings = 12;
    public const int MaxRestorePointDescription = 256;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct RestorePointInfo
    {
        public int EventType;
        public int RestorePointType;
        public long SequenceNumber;
        public fixed char Description[MaxRestorePointDescription];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct StateManagerStatus
    {
        public int Status;
        public long SequenceNumber;
    }

    [LibraryImport("srclient.dll", EntryPoint = "SRSetRestorePointW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SRSetRestorePoint(RestorePointInfo* info, StateManagerStatus* status);

    // ---- Restart Manager (who holds a file open) ----
    public const int ErrorMoreData = 234;
    private const int CchRmSessionKey = 32;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    [StructLayout(LayoutKind.Sequential)]
    public struct RmUniqueProcess
    {
        public int ProcessId;
        public uint StartTimeLow;   // FILETIME split into DWORDs keeps 4-byte alignment (no padding).
        public uint StartTimeHigh;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        public fixed char AppName[CchRmMaxAppName + 1];
        public fixed char ServiceShortName[CchRmMaxSvcName + 1];
        public int ApplicationType;
        public int AppStatus;
        public int TsSessionId;
        public int Restartable;
    }

    [LibraryImport("rstrtmgr.dll")]
    public static partial int RmStartSession(out uint sessionHandle, int sessionFlags, char* sessionKey);

    [LibraryImport("rstrtmgr.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        string[] fileNames,
        uint applicationCount,
        nint applications,
        uint serviceCount,
        nint serviceNames);

    [LibraryImport("rstrtmgr.dll")]
    public static partial int RmGetList(uint sessionHandle, out uint needed, ref uint count, RmProcessInfo* affectedApps, out uint rebootReasons);

    [LibraryImport("rstrtmgr.dll")]
    public static partial int RmEndSession(uint sessionHandle);

    public static int RmSessionKeyLength => CchRmSessionKey + 1;

    // ---- Shell file operations (Recycle Bin) ----
    public const uint FoDelete = 0x0003;
    public const ushort FofSilent = 0x0004;
    public const ushort FofNoConfirmation = 0x0010;
    public const ushort FofAllowUndo = 0x0040;
    public const ushort FofNoErrorUi = 0x0400;
    public const ushort FofWantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    public struct ShFileOpStruct
    {
        public nint Hwnd;
        public uint Func;
        public nint From;
        public nint To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    public static partial int SHFileOperation(ref ShFileOpStruct operation);

    // ---- Delete on reboot ----
    public const uint MoveFileDelayUntilReboot = 0x4;

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileEx(string existingFileName, string? newFileName, uint flags);
}
