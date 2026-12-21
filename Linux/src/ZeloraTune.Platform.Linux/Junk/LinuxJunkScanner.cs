// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Files;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux.Junk;

/// <summary>
/// Scans the <see cref="LinuxJunkCatalog"/>: all categories in parallel, each result streamed as soon as it is
/// complete. Never follows links, never yields excluded/protected paths, warns when a browser is running, and leaves
/// the root-owned categories to the package manager, journalctl, snap and flatpak through the helper.
/// </summary>
public sealed partial class LinuxJunkScanner : IPlatformJunkScanner
{
    /// <summary>Journal entries younger than this are kept.</summary>
    internal const int JournalKeepDays = 14;

    private static readonly string[] TempPrune = [".X11-unix", ".ICE-unix", ".XIM-unix", ".font-unix", ".Test-unix", "systemd-private-*", "snap-private-tmp", "tmux-*", "ssh-*", ".com.google.Chrome.*", "pulse-*", ".zeloratune*"];

    private readonly LinuxJunkLocations _locations;
    private readonly PrivilegedHelper _helper;
    private readonly ILogger<LinuxJunkScanner> _logger;
    private readonly TimeProvider _time;
    private readonly FreedesktopTrash _trash;
    private IReadOnlyList<JunkDefinition> _definitions;

    public LinuxJunkScanner(LinuxJunkLocations locations, PrivilegedHelper helper, TimeProvider time, ILogger<LinuxJunkScanner> logger)
    {
        ArgumentNullException.ThrowIfNull(locations);
        _locations = locations;
        _helper = helper;
        _time = time;
        _logger = logger;
        _trash = new FreedesktopTrash(locations.Xdg);
        _definitions = LinuxJunkCatalog.Build(locations);
    }

    public IReadOnlyList<JunkCategory> GetCategories()
    {
        _definitions = LinuxJunkCatalog.Build(_locations);
        return _definitions.Select(d => d.Category).ToArray();
    }

    public Task<IReadOnlyList<BrowserProfile>> GetBrowserProfilesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<BrowserProfile>>(() => LinuxJunkCatalog.DetectBrowsers(_locations)
            .SelectMany(b => b.Profiles.Select(p => new BrowserProfile(b.Id, b.Name, p.Name, p.Config, IsRunning(b.Process))))
            .ToArray(), cancellationToken);

    public async IAsyncEnumerable<JunkCategoryResult> ScanAsync(
        JunkScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(exclusions);

        _definitions = LinuxJunkCatalog.Build(_locations);
        var selected = _definitions.Where(d => options.CategoryIds.Contains(d.Category.Id)).ToList();
        var channel = Channel.CreateUnbounded<JunkCategoryResult>();
        var done = 0;

        var producer = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(
                    selected,
                    new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
                    async (definition, ct) =>
                    {
                        var result = definition.Native == NativeCleanup.None
                            ? ScanCategory(definition, options, exclusions, ct)
                            : await ScanNativeAsync(definition, ct).ConfigureAwait(false);
                        await channel.Writer.WriteAsync(result, ct).ConfigureAwait(false);
                        progress?.Report(new OperationProgress("Progress.Stage.Scanning", Interlocked.Increment(ref done), selected.Count, CurrentItem: definition.Category.Id));
                    }).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, cancellationToken);

        await foreach (var result in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return result;
        await producer.ConfigureAwait(false);
    }

    private JunkCategoryResult ScanCategory(JunkDefinition definition, JunkScanOptions options, IExclusionPolicy exclusions, CancellationToken cancellationToken)
    {
        var items = new List<JunkItem>();
        var warnings = new List<LocalizedMessage>();
        var cutoff = _time.GetUtcNow().UtcDateTime - options.TempMinimumAge;
        if (definition.BrowserProcess is { } process && IsRunning(process))
            warnings.Add(new LocalizedMessage("Junk.BrowserRunning", definition.BrowserName ?? process));

        foreach (var source in definition.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (source.WholeDirectory)
                {
                    if (Directory.Exists(source.Root) && !exclusions.IsPathExcluded(source.Root) && !exclusions.ContainsExcludedPaths(source.Root))
                    {
                        var info = new DirectoryInfo(source.Root);
                        items.Add(new JunkItem(definition.Category.Id, source.Root, FileSystemUtilities.GetDirectorySize(source.Root, cancellationToken), info.LastWriteTimeUtc, true, Path.GetDirectoryName(source.Root)!));
                    }

                    continue;
                }

                if (!Directory.Exists(source.Root))
                    continue;

                foreach (var file in source.OwnedOnly ? OwnedRegularFiles(source.Root) : EnumerateFiles(source))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (definition.IsTemporary && (file.LastWriteTimeUtc > cutoff || file.Length < options.TempMinimumSizeBytes))
                        continue;
                    if (source.Filter is { } filter && !filter(file))
                        continue;
                    if (exclusions.IsPathExcluded(file.FullName))
                        continue;
                    items.Add(new JunkItem(definition.Category.Id, file.FullName, file.Length, file.LastWriteTimeUtc, false, source.Root));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                LogSourceFailed(source.Root, ex);
                if (warnings.All(w => w.Key != "Junk.PartiallyInaccessible"))
                    warnings.Add(new LocalizedMessage("Junk.PartiallyInaccessible"));
            }
        }

