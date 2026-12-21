// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Monitoring;

namespace ZeloraTune.Platform.Linux.Storage;

/// <summary>
/// Volumes from the mount table, media type from <c>/sys/block/*/queue/rotational</c> (through partitions, LUKS and
/// LVM), TRIM with <c>fstrim</c> and — for hard disks only — defragmentation with the file system's own tool
/// (<c>e4defrag</c> for ext4, <c>btrfs filesystem defragment</c>, <c>xfs_fsr</c>). Both run as root through the helper.
/// </summary>
public sealed partial class LinuxDiskService(PrivilegedHelper helper, ILogger<LinuxDiskService> logger) : IPlatformDiskService
{
    /// <summary>File systems the Storage page can optimize on Linux.</summary>
    public static readonly IReadOnlySet<string> OptimizableFileSystems = new HashSet<string>(StringComparer.Ordinal) { "ext4", "btrfs", "xfs", "f2fs" };

    public Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<VolumeInfo>>(() =>
        {
            var labels = Labels();
            var result = new List<VolumeInfo>();
            foreach (var mount in LinuxSystemMonitor.Volumes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var drive = new DriveInfo(mount.MountPoint);
                    var disks = BlockDevices.Resolve(mount.Device);
                    var media = disks.Count == 0 ? DriveMediaType.Unknown
                        : disks.All(d => d.Media == DriveMediaType.Nvme) ? DriveMediaType.Nvme
                        : disks.Any(d => d.Media == DriveMediaType.Hdd) ? DriveMediaType.Hdd
                        : disks[0].Media;
                    var label = labels.GetValueOrDefault(Monitoring.LinuxSystemMonitor.DiskActivitySampler.KernelName(mount.Device) ?? string.Empty)
                                ?? (mount.MountPoint == "/" ? string.Empty : Path.GetFileName(mount.MountPoint));
                    result.Add(new VolumeInfo(
                        mount.MountPoint,
                        label,
                        mount.FileSystem,
                        drive.TotalSize,
                        drive.AvailableFreeSpace,
                        mount.IsNetwork ? DriveMediaType.Network : media,
                        IsSystemVolume: mount.MountPoint == "/",
                        PhysicalDiskModel: disks.Count > 0 ? disks[0].Model : null,
                        BusType: disks.Count > 0 ? disks[0].Bus?.ToUpperInvariant() : null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    LogVolumeFailed(mount.MountPoint, ex);
                }
            }

            return result;
        }, cancellationToken);

    /// <summary>
    /// ext4 only: <c>e4defrag -c</c> reports a fragmentation score (0–30 fine, 31–55 a little, 56+ needs
    /// defragmentation), mapped so that 56 lands on the 10 % threshold of <see cref="DriveOptimizationPolicy"/>.
    /// Other file systems have no read-only analysis; they get the media-based recommendation.
    /// </summary>
    public async Task<FragmentationReport> AnalyzeAsync(string rootPath, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var volume = (await GetVolumesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(v => v.RootPath == rootPath)
                     ?? throw new ArgumentException("Unknown volume.", nameof(rootPath));
        progress?.Report(new OperationProgress("Storage.Analyzing", 0, CurrentItem: rootPath));

        double? percent = null;
        if (volume.FileSystem == "ext4" && volume.MediaType == DriveMediaType.Hdd)
        {
            var result = await helper.RunAsync("frag-score", [rootPath], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.Succeeded && ParseFragmentationScore(result.Output) is { } score)
                percent = Math.Round(score * DriveOptimizationPolicy.DefragmentThresholdPercent / 56d, 1);
        }

        return new FragmentationReport(rootPath, percent ?? 0, 0, 0, null, null, DriveOptimizationPolicy.Recommend(volume.MediaType, percent));
    }

    public async Task<DriveOptimizationResult> OptimizeAsync(
        string rootPath,
        DriveOptimizationKind kind,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var volume = (await GetVolumesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(v => v.RootPath == rootPath)
                     ?? throw new ArgumentException("Unknown volume.", nameof(rootPath));
        DriveOptimizationPolicy.EnsureAllowed(volume.MediaType, kind);
        if (kind == DriveOptimizationKind.None)
            return new DriveOptimizationResult(rootPath, kind, true, TimeSpan.Zero, null, null);
        if (!OptimizableFileSystems.Contains(volume.FileSystem))
            return new DriveOptimizationResult(rootPath, kind, false, TimeSpan.Zero, null, null, new LocalizedMessage("Linux.UnsupportedFileSystem", volume.FileSystem));
        if (!helper.IsAvailable)
            return new DriveOptimizationResult(rootPath, kind, false, TimeSpan.Zero, null, null, new LocalizedMessage("Linux.HelperMissing"));

        var stopwatch = Stopwatch.StartNew();
        double? before = null;
        if (kind == DriveOptimizationKind.Defragment)
            before = (await AnalyzeAsync(rootPath, progress, cancellationToken).ConfigureAwait(false)).FragmentedPercent;

        progress?.Report(new OperationProgress(kind == DriveOptimizationKind.Retrim ? "Storage.Retrimming" : "Storage.Defragmenting", 0, CurrentItem: rootPath));
        var verb = kind == DriveOptimizationKind.Retrim ? "fstrim" : "defrag";
        var run = await helper.RunAsync(verb, [rootPath], cancellationToken: cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();
        if (!run.Succeeded)
        {
            LogOptimizeFailed(verb, rootPath, run.Output);
            var message = run.Denied ? run.DeniedMessage : new LocalizedMessage("Storage.OptimizeFailed", run.ExitCode);
            return new DriveOptimizationResult(rootPath, kind, false, stopwatch.Elapsed, before, null, message);
        }

        double? after = null;
        if (kind == DriveOptimizationKind.Defragment && before is not null)
            after = (await AnalyzeAsync(rootPath, null, cancellationToken).ConfigureAwait(false)).FragmentedPercent;
        LogOptimized(verb, rootPath, run.Output);
        return new DriveOptimizationResult(rootPath, kind, true, stopwatch.Elapsed, before, after);
    }

    /// <summary>" Fragmentation score                 12" (last line of <c>e4defrag -c</c>).</summary>
    internal static double? ParseFragmentationScore(string output)
    {
        var match = ScoreRegex().Match(output);
        return match.Success ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Kernel device name → file system label, from <c>/dev/disk/by-label</c>.</summary>
    private static Dictionary<string, string> Labels()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        const string ByLabel = "/dev/disk/by-label";
        try
        {
            if (!Directory.Exists(ByLabel))
                return result;
            foreach (var link in Directory.EnumerateFileSystemEntries(ByLabel))
            {
                var target = new FileInfo(link).LinkTarget;
                if (target is null)
                    continue;
                var device = Path.GetFileName(Path.GetFullPath(target, ByLabel));
                result[device] = Mounts.Unescape(Path.GetFileName(link).Replace("\\x20", " ", StringComparison.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return result;
    }

    [GeneratedRegex(@"Fragmentation score\s+(\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ScoreRegex();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Volume {Mount} could not be read.")]
    private partial void LogVolumeFailed(string mount, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Verb} on {Mount} failed: {Output}")]
    private partial void LogOptimizeFailed(string verb, string mount, string output);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Verb} on {Mount}: {Output}")]
    private partial void LogOptimized(string verb, string mount, string output);
}
