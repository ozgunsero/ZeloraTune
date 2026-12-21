// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>Read-only access to a whole disk.</summary>
internal interface IRawDisk : IDisposable
{
    long Length { get; }

    /// <summary>Logical sector size; reads are aligned to it.</summary>
    int SectorSize { get; }

    /// <summary>Reads <paramref name="length"/> bytes at <paramref name="offset"/> (data is discarded).</summary>
    /// <returns>0, or the Win32 error of the read.</returns>
    int Read(long offset, int length);
}

/// <summary>
/// <c>\\.\PhysicalDriveN</c> opened for reading with <c>FILE_FLAG_NO_BUFFERING</c>: every read goes to the drive. The
/// buffer is page-aligned native memory, as unbuffered I/O requires.
/// </summary>
internal sealed unsafe class WindowsRawDisk : IRawDisk
{
    private const int Alignment = 4096;
    private readonly SafeFileHandle _handle;
    private void* _buffer;
    private int _bufferSize;

    private WindowsRawDisk(SafeFileHandle handle, long length, int sectorSize)
    {
        _handle = handle;
        Length = length;
        SectorSize = sectorSize;
    }

    public long Length { get; }

    public int SectorSize { get; }

    /// <exception cref="IOException">The disk could not be opened (the Win32 error is in the message).</exception>
    public static WindowsRawDisk Open(int diskNumber)
    {
        var handle = NativeDiskInterop.OpenForRead($@"\\.\PhysicalDrive{diskNumber}", unbuffered: true);
        if (handle.IsInvalid)
            throw new IOException($"PhysicalDrive{diskNumber} could not be opened ({Marshal.GetLastPInvokeError()}).");

        NativeDiskInterop.DiskGeometryEx geometry;
        if (!NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.IoctlDiskGetDriveGeometryEx, null, 0, &geometry, (uint)sizeof(NativeDiskInterop.DiskGeometryEx), out _, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"Disk geometry of PhysicalDrive{diskNumber} unavailable ({error}).");
        }

        return new WindowsRawDisk(handle, geometry.DiskSize, (int)Math.Max(512, geometry.BytesPerSector));
    }

    public int Read(long offset, int length)
    {
        if (length > _bufferSize)
        {
            if (_buffer is not null)
                NativeMemory.AlignedFree(_buffer);
            _buffer = NativeMemory.AlignedAlloc((nuint)length, Alignment);
            _bufferSize = length;
        }

        if (!NativeDiskInterop.SetFilePointerEx(_handle, offset, out _, NativeDiskInterop.FileBegin))
            return Marshal.GetLastPInvokeError();
        return NativeDiskInterop.ReadFile(_handle, _buffer, (uint)length, out var read, 0)
            ? read == length ? 0 : NativeDiskInterop.ErrorSectorNotFound
            : Marshal.GetLastPInvokeError();
    }

    public void Dispose()
    {
        _handle.Dispose();
        if (_buffer is not null)
        {
            NativeMemory.AlignedFree(_buffer);
            _buffer = null;
        }
    }
}

/// <summary>
/// The surface scan: the disk is divided into map cells; each cell is read (sampled or completely) in chunks and
/// classified by its slowest response. A failed chunk is re-read sector by sector to pin down the exact bad LBAs.
/// Only reads are ever issued.
/// </summary>
internal static class SurfaceScanner
{
    public const int MinBlocks = 100;
    public const int MaxBlocks = 2500;

    /// <summary>Exact bad LBAs recorded per cell; a failing area does not turn into hours of sector reads.</summary>
    public const int MaxBadLbasPerBlock = 16;

    private const int Alignment = 4096;

    /// <summary>Splits the disk into cells of whole, 4 KiB-aligned ranges.</summary>
    public static SectorBlockModel[] Plan(long length, int sectorSize, int blockCount)
    {
        var align = Math.Max(Alignment, sectorSize);
        var count = (int)Math.Clamp(blockCount, MinBlocks, MaxBlocks);
        count = (int)Math.Max(1, Math.Min(count, length / align));
        var blockLength = (length / count + align - 1) / align * align;
        var blocks = new List<SectorBlockModel>(count);
        for (long offset = 0, index = 0; offset < length; offset += blockLength, index++)
        {
            var len = Math.Min(blockLength, length - offset);
            blocks.Add(new SectorBlockModel((int)index, offset / sectorSize, len / sectorSize, offset, len));
        }

        return [.. blocks];
    }

