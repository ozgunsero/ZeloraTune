// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>
/// The read/write speed test. A temporary file is written and read with <c>FILE_FLAG_NO_BUFFERING</c> and
/// <c>FILE_FLAG_WRITE_THROUGH</c> (so the drive, not the Windows cache, is measured) and opened with
/// <c>FILE_FLAG_DELETE_ON_CLOSE</c>, so it disappears whatever happens. Data is random, so drives that compress do not
/// look faster than they are. Nothing but this file is ever written.
/// </summary>
internal static unsafe class DiskBenchmark
{
    public const string FolderName = "ZeloraTune.SpeedTest";
    private const int Alignment = 4096;

    /// <summary>Free space that must remain after the test file is written.</summary>
    public const long Reserve = 2L << 30;

    public static BenchmarkResult Run(string folder, string volume, BenchmarkOptions options, IProgress<BenchmarkProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var block = Align(options.SequentialBlockBytes);
        var small = Align(options.RandomBlockBytes);
        var length = Math.Max(block, options.FileBytes / block * block);

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        var buffer = (byte*)NativeMemory.AlignedAlloc((nuint)block, Alignment);
        try
        {
            Random.Shared.NextBytes(new Span<byte>(buffer, block));
            using var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                FileOptions.WriteThrough | FileOptions.DeleteOnClose | (FileOptions)NativeDiskInterop.FileFlagNoBuffering);

            var writeMBps = Sequential(file, buffer, block, length, write: true, BenchmarkStage.SequentialWrite, progress, cancellationToken);
            var readMBps = Sequential(file, buffer, block, length, write: false, BenchmarkStage.SequentialRead, progress, cancellationToken);
            var (randomWriteIops, randomWriteMBps) = Random4K(file, buffer, small, length, write: true, options.RandomSeconds, BenchmarkStage.RandomWrite, progress, cancellationToken);
            var (randomReadIops, randomReadMBps) = Random4K(file, buffer, small, length, write: false, options.RandomSeconds, BenchmarkStage.RandomRead, progress, cancellationToken);
            return new BenchmarkResult(volume, length, readMBps, writeMBps, randomReadMBps, randomWriteMBps, randomReadIops, randomWriteIops);
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
            TryDelete(path);
            TryDeleteFolder(folder);
        }
    }

    private static double Sequential(SafeFileHandle file, byte* buffer, int block, long length, bool write, BenchmarkStage stage, IProgress<BenchmarkProgress>? progress, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var lastReport = 0L;
        for (long offset = 0; offset < length; offset += block)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var span = new Span<byte>(buffer, block);
            if (write)
                RandomAccess.Write(file, span, offset);
            else if (RandomAccess.Read(file, span, offset) != block)
                throw new IOException("The speed test file could not be read back.");

            if (clock.ElapsedMilliseconds - lastReport >= 100)
            {
                lastReport = clock.ElapsedMilliseconds;
                progress?.Report(new BenchmarkProgress(stage, (double)(offset + block) / length));
            }
        }

        progress?.Report(new BenchmarkProgress(stage, 1));
        return Round(length / 1_048_576d / Math.Max(clock.Elapsed.TotalSeconds, 1e-6));
    }

    private static (double Iops, double MBps) Random4K(SafeFileHandle file, byte* buffer, int small, long length, bool write, double seconds, BenchmarkStage stage, IProgress<BenchmarkProgress>? progress, CancellationToken cancellationToken)
    {
        var slots = length / small;
        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(Math.Max(0.2, seconds));
        long operations = 0;
        var lastReport = 0L;
        while (clock.Elapsed < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = Random.Shared.NextInt64(slots) * small;
            var span = new Span<byte>(buffer, small);
            if (write)
                RandomAccess.Write(file, span, offset);
            else
                RandomAccess.Read(file, span, offset);
            operations++;

            if (clock.ElapsedMilliseconds - lastReport >= 100)
            {
                lastReport = clock.ElapsedMilliseconds;
                progress?.Report(new BenchmarkProgress(stage, Math.Min(1, clock.Elapsed / limit)));
            }
        }

        progress?.Report(new BenchmarkProgress(stage, 1));
        var iops = operations / clock.Elapsed.TotalSeconds;
        return (Math.Round(iops), Round(iops * small / 1_048_576d));
    }

    private static int Align(int bytes) => Math.Max(Alignment, bytes / Alignment * Alignment);

    private static double Round(double value) => Math.Round(value, 1);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
