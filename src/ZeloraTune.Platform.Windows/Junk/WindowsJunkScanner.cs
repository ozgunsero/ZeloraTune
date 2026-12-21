// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.ServiceProcess;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Junk;

/// <summary>
/// Scans the <see cref="JunkCatalog"/>: all categories in parallel, each result streamed as soon as it is complete.
/// Never follows links, never yields excluded/protected paths, and warns when a browser is running (its files are
/// locked and would be skipped).
/// </summary>
public sealed partial class WindowsJunkScanner : IPlatformJunkScanner
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(30);

    private readonly JunkLocations _locations;
    private readonly IPlatformInfo _platform;
    private readonly ILogger<WindowsJunkScanner> _logger;
    private readonly TimeProvider _time;
    private IReadOnlyList<JunkDefinition> _definitions;

    public WindowsJunkScanner(JunkLocations locations, IPlatformInfo platform, TimeProvider time, ILogger<WindowsJunkScanner> logger)
    {
        ArgumentNullException.ThrowIfNull(locations);
        _locations = locations;
        _platform = platform;
        _time = time;
        _logger = logger;
        _definitions = JunkCatalog.Build(locations);
    }

    /// <summary>
    /// Always current: browsers and profiles installed while the app runs show up at once (the catalog build is only a
    /// handful of directory checks).
    /// </summary>
    public IReadOnlyList<JunkCategory> GetCategories()
    {
        _definitions = JunkCatalog.Build(_locations);
        return _definitions.Select(d => d.Category).ToArray();
    }

    public Task<IReadOnlyList<BrowserProfile>> GetBrowserProfilesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<BrowserProfile>>(() => JunkCatalog.DetectBrowsers(_locations)
            .SelectMany(b => b.Profiles.Select(p => new BrowserProfile(b.Id, b.Name, p.Name, p.Roaming, IsRunning(b.Process))))
            .ToArray(), cancellationToken);

    public async IAsyncEnumerable<JunkCategoryResult> ScanAsync(
        JunkScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(exclusions);

        // Re-read the catalog: browsers/profiles may have been installed since the last scan.
        _definitions = JunkCatalog.Build(_locations);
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
                        var result = ScanCategory(definition, options, exclusions, ct);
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

        if (definition.Category.RequiresElevation && !_platform.IsElevated)
            warnings.Add(new LocalizedMessage("Junk.NeedsAdmin"));
        if (definition.BrowserProcess is { } process && IsRunning(process))
            warnings.Add(new LocalizedMessage("Junk.BrowserRunning", definition.BrowserName ?? process));

        if (definition.Native == NativeCleanup.RecycleBin && _locations.RecycleBin is { } bin)
        {
            // One entry per drive; the shell empties them, the files themselves are never enumerated.
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var drive in bin.Query())
                items.Add(new JunkItem(definition.Category.Id, Path.Combine(drive.Root, "$Recycle.Bin"), drive.SizeBytes, now, true, drive.Root));
            return new JunkCategoryResult(definition.Category, items, warnings);
        }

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

                var enumeration = new EnumerationOptions
                {
                    RecurseSubdirectories = source.Recursive,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    ReturnSpecialDirectories = false,
                };

                foreach (var file in new DirectoryInfo(source.Root).EnumerateFiles(source.Pattern, enumeration))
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

    public async Task<IAsyncDisposable> PrepareCleanAsync(IReadOnlySet<string> categoryIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        var services = _definitions
            .Where(d => categoryIds.Contains(d.Category.Id))
            .SelectMany(d => d.ServicesToStop ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var stopped = new List<string>();
        foreach (var name in services)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await Task.Run(() => TryStopService(name), cancellationToken).ConfigureAwait(false))
                stopped.Add(name);
        }

        return new ServiceRestorer(stopped, this);
    }

    public async Task<(IReadOnlyList<ItemResult> Handled, IReadOnlyList<JunkItem> Remaining)> CleanNativeAsync(
        IReadOnlyList<JunkItem> items,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var kinds = _definitions.Where(d => d.Native != NativeCleanup.None).ToDictionary(d => d.Category.Id, d => d.Native);
        var native = items.Where(i => kinds.ContainsKey(i.CategoryId)).ToList();
        if (native.Count == 0)
            return ([], items);

        var handled = new List<ItemResult>();
        foreach (var item in native.Where(i => kinds[i.CategoryId] == NativeCleanup.DiskCleanup))
        {
            progress?.Report(new OperationProgress("Junk.RunningDiskCleanup", 0, CurrentItem: item.Path));
            // Disk Cleanup's documented unattended mode removes previous Windows installations and upgrade leftovers.
            var result = await SystemTool.RunAsync("cleanmgr.exe", ["/autoclean"], TimeSpan.FromHours(1), cancellationToken: cancellationToken).ConfigureAwait(false);
            handled.Add(!Directory.Exists(item.Path)
                ? new ItemResult(item.Path, ItemOutcome.Succeeded, item.SizeBytes)
                : new ItemResult(item.Path, ItemOutcome.Failed, 0, new LocalizedMessage("Junk.DiskCleanupFailed", result.ExitCode)));
        }

        var bins = native.Where(i => kinds[i.CategoryId] == NativeCleanup.RecycleBin).ToList();
        if (bins.Count > 0 && _locations.RecycleBin is { } bin)
        {
            progress?.Report(new OperationProgress("Junk.EmptyingRecycleBin", 0));
            await Task.Run(bin.Empty, cancellationToken).ConfigureAwait(false);
            var left = bin.Query().ToDictionary(d => d.Root, StringComparer.OrdinalIgnoreCase);
            foreach (var item in bins)
            {
                handled.Add(left.ContainsKey(item.Root)
                    ? new ItemResult(item.Path, ItemOutcome.Failed, 0, new LocalizedMessage("Junk.RecycleBinFailed"))
                    : new ItemResult(item.Path, ItemOutcome.Succeeded, item.SizeBytes));
            }
        }

        return (handled, items.Where(i => !kinds.ContainsKey(i.CategoryId)).ToList());
    }

    private static bool IsRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        foreach (var p in processes)
            p.Dispose();
        return processes.Length > 0;
    }

    private bool TryStopService(string name)
    {
        try
        {
            using var service = new ServiceController(name);
            if (service.Status != ServiceControllerStatus.Running || !service.CanStop)
                return false;
            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
            LogServiceStopped(name);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
        {
            LogServiceStopFailed(name, ex);
            return false;
        }
    }

    private void StartService(string name)
    {
        try
        {
            using var service = new ServiceController(name);
            if (service.Status is ServiceControllerStatus.Stopped)
                service.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            LogServiceStartFailed(name, ex);
        }
    }

    private sealed class ServiceRestorer(List<string> stopped, WindowsJunkScanner owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            foreach (var name in stopped)
                owner.StartService(name);
            return ValueTask.CompletedTask;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Junk source '{Root}' could not be fully read.")]
    private partial void LogSourceFailed(string root, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Service {Name} stopped for cleaning.")]
    private partial void LogServiceStopped(string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Service {Name} could not be stopped; its files may be skipped.")]
    private partial void LogServiceStopFailed(string name, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Service {Name} could not be restarted after cleaning.")]
    private partial void LogServiceStartFailed(string name, Exception exception);
}
