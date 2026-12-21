// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

public enum AppPackageKind
{
    Win32,
    Msi,
    Msix,
    MacAppBundle,
    Homebrew,
    Deb,
    Rpm,
    Flatpak,
    Snap,

    /// <summary>Arch Linux package (pacman).</summary>
    Pacman,

    /// <summary>Self-contained Linux AppImage file.</summary>
    AppImage,
}

public enum AppArchitecture
{
    Unknown,
    X86,
    X64,
    Arm64,
    Neutral,
}

/// <summary>An installed application. Platform-specific identifiers go into <see cref="PlatformData"/>.</summary>
public sealed record InstalledApp(
    string Id,
    string DisplayName,
    string? Publisher,
    string? Version,
    DateOnly? InstallDate,
    long? EstimatedSizeBytes,
    string? InstallLocation,
    string? IconPath,
    AppPackageKind Kind,
    AppArchitecture Architecture,
    bool IsSystemComponent,
    IReadOnlyDictionary<string, string> PlatformData);

public sealed record UninstallOptions(
    bool Silent,
    bool ForceRemoval,
    bool ScanLeftoversAfterwards,
    TimeSpan UninstallerTimeout);

public sealed record UninstallResult(
    InstalledApp App,
    bool UninstallerSucceeded,
    int? ExitCode,
    bool RegistrationRemoved,
    LocalizedMessage? Message);

public enum LeftoverConfidence
{
    Low,
    Medium,
    High,
}

/// <summary>Remnant of an uninstalled app. Only <see cref="LeftoverConfidence.High"/> items are pre-checked.</summary>
public sealed record Leftover(
    ArtifactReference Artifact,
    long SizeBytes,
    LeftoverConfidence Confidence,
    LocalizedMessage MatchReason);
