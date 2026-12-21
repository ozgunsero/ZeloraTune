// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// One-off housekeeping after launch: restarts services left stopped by a Game/Work mode session that ended with a
/// crash, and purges quarantine entries older than the retention period.
/// </summary>
public sealed partial class StartupMaintenance(
    IPlatformPerformanceBooster booster,
    IQuarantineVault vault,
    ISettingsService settings,
    ILogger<StartupMaintenance> logger)
{
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var restarted = await booster.RecoverInterruptedSessionAsync(cancellationToken).ConfigureAwait(false);
            if (restarted.Count > 0)
                LogRecovered(restarted.Count);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogMaintenanceFailed("boost recovery", ex);
        }

        try
        {
            var retention = TimeSpan.FromDays(Math.Max(1, settings.Current.Safety.QuarantineRetentionDays));
            var purged = await vault.PurgeExpiredAsync(retention, cancellationToken).ConfigureAwait(false);
            if (purged > 0)
                LogPurged(purged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogMaintenanceFailed("quarantine purge", ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted {Count} services left stopped by an interrupted boost session.")]
    private partial void LogRecovered(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} expired quarantine entries.")]
    private partial void LogPurged(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup maintenance step '{Step}' failed.")]
    private partial void LogMaintenanceFailed(string step, Exception exception);
}
