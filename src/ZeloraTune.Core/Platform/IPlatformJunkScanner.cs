// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Knows where each OS keeps its caches, temp files, logs and browser profiles.
/// Only discovers — deletion goes through <see cref="IPlatformFileOperations"/> so that
/// exclusion rules, locked-file handling and quarantine are applied uniformly.
/// </summary>
public interface IPlatformJunkScanner
{
    /// <summary>All categories supported on this OS (system, browser, application, developer).</summary>
    IReadOnlyList<JunkCategory> GetCategories();

    /// <summary>Detects installed browsers and all their profiles.</summary>
    Task<IReadOnlyList<BrowserProfile>> GetBrowserProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans the requested categories in parallel, yielding each category as soon as it completes so the UI can
    /// fill progressively. Paths rejected by <paramref name="exclusions"/> are never yielded.
    /// </summary>
    IAsyncEnumerable<JunkCategoryResult> ScanAsync(
        JunkScanOptions options,
        Services.IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prepares the OS for cleaning the given categories (e.g. stops the Windows Update / Font Cache / Delivery
    /// Optimization services, takes ownership of Windows.old). Disposing the returned scope restores everything.
    /// </summary>
    Task<IAsyncDisposable> PrepareCleanAsync(IReadOnlySet<string> categoryIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cleans the items that must be removed with an OS tool rather than by deleting files (e.g. Windows.old via
    /// Disk Cleanup). Returns results for the items it handled and the items left for regular deletion.
    /// </summary>
    Task<(IReadOnlyList<ItemResult> Handled, IReadOnlyList<JunkItem> Remaining)> CleanNativeAsync(
        IReadOnlyList<JunkItem> items,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
