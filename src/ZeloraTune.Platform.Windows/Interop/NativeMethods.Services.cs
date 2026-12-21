// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Interop;

internal static partial class NativeMethods
{
    public const uint ScManagerConnect = 0x0001;
    public const uint ServiceChangeConfig = 0x0002;
    public const int ErrorAccessDenied = 5;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceConfigLaunchProtected = 12;

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenService(nint manager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseServiceHandle(nint handle);

    /// <summary>With <see cref="ServiceConfigLaunchProtected"/> the buffer is one DWORD (<c>SERVICE_LAUNCH_PROTECTED_INFO</c>).</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceConfig2(nint service, uint infoLevel, out uint launchProtected, uint bufferSize, out uint bytesNeeded);
}
