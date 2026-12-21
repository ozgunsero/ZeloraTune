// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Safety;

/// <summary>Which snapshot tool backs the "restore points" on this machine.</summary>
public enum SnapshotTool
{
    None,

    /// <summary>Timeshift (Linux Mint default; Ubuntu, Debian, Arch) — rsync or btrfs snapshots of the system.</summary>
    Timeshift,

    /// <summary>Snapper (openSUSE default; Fedora/Arch on btrfs) — the "root" configuration.</summary>
    Snapper,
}

/// <summary>
/// System snapshots as the Linux counterpart of Windows restore points: Timeshift or Snapper, whichever is installed
/// and configured. Snapshots are created and listed as root through the helper (listing uses its no-prompt read-only
/// variant); restoring is done in the tool's own window (<c>timeshift-launcher</c>) or from the boot menu, never by
/// this app.
/// </summary>
public sealed partial class LinuxSnapshotService(PrivilegedHelper helper, ILogger<LinuxSnapshotService> logger) : IPlatformRestorePointService
{
    public SnapshotTool Tool { get; } =
        LinuxTool.Exists("timeshift") ? SnapshotTool.Timeshift
        : LinuxTool.Exists("snapper") ? SnapshotTool.Snapper
        : SnapshotTool.None;

    public bool IsSupported => Tool != SnapshotTool.None && helper.IsAvailable;

    public async Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (!IsSupported)
            return new RestorePointResult(false, null, new LocalizedMessage("Linux.NoSnapshotTool"));

        var clean = SafeDescription(description);
        var result = await helper.RunAsync("snapshot-create", [clean], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            LogCreateFailed(result.ExitCode, result.Output);
            if (result.Denied)
                return new RestorePointResult(false, null, result.DeniedMessage);
            if (Tool == SnapshotTool.Timeshift && result.Output.Contains("not configured", StringComparison.OrdinalIgnoreCase))
                return new RestorePointResult(false, null, new LocalizedMessage("Linux.SnapshotNotConfigured", "Timeshift"));
            return new RestorePointResult(false, null, new LocalizedMessage("Messages.RestorePointFailed", result.ExitCode));
        }

        var points = await ListAsync(cancellationToken).ConfigureAwait(false);
        return new RestorePointResult(true, (points.Count > 0 ? points[0].SequenceNumber : (long?)null), new LocalizedMessage("Messages.RestorePointCreated"));
    }

    public async Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (Tool == SnapshotTool.None)
            return [];
        var result = await helper.ReadAsync("snapshot-list", [], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            return [];
        var entries = Tool == SnapshotTool.Timeshift ? ParseTimeshift(result.Output) : ParseSnapper(result.Output);
        return entries.OrderByDescending(e => e.CreatedUtc).ToArray();
    }

    /// <summary>Opens the tool's own restore window (Timeshift) or the snapshot manager, when one is installed.</summary>
    public bool OpenRestoreTool() =>
        Tool == SnapshotTool.Timeshift
            ? LinuxTool.Launch("timeshift-launcher") || LinuxTool.Launch("timeshift-gtk")
            : LinuxTool.Launch("btrfs-assistant") || LinuxTool.Launch("snapper-gui");

    /// <summary>
    /// <c>timeshift --list</c>:
    /// <code>
    /// Num     Name                 Tags  Description
    /// 0    >  2026-10-01_12-00-01  O     Before cleanup
    /// </code>
    /// </summary>
    internal static List<RestorePointEntry> ParseTimeshift(string output)
    {
        var entries = new List<RestorePointEntry>();
        foreach (Match match in TimeshiftLineRegex().Matches(output))
        {
            if (!DateTime.TryParseExact(match.Groups["name"].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
                continue;
            var number = long.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
            entries.Add(new RestorePointEntry(number, new DateTimeOffset(local).ToUniversalTime(), match.Groups["desc"].Value.Trim()));
        }

        return entries;
    }

    /// <summary><c>snapper --csvout list --columns number,date,description</c> (snapshot 0 is the live system).</summary>
    internal static List<RestorePointEntry> ParseSnapper(string output)
    {
        var entries = new List<RestorePointEntry>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = SplitCsv(line);
            if (fields.Count < 3 || !long.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number == 0)
                continue;
            if (!DateTime.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
                continue;
            entries.Add(new RestorePointEntry(number, new DateTimeOffset(local).ToUniversalTime(), fields[2]));
        }

        return entries;
    }

    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (c == ',' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    /// <summary>Printable characters only, at most 100 (the helper validates again).</summary>
    internal static string SafeDescription(string description)
    {
        var clean = new string(description.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 100 ? clean[..100] : clean.Length == 0 ? "Zelora Tune" : clean;
    }

    [GeneratedRegex(@"^[ \t]*(?<num>\d+)[ \t]+>?[ \t]*(?<name>\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})[ \t]*(?:(?<tags>[ODWMHB]{1,6})(?:[ \t]+|(?=\r?$)))?(?<desc>[^\r\n]*)\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TimeshiftLineRegex();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshot could not be created ({ExitCode}): {Output}")]
    private partial void LogCreateFailed(int exitCode, string output);
}
