// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux.Files;

/// <summary>
/// The desktop trash as every Linux file manager (Files/Nautilus, Dolphin, Nemo, Thunar, Caja) implements it — the
/// freedesktop.org Trash specification 1.0: the file moves to <c>Trash/files</c>, a <c>.trashinfo</c> next to it in
/// <c>Trash/info</c> records the original path and deletion time, so "Restore" in the file manager works.
/// Files on another file system go to that volume's <c>$topdir/.Trash-$uid</c>, because a move across file systems
/// would be a slow copy.
/// </summary>
internal sealed class FreedesktopTrash(XdgDirectories xdg)
{
    /// <summary>Moves the file or folder to the trash. Throws <see cref="IOException"/>/<see cref="UnauthorizedAccessException"/>.</summary>
    public void Move(string path)
    {
        var full = Path.GetFullPath(path);
        var homeTrash = xdg.Trash;
        if (TryMoveInto(homeTrash, full))
            return;

        // Different file system: the volume's own trash.
        var topDir = MountPointOf(full);
        if (topDir is null || topDir == "/")
            throw new IOException("The item could not be moved to the trash.");
        var uid = LibC.UserId?.ToString(CultureInfo.InvariantCulture) ?? Environment.UserName;
        if (!TryMoveInto(Path.Combine(topDir, ".Trash-" + uid), full, relativeTo: topDir))
            throw new IOException("The item could not be moved to the trash.");
    }

    /// <summary>Total size of the user's trash (all volumes), and the trash folders found.</summary>
    public IReadOnlyList<string> TrashFolders()
    {
        var folders = new List<string>();
        if (Directory.Exists(Path.Combine(xdg.Trash, "files")))
            folders.Add(xdg.Trash);
        var uid = LibC.UserId?.ToString(CultureInfo.InvariantCulture);
        if (uid is not null)
        {
            foreach (var mount in Mounts.Read().Where(m => m.IsUserVolume))
            {
                var trash = Path.Combine(mount.MountPoint, ".Trash-" + uid);
                if (Directory.Exists(Path.Combine(trash, "files")))
                    folders.Add(trash);
            }
        }

        return folders;
    }

    private static bool TryMoveInto(string trash, string path, string? relativeTo = null)
    {
        var files = Path.Combine(trash, "files");
        var info = Path.Combine(trash, "info");
        try
        {
            Directory.CreateDirectory(files, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(info, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        // Reserve a unique name by creating its .trashinfo exclusively (the spec's atomic step).
        var name = Path.GetFileName(path.TrimEnd('/'));
        string infoFile;
        string target;
        for (var i = 0; ; i++)
        {
            var candidate = i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)}.{i}{Path.GetExtension(name)}";
            infoFile = Path.Combine(info, candidate + ".trashinfo");
            target = Path.Combine(files, candidate);
            try
            {
                using var stream = new FileStream(infoFile, FileMode.CreateNew, FileAccess.Write);
                var original = relativeTo is null ? path : Path.GetRelativePath(relativeTo, path);
                var content = $"[Trash Info]\nPath={EscapePath(original)}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n";
                stream.Write(Encoding.UTF8.GetBytes(content));
                break;
            }
            catch (IOException) when (File.Exists(infoFile) && i < 10_000)
            {
            }
        }

        try
        {
            if (Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
                Directory.Move(path, target);
            else
                File.Move(path, target);
            return true;
        }
        catch (IOException)
        {
            // EXDEV (another file system) — or the item vanished; undo the reservation.
            TryDelete(infoFile);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(infoFile);
            throw;
        }
    }

    /// <summary>Percent-encodes like a URI path (the spec's "Path" key), keeping '/'.</summary>
    internal static string EscapePath(string path)
    {
        var builder = new StringBuilder(path.Length);
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~'))
                builder.Append(c);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static string? MountPointOf(string path) =>
        Mounts.Read().Select(m => m.MountPoint)
            .Where(m => m == "/" || path == m || path.StartsWith(m + "/", StringComparison.Ordinal))
            .MaxBy(m => m.Length);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
