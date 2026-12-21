// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Junk;

/// <summary>Why a scheduled run did or did not clean.</summary>
public enum ScheduledRunOutcome
{
    Cleaned,
    NothingToClean,
    SkippedEnoughSpace,
    Disabled,
}

/// <summary>
/// Unattended cleanup, launched by the OS scheduler (<c>--scheduled-clean</c> / <c>--low-disk-check</c>).
/// Deliberately conservative: only categories that are both <see cref="JunkRisk.Safe"/> and enabled by the user,
/// and always permanent deletion of caches/temp data — never anything that needs a decision.
/// </summary>
public sealed partial class ScheduledCleanupRunner(IJunkCleanerService cleaner, ISettingsService settings, ILogger<ScheduledCleanupRunner> logger)
{
    public async Task<(ScheduledRunOutcome Outcome, BatchResult Result)> RunAsync(bool lowDiskCheckOnly, CancellationToken cancellationToken = default)
    {
        var automation = settings.Current.Automation;
        if (lowDiskCheckOnly)
        {
            if (!automation.LowDiskSpaceTriggerEnabled)
                return (ScheduledRunOutcome.Disabled, BatchResult.Empty);

            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetPathRoot(AppContext.BaseDirectory)!;
            var free = new DriveInfo(systemRoot).AvailableFreeSpace;
            if (free >= automation.LowDiskSpaceThresholdGb * 1024L * 1024 * 1024)
            {
                LogEnoughSpace(free);
                return (ScheduledRunOutcome.SkippedEnoughSpace, BatchResult.Empty);
            }
        }
        else if (!automation.ScheduledCleanupEnabled)
        {
            return (ScheduledRunOutcome.Disabled, BatchResult.Empty);
        }

        var categories = cleaner.Categories.Where(c => c.Risk == JunkRisk.Safe && cleaner.IsEnabled(c)).Select(c => c.Id).ToHashSet();
        var items = new List<JunkItem>();
        await foreach (var result in cleaner.ScanAsync(categories, null, cancellationToken).ConfigureAwait(false))
            items.AddRange(result.Items);

        if (items.Count == 0)
            return (ScheduledRunOutcome.NothingToClean, BatchResult.Empty);

        var batch = await cleaner.CleanAsync(items, null, CleanupSource.Scheduled, cancellationToken).ConfigureAwait(false);
        var removed = batch.Count(ItemOutcome.Succeeded);
        LogCleaned(batch.BytesFreed, removed);
        return (ScheduledRunOutcome.Cleaned, batch);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Low-disk check: {Free} bytes free, above threshold; nothing to do.")]
    private partial void LogEnoughSpace(long free);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled cleanup freed {Bytes} bytes ({Count} items).")]
    private partial void LogCleaned(long bytes, int count);
}