    public static SurfaceScanResult Scan(IRawDisk disk, SurfaceScanOptions options, IProgress<SurfaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        var blocks = Plan(disk.Length, disk.SectorSize, options.BlockCount);
        var total = options.Mode == SurfaceScanMode.Full
            ? disk.Length
            : blocks.Sum(b => (long)Samples(b, disk.SectorSize, options).Sum(s => s.Length));
        var clock = Stopwatch.StartNew();
        long bytesRead = 0;
        var cancelled = false;

        for (var i = 0; i < blocks.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var started = clock.Elapsed;
            var (block, read) = ScanBlock(disk, blocks[i], options, cancellationToken);
            blocks[i] = block;
            bytesRead += read;

            var spent = (clock.Elapsed - started).TotalSeconds;
            var speed = spent > 0 ? read / 1_048_576d / spent : 0;
            var remaining = bytesRead > 0 ? TimeSpan.FromTicks((long)(clock.Elapsed.Ticks * ((double)(total - bytesRead) / bytesRead))) : (TimeSpan?)null;
            progress?.Report(new SurfaceScanProgress(block, bytesRead, speed, clock.Elapsed, remaining, i + 1, blocks.Length));
        }

        return new SurfaceScanResult(blocks, bytesRead, clock.Elapsed, cancelled);
    }

    /// <summary>The reads that cover a cell: every chunk (full) or a few chunks spread evenly over it (sampled).</summary>
    internal static IEnumerable<(long Offset, int Length)> Samples(SectorBlockModel block, int sectorSize, SurfaceScanOptions options)
    {
        var align = Math.Max(Alignment, sectorSize);
        var chunk = (int)Math.Max(align, options.ChunkBytes / align * align);
        if (options.Mode == SurfaceScanMode.Full)
        {
            for (var offset = block.ByteOffset; offset < block.ByteOffset + block.Length; offset += chunk)
                yield return (offset, (int)Math.Min(chunk, block.ByteOffset + block.Length - offset));
            yield break;
        }

        var length = (int)Math.Min(chunk, block.Length);
        var samples = Math.Max(1, options.SamplesPerBlock);
        var span = block.Length - length;
        long previous = -1;
        for (var s = 0; s < samples; s++)
        {
            var at = samples == 1 ? 0 : span * s / (samples - 1);
            var offset = block.ByteOffset + at / align * align;
            if (offset == previous)
                continue;
            previous = offset;
            yield return (offset, length);
        }
    }

    private static (SectorBlockModel Block, long BytesRead) ScanBlock(IRawDisk disk, SectorBlockModel block, SurfaceScanOptions options, CancellationToken cancellationToken)
    {
        double slowest = 0;
        long read = 0;
        var started = Stopwatch.GetTimestamp();
        List<long>? bad = null;

        foreach (var (offset, length) in Samples(block, disk.SectorSize, options))
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            var before = Stopwatch.GetTimestamp();
            var error = disk.Read(offset, length);
            var ms = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            if (error != 0 && NativeDiskInterop.IsDeviceGone(error))
                throw new IOException($"The disk stopped responding ({error}).");

            read += length;
            slowest = Math.Max(slowest, ms);
            if (error != 0)
                PinpointBadSectors(disk, offset, length, bad ??= [], cancellationToken);
        }

        var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var state = bad is { Count: > 0 } ? SectorState.Bad : SectorLatency.Classify(slowest);
        return (block with
        {
            State = state,
            LatencyMs = Math.Round(slowest, 1),
            SpeedMBps = seconds > 0 ? Math.Round(read / 1_048_576d / seconds, 1) : null,
            BadLbas = bad,
        }, read);
    }

    /// <summary>Re-reads a failed chunk sector by sector and records the LBAs that still fail.</summary>
    private static void PinpointBadSectors(IRawDisk disk, long offset, int length, List<long> bad, CancellationToken cancellationToken)
    {
        var sector = disk.SectorSize;
        var found = false;
        for (var at = offset; at < offset + length && bad.Count < MaxBadLbasPerBlock; at += sector)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            var error = disk.Read(at, sector);
            if (error == 0)
                continue;
            if (NativeDiskInterop.IsDeviceGone(error))
                throw new IOException($"The disk stopped responding ({error}).");
            bad.Add(at / sector);
            found = true;
        }

        // The chunk failed but every sector read back (a transient error): still report where it happened.
        if (!found && bad.Count < MaxBadLbasPerBlock)
            bad.Add(offset / sector);
    }
}
