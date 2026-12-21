// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>Result of running a console tool.</summary>
internal sealed record ToolResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    public string Combined => (Output + Environment.NewLine + Error).Trim();
}

/// <summary>
/// Runs Windows console tools (<c>reg</c>, <c>schtasks</c>, <c>sc</c>, <c>defrag</c>, …) by absolute System32 path —
/// never via PATH — with arguments passed as a list (no shell, no quoting bugs) and a hard timeout.
/// </summary>
internal static class SystemTool
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    public static string PathOf(string tool) => Path.Combine(Environment.SystemDirectory, tool);

    public static async Task<ToolResult> RunAsync(
        string tool,
        IEnumerable<string> arguments,
        TimeSpan? timeout = null,
        Action<string>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(PathOf(tool))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var output = new System.Text.StringBuilder();
        var error = new System.Text.StringBuilder();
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

        // Flush the async readers.
        process.WaitForExit();
        lock (output)
        lock (error)
            return new ToolResult(process.ExitCode, output.ToString(), error.ToString());
    }
}
