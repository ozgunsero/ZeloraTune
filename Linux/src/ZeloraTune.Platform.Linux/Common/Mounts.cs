// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>One line of <c>/proc/self/mounts</c>.</summary>
/// <param name="Device">Source device (<c>/dev/nvme0n1p2</c>, <c>tmpfs</c>, <c>server:/export</c>…).</param>
/// <param name="MountPoint">Where it is mounted (octal escapes decoded).</param>
/// <param name="FileSystem">ext4, btrfs, xfs, vfat, ntfs3…</param>
/// <param name="Options">Mount options.</param>
public sealed record MountEntry(string Device, string MountPoint, string FileSystem, IReadOnlyList<string> Options)
{
    private static readonly HashSet<string> DiskFileSystems = new(StringComparer.Ordinal)
    {
        "ext2", "ext3", "ext4", "btrfs", "xfs", "f2fs", "jfs", "reiserfs", "bcachefs", "zfs",
        "vfat", "exfat", "ntfs", "ntfs3", "fuseblk", "hfsplus",
    };

    private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.Ordinal)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "sshfs", "fuse.sshfs", "fuse.rclone", "9p", "davfs", "fuse.gvfsd-fuse",
    };

    public bool IsDiskFileSystem => DiskFileSystems.Contains(FileSystem);

    public bool IsNetwork => NetworkFileSystems.Contains(FileSystem) || Device.StartsWith("//", StringComparison.Ordinal) || Device.Contains(":/", StringComparison.Ordinal);

    public bool IsReadOnly => Options.Contains("ro");

    /// <summary>Block-device backed volume the user sees as a drive (not /boot/efi, snaps or bind mounts of system trees).</summary>
    public bool IsUserVolume =>
        IsDiskFileSystem
        && Device.StartsWith("/dev/", StringComparison.Ordinal)
        && !Device.StartsWith("/dev/loop", StringComparison.Ordinal)
        && !MountPoint.StartsWith("/snap/", StringComparison.Ordinal)
        && !MountPoint.StartsWith("/boot", StringComparison.Ordinal)
        && !MountPoint.StartsWith("/efi", StringComparison.Ordinal)
        && !MountPoint.StartsWith("/var/lib/", StringComparison.Ordinal)
        && !MountPoint.StartsWith("/var/snap/", StringComparison.Ordinal);
}

/// <summary>Reads the mount table.</summary>
public static class Mounts
{
    private static readonly System.Buffers.SearchValues<char> OctalDigits = System.Buffers.SearchValues.Create("01234567");

    public static IReadOnlyList<MountEntry> Read()
    {
        foreach (var file in new[] { "/proc/self/mounts", "/proc/mounts", "/etc/mtab" })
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

        return [];
    }

    /// <summary>
    /// Parses mount-table content. A device mounted at several places (btrfs subvolumes, bind mounts) keeps every
    /// line; callers pick the mount points they need.
    /// </summary>
    internal static IReadOnlyList<MountEntry> Parse(string content)
    {
        var result = new List<MountEntry>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4)
                continue;
            result.Add(new MountEntry(Unescape(fields[0]), Unescape(fields[1]), fields[2], fields[3].Split(',')));
        }

        return result;
    }

    /// <summary>The kernel writes space, tab, newline and backslash as <c>\040</c>, <c>\011</c>, <c>\012</c>, <c>\134</c>.</summary>
    internal static string Unescape(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
            return value;
        var builder = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && IsOctal(value, i + 1))
            {
                builder.Append((char)Convert.ToInt32(value.Substring(i + 1, 3), 8));
                i += 3;
            }
            else
            {
                builder.Append(value[i]);
            }
        }

        return builder.ToString();
    }

    private static bool IsOctal(string value, int start) =>
        start + 3 <= value.Length && value.AsSpan(start, 3).IndexOfAnyExcept(OctalDigits) < 0;
}
