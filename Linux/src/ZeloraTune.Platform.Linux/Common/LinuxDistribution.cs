// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>The distribution families the app is tuned for. Derivatives map to their parent (Pop!_OS → Ubuntu…).</summary>
public enum DistroFamily
{
    Other,
    Ubuntu,
    Debian,
    LinuxMint,
    Fedora,
    Arch,
    OpenSuse,
}

/// <summary>Native package manager of the distribution.</summary>
public enum PackageManagerKind
{
    None,

    /// <summary>apt + dpkg (Ubuntu, Debian, Linux Mint).</summary>
    Apt,

    /// <summary>dnf (dnf5 on Fedora 41+) + rpm.</summary>
    Dnf,

    /// <summary>pacman (Arch Linux, Manjaro, EndeavourOS).</summary>
    Pacman,

    /// <summary>zypper + rpm (openSUSE).</summary>
    Zypper,
}

/// <summary>
/// The running distribution, read from <c>/etc/os-release</c> (falling back to <c>/usr/lib/os-release</c>), plus the
/// package manager and snapshot tools actually installed.
/// </summary>
public sealed record LinuxDistribution(
    string Id,
    IReadOnlyList<string> IdLike,
    string Name,
    string PrettyName,
    string? VersionId,
    DistroFamily Family,
    PackageManagerKind PackageManager)
{
    public static LinuxDistribution Current { get; } = Detect();

    public static bool HasFlatpak => LinuxTool.Exists("flatpak");

    public static bool HasSnap => LinuxTool.Exists("snap");

    /// <summary>Timeshift: the default snapshot tool of Linux Mint, common on Ubuntu/Debian.</summary>
    public static bool HasTimeshift => LinuxTool.Exists("timeshift");

    /// <summary>Snapper: openSUSE's default, and the usual choice on Fedora/Arch btrfs installs.</summary>
    public static bool HasSnapper => LinuxTool.Exists("snapper");

    public static LinuxDistribution Detect()
    {
        foreach (var file in new[] { "/etc/os-release", "/usr/lib/os-release" })
        {
            try
            {
                if (File.Exists(file))
                    return Parse(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return Parse(string.Empty);
    }

    /// <summary>Parses os-release content (KEY=value lines, values optionally quoted).</summary>
    internal static LinuxDistribution Parse(string content, Func<string, bool>? toolExists = null)
    {
        var values = ParseKeyValues(content);
        var id = (values.GetValueOrDefault("ID") ?? "linux").ToLowerInvariant();
        var like = (values.GetValueOrDefault("ID_LIKE") ?? string.Empty)
            .ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = values.GetValueOrDefault("NAME") ?? "Linux";
        var pretty = values.GetValueOrDefault("PRETTY_NAME") ?? name;
        var family = FamilyOf(id, like);
        var exists = toolExists ?? LinuxTool.Exists;
        return new LinuxDistribution(id, like, name, pretty, values.GetValueOrDefault("VERSION_ID"), family, PackageManagerOf(family, exists));
    }

    internal static Dictionary<string, string> ParseKeyValues(string content)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
                continue;
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                value = value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\$", "$", StringComparison.Ordinal);
            values[line[..eq].Trim()] = value;
        }

        return values;
    }

    private static DistroFamily FamilyOf(string id, string[] like)
    {
        // The distribution itself first: Mint lists "ubuntu debian" in ID_LIKE but has its own tools (Timeshift, mintupdate).
        var direct = Map(id);
        if (direct != DistroFamily.Other)
            return direct;
        foreach (var parent in like)
        {
            var mapped = Map(parent);
            if (mapped != DistroFamily.Other)
                return mapped;
        }

        return DistroFamily.Other;

        static DistroFamily Map(string value) => value switch
        {
            "ubuntu" or "pop" or "elementary" or "zorin" or "neon" or "kubuntu" or "xubuntu" or "lubuntu" => DistroFamily.Ubuntu,
            "linuxmint" or "lmde" => DistroFamily.LinuxMint,
            "debian" or "raspbian" or "kali" or "mx" or "deepin" => DistroFamily.Debian,
            "fedora" or "rhel" or "centos" or "rocky" or "almalinux" or "nobara" or "ultramarine" => DistroFamily.Fedora,
            "arch" or "manjaro" or "endeavouros" or "garuda" or "cachyos" or "artix" => DistroFamily.Arch,
            "opensuse" or "opensuse-tumbleweed" or "opensuse-leap" or "suse" or "sles" => DistroFamily.OpenSuse,
            _ when value.StartsWith("opensuse", StringComparison.Ordinal) => DistroFamily.OpenSuse,
            _ => DistroFamily.Other,
        };
    }

    private static PackageManagerKind PackageManagerOf(DistroFamily family, Func<string, bool> exists)
    {
        var expected = family switch
        {
            DistroFamily.Ubuntu or DistroFamily.Debian or DistroFamily.LinuxMint => PackageManagerKind.Apt,
            DistroFamily.Fedora => PackageManagerKind.Dnf,
            DistroFamily.Arch => PackageManagerKind.Pacman,
            DistroFamily.OpenSuse => PackageManagerKind.Zypper,
            _ => PackageManagerKind.None,
        };
        if (expected != PackageManagerKind.None && exists(ToolOf(expected)))
            return expected;

        // Unknown derivative: whatever is installed.
        foreach (var kind in new[] { PackageManagerKind.Apt, PackageManagerKind.Dnf, PackageManagerKind.Pacman, PackageManagerKind.Zypper })
        {
            if (exists(ToolOf(kind)))
                return kind;
        }

        return PackageManagerKind.None;
    }

    internal static string ToolOf(PackageManagerKind kind) => kind switch
    {
        PackageManagerKind.Apt => "dpkg-query",
        PackageManagerKind.Dnf => "dnf",
        PackageManagerKind.Pacman => "pacman",
        PackageManagerKind.Zypper => "zypper",
        _ => string.Empty,
    };
}
