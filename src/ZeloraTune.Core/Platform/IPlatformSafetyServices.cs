// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>OS-level rollback snapshots (Windows System Restore via <c>SRSetRestorePointW</c>/WMI <c>SystemRestore</c>).</summary>
public interface IPlatformRestorePointService
{
    /// <summary><c>false</c> on platforms or editions without system restore (or when it is disabled by policy).</summary>
    bool IsSupported { get; }

    Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default);

    /// <summary>Existing restore points, newest first (empty when unsupported or unreadable).</summary>
    Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Backs up, deletes and restores one family of artifacts. The portable quarantine vault delegates to the handler
/// that <see cref="CanHandle"/> a given <see cref="ArtifactKind"/> (e.g. Windows registry keys are exported as .reg).
/// </summary>
public interface IPlatformArtifactHandler
{
    bool CanHandle(ArtifactKind kind);

    /// <summary>Exports the artifact into <paramref name="destinationDirectory"/> and returns its backup descriptor.</summary>
    Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default);

    Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default);

    Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default);
}

/// <summary>Registers silent background cleanups with the OS scheduler (Task Scheduler / systemd timers / launchd).</summary>
public interface IPlatformTaskScheduler
{
    Task RegisterAsync(Settings.AutomationSettings schedule, string executablePath, string arguments, CancellationToken cancellationToken = default);

    Task UnregisterAsync(CancellationToken cancellationToken = default);

    Task<bool> IsRegisteredAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Registers/unregisters the app itself to launch at user logon. On Windows this is an elevated logon task,
/// because Run-key entries of apps that require administrator rights are silently skipped by UAC.
/// </summary>
public interface IPlatformAutoLaunch
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    /// <param name="enabled">Register or remove the launch entry.</param>
    /// <param name="executablePath">Absolute path of the executable to start.</param>
    /// <param name="arguments">Command-line arguments (e.g. <c>--minimized</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task SetEnabledAsync(bool enabled, string executablePath, string arguments, CancellationToken cancellationToken = default);
}

/// <summary>Live CPU/RAM/disk telemetry for the dashboard gauges.</summary>
public interface IPlatformSystemMonitor
{
    /// <summary>
    /// Samples every <paramref name="interval"/> until cancelled. The first sample is emitted after a short warm-up
    /// (CPU usage is a delta between two readings). Sampling runs off the caller's context.
    /// </summary>
    IAsyncEnumerable<SystemSnapshot> WatchAsync(TimeSpan interval, CancellationToken cancellationToken = default);
}
