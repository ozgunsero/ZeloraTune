// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Services;

/// <summary>Which feature produced a cleanup.</summary>
public enum CleanupSource
{
    JunkCleaner,
    DuplicateFinder,
    Scheduled,
    Uninstaller,
    StorageAnalyzer,
    SmartCleanup,
    RegistryCleaner,
}

/// <summary>Summary of one completed cleanup, shown on the dashboard ("Last cleanup") and kept as a short history.</summary>
public sealed record CleanupRecord(
    DateTimeOffset CompletedUtc,
    CleanupSource Source,
    long BytesFreed,
    int ItemsRemoved,
    int ItemsSkipped);

/// <summary>Durable log of recent cleanups (bounded; newest first).</summary>
public interface ICleanupHistory
{
    Task RecordAsync(CleanupRecord record, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupRecord>> GetRecentAsync(int count, CancellationToken cancellationToken = default);

    /// <summary>Raised after a record is stored (on the caller's thread).</summary>
    event EventHandler<CleanupRecord>? Recorded;
}
