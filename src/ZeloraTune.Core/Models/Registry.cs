// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>Kinds of invalid registry entries the registry cleaner looks for.</summary>
public enum RegistryIssueCategory
{
    /// <summary>SharedDLLs reference counts for DLLs that no longer exist.</summary>
    SharedDlls,

    /// <summary>"Apps &amp; features" entries whose uninstaller and install folder are gone.</summary>
    ObsoleteSoftware,

    /// <summary>App Paths registrations of programs that no longer exist.</summary>
    AppPaths,

    /// <summary>Run/RunOnce entries that start a missing program.</summary>
    StartupEntries,

    /// <summary>Explorer's cached display names of programs that no longer exist.</summary>
    MuiCache,

    /// <summary>Windows Installer folder references to folders that no longer exist.</summary>
    InstallerFolders,

    /// <summary>Windows Firewall rules for programs that no longer exist.</summary>
    FirewallRules,

    /// <summary>File types / "Open with" registrations whose program no longer exists.</summary>
    FileAssociations,

    /// <summary>COM / ActiveX classes whose server DLL or EXE no longer exists.</summary>
    ComClasses,

    /// <summary>Services (not drivers) whose program file no longer exists.</summary>
    Services,
}

public enum RegistryRisk
{
    Safe,
    Moderate,
    High,
}

/// <param name="Category">The category.</param>
/// <param name="Risk">How careful the user should be (advanced categories are not pre-selected).</param>
/// <param name="EnabledByDefault">Scanned and fixed unless the user unticks it.</param>
public sealed record RegistryCategoryInfo(RegistryIssueCategory Category, RegistryRisk Risk, bool EnabledByDefault);

/// <summary>One invalid registry entry and why it is considered invalid.</summary>
/// <param name="Category">The category.</param>
/// <param name="Artifact">The key, value, firewall rule or service to remove.</param>
/// <param name="Problem">What is wrong, e.g. "File not found: C:\…\app.exe".</param>
public sealed record RegistryIssue(RegistryIssueCategory Category, ArtifactReference Artifact, LocalizedMessage Problem);

/// <summary>A registry value as shown to the user (data rendered as text, truncated when long).</summary>
public sealed record RegistryValueInfo(string Name, string Kind, string Data);

/// <summary>Read-only look into a registry key before it is deleted.</summary>
/// <param name="Path">Key path.</param>
/// <param name="Exists">Whether the key exists.</param>
/// <param name="SubKeyCount">Number of direct sub-keys (deleted with the key).</param>
/// <param name="Values">The key's values (at most the requested number).</param>
/// <param name="Truncated">More values exist than were returned.</param>
public sealed record RegistryKeyPreview(string Path, bool Exists, int SubKeyCount, IReadOnlyList<RegistryValueInfo> Values, bool Truncated);

/// <summary>A process running from a program's folder; it must end before the program's files can be removed.</summary>
public sealed record RunningProcessInfo(int ProcessId, string Name, string Path);

/// <summary>Everything a forced uninstall would remove, for review.</summary>
/// <param name="App">The program.</param>
/// <param name="Processes">Processes running from its folder.</param>
/// <param name="Items">Registry keys and values, files and folders, services, tasks and firewall rules.</param>
public sealed record ForceUninstallAnalysis(InstalledApp App, IReadOnlyList<RunningProcessInfo> Processes, IReadOnlyList<Leftover> Items);
