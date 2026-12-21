// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Files;

/// <summary>
/// Windows deletion engine: permanent delete, Recycle Bin (<c>SHFileOperationW</c>), secure shredding, move-to-folder,
/// and locked-file handling (Restart Manager lookup, optional owner termination, delete-on-reboot).
/// Per-item failures never throw; every path gets an <see cref="ItemResult"/>.
/// </summary>
public sealed partial class WindowsFileOperations(IPlatformProtectionPolicy protection, ILogger<WindowsFileOperations> logger) : IPlatformFileOperations
{
    private const int BufferSize = 1 << 20;

    public Task<BatchResult> DeleteAsync(DeletionRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method == DeletionMethod.MoveToFolder && string.IsNullOrWhiteSpace(request.DestinationFolder))
            throw new ArgumentException("A destination folder is required for MoveToFolder.", nameof(request));

        return Task.Run(async () =>
        {
            var results = new List<ItemResult>(request.Paths.Count);
            long bytes = 0;
            for (var i = 0; i < request.Paths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = request.Paths[i];
                var result = protection.IsProtectedPath(path) || (Directory.Exists(path) && protection.ContainsProtectedPath(path))
                    ? new ItemResult(path, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Protected"))
                    : await DeleteOneAsync(path, request, cancellationToken).ConfigureAwait(false);
                results.Add(result);
                if (result.Outcome == ItemOutcome.Succeeded)
                    bytes += result.BytesAffected;
                progress?.Report(new OperationProgress("Progress.Stage.Cleaning", i + 1, request.Paths.Count, bytes, path));
            }

            return new BatchResult(results);
        }, cancellationToken);
    }

