// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>Robust, non-throwing file system primitives shared by the cleaners and the quarantine vault.</summary>
public static class FileSystemUtilities
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private static readonly EnumerationOptions RecursiveNoLinks = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>Recursive size; reparse points (junctions, symlinks) are not followed.</summary>
    public static long GetDirectorySize(string directory, CancellationToken cancellationToken = default)
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", RecursiveNoLinks))
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += file.Length;
            }
        }
        catch (DirectoryNotFoundException)
        {
        }

        return total;
    }

    /// <summary>True for sharing/lock violations (file open in another process).</summary>
    public static bool IsLockViolation(IOException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var code = exception.HResult & 0xFFFF;
        return code is ErrorSharingViolation or ErrorLockViolation;
    }

    public static ItemResult DeleteFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return new ItemResult(path, ItemOutcome.NotFound);

        var size = info.Length;
        try
        {
            if (info.IsReadOnly)
                info.IsReadOnly = false;
            info.Delete();
            return new ItemResult(path, ItemOutcome.Succeeded, size);
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied, size);
        }
        catch (IOException ex) when (IsLockViolation(ex))
        {
            return new ItemResult(path, ItemOutcome.Locked, size);
        }
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, size, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    /// <summary>
    /// Deletes a directory tree, continuing past individual failures. Links (junctions, symlinks) are removed as links;
    /// their targets are never entered. Succeeds only if the directory is gone; otherwise reports how many entries
    /// remain. <see cref="ItemResult.BytesAffected"/> is the space actually freed.
    /// </summary>
    public static ItemResult DeleteDirectory(string directory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory))
            return new ItemResult(directory, ItemOutcome.NotFound);

        var state = new DeleteState();
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            DeleteEmptyDirectory(directory, state);
        else
            DeleteTree(directory, state, cancellationToken);

        if (!Directory.Exists(directory))
            return new ItemResult(directory, ItemOutcome.Succeeded, state.Freed);

        var outcome = state.AnyLocked ? ItemOutcome.Locked : state.AnyDenied ? ItemOutcome.AccessDenied : ItemOutcome.Failed;
        return new ItemResult(directory, outcome, state.Freed, new LocalizedMessage("Safety.ItemsRemaining", Math.Max(state.Failures, 1)));
    }

    private static readonly EnumerationOptions AllEntries = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private static void DeleteTree(string directory, DeleteState state, CancellationToken cancellationToken)
    {
        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", AllEntries).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state.Failures++;
            state.AnyDenied |= ex is UnauthorizedAccessException;
            return;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo sub)
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                    DeleteTree(sub.FullName, state, cancellationToken);
                DeleteEmptyDirectory(sub.FullName, state);
                continue;
            }

            var result = DeleteFile(entry.FullName);
            switch (result.Outcome)
            {
                case ItemOutcome.Succeeded:
                    // A symlink file frees no space of its own.
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                        state.Freed += result.BytesAffected;
                    break;
                case ItemOutcome.NotFound:
                    break;
                default:
                    state.Failures++;
                    state.AnyLocked |= result.Outcome == ItemOutcome.Locked;
                    state.AnyDenied |= result.Outcome == ItemOutcome.AccessDenied;
                    break;
            }
        }

        DeleteEmptyDirectory(directory, state);
    }

    private static void DeleteEmptyDirectory(string directory, DeleteState state)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            if (!info.Exists)
                return;
            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                info.Attributes &= ~FileAttributes.ReadOnly;
            info.Delete(recursive: false);
        }
        catch (IOException)
        {
            // Not empty because something inside failed; already counted.
        }
        catch (UnauthorizedAccessException)
        {
            state.AnyDenied = true;
        }
    }

    private sealed class DeleteState
    {
        public long Freed { get; set; }

        public int Failures { get; set; }

        public bool AnyLocked { get; set; }

        public bool AnyDenied { get; set; }
    }

    /// <summary>Removes empty directories from <paramref name="startDirectory"/> up to, but not including, <paramref name="stopAt"/>.</summary>
    public static void PruneEmptyDirectories(string startDirectory, string stopAt)
    {
        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAt));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startDirectory));

        while (current.Length > stop.Length
               && current.StartsWith(stop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                    return;
                Directory.Delete(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            current = Path.GetDirectoryName(current)!;
        }
    }

    /// <summary>"name.ext", "name (2).ext", … — first path that does not exist yet.</summary>
    public static string GetUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate); i++)
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
        return candidate;
    }
}
