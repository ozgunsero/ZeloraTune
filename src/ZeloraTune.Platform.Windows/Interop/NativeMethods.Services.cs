// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Interop;

internal static partial class NativeMethods
{
    public const uint ScManagerConnect = 0x0001;
    public const uint ScManagerCreateService = 0x0002;
    public const uint ServiceChangeConfig = 0x0002;
    public const int ErrorAccessDenied = 5;
    public const int ErrorServiceExists = 1073;
    public const int ErrorDuplicateServiceName = 1078;
    public const int ErrorServiceMarkedForDelete = 1072;
    public const int ErrorServiceDoesNotExist = 1060;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceStart = 0x0010;
    public const uint ServiceStop = 0x0020;
    public const uint ServiceDelete = 0x00010000;
    public const uint ServiceAllAccess = 0x000F01FF;
    public const uint ServiceWin32OwnProcess = 0x00000010;
    public const uint ServiceErrorNormal = 1;
    public const uint ServiceNoChange = 0xFFFFFFFF;
    public const uint ServiceAutoStart = 2;
    public const uint ServiceDemandStart = 3;
    public const uint ServiceDisabled = 4;
    public const uint ServiceConfigDescription = 1;
    public const uint ServiceConfigFailureActions = 2;
    public const uint ServiceConfigDelayedAutoStartInfo = 3;
    public const uint ServiceConfigLaunchProtected = 12;
    public const int ScActionRestart = 1;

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

    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateService(
        nint manager,
        string serviceName,
        string displayName,
        uint desiredAccess,
        uint serviceType,
        uint startType,
        uint errorControl,
        string binaryPathName,
        string? loadOrderGroup,
        nint tagId,
        string? dependencies,
        string? serviceStartName,
        string? password);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteService(nint service);

    /// <summary><paramref name="info"/> points at the structure of <paramref name="infoLevel"/>.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig2(nint service, uint infoLevel, nint info);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig(
        nint service,
        uint serviceType,
        uint startType,
        uint errorControl,
        string? binaryPathName,
        string? loadOrderGroup,
        nint tagId,
        string? dependencies,
        string? serviceStartName,
        string? password,
        string? displayName);

    /// <summary>Resolves <c>@%SystemRoot%\system32\x.dll,-123</c> resource strings (service descriptions).</summary>
    [LibraryImport("shlwapi.dll", EntryPoint = "SHLoadIndirectString", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHLoadIndirectString(string source, [Out] char[] outBuffer, uint outBufferSize, nint reserved);

    /// <summary>Sets only the start type of a service (everything else unchanged).</summary>
    public static bool SetStartType(string serviceName, uint startType)
    {
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0)
            return false;
        try
        {
            var service = OpenService(manager, serviceName, ServiceChangeConfig);
            if (service == 0)
                return false;
            try
            {
                return ChangeServiceConfig(service, ServiceNoChange, startType, ServiceNoChange, null, null, 0, null, null, null, null);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }
}
