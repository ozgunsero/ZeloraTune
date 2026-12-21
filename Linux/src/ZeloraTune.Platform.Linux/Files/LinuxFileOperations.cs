// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Files;

/// <summary>
/// Deletion on Linux: the freedesktop trash, permanent deletion, shredding and moving. POSIX files are not locked by
/// readers — an open file can be unlinked and its space is freed when the last handle closes — so "locked" only comes
/// from permissions; <see cref="GetLockingProcessesAsync"/> still lists processes holding the file open
/// (from <c>/proc/*/fd</c>) so the user can see why space was not freed yet.
/// </summary>
public sealed partial class LinuxFileOperations : IPlatformFileOperations
{
    private const int BufferSize = 1 << 20;

    private readonly IPlatformProtectionPolicy _protection;
    private readonly ILogger<LinuxFileOperations> _logger;
    private readonly FreedesktopTrash _trash;

    public LinuxFileOperations(IPlatformProtectionPolicy protection, ILogger<LinuxFileOperations> logger)
        : this(protection, logger, XdgDirectories.Current)
    {
    }

    internal LinuxFileOperations(IPlatformProtectionPolicy protection, ILogger<LinuxFileOperations> logger, XdgDirectories xdg)
    {
        _protection = protection;
        _logger = logger;
        _trash = new FreedesktopTrash(xdg);
    }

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
                var result = _protection.IsProtectedPath(path) || (IsRealDirectory(path) && _protection.ContainsProtectedPath(path))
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
        var isLink = IsSymbolicLink(path);
        var isDirectory = !isLink && Directory.Exists(path);
        if (!isLink && !isDirectory && !File.Exists(path))
            return new ItemResult(path, ItemOutcome.NotFound);

        var result = request.Method switch
        {
            DeletionMethod.RecycleBin => Recycle(path, isDirectory),
            DeletionMethod.Shred when isLink => new ItemResult(path, ItemOutcome.Skipped, 0, new LocalizedMessage("Files.ShredLinked")),
            DeletionMethod.Shred => isDirectory ? ShredDirectory(path, request.ShredAlgorithm, cancellationToken) : Shred(path, request.ShredAlgorithm, cancellationToken),
            DeletionMethod.MoveToFolder => MoveToFolder(path, request.DestinationFolder!, isDirectory),
            _ when isLink => DeleteLink(path),
            _ => isDirectory ? FileSystemUtilities.DeleteDirectory(path, cancellationToken) : FileSystemUtilities.DeleteFile(path),
        };

        if (result.Outcome is not (ItemOutcome.Locked or ItemOutcome.AccessDenied) || isDirectory)
            return result;

        // Nothing is ever terminated or scheduled for root-owned files; report who holds the file instead.
        var owners = await GetLockingProcessesAsync(path, cancellationToken).ConfigureAwait(false);
        if (request.LockedFilePolicy == LockedFilePolicy.TerminateOwnerThenDelete && owners.Count > 0 && owners.All(o => !o.IsCritical))
        {
            foreach (var owner in owners)
                TryTerminate(owner);
            return FileSystemUtilities.DeleteFile(path);
        }

