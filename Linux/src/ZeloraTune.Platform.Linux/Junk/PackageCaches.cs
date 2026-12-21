// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using ZeloraTune.Core.Common;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Junk;

/// <summary>
/// Read-only queries of the package managers (run as the user): cache sizes, packages nobody depends on any more,
/// disabled snap revisions and unused Flatpak runtimes. Removing them is the helper's job.
/// </summary>
internal static partial class PackageCaches
{
    /// <summary>Pseudo path of an unneeded package in a junk item ("package:libfoo1").</summary>
    public const string OrphanPrefix = "package:";

    /// <summary>Pseudo path of an unused Flatpak ref ("flatpak:org.gnome.Platform//47@system").</summary>
    public const string FlatpakPrefix = "flatpak:";

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The package cache folder(s) of the manager and their current size.</summary>
    public static IEnumerable<(string Path, long Size)> Measure(PackageManagerKind manager)
    {
        string[] folders = manager switch
        {
            PackageManagerKind.Apt => ["/var/cache/apt/archives"],
            PackageManagerKind.Dnf => ["/var/cache/libdnf5", "/var/cache/dnf"],
            PackageManagerKind.Pacman => ["/var/cache/pacman/pkg"],
            PackageManagerKind.Zypper => ["/var/cache/zypp/packages"],
            _ => [],
        };
        foreach (var folder in folders.Where(Directory.Exists))
        {
            var size = FileSystemUtilities.GetDirectorySize(folder);
            if (size > 0)
                yield return (folder, size);
        }
    }

    public static async Task<IReadOnlyList<(string Name, long Size)>> OrphansAsync(PackageManagerKind manager, CancellationToken cancellationToken)
    {
        switch (manager)
        {
            case PackageManagerKind.Apt:
            {
                var simulate = await LinuxTool.TryReadAsync("apt-get", ["-s", "autoremove"], QueryTimeout, cancellationToken).ConfigureAwait(false);
                var names = simulate is null ? [] : ParseAptAutoremove(simulate);
                if (names.Count == 0)
                    return [];
                var sizes = await LinuxTool.TryReadAsync("dpkg-query", ["-W", "-f=${Package}\t${Installed-Size}\n", .. names], QueryTimeout, cancellationToken).ConfigureAwait(false);
                return WithSizes(names, sizes, kibibytes: true);
            }

            case PackageManagerKind.Pacman:
            {
                // Exit code 1 with no output = no orphans.
                var list = await LinuxTool.TryReadAsync("pacman", ["-Qdtq"], QueryTimeout, cancellationToken).ConfigureAwait(false);
                var names = Lines(list);
                if (names.Count == 0)
                    return [];
                var info = await LinuxTool.TryReadAsync("pacman", ["-Qi", .. names], QueryTimeout, cancellationToken).ConfigureAwait(false);
                return ParsePacmanSizes(names, info ?? string.Empty);
            }

            case PackageManagerKind.Dnf:
            {
                var list = await LinuxTool.TryReadAsync("dnf", ["-q", "repoquery", "--unneeded", "--queryformat", "%{name}\n"], QueryTimeout, cancellationToken).ConfigureAwait(false);
                return await RpmSizesAsync(Lines(list), cancellationToken).ConfigureAwait(false);
            }

            case PackageManagerKind.Zypper:
            {
                var table = await LinuxTool.TryReadAsync("zypper", ["--quiet", "--non-interactive", "packages", "--unneeded"], QueryTimeout, cancellationToken).ConfigureAwait(false);
                var names = (table ?? string.Empty).Split('\n')
                    .Select(l => l.Split('|', StringSplitOptions.TrimEntries))
                    .Where(f => f.Length >= 4 && f[0] is "i" or "i+")
                    .Select(f => f[2])
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                return await RpmSizesAsync(names, cancellationToken).ConfigureAwait(false);
            }

            default:
                return [];
        }
    }

    /// <summary>Revisions of snaps that <c>snap list --all</c> shows as "disabled" (kept for rollback).</summary>
    public static async Task<IReadOnlyList<(string Name, string Revision, string File, long Size)>> DisabledSnapsAsync(CancellationToken cancellationToken)
    {
        var table = await LinuxTool.TryReadAsync("snap", ["list", "--all", "--unicode=never", "--color=never"], QueryTimeout, cancellationToken).ConfigureAwait(false);
        var result = new List<(string, string, string, long)>();
        foreach (var (name, revision) in ParseDisabledSnaps(table ?? string.Empty))
        {
            var file = $"/var/lib/snapd/snaps/{name}_{revision}.snap";
            var size = File.Exists(file) ? new FileInfo(file).Length : 0;
            result.Add((name, revision, file, size));
        }

        return result;
    }

