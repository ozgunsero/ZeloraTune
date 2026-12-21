// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>Well-known application directories. Resolved per-OS by the infrastructure layer.</summary>
public interface IAppPaths
{
    /// <summary>Per-user writable data root (Windows: <c>%APPDATA%\ZeloraTune</c>).</summary>
    string DataDirectory { get; }

    string SettingsFile { get; }

    /// <summary>Locale dictionaries shipped with the app (read-only, next to the executable).</summary>
    string BundledLocalesDirectory { get; }

    /// <summary>User-supplied/override locale dictionaries; overlaid on top of the bundled ones.</summary>
    string UserLocalesDirectory { get; }

    /// <summary>
    /// Machine-wide folder that only administrators can write (Windows: <c>%ProgramData%\ZeloraTune</c>, secured at
    /// startup). Everything the elevated process later trusts lives here: quarantine backups that are restored with
    /// admin rights, the boost journal that restarts services, temporary task definitions, the runtime extraction cache.
    /// </summary>
    string ProtectedDataDirectory { get; }

    /// <summary>Quarantine vault of the current user, inside <see cref="ProtectedDataDirectory"/>.</summary>
    string QuarantineDirectory { get; }

    string LogsDirectory { get; }
}