        return owners.Count == 0
            ? result
            : result with { Message = new LocalizedMessage("Messages.LockedSkipped", path, string.Join(", ", owners.Select(o => o.Name).Distinct(StringComparer.Ordinal))) };
    }

    /// <summary>Processes with an open descriptor on the file (only the user's own processes are visible without root).</summary>
    public Task<IReadOnlyList<ProcessReference>> GetLockingProcessesAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run<IReadOnlyList<ProcessReference>>(() =>
        {
            var full = Path.GetFullPath(path);
            var result = new List<ProcessReference>();
            foreach (var pid in ProcFs.ProcessIds())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fdDir = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/fd";
                try
                {
                    foreach (var fd in Directory.EnumerateFileSystemEntries(fdDir))
                    {
                        if (new FileInfo(fd).LinkTarget == full)
                        {
                            var name = ProcFs.ProcessName(pid) ?? pid.ToString(CultureInfo.InvariantCulture);
                            result.Add(new ProcessReference(pid, name, ProcFs.ExecutablePath(pid), _protection.IsCriticalProcess(name)));
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Other users' processes, or the process exited.
                }
            }

            return result;
        }, cancellationToken);
    }

    /// <summary>Linux has no "delete at next boot" for arbitrary files; open files can simply be unlinked.</summary>
    public bool ScheduleDeleteOnReboot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return false;
    }

    // ---------- strategies ----------

    private ItemResult Recycle(string path, bool isDirectory)
    {
        long size = 0;
        try
        {
            size = isDirectory ? FileSystemUtilities.GetDirectorySize(path) : new FileInfo(path).Length;
            _trash.Move(path);
            return new ItemResult(path, ItemOutcome.Succeeded, size);
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied, size, new LocalizedMessage("Messages.AccessDenied"));
        }
        catch (IOException ex)
        {
            LogRecycleFailed(path, ex);
            return new ItemResult(path, ItemOutcome.Failed, size, new LocalizedMessage("Files.RecycleFailed", ex.Message));
        }
    }

    private static ItemResult DeleteLink(string path)
    {
        try
        {
            File.Delete(path); // unlinks the link itself, never its target
            return new ItemResult(path, ItemOutcome.Succeeded);
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied);
        }
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    private static ItemResult MoveToFolder(string path, string destination, bool isDirectory)
    {
        try
        {
            Directory.CreateDirectory(destination);
            var target = FileSystemUtilities.GetUniquePath(destination, Path.GetFileName(path.TrimEnd('/')));
            var size = isDirectory ? FileSystemUtilities.GetDirectorySize(path) : new FileInfo(path).Length;
            if (isDirectory)
                Directory.Move(path, target);
            else
                File.Move(path, target);
            return new ItemResult(path, ItemOutcome.Succeeded, size, new LocalizedMessage("Files.MovedTo", target));
        }
        catch (UnauthorizedAccessException)
        {
            return new ItemResult(path, ItemOutcome.AccessDenied);
        }
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    private static ItemResult ShredDirectory(string path, ShredAlgorithm algorithm, CancellationToken cancellationToken)
    {
        long shredded = 0;
        var failures = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(path, "*", options).ToList())
        {
            var r = Shred(file, algorithm, cancellationToken);
            if (r.Outcome == ItemOutcome.Succeeded)
                shredded += r.BytesAffected;
            else
                failures++;
        }

        var cleanup = FileSystemUtilities.DeleteDirectory(path, cancellationToken);
        return failures == 0 && cleanup.Outcome == ItemOutcome.Succeeded
            ? new ItemResult(path, ItemOutcome.Succeeded, shredded)
            : cleanup with { BytesAffected = shredded };
    }

    /// <summary>
    /// Overwrites the file in place, then renames it to a random name, truncates and deletes it. Symbolic links and
    /// files with several hard links are refused: overwriting them would destroy another file's contents. On SSDs and
    /// copy-on-write file systems (btrfs) old blocks may survive physically; TRIM after deletion is the countermeasure.
    /// </summary>
    internal static ItemResult Shred(string path, ShredAlgorithm algorithm, CancellationToken cancellationToken)
    {
        long length = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || HardLinkCount(path) > 1)
                return new ItemResult(path, ItemOutcome.Skipped, 0, new LocalizedMessage("Files.ShredLinked"));
            length = info.Length;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(length, 1))];
                var verify = new byte[buffer.Length];
                foreach (var (pattern, check) in Passes(algorithm))
                {
                    stream.Position = 0;
                    var remaining = length;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var chunk = (int)Math.Min(buffer.Length, remaining);
                        var block = buffer.AsSpan(0, chunk);
                        if (pattern is { } value)
                            block.Fill(value);
                        else
                            RandomNumberGenerator.Fill(block);

                        var blockStart = stream.Position;
                        stream.Write(block);
                        if (check)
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
        catch (IOException ex)
        {
            return new ItemResult(path, ItemOutcome.Failed, length, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    private static IEnumerable<(byte? Pattern, bool Verify)> Passes(ShredAlgorithm algorithm) => algorithm switch
    {
        ShredAlgorithm.ZeroFill => [(0, false)],
        ShredAlgorithm.Random => [(null, false)],
        _ => [(0, false), (0xFF, false), (null, true)],
    };

    private static int HardLinkCount(string path)
    {
        var result = LinuxTool.TryReadAsync("stat", ["-c", "%h", path], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return int.TryParse(result?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var links) ? links : 1;
    }

    private static bool IsSymbolicLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsRealDirectory(string path) => Directory.Exists(path) && !IsSymbolicLink(path);

    private void TryTerminate(ProcessReference owner)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(owner.ProcessId);
            if (!process.CloseMainWindow())
                _ = Interop.LibC.Kill(owner.ProcessId, Interop.LibC.SigTerm);
            if (!process.WaitForExit(5000))
                process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            LogTerminateFailed(owner.Name, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "'{Path}' could not be moved to the trash.")]
    private partial void LogRecycleFailed(string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Process {Name} could not be ended.")]
    private partial void LogTerminateFailed(string name, Exception exception);
}
