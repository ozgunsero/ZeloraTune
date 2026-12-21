// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Monitoring;

/// <summary>
/// CPU from <c>GetSystemTimes</c> deltas, RAM from <c>GlobalMemoryStatusEx</c>, capacity from <see cref="DriveInfo"/>,
/// per-volume active time from the PDH counter <c>\LogicalDisk(X:)\% Idle Time</c>, and GPU load from
/// <c>\GPU Engine(*)\Utilization Percentage</c> (<see cref="GpuSampler"/>).
/// Cheap enough to sample every 250 ms.
/// </summary>
public sealed class WindowsSystemMonitor(TimeProvider timeProvider) : IPlatformSystemMonitor
{
    private static readonly TimeSpan WarmUp = TimeSpan.FromMilliseconds(250);

    public async IAsyncEnumerable<SystemSnapshot> WatchAsync(TimeSpan interval, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromMilliseconds(100));

        var cpu = new CpuSampler();
        using var disks = new DiskActivitySampler();
        using var gpu = new GpuSampler();
        cpu.Sample();
        disks.Sample(FixedVolumes());

        if (!await DelayAsync(WarmUp, cancellationToken).ConfigureAwait(false))
            yield break;

        using var timer = new PeriodicTimer(interval, timeProvider);
        while (true)
        {
            yield return TakeSnapshot(cpu, disks, gpu);

            if (!await TickAsync(timer, cancellationToken).ConfigureAwait(false))
                yield break;
        }
    }

    private SystemSnapshot TakeSnapshot(CpuSampler cpu, DiskActivitySampler disks, GpuSampler gpu)
    {
        var memory = NativeMethods.MemoryStatusEx.Create();
        long total = 0, used = 0;
        if (NativeMethods.GlobalMemoryStatusEx(ref memory))
        {
            total = (long)memory.TotalPhys;
            used = (long)(memory.TotalPhys - memory.AvailPhys);
        }

        var volumes = FixedVolumes();
        var activity = disks.Sample(volumes);
        var usage = new List<VolumeUsage>(volumes.Count);
        foreach (var drive in volumes)
        {
            try
            {
                usage.Add(new VolumeUsage(
                    drive.RootDirectory.FullName,
                    drive.TotalSize,
                    drive.AvailableFreeSpace,
                    activity.TryGetValue(drive.RootDirectory.FullName, out var active) ? active : null));
            }
            catch (IOException)
            {
                // Volume went away between enumeration and query (e.g. BitLocker lock, USB removal).
            }
        }

        return new SystemSnapshot(timeProvider.GetUtcNow(), cpu.Sample(), total, used, usage) { GpuPercent = gpu.Sample() };
    }

    private static List<DriveInfo> FixedVolumes()
    {
        var result = new List<DriveInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    result.Add(drive);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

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

    /// <summary>Busy fraction between two consecutive <c>GetSystemTimes</c> readings.</summary>
    internal sealed class CpuSampler
    {
        private long _idle;
        private long _total;

        public double Sample()
        {
            if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
                return 0;

            var total = kernel + user;
            var idleDelta = idle - _idle;
            var totalDelta = total - _total;
            _idle = idle;
            _total = total;

            return totalDelta <= 0 ? 0 : Math.Clamp(100d * (totalDelta - idleDelta) / totalDelta, 0, 100);
        }
    }

    /// <summary>Owns one PDH query with a <c>% Idle Time</c> counter per volume; rebuilt when the volume set changes.</summary>
    private sealed class DiskActivitySampler : IDisposable
    {
        private nint _query;
        private Dictionary<string, nint> _counters = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, double> Sample(IReadOnlyList<DriveInfo> volumes)
        {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            EnsureCounters(volumes);
            if (_query == 0 || NativeMethods.PdhCollectQueryData(_query) != NativeMethods.ErrorSuccess)
                return result;

            foreach (var (root, counter) in _counters)
            {
                if (NativeMethods.PdhGetFormattedCounterValue(counter, NativeMethods.PdhFmtDouble | NativeMethods.PdhFmtNoCap100, out _, out var value) == NativeMethods.ErrorSuccess
                    && value.CStatus == NativeMethods.ErrorSuccess)
                {
                    result[root] = Math.Clamp(100 - value.DoubleValue, 0, 100);
                }
            }

            return result;
        }

        private void EnsureCounters(IReadOnlyList<DriveInfo> volumes)
        {
            var roots = volumes.Select(v => v.RootDirectory.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_query != 0 && roots.SetEquals(_counters.Keys))
                return;

            Close();
            if (NativeMethods.PdhOpenQuery(null, 0, out _query) != NativeMethods.ErrorSuccess)
            {
                _query = 0;
                return;
            }

            var counters = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                var instance = root.TrimEnd('\\'); // "C:"
                if (NativeMethods.PdhAddEnglishCounter(_query, $@"\LogicalDisk({instance})\% Idle Time", 0, out var counter) == NativeMethods.ErrorSuccess)
                    counters[root] = counter;
            }

            _counters = counters;
            // Rate counters need a first collection before they return values.
            _ = NativeMethods.PdhCollectQueryData(_query);
        }

        private void Close()
        {
            if (_query != 0)
                _ = NativeMethods.PdhCloseQuery(_query);
            _query = 0;
            _counters.Clear();
        }

        public void Dispose() => Close();
    }
}
