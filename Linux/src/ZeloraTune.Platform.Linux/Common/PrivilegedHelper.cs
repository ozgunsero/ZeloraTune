// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>Outcome of a privileged helper call.</summary>
/// <param name="ExitCode">Exit code of the helper (126/127 = authorization dismissed/denied by polkit).</param>
/// <param name="Output">Standard output and error.</param>
internal sealed record HelperResult(int ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>The user dismissed the password prompt or polkit refused.</summary>
    public bool Denied => ExitCode is 126 or 127;

    /// <summary>
    /// pkexec could not ask at all: no polkit agent runs in this session (WSLg, a bare window manager, SSH) and there
    /// is no terminal for its text prompt.
    /// </summary>
    public bool NoAgent => ExitCode == 127
        && (Output.Contains("authentication agent", StringComparison.OrdinalIgnoreCase) || Output.Contains("controlling terminal", StringComparison.OrdinalIgnoreCase));

    /// <summary>What to tell the user when <see cref="Denied"/> is true.</summary>
    public LocalizedMessage DeniedMessage => new(NoAgent ? "Linux.NoAuthenticationAgent" : "Linux.AuthorizationDenied");

    public static HelperResult Unavailable { get; } = new(-1, "helper unavailable");
}

/// <summary>
/// The app runs with the user's rights — Wayland and most X11 setups refuse root GUI applications, and a cleaner
/// does not need root for the user's own files. The few system-wide operations (package cache, journal, fstrim,
/// systemd services, snapshots, package removal) go through <c>zeloratune-helper</c>: a small root-owned script that
/// accepts only a fixed list of verbs with validated arguments, started through polkit's <c>pkexec</c> (password or
/// fingerprint prompt, cached for a few minutes by the shipped policy).
/// <para>
/// Security rule, the same as on Windows: nothing a non-root process can modify is ever run as root. The helper is
/// therefore used only from its packaged location, and only when it and every parent directory are owned by root and
/// not writable by anyone else. A portable or development copy has no helper: those features report that they need
/// administrator rights instead.
/// </para>
/// </summary>
public sealed partial class PrivilegedHelper(ILogger<PrivilegedHelper> logger)
{
    public const string InstalledPath = "/usr/lib/zeloratune/zeloratune-helper";

    /// <summary>
    /// The same script under a second name that accepts only read-only verbs (listing snapshots, drive health). Its
    /// polkit action allows active local sessions without a prompt, so opening a page never asks for a password.
    /// </summary>
    public const string ReadOnlyPath = "/usr/lib/zeloratune/zeloratune-helper-read";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    private readonly Lazy<bool> _trusted = new(() => IsTrusted(InstalledPath));
    private readonly Lazy<bool> _trustedReader = new(() => IsTrusted(ReadOnlyPath));

    /// <summary>The helper is installed and safe to run as root.</summary>
    public bool IsAvailable => LibC.IsRoot ? _trusted.Value : _trusted.Value && LinuxTool.Exists("pkexec");

    /// <summary>The read-only helper is installed (no password prompt).</summary>
    public bool IsReaderAvailable => LibC.IsRoot ? _trustedReader.Value : _trustedReader.Value && LinuxTool.Exists("pkexec");

    /// <summary>Runs a read-only verb as root without a prompt; <see cref="HelperResult.Unavailable"/> without the reader.</summary>
    internal Task<HelperResult> ReadAsync(string verb, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) =>
        IsReaderAvailable ? RunCoreAsync(ReadOnlyPath, verb, arguments, null, cancellationToken) : Task.FromResult(HelperResult.Unavailable);

    /// <summary>Runs a helper verb as root. Never throws for tool failures.</summary>
    internal Task<HelperResult> RunAsync(string verb, IReadOnlyList<string> arguments, Action<string>? onOutputLine = null, CancellationToken cancellationToken = default) =>
        IsAvailable ? RunCoreAsync(InstalledPath, verb, arguments, onOutputLine, cancellationToken) : Task.FromResult(HelperResult.Unavailable);

    private async Task<HelperResult> RunCoreAsync(string helper, string verb, IReadOnlyList<string> arguments, Action<string>? onOutputLine, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verb);

        // Already root (sudo, a root shell): no prompt needed.
        var root = LibC.IsRoot;
        var tool = root ? helper : "pkexec";
        List<string> args = root ? [verb, .. arguments] : [helper, verb, .. arguments];
        try
        {
            var result = await LinuxTool.RunAsync(tool, args, Timeout, onOutputLine, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                LogHelperFailed(verb, result.ExitCode, result.Combined);
            return new HelperResult(result.ExitCode, result.Combined);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            LogHelperError(verb, ex);
            return new HelperResult(-1, ex.Message);
        }
    }

    /// <summary>
    /// The file and each parent directory are owned by root (uid 0) and writable by nobody else. Ownership comes from
    /// <c>stat</c>; the mode from .NET.
    /// </summary>
    internal static bool IsTrusted(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                var mode = File.GetUnixFileMode(current);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    return false;
                if (OwnerOf(current) != 0)
                    return false;
                if (current == "/")
                    break;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static int OwnerOf(string path)
    {
        var stat = LinuxTool.Find("stat");
        if (stat is null)
            return -1;
        var result = LinuxTool.RunAsync("stat", ["-c", "%u", path], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return result.Succeeded && int.TryParse(result.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) ? uid : -1;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "zeloratune-helper {Verb} failed ({ExitCode}): {Output}")]
    private partial void LogHelperFailed(string verb, int exitCode, string output);

    [LoggerMessage(Level = LogLevel.Error, Message = "zeloratune-helper {Verb} could not be run.")]
    private partial void LogHelperError(string verb, Exception exception);
}
