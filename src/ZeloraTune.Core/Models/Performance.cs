// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

public enum BoostProfile
{
    /// <summary>One-shot working-set trim of idle background processes.</summary>
    Quick,

    /// <summary>Trim + suspend non-essential services and close background apps until the session ends.</summary>
    Game,

    /// <summary>Lighter variant of game mode that keeps sync/indexing-sensitive services alive.</summary>
    Work,
}

public sealed record ProcessSnapshot(
    int ProcessId,
    string Name,
    string? ExecutablePath,
    long WorkingSetBytes,
    long PrivateBytes,
    double CpuPercent,
    bool IsForeground,
    bool IsCritical);

/// <param name="Profile">Boost profile.</param>
/// <param name="MinimumWorkingSetBytes">Smaller processes are not trimmed.</param>
/// <param name="ExcludedProcesses">Processes never trimmed or closed.</param>
/// <param name="ServicesToSuspend">Services stopped for the session.</param>
/// <param name="AppsToClose">Background apps (process names) closed for the session and restarted afterwards.</param>
public sealed record BoostOptions(
    BoostProfile Profile,
    long MinimumWorkingSetBytes,
    IReadOnlySet<string> ExcludedProcesses,
    IReadOnlyList<string> ServicesToSuspend,
    IReadOnlyList<string>? AppsToClose = null);

public sealed record BoostResult(
    long BytesReleased,
    int ProcessesTrimmed,
    IReadOnlyList<string> SuspendedServices,
    IReadOnlyList<ItemResult> Failures)
{
    /// <summary>Background apps closed for the session (display names).</summary>
    public IReadOnlyList<string> ClosedApps { get; init; } = [];
}

/// <summary>Point-in-time health metrics for the dashboard gauges.</summary>
public sealed record SystemSnapshot(
    DateTimeOffset Timestamp,
    double CpuPercent,
    long MemoryTotalBytes,
    long MemoryUsedBytes,
    IReadOnlyList<VolumeUsage> Volumes)
{
    public double MemoryUsedFraction => MemoryTotalBytes > 0 ? (double)MemoryUsedBytes / MemoryTotalBytes : 0;

    /// <summary>GPU load 0–100 (busiest engine), or <c>null</c> when the platform cannot read it.</summary>
    public double? GpuPercent { get; init; }
}

public sealed record VolumeUsage(string RootPath, long TotalBytes, long FreeBytes, double? ActiveTimePercent);
