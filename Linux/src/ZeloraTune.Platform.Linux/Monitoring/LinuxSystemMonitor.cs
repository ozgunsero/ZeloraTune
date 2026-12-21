// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Monitoring;

/// <summary>
/// CPU from <c>/proc/stat</c> deltas, RAM from <c>/proc/meminfo</c> (MemTotal − MemAvailable, like <c>free</c> and
/// GNOME System Monitor), capacity from <see cref="DriveInfo"/>, and per-volume active time from the
/// <c>io_ticks</c> column of <c>/proc/diskstats</c>.
/// </summary>
public sealed class LinuxSystemMonitor(TimeProvider timeProvider) : IPlatformSystemMonitor
{
    private static readonly TimeSpan WarmUp = TimeSpan.FromMilliseconds(250);

    public async IAsyncEnumerable<SystemSnapshot> WatchAsync(TimeSpan interval, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromMilliseconds(100));

        var cpu = new CpuSampler();
        var disks = new DiskActivitySampler();
        cpu.Sample();
        disks.Sample(Volumes());

        if (!await DelayAsync(WarmUp, cancellationToken).ConfigureAwait(false))
            yield break;

        using var timer = new PeriodicTimer(interval, timeProvider);
        while (true)
        {
            yield return TakeSnapshot(cpu, disks);
            if (!await TickAsync(timer, cancellationToken).ConfigureAwait(false))
                yield break;
        }
    }

    private SystemSnapshot TakeSnapshot(CpuSampler cpu, DiskActivitySampler disks)
    {
        var (total, available, _) = ProcFs.MemoryInfo();
        var volumes = Volumes();
        var activity = disks.Sample(volumes);
        var usage = new List<VolumeUsage>(volumes.Count);
        foreach (var volume in volumes)
        {
            try
            {
                var drive = new DriveInfo(volume.MountPoint);
                usage.Add(new VolumeUsage(volume.MountPoint, drive.TotalSize, drive.AvailableFreeSpace, activity.TryGetValue(volume.MountPoint, out var active) ? active : null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Unmounted between enumeration and query (USB removed).
            }
        }

        return new SystemSnapshot(timeProvider.GetUtcNow(), cpu.Sample(), total, Math.Max(0, total - available), usage);
    }

    /// <summary>One mount per block device (btrfs subvolumes share a device), the root file system first.</summary>
    internal static List<MountEntry> Volumes() =>
        Mounts.Read()
            .Where(m => m.IsUserVolume)
            .GroupBy(m => m.Device, StringComparer.Ordinal)
            .Select(g => g.OrderBy(m => m.MountPoint.Length).First())
            .OrderBy(m => m.MountPoint == "/" ? 0 : 1)
            .ThenBy(m => m.MountPoint, StringComparer.Ordinal)
            .ToList();

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TickAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Busy fraction between two consecutive <c>/proc/stat</c> readings.</summary>
    internal sealed class CpuSampler
    {
        private CpuTimes _last;

        public double Sample()
        {
            if (ProcFs.SystemCpuTimes() is not { } now)
                return 0;
            var idle = now.Idle - _last.Idle;
            var total = now.Total - _last.Total;
            _last = now;
            return total <= 0 ? 0 : Math.Clamp(100d * (total - idle) / total, 0, 100);
        }
    }

    /// <summary>Per-device milliseconds spent doing I/O, turned into a busy percentage between samples.</summary>
    internal sealed class DiskActivitySampler
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Dictionary<string, long> _last = new(StringComparer.Ordinal);
        private TimeSpan _lastTime;

        public Dictionary<string, double> Sample(IReadOnlyList<MountEntry> volumes)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            var stats = ParseIoTicks(ProcFs.Read("/proc/diskstats") ?? string.Empty);
            var now = _clock.Elapsed;
            var elapsed = (now - _lastTime).TotalMilliseconds;
            var current = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var volume in volumes)
            {
                var name = KernelName(volume.Device);
                if (name is null || !stats.TryGetValue(name, out var ticks))
                    continue;
                current[name] = ticks;
                if (elapsed > 0 && _last.TryGetValue(name, out var before))
                    result[volume.MountPoint] = Math.Clamp(100d * (ticks - before) / elapsed, 0, 100);
            }

            _last = current;
            _lastTime = now;
            return result;
        }

        /// <summary>Column 13 (io_ticks, ms) keyed by device name (column 3).</summary>
        internal static Dictionary<string, long> ParseIoTicks(string diskstats)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var line in diskstats.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 12 && long.TryParse(fields[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                    result[fields[2]] = ticks;
            }

            return result;
        }

        /// <summary>"/dev/nvme0n1p2" → "nvme0n1p2"; "/dev/mapper/luks-…" → "dm-0" (via the symlink).</summary>
        internal static string? KernelName(string device)
        {
            if (!device.StartsWith("/dev/", StringComparison.Ordinal))
                return null;
            try
            {
                var info = new FileInfo(device);
                if (info.LinkTarget is { } target)
                    return Path.GetFileName(Path.GetFullPath(target, Path.GetDirectoryName(device)!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return Path.GetFileName(device);
        }
    }
}
