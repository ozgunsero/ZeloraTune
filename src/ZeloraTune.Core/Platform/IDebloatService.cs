// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Windows debloat, privacy and system tweaks. Every tweak reports its live state and can be applied or reverted to
/// the Windows default; nothing is a one-way script. Callers create the safety checkpoint (restore point and
/// <see cref="GetBackupArtifacts"/> in the quarantine vault) before <see cref="ApplyAsync"/>.
/// </summary>
public interface IDebloatService
{
    /// <summary><c>false</c> on platforms without these settings (the page is then hidden).</summary>
    bool IsSupported { get; }

    IReadOnlyList<DebloatRuleInfo> Rules { get; }

    /// <summary>Reads every tweak's live state.</summary>
    Task<IReadOnlyList<DebloatRuleItem>> InspectAsync(CancellationToken cancellationToken = default);

    /// <summary>The existing registry keys and services the changes will modify, for the backup taken before them.</summary>
    IReadOnlyList<ArtifactReference> GetBackupArtifacts(IReadOnlyCollection<DebloatChange> changes);

    /// <summary>Applies or reverts each tweak. One failing tweak never stops the others.</summary>
    Task<IReadOnlyList<DebloatChangeResult>> ApplyAsync(
        IReadOnlyList<DebloatChange> changes,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Pre-installed Store apps found on this PC that the module offers to remove (protected apps never appear).</summary>
    Task<IReadOnlyList<AppxBloatPackage>> FindPackagesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the apps for the current user and, with <paramref name="deprovision"/>, stops Windows from installing
    /// them for new user accounts. Protected apps (Store, App Installer, frameworks) are always refused.
    /// </summary>
    Task<IReadOnlyList<ItemResult>> RemovePackagesAsync(
        IReadOnlyList<AppxBloatPackage> packages,
        bool deprovision,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the app's Microsoft Store page (to reinstall it), with the user's normal rights.</summary>
    bool OpenStorePage(string familyName);

    /// <summary>Restarts Windows Explorer (taskbar, Start, open folder windows) so UI tweaks take effect.</summary>
    Task<bool> RestartExplorerAsync(CancellationToken cancellationToken = default);
}
