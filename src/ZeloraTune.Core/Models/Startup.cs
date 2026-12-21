// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Models;

/// <summary>Where an auto-start entry is registered. Covers all target OSes.</summary>
public enum StartupLocationKind
{
    RegistryRun,
    RegistryRunOnce,
    StartupFolder,
    ScheduledTask,
    Service,
    LaunchAgent,
    LaunchDaemon,
    SystemdUnit,
    XdgAutostart,

    /// <summary>A Store (MSIX) app's own startup task (Windows <c>windows.startupTask</c>).</summary>
    StoreApp,
}

public enum StartupScope
{
    CurrentUser,
    AllUsers,
}

public enum StartupImpact
{
    NotMeasured,
    None,
    Low,
    Medium,
    High,
}

/// <summary>An auto-start item. <see cref="Id"/> is stable across enumerations so toggles can be persisted.</summary>
/// <remarks>
/// <see cref="IsProtected"/>: the program that owns the entry blocks changes even for administrators (e.g. an
/// antivirus self-protection); it can only be changed from that program's own settings.
/// </remarks>
public sealed record StartupEntry(
    string Id,
    string Name,
    string Command,
    string? ExecutablePath,
    string? Publisher,
    StartupLocationKind Location,
    StartupScope Scope,
    string LocationDetail,
    bool IsEnabled,
    bool IsOsComponent,
    StartupImpact Impact,
    TimeSpan? EstimatedBootDelay,
    bool CanToggle = true,
    bool CanRemove = true,
    bool IsProtected = false);
