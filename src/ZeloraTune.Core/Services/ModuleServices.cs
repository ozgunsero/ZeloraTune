// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Services;

/// <summary>Deep, parallel directory-tree analysis feeding the treemap/sunburst and large-file list.</summary>
public interface IStorageAnalyzer
{
    /// <remarks>Read-only, so exclusions do not apply: protected folders are still measured.</remarks>
    Task<StorageScanResult> ScanAsync(
        StorageScanOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Hashing primitives for the 3-stage duplicate pipeline:
/// size grouping → partial xxHash64 (first + last block) → full hash.
/// </summary>
public interface IFileHasher
{
    /// <summary>xxHash64 over the first and last <paramref name="blockSize"/> bytes (whole file if smaller than two blocks).</summary>
    ValueTask<ulong> ComputePartialHashAsync(string path, int blockSize, CancellationToken cancellationToken = default);

    /// <summary>Full-content hash as lowercase hex.</summary>
    ValueTask<string> ComputeFullHashAsync(string path, HashAlgorithmKind algorithm, CancellationToken cancellationToken = default);
}

public interface IDuplicateFinder
{
    /// <summary>Yields each confirmed duplicate group as soon as stage 3 confirms it.</summary>
    IAsyncEnumerable<DuplicateGroup> FindAsync(
        DuplicateScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Applies a smart-select rule and returns the files to remove (never all files of a group).</summary>
    IReadOnlyList<DuplicateFile> SelectForRemoval(DuplicateGroup group, SmartSelectRule rule, string? preferredFolder = null);
}

/// <summary>Orchestrates junk scan → user review → clean, applying exclusions, locked-file policy and settings.</summary>
public interface IJunkCleanerService
{
    /// <summary>Categories offered under the current settings (developer caches, cookies, history, passwords gates).</summary>
    IReadOnlyList<JunkCategory> Categories { get; }

    /// <summary>Whether a category is checked by default under the current settings.</summary>
    bool IsEnabled(JunkCategory category);

    IAsyncEnumerable<JunkCategoryResult> ScanAsync(
        IReadOnlySet<string> categoryIds,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <param name="items">Items to remove.</param>
    /// <param name="progress">Progress sink.</param>
    /// <param name="source">How the cleanup is recorded in the history (manual vs scheduled).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<BatchResult> CleanAsync(
        IReadOnlyList<JunkItem> items,
        IProgress<OperationProgress>? progress = null,
        CleanupSource source = CleanupSource.JunkCleaner,
        CancellationToken cancellationToken = default);
}

/// <summary>Safety/rollback orchestration in front of every risky operation.</summary>
public interface ISafetyEngine
{
    /// <summary>Creates a restore point when the settings require it for <paramref name="operation"/>.</summary>
    Task<SafetyCheckpoint> PrepareAsync(SafetyOperation operation, string description, CancellationToken cancellationToken = default);

    /// <summary>
    /// Backs up then deletes each artifact; artifacts whose backup fails are NOT deleted. Excluded/protected artifacts are
    /// skipped. Returns <c>null</c> for the entry when quarantine is disabled in settings (artifacts are deleted directly).
    /// </summary>
    Task<(QuarantineEntry? Entry, BatchResult Result)> QuarantineAndDeleteAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Backs the artifacts up into one restorable vault entry without deleting anything, for changes that modify
    /// rather than remove (system tweaks). Returns <c>null</c> when quarantine is disabled or nothing could be saved.
    /// </summary>
    Task<QuarantineEntry?> BackupAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        CancellationToken cancellationToken = default);
}

/// <summary>Timestamped on-disk vault of backed-up artifacts with one-click restore and retention purge.</summary>
public interface IQuarantineVault
{
    Task<IReadOnlyList<QuarantineEntry>> ListAsync(CancellationToken cancellationToken = default);

    Task<QuarantineEntry> CreateAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        CancellationToken cancellationToken = default);

    Task<BatchResult> RestoreAsync(Guid entryId, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid entryId, CancellationToken cancellationToken = default);

    /// <summary>Deletes entries older than <paramref name="retention"/>; returns how many were purged.</summary>
    Task<int> PurgeExpiredAsync(TimeSpan retention, CancellationToken cancellationToken = default);
}
