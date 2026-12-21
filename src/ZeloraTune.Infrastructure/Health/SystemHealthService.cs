// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Health;

/// <summary>
/// Gathers the health inputs in parallel and scores them with <see cref="HealthScoring"/>. The junk estimate is a real
/// (read-only) scan of the categories a cleanup would remove; it is cached for a while because it touches many files.
/// </summary>
public sealed partial class SystemHealthService(
    IPlatformHealthProbe probe,
    IJunkCleanerService junk,
    IPlatformStartupManager startup,
    ICleanupHistory history,
    TimeProvider time,
    ILogger<SystemHealthService> logger) : ISystemHealthService, IDisposable
{
    private static readonly TimeSpan JunkCacheLifetime = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim _junkGate = new(1, 1);
    private (long Bytes, DateTimeOffset At)? _junkEstimate;

    public async Task<SystemHealthSnapshot> EvaluateAsync(bool refreshJunk = false, CancellationToken cancellationToken = default)
    {
        var disksTask = probe.GetDiskHealthAsync(cancellationToken);
        var bootTask = probe.GetBootInfoAsync(cancellationToken);
        var securityTask = probe.GetSecurityAsync(cancellationToken);
        var startupTask = SafeAsync(() => startup.GetEntriesAsync(includeOsComponents: false, cancellationToken), (IReadOnlyList<StartupEntry>)[], "startup");
        var junkTask = EstimateJunkAsync(refreshJunk, cancellationToken);
        var historyTask = history.GetRecentAsync(1, cancellationToken);
        await Task.WhenAll(disksTask, bootTask, securityTask, startupTask, junkTask, historyTask).ConfigureAwait(false);

        var disks = await disksTask.ConfigureAwait(false);
        var boot = await bootTask.ConfigureAwait(false);
        var security = await securityTask.ConfigureAwait(false);
        var entries = await startupTask.ConfigureAwait(false);
        var junkBytes = await junkTask.ConfigureAwait(false);
        var recent = await historyTask.ConfigureAwait(false);

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        long total = 0, free = 0;
        try
        {
            var drive = new DriveInfo(systemRoot);
            total = drive.TotalSize;
            free = drive.AvailableFreeSpace;
        }
        catch (IOException ex)
        {
            LogSourceFailed("system drive", ex);
        }

        var enabled = entries.Where(e => e.IsEnabled).ToList();
        var inputs = new HealthInputs(
            total,
            free,
            junkBytes,
            enabled.Count,
            enabled.Count(e => e.Impact == StartupImpact.High),
            boot.RecentBoots.Count > 0 ? boot.RecentBoots[0].Duration : null,
            boot.Uptime,
            disks,
            recent.Count > 0 ? recent[0].CompletedUtc : null,
            time.GetUtcNow())
        {
            Security = security,
        };

        return new SystemHealthSnapshot(HealthScoring.Compute(inputs), disks, boot, security, junkBytes);
    }

    private async Task<long?> EstimateJunkAsync(bool refresh, CancellationToken cancellationToken)
    {
        await _junkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && _junkEstimate is { } cached && time.GetUtcNow() - cached.At < JunkCacheLifetime)
                return cached.Bytes;

            // The same categories a one-click cleanup would remove: safe and enabled.
            var categories = junk.Categories.Where(c => c.Risk == JunkRisk.Safe && junk.IsEnabled(c)).Select(c => c.Id).ToHashSet();
            long bytes = 0;
            await foreach (var result in junk.ScanAsync(categories, null, cancellationToken).ConfigureAwait(false))
                bytes += result.TotalBytes;
            _junkEstimate = (bytes, time.GetUtcNow());
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogSourceFailed("junk estimate", ex);
            return _junkEstimate?.Bytes;
        }
        finally
        {
            _junkGate.Release();
        }
    }

    private async Task<T> SafeAsync<T>(Func<Task<T>> action, T fallback, string source)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            LogSourceFailed(source, ex);
            return fallback;
        }
    }

    public void Dispose() => _junkGate.Dispose();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Health input {Source} unavailable.")]
    private partial void LogSourceFailed(string source, Exception exception);
}
