// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Auto-start enumeration and control.
/// Windows: HKLM/HKCU Run &amp; RunOnce (incl. WOW6432Node), <c>StartupApproved</c> flags, Startup folders,
/// Task Scheduler boot/logon triggers, non-Microsoft auto-start services.
/// </summary>
public interface IPlatformStartupManager
{
    Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables or disables an entry reversibly (Windows: <c>StartupApproved</c> binary flag, task enable state,
    /// service start type) — never deletes. Returns the refreshed entry.
    /// </summary>
    Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Permanently removes an entry. Callers must quarantine it first via the safety engine.</summary>
    Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// The system artifacts that make up an entry (registry values, shortcut file, task), so the safety engine can
    /// quarantine and delete them — and restore them with one click.
    /// </summary>
    IReadOnlyList<Common.ArtifactReference> GetArtifacts(StartupEntry entry);
}
