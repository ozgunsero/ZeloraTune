// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// <c>shutdown.exe /r /t {seconds}</c>: a planned restart (reason "application: maintenance") that Windows announces
/// with the message and that <c>shutdown /a</c> can still cancel during the countdown. Open apps get the normal chance
/// to ask about unsaved work.
/// </summary>
public sealed partial class WindowsRestart(ILogger<WindowsRestart> logger) : IPlatformRestart
{
    private const int MaxMessage = 500;

    public DateTimeOffset BootTimeUtc { get; } = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public async Task<bool> ScheduleAsync(TimeSpan delay, string message, CancellationToken cancellationToken = default)
    {
        var seconds = (int)Math.Clamp(delay.TotalSeconds, 0, 600);
        var comment = message.Length > MaxMessage ? message[..MaxMessage] : message;
        var result = await SystemTool.RunAsync(
            "shutdown.exe",
            ["/r", "/t", seconds.ToString(CultureInfo.InvariantCulture), "/c", comment, "/d", "p:4:1"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            LogRestartFailed(result.ExitCode, result.Combined);
        return result.Succeeded;
    }

    public async Task<bool> CancelAsync(CancellationToken cancellationToken = default)
    {
        var result = await SystemTool.RunAsync("shutdown.exe", ["/a"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restart could not be scheduled ({ExitCode}): {Output}")]
    private partial void LogRestartFailed(int exitCode, string output);
}
