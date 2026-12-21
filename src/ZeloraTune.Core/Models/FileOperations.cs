// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Models;

/// <summary>How a file is removed.</summary>
public enum DeletionMethod
{
    RecycleBin,
    Permanent,
    Shred,
    MoveToFolder,
}

/// <summary>Overwrite strategy for secure deletion.</summary>
public enum ShredAlgorithm
{
    /// <summary>Single pass of zeros.</summary>
    ZeroFill,

    /// <summary>Single pass of cryptographically random data.</summary>
    Random,

    /// <summary>DoD 5220.22-M (E): zeros, ones, random, then verify.</summary>
    DoD522022M,
}

/// <summary>Behaviour when a target is held open by another process.</summary>
public enum LockedFilePolicy
{
    Skip,
    ScheduleDeleteOnReboot,
    TerminateOwnerThenDelete,
}

/// <summary>A batch of paths to remove with a single method.</summary>
public sealed record DeletionRequest(
    IReadOnlyList<string> Paths,
    DeletionMethod Method,
    LockedFilePolicy LockedFilePolicy = LockedFilePolicy.Skip,
    ShredAlgorithm ShredAlgorithm = ShredAlgorithm.ZeroFill,
    string? DestinationFolder = null);

/// <summary>A process that holds a handle on a file.</summary>
public sealed record ProcessReference(int ProcessId, string Name, string? ExecutablePath, bool IsCritical);
