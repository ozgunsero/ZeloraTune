// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// OS-specific destructive file operations: recycle bin, secure shredding, locked-file detection and
/// deferred deletion (Windows: <c>SHFileOperation</c>/<c>IFileOperation</c>, Restart Manager,
/// <c>MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)</c>).
/// </summary>
public interface IPlatformFileOperations
{
    /// <summary>
    /// Deletes all paths in the request. Never throws for per-item failures; each path gets an
    /// <see cref="ItemResult"/>. Throws only on cancellation or invalid arguments.
    /// </summary>
    Task<BatchResult> DeleteAsync(
        DeletionRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Lists processes currently holding a handle on <paramref name="path"/>.</summary>
    Task<IReadOnlyList<ProcessReference>> GetLockingProcessesAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Registers <paramref name="path"/> for deletion at the next boot.</summary>
    /// <returns><c>false</c> if the OS has no such mechanism or the request was refused.</returns>
    bool ScheduleDeleteOnReboot(string path);
}
