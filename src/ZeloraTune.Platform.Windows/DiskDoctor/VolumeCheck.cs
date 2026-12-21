// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>
/// Runs <c>chkdsk</c> and streams its console output. chkdsk writes in the OEM code page and redraws its progress line
/// with carriage returns, so the output is decoded and split on both <c>\r</c> and <c>\n</c>.
/// </summary>
internal static class ChkdskRunner
{
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, IProgress<string>? output, bool allowCancel, CancellationToken cancellationToken)
    {
        var encoding = OemEncoding();
        var startInfo = new ProcessStartInfo(SystemTool.PathOf("chkdsk.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("chkdsk could not be started.");
        process.StandardInput.Close(); // any question chkdsk asks is answered "no" (end of input)

        var pump = PumpAsync(process.StandardOutput, output);
        var errors = PumpAsync(process.StandardError, output);
        try
        {
            // A repair is never interrupted half-way; only the read-only scan can be cancelled.
            await process.WaitForExitAsync(allowCancel ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        await Task.WhenAll(pump, errors).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static async Task PumpAsync(StreamReader reader, IProgress<string>? output)
    {
        var line = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c is '\r' or '\n')
                {
                    if (line.Length > 0)
                        output?.Report(line.ToString().TrimEnd());
                    line.Clear();
                }
                else
                {
                    line.Append(c);
                }
            }
        }

        if (line.Length > 0)
            output?.Report(line.ToString().TrimEnd());
    }

    /// <summary>The console's OEM code page (e.g. 857 for Turkish), which chkdsk writes in.</summary>
    private static Encoding OemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }
}

/// <summary>
/// A repair of a volume Windows is using runs at the next start, exactly as chkdsk schedules it: an
/// <c>autocheck autochk /r \??\X:</c> line before the default <c>autocheck autochk *</c> in the Session Manager's
/// <c>BootExecute</c>. Cancelling removes that line again.
/// </summary>
internal sealed class BootTimeCheck(Func<RegistryKey?> openSessionManager)
{
    public const string SessionManager = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    public const string DefaultEntry = "autocheck autochk *";

    public static BootTimeCheck System { get; } = new(() => Registry.LocalMachine.OpenSubKey(SessionManager, writable: true));

    public static string EntryFor(string letter) => $@"autocheck autochk /r \??\{letter.TrimEnd('\\').ToUpperInvariant()}";

    public bool IsScheduled(string letter)
    {
        using var key = openSessionManager();
        return Entries(key).Any(e => string.Equals(e, EntryFor(letter), StringComparison.OrdinalIgnoreCase));
    }

    public void Schedule(string letter)
    {
        using var key = openSessionManager() ?? throw new InvalidOperationException("Session Manager key not found.");
        var entries = Entries(key).ToList();
        if (entries.Any(e => string.Equals(e, EntryFor(letter), StringComparison.OrdinalIgnoreCase)))
            return;
        if (!entries.Contains(DefaultEntry, StringComparer.OrdinalIgnoreCase))
            entries.Add(DefaultEntry);
        var at = entries.FindIndex(e => string.Equals(e, DefaultEntry, StringComparison.OrdinalIgnoreCase));
        entries.Insert(at, EntryFor(letter));
        key.SetValue("BootExecute", entries.ToArray(), RegistryValueKind.MultiString);
    }

    public bool Cancel(string letter)
    {
        using var key = openSessionManager();
        if (key is null)
            return false;
        var entries = Entries(key).ToList();
        var removed = entries.RemoveAll(e => string.Equals(e, EntryFor(letter), StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return false;
        key.SetValue("BootExecute", entries.ToArray(), RegistryValueKind.MultiString);
        return true;
    }

    private static string[] Entries(RegistryKey? key) => key?.GetValue("BootExecute") as string[] ?? [DefaultEntry];
}
