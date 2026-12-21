// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Platform;

/// <summary>How this copy of the app runs.</summary>
public enum InstallationMode
{
    /// <summary>Installed into the protected program folder, registered with the OS (Start menu, Apps &amp; features).</summary>
    Installed,

    /// <summary>Runs from wherever the executable is; settings live next to it.</summary>
    Portable,
}

/// <summary>A machine-wide installation found on this computer.</summary>
public sealed record InstalledCopy(string ExecutablePath, string Version)
{
    public string Directory => System.IO.Path.GetDirectoryName(ExecutablePath) ?? ExecutablePath;
}

/// <param name="Directory">Program folder (created if needed).</param>
/// <param name="DesktopShortcut">Also create a desktop shortcut.</param>
public sealed record InstallOptions(string Directory, bool DesktopShortcut);

/// <summary>
/// The single executable is both the installer and the app: it can install itself, update an existing installation,
/// run portable, and uninstall itself.
/// </summary>
public interface IPlatformInstallation
{
    InstallationMode Mode { get; }

    /// <summary>Full path of the running executable.</summary>
    string ExecutablePath { get; }

    /// <summary>
    /// <c>true</c> when only administrators can modify the executable (e.g. Program Files). Only then may the OS be
    /// asked to start it elevated without a prompt (scheduled cleanup, launch at sign-in); otherwise any non-elevated
    /// process could replace the file and gain admin rights.
    /// </summary>
    bool IsExecutableProtected { get; }

    /// <summary>Version of the running executable.</summary>
    string Version { get; }

    /// <summary>Suggested program folder for a new installation (Program Files).</summary>
    string DefaultInstallDirectory { get; }

    /// <summary>
    /// Checks a folder chosen for installation. Returns <c>null</c> when it is usable, otherwise the key of a
    /// localized reason (drive root, system folder, …).
    /// </summary>
    string? ValidateInstallDirectory(string directory);

    /// <summary>The machine-wide installation, if any (may be this very copy).</summary>
    InstalledCopy? FindInstalled();

    /// <summary>Copies this executable into the program folder and registers it; returns the installed path.</summary>
    Task<string> InstallAsync(InstallOptions options, CancellationToken cancellationToken = default);

    /// <summary>Removes the installation (tasks, shortcuts, registration, program folder).</summary>
    /// <param name="removeUserData">Also delete settings, history and quarantined backups.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task UninstallAsync(bool removeUserData, CancellationToken cancellationToken = default);
}
