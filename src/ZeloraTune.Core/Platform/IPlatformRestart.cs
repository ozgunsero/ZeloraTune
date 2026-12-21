// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Platform;

/// <summary>Restarts the computer so system-wide changes take effect (Windows: <c>shutdown /r</c> with a countdown).</summary>
public interface IPlatformRestart
{
    /// <summary>When the session was started (the last boot), used to tell whether a restart has happened since.</summary>
    DateTimeOffset BootTimeUtc { get; }

    /// <summary>Schedules a restart after <paramref name="delay"/>; Windows shows <paramref name="message"/> meanwhile.</summary>
    /// <returns><c>false</c> when the system refused (the reason is logged).</returns>
    Task<bool> ScheduleAsync(TimeSpan delay, string message, CancellationToken cancellationToken = default);

    /// <summary>Cancels a scheduled restart; <c>false</c> when none was pending.</summary>
    Task<bool> CancelAsync(CancellationToken cancellationToken = default);
}
