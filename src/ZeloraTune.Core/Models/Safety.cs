// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>Operations that require a safety checkpoint before running.</summary>
public enum SafetyOperation
{
    RegistryCleanup,
    ForceUninstall,
    LeftoverRemoval,
    StartupChange,
    ServiceChange,
    SystemTweaks,
}

public sealed record RestorePointResult(bool Created, long? SequenceNumber, LocalizedMessage? Message);

/// <summary>An existing OS restore point (any creator, not only ZeloraTune).</summary>
public sealed record RestorePointEntry(long SequenceNumber, DateTimeOffset CreatedUtc, string Description);

/// <summary>Backup of one artifact inside a quarantine entry.</summary>
/// <param name="Artifact">What was backed up.</param>
/// <param name="PayloadFile">File name (relative to the entry folder) holding the exported data.</param>
/// <param name="SizeBytes">Size of the original artifact.</param>
public sealed record ArtifactBackup(ArtifactReference Artifact, string PayloadFile, long SizeBytes);

/// <summary>A timestamped quarantine vault entry that can be restored with one click.</summary>
public sealed record QuarantineEntry(
    Guid Id,
    DateTimeOffset CreatedUtc,
    SafetyOperation Operation,
    string Description,
    IReadOnlyList<ArtifactBackup> Backups)
{
    public long TotalBytes => Backups.Sum(b => b.SizeBytes);
}

/// <summary>What the safety engine did before a risky operation.</summary>
public sealed record SafetyCheckpoint(
    SafetyOperation Operation,
    RestorePointResult? RestorePoint,
    DateTimeOffset CreatedUtc);
