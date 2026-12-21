// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// Up to 1.7.0.2 the installed copy kept its per-user data (settings, history, restart reasons, disabled services) in
/// <c>%APPDATA%\ZeloraTune</c>. The user's non-elevated processes can write there, so the elevated app writing,
/// replacing and copying files in that folder could be redirected through junctions or object-manager links into an
/// arbitrary file write with admin rights, and anything read back from it was attacker-controlled. Since 1.7.0.3 that
/// data lives in a per-user folder inside the admin-only data root; this class names that folder and copies the old
/// files over once.
/// </summary>
public static class LegacyUserData
{
    /// <summary>The per-user data files the app keeps; nothing else (user locale overrides in particular) is copied.</summary>
    internal static readonly string[] FileNames = ["settings.json", "history.json", "restart-required.txt", "startup-disabled-services.json"];

    /// <summary>Real data files are a few kilobytes; anything larger is not ours.</summary>
    internal const long MaxFileBytes = 4L * 1024 * 1024;

    /// <summary>
    /// Settings that make the elevated app act on system objects and that a non-elevated process may have planted in the
    /// old file: they are dropped on migration (the platform defaults apply until the user chooses again).
    /// </summary>
    private static readonly string[] UntrustedBoosterLists = ["gameModeServices", "workModeServices"];

    /// <summary><c>{protectedRoot}\Users\{SID}</c>: per-user, inherits the admin-only access list of the root.</summary>
    public static string UserDataDirectory(string protectedRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedRoot);
        using var identity = WindowsIdentity.GetCurrent();
        return Path.Combine(protectedRoot, "Users", identity.User!.Value);
    }

    /// <summary>
    /// Copies the old data files that do not exist yet in <paramref name="targetDirectory"/>. Never writes to, deletes
    /// from or follows links in <paramref name="legacyDirectory"/>. Returns the number of files copied.
    /// </summary>
    public static int Migrate(string legacyDirectory, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        try
        {
            var legacy = new DirectoryInfo(legacyDirectory);
            if (!legacy.Exists || legacy.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return 0;

            Directory.CreateDirectory(targetDirectory);
            var copied = 0;
            foreach (var name in FileNames)
            {
                var target = Path.Combine(targetDirectory, name);
                if (File.Exists(target))
                    continue;
                var bytes = ReadPlainFile(Path.Combine(legacyDirectory, name));
                if (bytes is null)
                    continue;
                if (name == "settings.json")
                    bytes = SanitizeSettings(bytes);

                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(bytes);
                copied++;
            }

            return copied;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0; // the old data is a convenience; starting with defaults is safe
        }
    }

    /// <summary>
    /// Reads a regular file: opened without following a final reparse point, refused when the handle turns out to be a
    /// link, a hard link or too large. The checks are made on the open handle, so the file cannot be swapped in between.
    /// </summary>
    internal static byte[]? ReadPlainFile(string path)
    {
        using var handle = NativeMethods.CreateFile(
            path, NativeMethods.GenericRead, (uint)FileShare.Read, 0, NativeMethods.OpenExisting, NativeMethods.FileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
            return null;

        if (!NativeMethods.GetFileInformationByHandle(handle, out var information) ||
            (information.FileAttributes & (NativeMethods.FileAttributeReparsePoint | (uint)FileAttributes.Directory)) != 0 ||
            information.NumberOfLinks > 1)
            return null;

        var length = ((long)information.FileSizeHigh << 32) | information.FileSizeLow;
        if (length > MaxFileBytes)
            return null;

        using var stream = new FileStream(handle, FileAccess.Read);
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Removes the booster service lists; a file that is not a JSON object is passed on as is (the settings
    /// service preserves and replaces a corrupt file itself).</summary>
    internal static byte[] SanitizeSettings(byte[] bytes)
    {
        try
        {
            if (JsonNode.Parse(bytes, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) is not JsonObject root)
                return bytes;

            var changed = false;
            foreach (var section in root.Where(p => string.Equals(p.Key, "booster", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).ToArray())
            {
                if (section is not JsonObject booster)
                    continue;
                foreach (var key in booster.Select(p => p.Key).Where(k => UntrustedBoosterLists.Contains(k, StringComparer.OrdinalIgnoreCase)).ToArray())
                    changed |= booster.Remove(key);
            }

            if (!changed)
                return bytes;
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
                root.WriteTo(writer);
            return buffer.ToArray();
        }
        catch (JsonException)
        {
            return bytes;
        }
    }
}