        return new JunkCategoryResult(definition.Category, items, warnings);
    }

    private static IEnumerable<FileInfo> EnumerateFiles(JunkSource source)
    {
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = source.Recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
            MatchCasing = MatchCasing.CaseSensitive,
        };
        return new DirectoryInfo(source.Root).EnumerateFiles(source.Pattern, enumeration);
    }

    /// <summary>
    /// The user's regular files in a shared folder, via <c>find -user</c>: sockets and pipes of running programs and
    /// the X11/ICE/systemd session folders are never listed.
    /// </summary>
    private static List<FileInfo> OwnedRegularFiles(string root)
    {
        var uid = LibC.UserId;
        if (uid is null)
            return [];
        List<string> args = [root, "-xdev", "-mindepth", "1", "("];
        for (var i = 0; i < TempPrune.Length; i++)
        {
            if (i > 0)
                args.Add("-o");
            args.AddRange(["-name", TempPrune[i]]);
        }

        args.AddRange([")", "-prune", "-o", "-type", "f", "-user", uid.Value.ToString(CultureInfo.InvariantCulture), "-print0"]);
        var output = LinuxTool.TryReadAsync("find", args, TimeSpan.FromMinutes(2)).GetAwaiter().GetResult();
        if (output is null)
        {
            // find exits non-zero when some sub-folder is unreadable; it still printed everything else.
            var result = LinuxTool.Exists("find") ? LinuxTool.RunAsync("find", args, TimeSpan.FromMinutes(2)).GetAwaiter().GetResult() : null;
            output = result?.Output;
        }

        return (output ?? string.Empty).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => new FileInfo(p)).Where(f => f.Exists).ToList();
    }

    // ---------- native categories ----------

    private async Task<JunkCategoryResult> ScanNativeAsync(JunkDefinition definition, CancellationToken cancellationToken)
    {
        var category = definition.Category;
        var warnings = new List<LocalizedMessage>();
        if (category.RequiresElevation && !_helper.IsAvailable)
            warnings.Add(new LocalizedMessage("Linux.HelperMissing"));
        var now = _time.GetUtcNow().UtcDateTime;
        var items = new List<JunkItem>();
        try
        {
            switch (definition.Native)
            {
                case NativeCleanup.Trash:
                    foreach (var trash in _trash.TrashFolders())
                    {
                        var files = Path.Combine(trash, "files");
                        var size = FileSystemUtilities.GetDirectorySize(files, cancellationToken);
                        if (size > 0 || Directory.EnumerateFileSystemEntries(files).Any())
                            items.Add(new JunkItem(category.Id, trash, size, now, true, trash));
                    }

                    break;

                case NativeCleanup.Journal:
                    if (await JournalUsageAsync(cancellationToken).ConfigureAwait(false) is { } usage && usage > 0)
                        items.Add(new JunkItem(category.Id, "/var/log/journal", usage, now, true, "/var/log"));
                    break;

                case NativeCleanup.PackageCache:
                    foreach (var (path, size) in PackageCaches.Measure(_locations.PackageManager))
                        items.Add(new JunkItem(category.Id, path, size, now, true, path));
                    break;

                case NativeCleanup.OrphanPackages:
                    foreach (var (name, size) in await PackageCaches.OrphansAsync(_locations.PackageManager, cancellationToken).ConfigureAwait(false))
                        items.Add(new JunkItem(category.Id, PackageCaches.OrphanPrefix + name, size, now, false, PackageCaches.OrphanPrefix));
                    break;

                case NativeCleanup.SnapRevisions:
                    foreach (var (name, revision, file, size) in await PackageCaches.DisabledSnapsAsync(cancellationToken).ConfigureAwait(false))
                        items.Add(new JunkItem(category.Id, file, size, now, false, $"{name}\t{revision}"));
                    break;

                case NativeCleanup.FlatpakUnused:
                    foreach (var (reference, size) in await PackageCaches.UnusedFlatpaksAsync(cancellationToken).ConfigureAwait(false))
                        items.Add(new JunkItem(category.Id, PackageCaches.FlatpakPrefix + reference, size, now, false, PackageCaches.FlatpakPrefix));
                    break;

                case NativeCleanup.CrashDumps:
                    foreach (var dir in new[] { "/var/lib/systemd/coredump", "/var/crash" })
                    {
                        if (!Directory.Exists(dir))
                            continue;
                        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                            items.Add(new JunkItem(category.Id, file.FullName, file.Length, file.LastWriteTimeUtc, false, dir));
                    }

                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            LogSourceFailed(category.Id, ex);
            warnings.Add(new LocalizedMessage("Junk.PartiallyInaccessible"));
        }

        return new JunkCategoryResult(category, items, warnings);
    }

    /// <summary>Linux needs no services stopped before cleaning: open files can be unlinked.</summary>
    public Task<IAsyncDisposable> PrepareCleanAsync(IReadOnlySet<string> categoryIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        return Task.FromResult<IAsyncDisposable>(NoScope.Instance);
    }

    public async Task<(IReadOnlyList<ItemResult> Handled, IReadOnlyList<JunkItem> Remaining)> CleanNativeAsync(
        IReadOnlyList<JunkItem> items,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var kinds = _definitions.Where(d => d.Native != NativeCleanup.None).ToDictionary(d => d.Category.Id, d => d.Native, StringComparer.Ordinal);
        var native = items.Where(i => kinds.ContainsKey(i.CategoryId)).ToList();
        if (native.Count == 0)
            return ([], items);

        var handled = new List<ItemResult>();
        foreach (var group in native.GroupBy(i => kinds[i.CategoryId]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var list = group.ToList();
            progress?.Report(new OperationProgress("Linux.Cleaning." + group.Key, 0, CurrentItem: list[0].Path));
            handled.AddRange(group.Key switch
            {
                NativeCleanup.Trash => list.Select(EmptyTrash),
                NativeCleanup.Journal => await HelperForAllAsync(list, "journal-vacuum", [JournalKeepDays.ToString(CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false),
                NativeCleanup.PackageCache => await CleanPackageCacheAsync(list, cancellationToken).ConfigureAwait(false),
                NativeCleanup.OrphanPackages => await HelperForAllAsync(list, "pkg-remove", list.Select(i => i.Path[PackageCaches.OrphanPrefix.Length..]).ToArray(), cancellationToken).ConfigureAwait(false),
                NativeCleanup.SnapRevisions => await CleanSnapsAsync(list, cancellationToken).ConfigureAwait(false),
                NativeCleanup.FlatpakUnused => await CleanFlatpaksAsync(list, cancellationToken).ConfigureAwait(false),
                NativeCleanup.CrashDumps => await HelperForAllAsync(list, "crash-clean", [], cancellationToken, verifyGone: true).ConfigureAwait(false),
                _ => list.Select(i => new ItemResult(i.Path, ItemOutcome.Skipped)),
            });
        }

        return (handled, items.Where(i => !kinds.ContainsKey(i.CategoryId)).ToList());
    }

    private ItemResult EmptyTrash(JunkItem item)
    {
        long freed = 0;
        var failed = 0;
        foreach (var sub in new[] { "files", "info", "expunged" })
        {
            var folder = Path.Combine(item.Path, sub);
            if (!Directory.Exists(folder))
                continue;
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                var result = entry is DirectoryInfo && entry.LinkTarget is null
                    ? FileSystemUtilities.DeleteDirectory(entry.FullName)
                    : FileSystemUtilities.DeleteFile(entry.FullName);
                if (result.Outcome == ItemOutcome.Succeeded)
                    freed += result.BytesAffected;
                else if (result.Outcome != ItemOutcome.NotFound)
                    failed++;
            }
        }

        // The size cache file of the spec; recomputed by file managers.
        try
        {
            File.Delete(Path.Combine(item.Path, "directorysizes"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return failed == 0
            ? new ItemResult(item.Path, ItemOutcome.Succeeded, Math.Max(freed, item.SizeBytes))
            : new ItemResult(item.Path, ItemOutcome.Failed, freed, new LocalizedMessage("Junk.RecycleBinFailed"));
    }

    /// <summary>One helper call covers every item of the category; success frees what the scan measured.</summary>
    private async Task<IEnumerable<ItemResult>> HelperForAllAsync(List<JunkItem> items, string verb, IReadOnlyList<string> arguments, CancellationToken cancellationToken, bool verifyGone = false)
    {
        var result = await _helper.RunAsync(verb, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            return items.Select(i => Failure(i, result));
        return items.Select(i => verifyGone && File.Exists(i.Path)
            ? new ItemResult(i.Path, ItemOutcome.Failed, 0, new LocalizedMessage("Linux.HelperFailed", result.ExitCode))
            : new ItemResult(i.Path, ItemOutcome.Succeeded, i.SizeBytes));
    }

    private async Task<IEnumerable<ItemResult>> CleanPackageCacheAsync(List<JunkItem> items, CancellationToken cancellationToken)
    {
        var result = await _helper.RunAsync("pkg-cache-clean", [], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            return items.Select(i => Failure(i, result));
        // pacman's paccache keeps the newest versions on purpose: report what was actually freed.
        var after = PackageCaches.Measure(_locations.PackageManager).ToDictionary(c => c.Path, c => c.Size, StringComparer.Ordinal);
        return items.Select(i => new ItemResult(i.Path, ItemOutcome.Succeeded, Math.Max(0, i.SizeBytes - after.GetValueOrDefault(i.Path))));
    }

    private async Task<IEnumerable<ItemResult>> CleanSnapsAsync(List<JunkItem> items, CancellationToken cancellationToken)
    {
        var results = new List<ItemResult>();
        foreach (var item in items)
        {
            var parts = item.Root.Split('\t');
            var result = parts.Length == 2
                ? await _helper.RunAsync("snap-remove-revision", [parts[0], parts[1]], cancellationToken: cancellationToken).ConfigureAwait(false)
                : HelperResult.Unavailable;
            results.Add(result.Succeeded ? new ItemResult(item.Path, ItemOutcome.Succeeded, item.SizeBytes) : Failure(item, result));
            if (result.Denied)
                break; // the user cancelled the password prompt: do not ask again for every revision
        }

        return results.Concat(items.Skip(results.Count).Select(i => new ItemResult(i.Path, ItemOutcome.Skipped)));
    }

    /// <summary>The user's own installation needs no root; the system installation goes through the helper.</summary>
    private async Task<IEnumerable<ItemResult>> CleanFlatpaksAsync(List<JunkItem> items, CancellationToken cancellationToken)
    {
        var results = new List<ItemResult>();
        var user = items.Where(i => i.Path.EndsWith("@user", StringComparison.Ordinal)).ToList();
        var system = items.Except(user).ToList();
        if (user.Count > 0)
        {
            ToolResult? run = null;
            try
            {
                run = await LinuxTool.RunAsync("flatpak", ["uninstall", "--user", "--unused", "--noninteractive", "-y"], TimeSpan.FromMinutes(10), cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or FileNotFoundException)
            {
                LogSourceFailed("flatpak", ex);
            }

            results.AddRange(user.Select(i => run?.Succeeded == true
                ? new ItemResult(i.Path, ItemOutcome.Succeeded, i.SizeBytes)
                : new ItemResult(i.Path, ItemOutcome.Failed, 0, new LocalizedMessage("Linux.HelperFailed", run?.ExitCode ?? -1))));
        }

        if (system.Count > 0)
            results.AddRange(await HelperForAllAsync(system, "flatpak-unused", [], cancellationToken).ConfigureAwait(false));
        return results;
    }

    private async Task<long?> JournalUsageAsync(CancellationToken cancellationToken)
    {
        // Root reads the whole journal; users see their own (and everything when in the adm/systemd-journal group).
        var read = await _helper.ReadAsync("journal-usage", [], cancellationToken).ConfigureAwait(false);
        var text = read.Succeeded ? read.Output : await LinuxTool.TryReadAsync("journalctl", ["--disk-usage"], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return text is null ? null : PackageCaches.ParseJournalUsage(text);
    }

    private static ItemResult Failure(JunkItem item, HelperResult result) =>
        result == HelperResult.Unavailable
            ? new ItemResult(item.Path, ItemOutcome.AccessDenied, 0, new LocalizedMessage("Linux.HelperMissing"))
            : result.Denied
                ? new ItemResult(item.Path, ItemOutcome.AccessDenied, 0, result.DeniedMessage)
                : new ItemResult(item.Path, ItemOutcome.Failed, 0, new LocalizedMessage("Linux.HelperFailed", result.ExitCode));

    internal static bool IsRunning(string processName) =>
        ProcFs.ProcessIds().Any(pid => string.Equals(ProcFs.ProcessName(pid), processName, StringComparison.Ordinal));

    private sealed class NoScope : IAsyncDisposable
    {
        public static NoScope Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Junk source '{Root}' could not be fully read.")]
    private partial void LogSourceFailed(string root, Exception exception);
}
