// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Duplicates;

/// <summary>
/// Three-stage duplicate detection that never hashes whole drives blindly:
/// <list type="number">
/// <item>Group by exact size (zero-byte files ignored) — most files are eliminated without being opened.</item>
/// <item>xxHash64 of the first and last block (plus the length) for size-collisions only.</item>
/// <item>Full-content hash (SHA-256 / BLAKE3 / xxHash128) only for files that still collide.</item>
/// </list>
/// Size groups are processed largest-first, and each confirmed group is streamed immediately.
/// Hard links (the same file reachable by two paths) are filtered out, so "deleting" one never frees nothing.
/// </summary>
public sealed class DuplicateFinder(IFileHasher hasher) : IDuplicateFinder
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    public async IAsyncEnumerable<DuplicateGroup> FindAsync(
        DuplicateScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(exclusions);
        var parallelism = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Math.Clamp(Environment.ProcessorCount, 2, 8);

        // Stage 1: enumerate and bucket by size.
        var bySize = await Task.Run(() => Enumerate(options, exclusions, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        var candidates = bySize.Where(g => g.Value.Count > 1).OrderByDescending(g => g.Key).ToList();
        var candidateFiles = candidates.Sum(c => c.Value.Count);

        var channel = Channel.CreateUnbounded<DuplicateGroup>();
        var producer = Task.Run(async () =>
        {
            try
            {
                var partialDone = 0L;
                var fullDone = 0L;
                var throttle = new Throttle(ProgressInterval);

                await Parallel.ForEachAsync(
                    candidates,
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                    async (sizeGroup, ct) =>
                    {
                        // Stage 2: partial fingerprint.
                        var byPartial = new Dictionary<ulong, List<DuplicateFile>>();
                        foreach (var file in sizeGroup.Value)
                        {
                            var partial = await TryAsync(() => hasher.ComputePartialHashAsync(file.Path, BlockSize(options), ct)).ConfigureAwait(false);
                            var done = Interlocked.Increment(ref partialDone);
                            if (throttle.ShouldReport())
                                progress?.Report(new OperationProgress("Progress.Stage.PartialHashing", done, candidateFiles, CurrentItem: file.Path));
                            if (partial is { } key)
                                (byPartial.TryGetValue(key, out var list) ? list : byPartial[key] = []).Add(file);
                        }

                        // Stage 3: full hash for remaining collisions.
                        foreach (var partialGroup in byPartial.Values.Where(g => g.Count > 1))
                        {
                            var byFull = new Dictionary<string, List<DuplicateFile>>(StringComparer.Ordinal);
                            foreach (var file in partialGroup)
                            {
                                var full = await TryAsync(() => hasher.ComputeFullHashAsync(file.Path, options.FullHashAlgorithm, ct)).ConfigureAwait(false);
                                var done = Interlocked.Increment(ref fullDone);
                                if (throttle.ShouldReport())
                                    progress?.Report(new OperationProgress("Progress.Stage.FullHashing", done, null, sizeGroup.Key * done, file.Path));
                                if (full is not null)
                                    (byFull.TryGetValue(full, out var list) ? list : byFull[full] = []).Add(file);
                            }

                            foreach (var (hash, files) in byFull)
                            {
                                var distinct = RemoveHardLinks(files);
                                if (distinct.Count > 1)
                                    await channel.Writer.WriteAsync(new DuplicateGroup(hash, sizeGroup.Key, FileKinds.Classify(distinct[0].Path), distinct), ct).ConfigureAwait(false);
                            }
                        }
                    }).ConfigureAwait(false);

                progress?.Report(new OperationProgress("Progress.Stage.Completed", candidateFiles, candidateFiles));
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, cancellationToken);

        await foreach (var group in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return group;
        await producer.ConfigureAwait(false);
    }

    public IReadOnlyList<DuplicateFile> SelectForRemoval(DuplicateGroup group, SmartSelectRule rule, string? preferredFolder = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Files.Count < 2)
            return [];

        DuplicateFile keep = rule switch
        {
            SmartSelectRule.KeepOldest => group.Files.MinBy(f => f.LastWriteUtc)!,
            SmartSelectRule.KeepShortestPath => group.Files.MinBy(f => f.Path.Length)!,
            SmartSelectRule.KeepLongestPath => group.Files.MaxBy(f => f.Path.Length)!,
            SmartSelectRule.KeepFirstInPreferredFolder when preferredFolder is not null
                && group.Files.FirstOrDefault(f => IsInside(f.Path, preferredFolder)) is { } preferred => preferred,
            _ => group.Files.MaxBy(f => f.LastWriteUtc)!,
        };

        return group.Files.Where(f => !ReferenceEquals(f, keep)).ToArray();
    }

    private static Dictionary<long, List<DuplicateFile>> Enumerate(DuplicateScanOptions options, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var bySize = new ConcurrentDictionary<long, List<DuplicateFile>>();
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = (options.IncludeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System)
                               | (options.FollowReparsePoints ? 0 : FileAttributes.ReparsePoint),
        };
        var minimum = Math.Max(1, options.MinimumFileSizeBytes);
        var count = 0L;
        var throttle = new Throttle(ProgressInterval);

        // Overlapping roots (C:\Photos and C:\Photos\2024) must not count a file twice.
        var roots = options.Roots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Parallel.ForEach(roots, new ParallelOptions { CancellationToken = cancellationToken }, root =>
        {
            if (!Directory.Exists(root) || exclusions.IsPathExcluded(root))
                return;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", enumeration))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long length;
                try
                {
                    length = file.Length;
                }
                catch (IOException)
                {
                    continue;
                }

                if (length < minimum || (options.MaximumFileSizeBytes is { } max && length > max))
                    continue;
                if (options.IgnoredExtensions.Contains(file.Extension.ToLowerInvariant()) || exclusions.IsPathExcluded(file.FullName))
                    continue;
                if (!seen.TryAdd(file.FullName, 0))
                    continue;

                var entry = new DuplicateFile(file.FullName, length, file.CreationTimeUtc, file.LastWriteTimeUtc);
                var list = bySize.GetOrAdd(length, _ => []);
                lock (list)
                    list.Add(entry);

                var n = Interlocked.Increment(ref count);
                if (throttle.ShouldReport())
                    progress?.Report(new OperationProgress("Progress.Stage.GroupingBySize", n, null, CurrentItem: file.FullName));
            }
        });

        return new Dictionary<long, List<DuplicateFile>>(bySize);
    }

    private static int BlockSize(DuplicateScanOptions options) => Math.Clamp(options.PartialBlockSize, 512, 1 << 20);

    /// <summary>Unreadable files (locked, deleted meanwhile, access denied) drop out of the comparison.</summary>
    private static async Task<T?> TryAsync<T>(Func<ValueTask<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static List<DuplicateFile> RemoveHardLinks(List<DuplicateFile> files)
    {
        var result = new List<DuplicateFile>(files.Count);
        var identities = new HashSet<(ulong, ulong)>();
        foreach (var file in files)
        {
            if (FileIdentity.TryGet(file.Path) is { } id && !identities.Add(id))
                continue;
            result.Add(file);
        }

        return result;
    }

    private static bool IsInside(string path, string folder)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return path.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Throttle(TimeSpan interval)
    {
        private long _last;

        public bool ShouldReport()
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _last);
            return now - last >= interval.TotalMilliseconds && Interlocked.CompareExchange(ref _last, now, last) == last;
        }
    }
}
