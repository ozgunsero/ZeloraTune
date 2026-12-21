// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Installed-application enumeration and removal.
/// Windows: <c>Uninstall</c> keys (HKLM 64/32-bit views + HKCU) and <c>PackageManager</c> for MSIX/UWP.
/// </summary>
public interface IPlatformUninstaller
{
    Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the app's own uninstaller (quiet variant when <see cref="UninstallOptions.Silent"/>) and reports whether the
    /// app is actually gone. Never deletes anything itself: with <see cref="UninstallOptions.ForceRemoval"/> the caller
    /// removes <see cref="GetRegistrationArtifacts"/> through the safety engine (quarantined, restorable), and files are
    /// handled by the leftover scanner.
    /// </summary>
    Task<UninstallResult> UninstallAsync(
        InstalledApp app,
        UninstallOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>The OS registration of an app (its Uninstall registry key) — what force removal deletes.</summary>
    IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app);
}

/// <summary>Heuristic search for files, registry keys, services, tasks and firewall rules left behind by an app.</summary>
public interface IPlatformLeftoverScanner
{
    Task<IReadOnlyList<Leftover>> ScanAsync(
        InstalledApp app,
        Services.IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
