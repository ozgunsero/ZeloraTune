// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>Static facts about the host OS and the current process.</summary>
public interface IPlatformInfo
{
    OperatingSystemFamily Family { get; }

    /// <summary>Human-readable OS name and build, e.g. "Windows 11 Pro 26100".</summary>
    string OsDescription { get; }

    System.Runtime.InteropServices.Architecture OsArchitecture { get; }

    /// <summary><c>true</c> when running elevated (Administrator / root).</summary>
    bool IsElevated { get; }
}

/// <summary>
/// Hard-coded, non-configurable safety net: OS paths and processes that no module may ever touch,
/// regardless of user settings. Applied in addition to the user's exclusion list.
/// </summary>
public interface IPlatformProtectionPolicy
{
    /// <summary>Returns <c>true</c> if <paramref name="fullPath"/> is (or is inside) an OS-critical location.</summary>
    bool IsProtectedPath(string fullPath);

    /// <summary>Returns <c>true</c> if a protected location lies inside <paramref name="directory"/>.</summary>
    bool ContainsProtectedPath(string directory);

    /// <summary>Returns <c>true</c> if terminating/suspending/trimming the process could destabilize the OS.</summary>
    bool IsCriticalProcess(string processName);

    /// <summary>
    /// Returns <c>true</c> if the registry key (<c>HKLM\Software\Vendor</c> form) may never be deleted: hive roots and
    /// structural keys (Software, Classes, CLSID, Run, Uninstall…), or anything inside a sealed system tree
    /// (SYSTEM, SAM, Windows NT, Policies…). Always <c>false</c> where there is no registry.
    /// </summary>
    bool IsProtectedRegistryKey(string keyPath);

    /// <summary>Returns <c>true</c> if a value of this key may never be deleted (the key lies in a sealed system tree).</summary>
    bool IsProtectedRegistryValue(string keyPath, string? valueName);
}