    private async Task<ItemResult> DeleteOneAsync(string path, DeletionRequest request, CancellationToken cancellationToken)
    {
        var isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path))
            return new ItemResult(path, ItemOutcome.NotFound);

        var result = request.Method switch
        {
            DeletionMethod.RecycleBin => Recycle(path, isDirectory),
            DeletionMethod.Shred => isDirectory ? ShredDirectory(path, request.ShredAlgorithm, cancellationToken) : Shred(path, request.ShredAlgorithm, cancellationToken),
            DeletionMethod.MoveToFolder => MoveToFolder(path, request.DestinationFolder!, isDirectory),
            _ => isDirectory ? DeleteDirectoryTree(path, cancellationToken) : FileSystemUtilities.DeleteFile(path),
        };

        if (result.Outcome is not (ItemOutcome.Locked or ItemOutcome.AccessDenied))
            return result;

        switch (request.LockedFilePolicy)
        {
            case LockedFilePolicy.ScheduleDeleteOnReboot:
                return ScheduleRemainingOnReboot(path, isDirectory, result);

            case LockedFilePolicy.TerminateOwnerThenDelete when result.Outcome == ItemOutcome.Locked && !isDirectory:
                var owners = await GetLockingProcessesAsync(path, cancellationToken).ConfigureAwait(false);
                if (owners.Count == 0 || owners.Any(o => o.IsCritical))
                    return WithOwners(result, owners);
                foreach (var owner in owners)
                    TryTerminate(owner);
                return request.Method == DeletionMethod.RecycleBin ? Recycle(path, isDirectory) : FileSystemUtilities.DeleteFile(path);

            default:
                if (result.Outcome == ItemOutcome.Locked && !isDirectory)
                    return WithOwners(result, await GetLockingProcessesAsync(path, cancellationToken).ConfigureAwait(false));
                return result;
        }
    }

    public Task<IReadOnlyList<ProcessReference>> GetLockingProcessesAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run<IReadOnlyList<ProcessReference>>(() => QueryRestartManager(path), cancellationToken);
    }

    public bool ScheduleDeleteOnReboot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (protection.IsProtectedPath(path))
            return false;
        return NativeMethods.MoveFileEx(path, null, NativeMethods.MoveFileDelayUntilReboot);
    }

    // ---------- strategies ----------

    private ItemResult DeleteDirectoryTree(string path, CancellationToken cancellationToken)
    {
        var result = FileSystemUtilities.DeleteDirectory(path, cancellationToken);
        if (result.Outcome is not (ItemOutcome.Succeeded or ItemOutcome.NotFound))
            LogPartialDirectory(path, 1);
        return result;
    }

    private ItemResult Recycle(string path, bool isDirectory)
    {
        var size = isDirectory ? FileSystemUtilities.GetDirectorySize(path) : new FileInfo(path).Length;
        var from = Marshal.StringToHGlobalUni(path + "\0"); // second terminator → double-null list
        try
        {
            var op = new NativeMethods.ShFileOpStruct
            {
                Func = NativeMethods.FoDelete,
                From = from,
                Flags = (ushort)(NativeMethods.FofAllowUndo | NativeMethods.FofNoConfirmation | NativeMethods.FofSilent
                                 | NativeMethods.FofNoErrorUi | NativeMethods.FofWantNukeWarning),
            };
            var code = NativeMethods.SHFileOperation(ref op);
            if (op.AnyOperationsAborted != 0)
                return new ItemResult(path, ItemOutcome.Skipped, 0, new LocalizedMessage("Files.RecycleAborted"));
            if (code == 0 && !File.Exists(path) && !Directory.Exists(path))
                return new ItemResult(path, ItemOutcome.Succeeded, size);

            // Shell error codes are not Win32 codes; the usual cause is a sharing violation.
            LogRecycleFailed(path, code);
            return new ItemResult(path, ItemOutcome.Locked, size, new LocalizedMessage("Files.RecycleFailed", code));
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    private ItemResult ShredDirectory(string path, ShredAlgorithm algorithm, CancellationToken cancellationToken)
    {
        long shredded = 0;
        var failures = 0;
        foreach (var file in EnumerateFilesNoLinks(path))
        {
            var r = Shred(file, algorithm, cancellationToken);
            if (r.Outcome == ItemOutcome.Succeeded)
                shredded += r.BytesAffected;
            else
                failures++;
        }

        var cleanup = DeleteDirectoryTree(path, cancellationToken);
        return failures == 0 && cleanup.Outcome == ItemOutcome.Succeeded
            ? new ItemResult(path, ItemOutcome.Succeeded, shredded)
            : cleanup with { BytesAffected = shredded };
    }

    /// <summary>
    /// Overwrites the file in place, then renames it to a random name, truncates and deletes it, so neither content
    /// nor original name/size survive in the file system metadata. On SSDs wear-levelling means overwritten blocks may
    /// persist physically; TRIM after deletion is the effective countermeasure there.
    /// </summary>
    internal static ItemResult Shred(string path, ShredAlgorithm algorithm, CancellationToken cancellationToken)
    {
        long length = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return new ItemResult(path, ItemOutcome.Skipped, 0, new LocalizedMessage("Files.ShredLinked"));
            if (info.IsReadOnly)
                info.IsReadOnly = false;

            using (var stream = OpenForShredding(path, out length))
            {
                if (stream is null)
                    return new ItemResult(path, ItemOutcome.Skipped, 0, new LocalizedMessage("Files.ShredLinked"));

                var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(length, 1))];
                var verify = new byte[buffer.Length];
                foreach (var pass in Passes(algorithm))
                {
                    stream.Position = 0;
                    var remaining = length;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var chunk = (int)Math.Min(buffer.Length, remaining);
                        var block = buffer.AsSpan(0, chunk);
                        if (pass.Pattern is { } pattern)
                            block.Fill(pattern);
                        else
                            RandomNumberGenerator.Fill(block);

                        var blockStart = stream.Position;
                        stream.Write(block);
                        if (pass.Verify)
                        {
                            stream.Flush(flushToDisk: true);
                            stream.Position = blockStart;
                            stream.ReadExactly(verify, 0, chunk);
                            if (!verify.AsSpan(0, chunk).SequenceEqual(block))
                                return new ItemResult(path, ItemOutcome.Failed, 0, new LocalizedMessage("Files.ShredVerifyFailed"));
                        }

                        remaining -= chunk;
                    }

                    stream.Flush(flushToDisk: true);
                }

                stream.SetLength(0);
            }

            var scrambled = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            File.Move(path, scrambled);
            File.Delete(scrambled);
            return new ItemResult(path, ItemOutcome.Succeeded, length);
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied, length);
        }
        catch (IOException ex) when (IsLock(ex))
        {
            return new ItemResult(path, ItemOutcome.Locked, length);
        }
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, length, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    /// <summary>
    /// Opens the file itself (not a link target) exclusively, then checks on that same handle that it is neither a
    /// reparse point nor one of several hard links. Overwriting a hard link or a symlink would destroy the contents of
    /// another file — possibly one the user could not write, since this process runs elevated. Checking the open handle
    /// rather than the path leaves no window to swap the file in between.
    /// </summary>
    /// <returns><c>null</c> when the file must not be shredded.</returns>
    private static FileStream? OpenForShredding(string path, out long length)
    {
        length = 0;
        var handle = NativeMethods.CreateFile(
            path,
            NativeMethods.GenericRead | NativeMethods.GenericWrite,
            0,
            0,
            NativeMethods.OpenExisting,
            NativeMethods.FileFlagOpenReparsePoint | NativeMethods.FileFlagWriteThrough,
            0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw error is 5 ? new UnauthorizedAccessException() : new IOException(Marshal.GetPInvokeErrorMessage(error), Marshal.GetHRForLastWin32Error());
        }

        if (!NativeMethods.GetFileInformationByHandle(handle, out var information) ||
            (information.FileAttributes & NativeMethods.FileAttributeReparsePoint) != 0 ||
            information.NumberOfLinks > 1)
        {
            handle.Dispose();
            return null;
        }

        length = ((long)information.FileSizeHigh << 32) | information.FileSizeLow;
        return new FileStream(handle, FileAccess.ReadWrite, BufferSize);
    }

    private static IEnumerable<(byte? Pattern, bool Verify)> Passes(ShredAlgorithm algorithm) => algorithm switch
    {
        ShredAlgorithm.Random => [(null, false)],
        ShredAlgorithm.DoD522022M => [(0x00, false), (0xFF, false), (null, true)],
        _ => [(0x00, false)],
    };

    private static ItemResult MoveToFolder(string path, string destinationFolder, bool isDirectory)
    {
        try
        {
            Directory.CreateDirectory(destinationFolder);
            var target = FileSystemUtilities.GetUniquePath(destinationFolder, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
            var size = isDirectory ? FileSystemUtilities.GetDirectorySize(path) : new FileInfo(path).Length;
            if (isDirectory)
            {
                if (string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Move(path, target);
                }
                else
                {
                    CopyDirectory(path, target);
                    Directory.Delete(path, recursive: true);
                }
            }
            else
            {
                File.Move(path, target);
            }

            return new ItemResult(path, ItemOutcome.Succeeded, size, new LocalizedMessage("Files.MovedTo", target));
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied);
        }
        catch (IOException ex) when (IsLock(ex))
        {
            return new ItemResult(path, ItemOutcome.Locked);
        }
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    private ItemResult ScheduleRemainingOnReboot(string path, bool isDirectory, ItemResult failed)
    {
        // Files first, then folders deepest-first: Windows processes the pending list in order.
        var targets = isDirectory
            ? EnumerateFilesNoLinks(path).Concat(EnumerateDirectoriesBottomUp(path)).ToList()
            : [path];
        var scheduled = targets.Count(ScheduleDeleteOnReboot);
        return scheduled == targets.Count
            ? new ItemResult(path, ItemOutcome.ScheduledForReboot, failed.BytesAffected, new LocalizedMessage("Messages.ScheduledForReboot", path))
            : failed;
    }

    // ---------- Restart Manager ----------

    private unsafe List<ProcessReference> QueryRestartManager(string path)
    {
        var key = stackalloc char[NativeMethods.RmSessionKeyLength];
        if (NativeMethods.RmStartSession(out var session, 0, key) != 0)
            return [];
        try
        {
            if (NativeMethods.RmRegisterResources(session, 1, [path], 0, 0, 0, 0) != 0)
                return [];

            uint count = 0;
            var rc = NativeMethods.RmGetList(session, out var needed, ref count, null, out _);
            if (rc != NativeMethods.ErrorMoreData || needed == 0)
                return [];

            var infos = new NativeMethods.RmProcessInfo[needed];
            count = needed;
            fixed (NativeMethods.RmProcessInfo* buffer = infos)
            {
                if (NativeMethods.RmGetList(session, out _, ref count, buffer, out _) != 0)
                    return [];
            }

            var result = new List<ProcessReference>((int)count);
            for (var i = 0; i < count; i++)
            {
                var pid = infos[i].Process.ProcessId;
                string name;
                fixed (char* appName = infos[i].AppName)
                    name = new string(appName);
                string? exe = null;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    name = process.ProcessName;
                    exe = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                result.Add(new ProcessReference(pid, name, exe, protection.IsCriticalProcess(name)));
            }

            return result;
        }
        finally
        {
            _ = NativeMethods.RmEndSession(session);
        }
    }

    private void TryTerminate(ProcessReference owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.ProcessId);
            process.Kill(entireProcessTree: false);
            process.WaitForExit(5000);
            LogTerminated(owner.Name, owner.ProcessId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static ItemResult WithOwners(ItemResult result, IReadOnlyList<ProcessReference> owners) =>
        owners.Count == 0
            ? result
            : result with { Message = new LocalizedMessage("Messages.LockedSkipped", Path.GetFileName(result.Target), string.Join(", ", owners.Select(o => o.Name).Distinct())) };

    // ---------- helpers ----------

    private static bool IsLock(IOException ex) => FileSystemUtilities.IsLockViolation(ex);

    private static readonly EnumerationOptions NoLinks = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static List<string> EnumerateFilesNoLinks(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", NoLinks).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>All sub-folders deepest first (links included as links, never entered), then the folder itself.</summary>
    private static List<string> EnumerateDirectoriesBottomUp(string directory)
    {
        var all = new List<string>();
        var stack = new Stack<string>();
        stack.Push(directory);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            all.Add(current);
            IEnumerable<DirectoryInfo> children;
            try
            {
                children = new DirectoryInfo(current).EnumerateDirectories("*", options).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    all.Add(child.FullName);
                else
                    stack.Push(child.FullName);
            }
        }

        return all.OrderByDescending(d => d.Count(c => c == '\\')).ToList();
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in EnumerateFilesNoLinks(source))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} entries in '{Path}' could not be removed.")]
    private partial void LogPartialDirectory(string path, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recycle Bin operation for '{Path}' failed with shell code {Code}.")]
    private partial void LogRecycleFailed(string path, int code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Terminated {Name} (PID {Pid}) to release a locked file.")]
    private partial void LogTerminated(string name, int pid);
}
