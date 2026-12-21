// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Diagnostics;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Storage;

/// <summary>
/// Parallel, single-pass directory analysis. Keeps one node per directory plus nodes only for large files; everything
/// smaller is folded into a per-directory "file group" node, which keeps memory flat on million-file drives while the
/// treemap still adds up exactly. Top levels are scanned in parallel; deep levels sequentially (enough parallelism,
/// no oversubscription on spinning disks).
/// </summary>
public sealed class StorageAnalyzer : IStorageAnalyzer
{
    private const int ParallelDepth = 3;
    private const int MaxLinkDepth = 64;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(120);

    public Task<StorageScanResult> ScanAsync(StorageScanOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Directory.Exists(options.RootPath))
            throw new DirectoryNotFoundException($"'{options.RootPath}' does not exist.");

        return Task.Run(() => Scan(options, progress, cancellationToken), cancellationToken);
    }

    private static StorageScanResult Scan(StorageScanOptions options, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var rootPath = Path.GetFullPath(options.RootPath);
        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(rootPath));
        var root = new StorageNode(rootName.Length == 0 ? rootPath : rootName, rootPath, isDirectory: true, parent: null);
        var context = new ScanContext(options, progress, cancellationToken);

        ScanDirectory(root, 0, context);
        context.Report(force: true, root.FullPath);

        return new StorageScanResult(
            root,
            context.LargeFiles.OrderByDescending(f => f.SizeBytes).ToArray(),
            context.Hotspots.OrderByDescending(h => h.FileCount).ToArray(),
            context.Inaccessible,
            stopwatch.Elapsed);
    }

    private static void ScanDirectory(StorageNode node, int depth, ScanContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        var subdirectories = new List<StorageNode>();
        long fileBytes = 0, fileCount = 0, largeBytes = 0, microCount = 0, microBytes = 0;
        var lastWrite = DateTimeOffset.MinValue;

        try
        {
            foreach (var entry in new DirectoryInfo(node.FullPath).EnumerateFileSystemInfos("*", context.Enumeration))
            {
                if (entry is DirectoryInfo directory)
                {
                    if (depth >= MaxLinkDepth && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    var child = new StorageNode(directory.Name, directory.FullName, isDirectory: true, node);
                    subdirectories.Add(child);
                    node.Children.Add(child);
                    continue;
                }

                var file = (FileInfo)entry;
                long length;
                try
                {
                    length = file.Length;
                    var written = file.LastWriteTimeUtc;
                    if (written > lastWrite)
                        lastWrite = written;
                }
                catch (IOException)
                {
                    continue;
                }

                fileBytes += length;
                fileCount++;
                if (length <= context.Options.MicroFileMaxBytes)
                {
                    microCount++;
                    microBytes += length;
                }

                if (length >= context.Options.LargeFileThresholdBytes)
                {
                    largeBytes += length;
                    var large = new StorageNode(file.Name, file.FullName, isDirectory: false, node)
                    {
                        SizeBytes = length,
                        FileCount = 1,
                        LastWriteUtc = file.LastWriteTimeUtc,
                    };
                    node.Children.Add(large);
                    context.LargeFiles.Add(large);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            node.IsInaccessible = true;
            Interlocked.Increment(ref context.InaccessibleCount);
        }

        context.AddFiles(fileCount, fileBytes, node.FullPath);

        if (depth < ParallelDepth && subdirectories.Count > 1)
        {
            Parallel.ForEach(
                subdirectories,
                new ParallelOptions { CancellationToken = context.CancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount },
                child => ScanDirectory(child, depth + 1, context));
        }
        else
        {
            foreach (var child in subdirectories)
                ScanDirectory(child, depth + 1, context);
        }

        var smallBytes = fileBytes - largeBytes;
        var smallCount = fileCount - (node.Children.Count - subdirectories.Count);
        if (smallCount > 0)
        {
            node.Children.Add(new StorageNode("*", node.FullPath, isDirectory: false, node)
            {
                IsFileGroup = true,
                SizeBytes = smallBytes,
                FileCount = smallCount,
                LastWriteUtc = lastWrite == DateTimeOffset.MinValue ? default : lastWrite,
            });
        }

        long totalBytes = fileBytes, totalFiles = fileCount;
        foreach (var child in subdirectories)
        {
            totalBytes += child.SizeBytes;
            totalFiles += child.FileCount;
            if (child.LastWriteUtc > lastWrite)
                lastWrite = child.LastWriteUtc;
        }

        node.SizeBytes = totalBytes;
        node.FileCount = totalFiles;
        node.LastWriteUtc = lastWrite == DateTimeOffset.MinValue ? default : lastWrite;

        var sorted = node.Children.OrderByDescending(c => c.SizeBytes).ToList();
        node.Children.Clear();
        foreach (var child in sorted)
            node.Children.Add(child);

        if (microCount >= context.Options.MicroFileHotspotMinCount)
            context.Hotspots.Add(new MicroFileHotspot(node.FullPath, microCount, microBytes));
    }

    private sealed class ScanContext(StorageScanOptions options, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
        private long _files;
        private long _bytes;

        public long InaccessibleCount;

        public StorageScanOptions Options { get; } = options;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public EnumerationOptions Enumeration { get; } = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = (options.IncludeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System)
                               | (options.FollowReparsePoints ? 0 : FileAttributes.ReparsePoint),
        };

        public ConcurrentBag<StorageNode> LargeFiles { get; } = [];

        public ConcurrentBag<MicroFileHotspot> Hotspots { get; } = [];

        public long Inaccessible => Interlocked.Read(ref InaccessibleCount);

        public void AddFiles(long count, long bytes, string current)
        {
            Interlocked.Add(ref _files, count);
            Interlocked.Add(ref _bytes, bytes);
            Report(force: false, current);
        }

        public void Report(bool force, string current)
        {
            if (progress is null)
                return;
            lock (_sinceReport)
            {
                if (!force && _sinceReport.Elapsed < ProgressInterval)
                    return;
                _sinceReport.Restart();
            }

            progress.Report(new OperationProgress("Progress.Stage.Enumerating", Interlocked.Read(ref _files), null, Interlocked.Read(ref _bytes), current));
        }
    }
}
