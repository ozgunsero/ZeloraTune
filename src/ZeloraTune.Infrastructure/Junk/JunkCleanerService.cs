// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Junk;

/// <summary>
/// Junk-cleaning workflow on top of the platform scanner: applies the settings gates (developer caches, cookies,
/// history, and the "never touch passwords/bookmarks" guarantees), re-checks exclusions at clean time, lets the OS
/// prepare (stop services), deletes with the configured method and locked-file policy, prunes emptied folders and
/// records the result.
/// </summary>
public sealed class JunkCleanerService(
    IPlatformJunkScanner scanner,
    IPlatformFileOperations files,
    ISettingsService settings,
    IExclusionPolicy exclusions,
    ICleanupHistory history,
    TimeProvider time) : IJunkCleanerService
{
    public IReadOnlyList<JunkCategory> Categories => scanner.GetCategories().Where(IsOffered).ToArray();

    public bool IsEnabled(JunkCategory category) => settings.Current.JunkCleaner.IsCategoryEnabled(category);

    public async IAsyncEnumerable<JunkCategoryResult> ScanAsync(
        IReadOnlySet<string> categoryIds,
        IProgress<OperationProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        var offered = Categories.Select(c => c.Id).Where(categoryIds.Contains).ToHashSet(StringComparer.Ordinal);
        var junk = settings.Current.JunkCleaner;
        var options = new JunkScanOptions(offered, TimeSpan.FromHours(junk.TempFileMinimumAgeHours), junk.TempFileMinimumSizeBytes);

        await foreach (var result in scanner.ScanAsync(options, exclusions, progress, cancellationToken).ConfigureAwait(false))
            yield return result;
    }

    public async Task<BatchResult> CleanAsync(
        IReadOnlyList<JunkItem> items,
        IProgress<OperationProgress>? progress = null,
        CleanupSource source = CleanupSource.JunkCleaner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var offered = Categories.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var results = new List<ItemResult>(items.Count);

        // Defense in depth: the scan already filtered these, but settings may have changed since. System-managed
        // categories (the Recycle Bin) are emptied by the OS itself, never by deleting their protected folders.
        var allowed = new List<JunkItem>(items.Count);
        foreach (var item in items)
        {
            if (!offered.TryGetValue(item.CategoryId, out var category))
                results.Add(new ItemResult(item.Path, ItemOutcome.Skipped));
            else if (!category.SystemManaged && (exclusions.IsPathExcluded(item.Path) || (item.IsDirectory && exclusions.ContainsExcludedPaths(item.Path))))
                results.Add(new ItemResult(item.Path, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Excluded")));
            else
                allowed.Add(item);
        }

        if (allowed.Count > 0)
        {
            var categoryIds = allowed.Select(i => i.CategoryId).ToHashSet(StringComparer.Ordinal);
            var scope = await scanner.PrepareCleanAsync(categoryIds, cancellationToken).ConfigureAwait(false);
            await using (scope.ConfigureAwait(false))
            {
                var (handled, remaining) = await scanner.CleanNativeAsync(allowed, progress, cancellationToken).ConfigureAwait(false);
                results.AddRange(handled);

                var junk = settings.Current.JunkCleaner;
                var request = new DeletionRequest(remaining.Select(i => i.Path).ToArray(), junk.DeletionMethod, junk.LockedFilePolicy);
                var deleted = await files.DeleteAsync(request, progress, cancellationToken).ConfigureAwait(false);
                results.AddRange(deleted.Items);

                PruneEmptiedFolders(remaining, deleted);
            }
        }

        var batch = new BatchResult(results);
        await history.RecordAsync(
            new CleanupRecord(time.GetUtcNow(), source, batch.BytesFreed, batch.Count(ItemOutcome.Succeeded), batch.Items.Count - batch.Count(ItemOutcome.Succeeded)),
            cancellationToken).ConfigureAwait(false);
        return batch;
    }

    private bool IsOffered(JunkCategory category)
    {
        var junk = settings.Current.JunkCleaner;
        var id = category.Id;
        if (id.StartsWith("dev.", StringComparison.Ordinal))
            return junk.IncludeDeveloperCaches;
        if (id.EndsWith(".cookies", StringComparison.Ordinal))
            return junk.CleanBrowserCookies;
        if (id.EndsWith(".history", StringComparison.Ordinal))
            return junk.CleanBrowserHistory;
        if (id.EndsWith(".passwords", StringComparison.Ordinal))
            return !junk.PreserveBrowserPasswords;
        if (id.EndsWith(".bookmarks", StringComparison.Ordinal))
            return !junk.PreserveBrowserBookmarks;
        return true;
    }

    private static void PruneEmptiedFolders(IReadOnlyList<JunkItem> items, BatchResult deleted)
    {
        var succeeded = deleted.Items.Where(i => i.Outcome == ItemOutcome.Succeeded).Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in items.Where(i => !i.IsDirectory && succeeded.Contains(i.Path)).GroupBy(i => (Folder: Path.GetDirectoryName(i.Path)!, i.Root)))
            FileSystemUtilities.PruneEmptyDirectories(group.Key.Folder, group.Key.Root);
    }
}
