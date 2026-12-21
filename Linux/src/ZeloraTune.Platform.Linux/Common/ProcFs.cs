// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>CPU time counters from the first line of <c>/proc/stat</c> (in clock ticks).</summary>
internal readonly record struct CpuTimes(long Idle, long Total);

/// <summary>Readers for <c>/proc</c>. Every reader tolerates processes that exit while being read.</summary>
internal static class ProcFs
{
    public static IEnumerable<int> ProcessIds()
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories("/proc").ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var entry in entries)
        {
            if (int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                yield return pid;
        }
    }

    /// <summary>Short process name (<c>comm</c>, at most 15 characters).</summary>
    public static string? ProcessName(int pid) => Read($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/comm")?.Trim();

    /// <summary>Executable path (readable for the user's own processes only). Deleted binaries end in " (deleted)".</summary>
    public static string? ExecutablePath(int pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/exe").LinkTarget;
            return target?.EndsWith(" (deleted)", StringComparison.Ordinal) == true ? target[..^10] : target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Command line as its argument vector.</summary>
    public static IReadOnlyList<string> CommandLine(int pid)
    {
        var raw = Read($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/cmdline");
        return raw is null ? [] : raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Owner uid of the process (from <c>/proc/pid/status</c>).</summary>
    public static uint? OwnerUid(int pid)
    {
        var status = Read($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status");
        if (status is null)
            return null;
        foreach (var line in status.Split('\n'))
        {
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                var parts = line[4..].Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                return parts.Length > 0 && uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : null;
            }
        }

        return null;
    }

    /// <summary>Resident set size and private (anonymous + swapped) bytes from <c>/proc/pid/status</c>.</summary>
    public static (long Rss, long Private) Memory(int pid)
    {
        var status = Read($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status");
        if (status is null)
            return (0, 0);
        long rss = 0, anon = 0, swap = 0;
        foreach (var line in status.Split('\n'))
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                rss = KiloBytes(line);
            else if (line.StartsWith("RssAnon:", StringComparison.Ordinal))
                anon = KiloBytes(line);
            else if (line.StartsWith("VmSwap:", StringComparison.Ordinal))
                swap = KiloBytes(line);
        }

        return (rss, anon + swap);
    }

    /// <summary>Total CPU time (user + system, in ticks) of a process, from fields 14/15 of <c>/proc/pid/stat</c>.</summary>
    public static long? ProcessCpuTicks(int pid)
    {
        var stat = Read($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
        return stat is null ? null : ParseProcessCpuTicks(stat);
    }

    internal static long? ParseProcessCpuTicks(string stat)
    {
        // The name (field 2) is in parentheses and may contain spaces: parse after the last ')'.
        var close = stat.LastIndexOf(')');
        if (close < 0)
            return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // fields[0] is field 3 (state) → utime is field 14 → index 11, stime index 12.
        return fields.Length > 12
               && long.TryParse(fields[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var user)
               && long.TryParse(fields[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var system)
            ? user + system
            : null;
    }

    public static CpuTimes? SystemCpuTimes()
    {
        var stat = Read("/proc/stat");
        return stat is null ? null : ParseCpuTimes(stat);
    }

    /// <summary>Aggregate "cpu" line: idle = idle + iowait; total = sum of all fields except guest (already in user).</summary>
    internal static CpuTimes? ParseCpuTimes(string stat)
    {
        var line = stat.Split('\n').FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        if (line is null)
            return null;
        var values = line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ToArray();
        if (values.Length < 4)
            return null;
        var idle = values[3] + (values.Length > 4 ? values[4] : 0);
        var total = values.Take(Math.Min(values.Length, 8)).Sum();
        return new CpuTimes(idle, total);
    }

    /// <summary>MemTotal and MemAvailable in bytes, plus Cached (page cache) for the memory boost report.</summary>
    public static (long Total, long Available, long Cached) MemoryInfo()
    {
        var text = Read("/proc/meminfo");
        return text is null ? (0, 0, 0) : ParseMemoryInfo(text);
    }

    internal static (long Total, long Available, long Cached) ParseMemoryInfo(string text)
    {
        long total = 0, available = -1, free = 0, cached = 0, buffers = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                total = KiloBytes(line);
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                available = KiloBytes(line);
            else if (line.StartsWith("MemFree:", StringComparison.Ordinal))
                free = KiloBytes(line);
            else if (line.StartsWith("Cached:", StringComparison.Ordinal))
                cached = KiloBytes(line);
            else if (line.StartsWith("Buffers:", StringComparison.Ordinal))
                buffers = KiloBytes(line);
        }

        // Kernels before 3.14 have no MemAvailable.
        return (total, available >= 0 ? available : free + cached + buffers, cached);
    }

    /// <summary>"Name:   12345 kB" → bytes.</summary>
    internal static long KiloBytes(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : 0;
    }

    /// <summary>Seconds since boot, from <c>/proc/uptime</c>.</summary>
    public static double? UptimeSeconds()
    {
        var text = Read("/proc/uptime");
        var first = text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }

    public static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
