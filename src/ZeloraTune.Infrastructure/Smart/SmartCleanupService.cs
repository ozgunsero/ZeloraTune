// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Smart;

/// <summary>
/// Smart cleanup suggestions, computed entirely on this PC. Read-only: it never deletes, it only explains what could go.
/// </summary>
public sealed partial class SmartCleanupService(TimeProvider time, ILogger<SmartCleanupService> logger) : ISmartCleanupService
{
    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase) { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".iso", ".img" };
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".xz" };
    private static readonly HashSet<string> PartialExtensions = new(StringComparer.OrdinalIgnoreCase) { ".crdownload", ".part", ".partial", ".download", ".opdownload", ".!ut", ".tmp" };

    /// <summary>Build-output folder names and the project file that must sit next to them (so "bin" in random places is left alone).</summary>
    private static readonly (string Folder, string[] ProjectMarkers)[] BuildOutputs =
    [
        ("node_modules", ["package.json"]),
        ("bin", ["*.csproj", "*.fsproj", "*.vbproj"]),
        ("obj", ["*.csproj", "*.fsproj", "*.vbproj"]),
        ("target", ["pom.xml", "Cargo.toml", "build.sbt"]),
        (".gradle", ["build.gradle", "build.gradle.kts", "settings.gradle"]),
        ("build", ["build.gradle", "build.gradle.kts", "CMakeLists.txt"]),
        ("__pycache__", ["*.py"]),
        (".venv", ["pyproject.toml", "requirements.txt", "setup.py"]),
    ];

    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    [GeneratedRegex(@"^(?<base>.+?) \((?<n>\d{1,3})\)$", RegexOptions.CultureInvariant)]
    private static partial Regex CopySuffix();

    // ---------------- images ----------------

    public async Task<ImageReport> AnalyzeImagesAsync(
        IReadOnlyList<string> roots,
        SmartScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(options);
        progress?.Report(new OperationProgress("Smart.Stage.Collecting", 0));
        var files = await Task.Run(() => Enumerate(roots, exclusions, f => ImageAnalyzer.Extensions.Contains(Path.GetExtension(f.Name)), cancellationToken).ToList(), cancellationToken).ConfigureAwait(false);

        var analyzed = new ConcurrentBag<ImageInfo>();
        var done = 0;
        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) },
            (file, _) =>
            {
                try
                {
                    if (ImageAnalyzer.Analyze(file.FullName, options.MinimumImageSide) is { } info)
                        analyzed.Add(info);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    LogSkipped(file.FullName, ex);
                }

                var count = Interlocked.Increment(ref done);
                if (count % 16 == 0 || count == files.Count)
                    progress?.Report(new OperationProgress("Smart.Stage.Analyzing", count, files.Count, CurrentItem: file.Name));
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        var images = analyzed.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();

        // Similarity and blur are photo concepts: screenshots of one app share their layout (near-identical hashes)
        // and flat interfaces have little edge contrast, so screenshots are judged only as screenshots.
        bool IsScreenshot(ImageInfo i) => i.ScreenshotScore >= options.ScreenshotThreshold;
        var photos = images.Where(i => !IsScreenshot(i)).ToList();
        var groups = GroupSimilar(photos, options.SimilarityThreshold);
        var grouped = groups.SelectMany(g => g.Images).ToHashSet();

        var blurry = photos
            .Where(i => i.Sharpness < options.BlurThreshold)
            .Select(i => new FlaggedImage(i, ImageIssue.Blurry, Math.Clamp(1 - (i.Sharpness / options.BlurThreshold), 0.3, 1)))
            .OrderBy(f => f.Image.Sharpness)
            .ToList();
        var screenshots = images
            .Where(IsScreenshot)
            .Select(i => new FlaggedImage(i, ImageIssue.Screenshot, i.ScreenshotScore))
            .OrderByDescending(f => f.Image.LastWriteUtc < time.GetUtcNow().UtcDateTime.AddDays(-30)) // old ones first
            .ThenByDescending(f => f.Image.SizeBytes)
            .ToList();

        LogImages(images.Count, groups.Count, blurry.Count, screenshots.Count);
        return new ImageReport(groups, blurry, screenshots, images.Count);
    }

    /// <summary>
    /// Union of every pair within the hash distance and of similar shape (so a crop of a different aspect ratio is not
    /// merged). The best picture is the largest, then the sharpest.
    /// </summary>
    internal static List<SimilarImageGroup> GroupSimilar(List<ImageInfo> images, int threshold)
    {
        var parent = Enumerable.Range(0, images.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        for (var i = 0; i < images.Count; i++)
        {
            for (var j = i + 1; j < images.Count; j++)
            {
                if (ImageAnalyzer.Distance(images[i].Hash, images[j].Hash) <= threshold && SimilarShape(images[i], images[j]))
                    parent[Find(j)] = Find(i);
            }
        }

        return images
            .Select((image, index) => (image, root: Find(index)))
            .GroupBy(x => x.root)
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var members = g.Select(x => x.image).ToList();
                var best = members.OrderByDescending(m => m.Pixels).ThenByDescending(m => m.Sharpness).ThenByDescending(m => m.SizeBytes).First();
                return new SimilarImageGroup(members, best);
            })
            .OrderByDescending(g => g.ReclaimableBytes)
            .ToList();
    }

    private static bool SimilarShape(ImageInfo a, ImageInfo b)
    {
        var ratioA = (double)a.Width / a.Height;
        var ratioB = (double)b.Width / b.Height;
        return Math.Abs(ratioA - ratioB) / Math.Max(ratioA, ratioB) < 0.08;
    }

    // ---------------- forgotten files ----------------

    public Task<IReadOnlyList<ForgottenItem>> FindForgottenAsync(
        IReadOnlyList<string> roots,
        SmartScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<ForgottenItem>>(() =>
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(options);
        var now = time.GetUtcNow().UtcDateTime;
        var items = new List<ForgottenItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;

        foreach (var root in roots.Where(Directory.Exists))
        {
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                if (!seen.Add(directory.FullName) || exclusions.IsPathExcluded(directory.FullName))
                    continue;
                progress?.Report(new OperationProgress("Smart.Stage.Forgotten", ++scanned, CurrentItem: directory.Name));

                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = directory.EnumerateFileSystemInfos().ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.Attributes.HasFlag(FileAttributes.System))
                        continue;

                    if (entry is DirectoryInfo sub)
                    {
                        if (StaleBuildOutput(sub, options, now) is { } stale)
                            items.Add(stale); // reported as a whole; not descended into
                        else if (!sub.Attributes.HasFlag(FileAttributes.Hidden) || sub.Name.StartsWith('.'))
                            pending.Push(sub);
                        continue;
                    }

                    if (entry is FileInfo file && !exclusions.IsPathExcluded(file.FullName) && Classify(file, options, now) is { } reason)
                        items.Add(new ForgottenItem(file.FullName, false, file.Length, reason, LastUsed(file)));
                }
            }
        }

        LogForgotten(items.Count);
        return items.OrderByDescending(i => i.SizeBytes).ToList();
    }, cancellationToken);

    internal static ForgottenReason? Classify(FileInfo file, SmartScanOptions options, DateTime now)
    {
        var extension = file.Extension;
        var age = now - LastUsed(file);
        if (PartialExtensions.Contains(extension) && age > options.PartialDownloadAge)
            return ForgottenReason.PartialDownload;

        // "photo (1).jpg" next to an identical "photo.jpg"
        var match = CopySuffix().Match(Path.GetFileNameWithoutExtension(file.Name));
        if (match.Success)
        {
            var original = new FileInfo(Path.Combine(file.DirectoryName!, match.Groups["base"].Value + extension));
            if (original.Exists && original.Length == file.Length)
                return ForgottenReason.DuplicateDownload;
        }

        var inDownloads = file.FullName.Contains(Path.DirectorySeparatorChar + "Downloads" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                          file.FullName.Contains(Path.DirectorySeparatorChar + "İndirilenler" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                          options.DownloadFolders.Any(d => file.FullName.StartsWith(d.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (inDownloads && InstallerExtensions.Contains(extension) && age > options.InstallerAge)
            return ForgottenReason.OldInstaller;
        if (inDownloads && ArchiveExtensions.Contains(extension) && age > options.ArchiveAge)
            return ForgottenReason.OldArchive;
        if (file.Length >= options.LargeFileBytes && age > options.UnusedAge)
            return ForgottenReason.LargeUnused;
        return null;
    }

    /// <summary>A known build/dependency folder next to its project file, in a project untouched for months.</summary>
    internal static ForgottenItem? StaleBuildOutput(DirectoryInfo folder, SmartScanOptions options, DateTime now)
    {
        var rule = BuildOutputs.FirstOrDefault(r => r.Folder.Equals(folder.Name, StringComparison.OrdinalIgnoreCase));
        if (rule.Folder is null || folder.Parent is not { } project)
            return null;
        try
        {
            if (!rule.ProjectMarkers.Any(m => project.EnumerateFiles(m).Any()))
                return null;

            // The project's own sources (everything except the output folders) decide whether it is still in use.
            var lastSourceChange = project.EnumerateFiles("*", SearchOption.TopDirectoryOnly).Select(f => f.LastWriteTimeUtc)
                .Concat(project.EnumerateDirectories().Where(d => !BuildOutputs.Any(b => b.Folder.Equals(d.Name, StringComparison.OrdinalIgnoreCase)))
                    .Select(d => d.LastWriteTimeUtc))
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
            if (now - lastSourceChange < options.BuildOutputAge)
                return null;

            var size = FileSystemUtilities.GetDirectorySize(folder.FullName);
            return size < options.BuildOutputMinimumBytes ? null : new ForgottenItem(folder.FullName, true, size, ForgottenReason.StaleBuildOutput, lastSourceChange);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static DateTime LastUsed(FileInfo file) => file.LastWriteTimeUtc > file.LastAccessTimeUtc ? file.LastWriteTimeUtc : file.LastAccessTimeUtc;

    private static IEnumerable<FileInfo> Enumerate(IReadOnlyList<string> roots, IExclusionPolicy exclusions, Func<FileInfo, bool> filter, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Cloud-only files (OneDrive "files on demand") would be downloaded just to look at them: skip them.
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess,
        };
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (filter(file) && seen.Add(file.FullName) && !exclusions.IsPathExcluded(file.FullName))
                    yield return file;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped image {Path}.")]
    private partial void LogSkipped(string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Analyzed {Images} images: {Groups} similar groups, {Blurry} blurry, {Screenshots} screenshots.")]
    private partial void LogImages(int images, int groups, int blurry, int screenshots);

    [LoggerMessage(Level = LogLevel.Information, Message = "Found {Count} forgotten items.")]
    private partial void LogForgotten(int count);
}
