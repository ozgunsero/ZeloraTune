// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Services;

/// <summary>Everything the dashboard's health section shows, gathered in one pass.</summary>
public sealed record SystemHealthSnapshot(
    HealthReport Report,
    IReadOnlyList<DiskHealth> Disks,
    BootInfo Boot,
    SecuritySummary Security,
    long? ReclaimableJunkBytes);

/// <summary>Collects the health inputs (disks, boot, security, junk, start-up, history) and scores them.</summary>
public interface ISystemHealthService
{
    /// <param name="refreshJunk">Re-scan for junk now instead of using the cached estimate (e.g. after a cleanup).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<SystemHealthSnapshot> EvaluateAsync(bool refreshJunk = false, CancellationToken cancellationToken = default);
}
