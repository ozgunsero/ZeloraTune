// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.Infrastructure.Safety;

/// <summary>
/// Portable backup/delete/restore for files and directories. Files are copied verbatim; directories are stored as a
/// zip archive. Restore never overwrites something that exists again at the original location.
/// </summary>
public sealed class FileArtifactHandler : IPlatformArtifactHandler
{
    private const string FilePayload = "file.bin";
    private const string DirectoryPayload = "directory.zip";

    public bool CanHandle(ArtifactKind kind) => kind is ArtifactKind.File or ArtifactKind.Directory;

    public Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        Directory.CreateDirectory(destinationDirectory);

        return Task.Run(() =>
        {
            if (artifact.Kind == ArtifactKind.File)
            {
                var source = new FileInfo(artifact.Location);
                if (!source.Exists)
                    throw new FileNotFoundException("File to back up was not found.", artifact.Location);
                source.CopyTo(Path.Combine(destinationDirectory, FilePayload), overwrite: false);
                return new ArtifactBackup(artifact, FilePayload, source.Length);
            }

            if (!Directory.Exists(artifact.Location))
                throw new DirectoryNotFoundException($"Directory to back up was not found: {artifact.Location}");

            var size = FileSystemUtilities.GetDirectorySize(artifact.Location, cancellationToken);
            ZipFile.CreateFromDirectory(artifact.Location, Path.Combine(destinationDirectory, DirectoryPayload), CompressionLevel.Fastest, includeBaseDirectory: false);
            return new ArtifactBackup(artifact, DirectoryPayload, size);
        }, cancellationToken);
    }

    public Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return Task.Run(() => artifact.Kind == ArtifactKind.File
            ? FileSystemUtilities.DeleteFile(artifact.Location)
            : FileSystemUtilities.DeleteDirectory(artifact.Location, cancellationToken), cancellationToken);
    }

    public Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var payload = Path.Combine(sourceDirectory, backup.PayloadFile);
        var target = backup.Artifact.Location;

        return Task.Run(() =>
        {
            try
            {
                if (backup.Artifact.Kind == ArtifactKind.File)
                {
                    if (File.Exists(target))
                        return new ItemResult(target, ItemOutcome.Skipped, 0, new LocalizedMessage("Safety.AlreadyExists"));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(payload, target);
                    return new ItemResult(target, ItemOutcome.Succeeded, backup.SizeBytes);
                }

                var skipped = ExtractWithoutOverwriting(payload, target, cancellationToken);
                return skipped == 0
                    ? new ItemResult(target, ItemOutcome.Succeeded, backup.SizeBytes)
                    : new ItemResult(target, ItemOutcome.Succeeded, backup.SizeBytes, new LocalizedMessage("Safety.PartiallyRestored", skipped));
            }
            catch (UnauthorizedAccessException)
            {
                return new ItemResult(target, ItemOutcome.AccessDenied);
            }
            catch (IOException ex)
            {
                return new ItemResult(target, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message));
            }
        }, cancellationToken);
    }

    /// <returns>Number of entries skipped because a file already exists at the destination.</returns>
    private static int ExtractWithoutOverwriting(string zipPath, string targetDirectory, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(targetDirectory);
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        var skipped = 0;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));

            // Zip-slip guard: never write outside the original directory.
            if (!destination.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                continue;

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            if (File.Exists(destination))
            {
                skipped++;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination);
        }

        return skipped;
    }
}