    internal static IEnumerable<(string Name, string Revision)> ParseDisabledSnaps(string table)
    {
        foreach (var line in table.Split('\n').Skip(1))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 4 && fields[^1].Split(',').Contains("disabled") && SafeName().IsMatch(fields[0]) && fields[2].All(char.IsAsciiDigit))
                yield return (fields[0], fields[2]);
        }
    }

    /// <summary>
    /// Runtimes and extensions no installed app uses: the list <c>flatpak uninstall --unused</c> would remove. With
    /// standard input closed the command only lists them and answers its own "Proceed?" with no.
    /// </summary>
    public static async Task<IReadOnlyList<(string Reference, long Size)>> UnusedFlatpaksAsync(CancellationToken cancellationToken)
    {
        var result = new List<(string, long)>();
        foreach (var installation in new[] { "user", "system" })
        {
            ToolResult run;
            try
            {
                run = await LinuxTool.RunAsync("flatpak", ["uninstall", "--" + installation, "--unused"], QueryTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or FileNotFoundException)
            {
                continue;
            }

            foreach (var reference in ParseFlatpakUnused(run.Output))
            {
                var info = await LinuxTool.TryReadAsync("flatpak", ["info", "--" + installation, reference], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                result.Add(($"{reference}@{installation}", ParseFlatpakInstalledSize(info ?? string.Empty)));
            }
        }

        return result;
    }

    /// <summary>Rows such as " 1.	[-]	org.gnome.Platform	x86_64	46	r" or " 1. org.gnome.Platform 46 r".</summary>
    internal static IEnumerable<string> ParseFlatpakUnused(string output)
    {
        foreach (Match match in FlatpakRowRegex().Matches(output))
        {
            var id = match.Groups["id"].Value;
            var branch = match.Groups["branch"].Value;
            if (SafeRef().IsMatch(id) && SafeRef().IsMatch(branch))
                yield return $"{id}//{branch}";
        }
    }

    /// <summary>"Installed: 1.1 GB" from <c>flatpak info</c> (decimal units).</summary>
    internal static long ParseFlatpakInstalledSize(string info)
    {
        var match = FlatpakSizeRegex().Match(info);
        if (!match.Success)
            return 0;
        var value = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var factor = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "KB" or "K" => 1e3,
            "MB" or "M" => 1e6,
            "GB" or "G" => 1e9,
            "TB" or "T" => 1e12,
            _ => 1,
        };
        return (long)(value * factor);
    }

    /// <summary>"Archived and active journals take up 1.2G in the file system." (binary units).</summary>
    internal static long? ParseJournalUsage(string output)
    {
        var match = JournalRegex().Match(output);
        if (!match.Success)
            return null;
        var value = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var factor = match.Groups[2].Value switch
        {
            "K" => 1024d,
            "M" => 1024d * 1024,
            "G" => 1024d * 1024 * 1024,
            "T" => 1024d * 1024 * 1024 * 1024,
            _ => 1d,
        };
        return (long)(value * factor);
    }

    /// <summary>"Remv libfoo1 [1.2-3]" lines of <c>apt-get -s autoremove</c>.</summary>
    internal static List<string> ParseAptAutoremove(string output) =>
        output.Split('\n')
            .Where(l => l.StartsWith("Remv ", StringComparison.Ordinal))
            .Select(l => l[5..].Split(' ', 2)[0])
            .Where(n => SafeName().IsMatch(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    internal static List<(string Name, long Size)> ParsePacmanSizes(IReadOnlyList<string> names, string info)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        string? current = null;
        foreach (var line in info.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key == "Name")
                current = value;
            else if (key == "Installed Size" && current is not null)
                sizes[current] = ParsePacmanSize(value);
        }

        return names.Select(n => (n, sizes.GetValueOrDefault(n))).ToList();
    }

    /// <summary>"12.34 MiB" → bytes.</summary>
    internal static long ParsePacmanSize(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return 0;
        var factor = parts[1] switch
        {
            "KiB" => 1024d,
            "MiB" => 1024d * 1024,
            "GiB" => 1024d * 1024 * 1024,
            _ => 1d,
        };
        return (long)(number * factor);
    }

    private static async Task<IReadOnlyList<(string Name, long Size)>> RpmSizesAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var safe = names.Where(n => SafeName().IsMatch(n)).ToList();
        if (safe.Count == 0)
            return [];
        var sizes = await LinuxTool.TryReadAsync("rpm", ["-q", "--qf", "%{NAME}\t%{SIZE}\n", .. safe], QueryTimeout, cancellationToken).ConfigureAwait(false);
        return WithSizes(safe, sizes, kibibytes: false);
    }

    private static List<(string Name, long Size)> WithSizes(IReadOnlyList<string> names, string? table, bool kibibytes)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in (table ?? string.Empty).Split('\n'))
        {
            var fields = line.Split('\t');
            if (fields.Length == 2 && long.TryParse(fields[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
                sizes[fields[0].Split(':')[0]] = kibibytes ? size * 1024 : size;
        }

        return names.Select(n => (n, sizes.GetValueOrDefault(n.Split(':')[0]))).ToList();
    }

    private static List<string> Lines(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => SafeName().IsMatch(n)).ToList();

    /// <summary>Package names as all four managers allow them (the helper checks the same pattern).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9+._@:-]{0,127}$", RegexOptions.CultureInvariant)]
    internal static partial Regex SafeName();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,254}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRef();

    [GeneratedRegex(@"^\s*\d+\.\s+(?:\[.\]\s+)?(?<id>[A-Za-z0-9._-]+)\s+(?:(?:x86_64|aarch64|i386|arm)\s+)?(?<branch>[A-Za-z0-9._-]+)\s+\S+\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FlatpakRowRegex();

    [GeneratedRegex(@"Installed:\s*([0-9.]+)\s*([kKMGT]?B?)", RegexOptions.CultureInvariant)]
    private static partial Regex FlatpakSizeRegex();

    [GeneratedRegex(@"take up\s+([0-9.]+)([BKMGT])", RegexOptions.CultureInvariant)]
    private static partial Regex JournalRegex();
}
