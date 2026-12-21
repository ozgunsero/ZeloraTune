// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>Result of running a command-line tool.</summary>
internal sealed record ToolResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    public string Combined => (Output + Environment.NewLine + Error).Trim();
}

/// <summary>
/// Runs system tools (<c>systemctl</c>, <c>dpkg-query</c>, <c>flatpak</c>, …) by absolute path from root-owned
/// directories only — never through <c>$PATH</c>, which the user (or anything running as the user) controls — with
/// arguments passed as a list (no shell, no quoting bugs), <c>LC_ALL=C</c> output and a hard timeout.
/// </summary>
internal static class LinuxTool
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Directories searched for tools, in order. All are root-owned on every supported distribution.</summary>
    internal static readonly string[] TrustedDirectories = ["/usr/bin", "/usr/sbin", "/bin", "/sbin", "/usr/local/bin", "/usr/local/sbin", "/snap/bin"];

    private static readonly Dictionary<string, string?> Cache = new(StringComparer.Ordinal);
    private static readonly Lock CacheGate = new();

    /// <summary>Absolute path of <paramref name="tool"/>, or <c>null</c> when it is not installed.</summary>
    public static string? Find(string tool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        if (tool.Contains('/', StringComparison.Ordinal))
            return File.Exists(tool) ? tool : null;

        lock (CacheGate)
        {
            if (Cache.TryGetValue(tool, out var cached))
                return cached;
            var found = TrustedDirectories.Select(d => Path.Combine(d, tool)).FirstOrDefault(File.Exists);
            Cache[tool] = found;
            return found;
        }
    }

    public static bool Exists(string tool) => Find(tool) is not null;

    public static async Task<ToolResult> RunAsync(
        string tool,
        IEnumerable<string> arguments,
        TimeSpan? timeout = null,
        Action<string>? onOutputLine = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var path = Find(tool) ?? throw new FileNotFoundException($"{tool} is not installed.", tool);
        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        // Stable, parseable output whatever the desktop language is.
        startInfo.Environment["LC_ALL"] = "C.UTF-8";
        startInfo.Environment["LANG"] = "C.UTF-8";
        startInfo.Environment["SYSTEMD_PAGER"] = string.Empty;
        startInfo.Environment["PAGER"] = "cat";
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                startInfo.Environment[key] = value;
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (output)
                output.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (error)
                error.AppendLine(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException($"{tool} could not be started.");
        process.StandardInput.Close(); // tools that prompt read EOF instead of hanging
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException($"{tool} did not finish within the allotted time.");
        }

        process.WaitForExit();
        lock (output)
        lock (error)
            return new ToolResult(process.ExitCode, output.ToString(), error.ToString());
    }

    /// <summary>Runs the tool and returns its output, or <c>null</c> when it is missing, fails or times out.</summary>
    public static async Task<string?> TryReadAsync(string tool, IEnumerable<string> arguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!Exists(tool))
            return null;
        try
        {
            var result = await RunAsync(tool, arguments, timeout ?? TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? result.Output : null;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    /// <summary>Starts a GUI program detached (file manager, snapshot tool); <c>false</c> if it is not installed.</summary>
    public static bool Launch(string tool, params string[] arguments)
    {
        var path = Find(tool);
        if (path is null)
            return false;
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
