// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Core.Common;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>Positional reads of a file being salvaged.</summary>
internal interface ISalvageSource : IDisposable
{
    long Length { get; }

    int SectorSize { get; }

    /// <summary>Reads into <paramref name="destination"/>; returns the bytes read.</summary>
    /// <exception cref="IOException">The range could not be read.</exception>
    int Read(long offset, Span<byte> destination);
}

/// <summary>A file opened for reading without the cache, so retries really go back to the disk.</summary>
internal sealed unsafe class UnbufferedFile : ISalvageSource
{
    private const int Alignment = 4096;
    private readonly SafeFileHandle _handle;
    private void* _buffer;
    private int _bufferSize;

    public UnbufferedFile(string path)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, (FileOptions)NativeDiskInterop.FileFlagNoBuffering);
        Length = RandomAccess.GetLength(_handle);
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        SectorSize = root is not null && NativeDiskInterop.GetDiskFreeSpace(root, out _, out var bytesPerSector, out _, out _) ? (int)Math.Max(512, bytesPerSector) : Alignment;
    }

    public long Length { get; }

    public int SectorSize { get; }

    public int Read(long offset, Span<byte> destination)
    {
        // Unbuffered reads need an aligned buffer and a length rounded up to whole sectors.
        var length = (destination.Length + SectorSize - 1) / SectorSize * SectorSize;
        if (length > _bufferSize)
        {
            if (_buffer is not null)
                NativeMemory.AlignedFree(_buffer);
            _buffer = NativeMemory.AlignedAlloc((nuint)length, Alignment);
            _bufferSize = length;
        }

        var span = new Span<byte>(_buffer, length);
        var read = RandomAccess.Read(_handle, span, offset);
        var useful = Math.Min(read, destination.Length);
        span[..useful].CopyTo(destination);
        return useful;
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
/// Copies everything readable from a damaged file: large reads first, then — around a failure — several passes sector
/// by sector. What stays unreadable is written as zeros (the copy keeps the original layout) and reported as ranges.
/// </summary>
internal static class FileSalvager
{
    public const int ChunkBytes = 64 * 1024;
    public const int Passes = 3;

    public static (long Recovered, long Unreadable, IReadOnlyList<(long Offset, long Length)> Ranges) Salvage(
        ISalvageSource source,
        Stream output,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var length = source.Length;
        var chunk = new byte[ChunkBytes];
        var ranges = new List<(long Offset, long Length)>();
        long recovered = 0, unreadable = 0;

        for (long offset = 0; offset < length; offset += ChunkBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var want = (int)Math.Min(ChunkBytes, length - offset);
            var span = chunk.AsSpan(0, want);
            if (TryRead(source, offset, span))
            {
                output.Write(span);
                recovered += want;
            }
            else
            {
                var sector = source.SectorSize;
                for (var at = 0; at < want; at += sector)
                {
                    var piece = span.Slice(at, Math.Min(sector, want - at));
                    if (TryRead(source, offset + at, piece))
                    {
                        recovered += piece.Length;
                    }
                    else
                    {
                        piece.Clear();
                        unreadable += piece.Length;
                        Add(ranges, offset + at, piece.Length);
                    }

                    output.Write(piece);
                }
            }

            progress?.Report(new OperationProgress("Disk.Salvage.Progress", offset + want, length, offset + want));
        }

        return (recovered, unreadable, ranges);
    }

    private static bool TryRead(ISalvageSource source, long offset, Span<byte> destination)
    {
        for (var pass = 0; pass < Passes; pass++)
        {
            try
            {
                var total = 0;
                while (total < destination.Length)
                {
                    var read = source.Read(offset + total, destination[total..]);
                    if (read <= 0)
                        break;
                    total += read;
                }

                if (total == destination.Length)
                    return true;
            }
            catch (IOException)
            {
                // try again: a weak sector sometimes reads on a later pass
            }
        }

        return false;
    }

    private static void Add(List<(long Offset, long Length)> ranges, long offset, long length)
    {
        if (ranges.Count > 0 && ranges[^1].Offset + ranges[^1].Length == offset)
            ranges[^1] = (ranges[^1].Offset, ranges[^1].Length + length);
        else
            ranges.Add((offset, length));
    }
}
