// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Live memory/CPU booster. Windows: <c>EmptyWorkingSet</c>/<c>SetProcessWorkingSetSizeEx</c>,
/// Service Control Manager for temporary service suspension.
/// </summary>
public interface IPlatformPerformanceBooster
{
    Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default);

    /// <summary>Platform-default list of non-essential services for the given profile (e.g. WSearch, DiagTrack).</summary>
    IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile);

    /// <summary>Platform-default background apps closed in game mode (cloud sync, chat, updaters).</summary>
    IReadOnlyList<string> GetDefaultClosableApps();

    /// <summary>
    /// Applies the boost. For <see cref="BoostProfile.Game"/>/<see cref="BoostProfile.Work"/> the returned session
    /// keeps services stopped (and, in game mode, background apps closed) until it is disposed, at which point every
    /// service it stopped is restarted and every app it closed is started again.
    /// </summary>
    Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts services and apps left stopped by a Game/Work session that never ended (app crash, power loss).
    /// Call once at startup. Returns what was restarted.
    /// </summary>
    Task<IReadOnlyList<string>> RecoverInterruptedSessionAsync(CancellationToken cancellationToken = default);
}

/// <summary>An active boost. Disposing it restores everything the boost changed.</summary>
public interface IBoostSession : IAsyncDisposable
{
    BoostResult Result { get; }

    bool IsActive { get; }
}
