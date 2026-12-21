// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Finds invalid registry entries — references to files, folders and programs that no longer exist. Read-only:
/// removal goes through <see cref="ISafetyEngine"/>, so every fix is backed up and restorable. A reference that
/// cannot be checked with certainty (network or removable drive, access denied, relative path) is never reported.
/// </summary>
public interface IPlatformRegistryCleaner
{
    IReadOnlyList<RegistryCategoryInfo> Categories { get; }

    Task<IReadOnlyList<RegistryIssue>> ScanAsync(
        IReadOnlySet<RegistryIssueCategory> categories,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Read-only registry viewing for review screens.</summary>
public interface IPlatformRegistryBrowser
{
    /// <summary>The key's values (at most <paramref name="maxValues"/>) and its number of sub-keys.</summary>
    RegistryKeyPreview Preview(string keyPath, int maxValues = 64);

    /// <summary>Opens the system registry editor at the key; <c>false</c> if it could not be started.</summary>
    bool OpenInEditor(string keyPath);
}

/// <summary>Removal of programs whose own uninstaller is missing or fails.</summary>
public interface IPlatformForceUninstaller
{
    /// <summary>
    /// Deep scan for everything the program left: its registration (including Windows Installer data), registry keys
    /// and values, files and folders, services, scheduled tasks, firewall rules — and processes running from its folder.
    /// </summary>
    Task<ForceUninstallAnalysis> AnalyzeAsync(
        InstalledApp app,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Ends the processes (critical system processes are never touched).</summary>
    Task<IReadOnlyList<ItemResult>> EndProcessesAsync(IReadOnlyList<RunningProcessInfo> processes, CancellationToken cancellationToken = default);
}
