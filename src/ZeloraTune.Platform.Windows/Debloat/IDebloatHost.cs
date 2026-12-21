// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Win32;

namespace ZeloraTune.Platform.Windows.Debloat;

/// <summary>An installed or provisioned Store package as the debloater sees it.</summary>
internal sealed record AppxPackageInfo(string Name, string FamilyName, string FullName, string DisplayName, string? Publisher, string Version);

/// <summary>
/// Everything <see cref="WindowsDebloatService"/> changes on the system goes through this host, so tests can run the
/// service against a throwaway registry key and fake services, tasks, power plans and packages.
/// </summary>
internal interface IDebloatHost
{
    int BuildNumber { get; }

    /// <summary>The root that <c>HKLM\…</c> / <c>HKCU\…</c> sub-key paths are opened under.</summary>
    RegistryKey OpenBaseKey(RegistryHive hive);

    /// <summary>Changes a service's start type (the caller reads it back from the registry).</summary>
    Task SetServiceStartAsync(string name, ServiceStart start, CancellationToken cancellationToken);

    /// <summary>Stops (<paramref name="run"/> = <c>false</c>) or starts a service; best effort.</summary>
    Task SetServiceRunningAsync(string name, bool run, CancellationToken cancellationToken);

    /// <summary><c>null</c> when the task does not exist (or cannot be read).</summary>
    Task<bool?> IsTaskEnabledAsync(string path, CancellationToken cancellationToken);

    Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken);

    /// <summary>The active power scheme, or <c>null</c> when it cannot be read.</summary>
    Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> ListPowerSchemesAsync(CancellationToken cancellationToken);

    /// <summary>Runs <c>powercfg.exe</c>; throws <see cref="InvalidOperationException"/> with its output when it fails.</summary>
    Task RunPowerCfgAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>Pushes the pointer settings stored in the registry to the running session.</summary>
    void RefreshMouseSettings(int speed, int threshold1, int threshold2);

    IReadOnlyList<AppxPackageInfo> FindInstalledPackages();

    IReadOnlyList<AppxPackageInfo> FindProvisionedPackages();

    Task RemovePackageAsync(string fullName, CancellationToken cancellationToken);

    Task DeprovisionPackageAsync(string familyName, CancellationToken cancellationToken);

    bool OpenUri(string uri);

    Task<bool> RestartExplorerAsync(CancellationToken cancellationToken);
}
