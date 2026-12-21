// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Duplicates;

/// <summary>
/// Hashing for the duplicate pipeline. Files are opened shared (read/write/delete) so scanning never blocks other
/// programs; buffers are pooled; reads are sequential so the OS read-ahead does the heavy lifting.
/// </summary>
public sealed class FileHasher : IFileHasher
{
    private const int BufferSize = 1 << 20;

    public async ValueTask<ulong> ComputePartialHashAsync(string path, int blockSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);
        var stream = Open(path, FileOptions.RandomAccess | FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var length = stream.Length;
            var hasher = new XxHash64();
            Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
            BitConverter.TryWriteBytes(lengthBytes, length);
            hasher.Append(lengthBytes);

            var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
            try
            {
                if (length <= 2L * blockSize)
                {
                    // Small file: the "partial" hash covers the whole content.
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, blockSize), cancellationToken).ConfigureAwait(false)) > 0)
                        hasher.Append(buffer.AsSpan(0, read));
                }
                else
                {
                    var head = await stream.ReadAtLeastAsync(buffer.AsMemory(0, blockSize), blockSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                    hasher.Append(buffer.AsSpan(0, head));
                    stream.Position = length - blockSize;
                    var tail = await stream.ReadAtLeastAsync(buffer.AsMemory(0, blockSize), blockSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                    hasher.Append(buffer.AsSpan(0, tail));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return hasher.GetCurrentHashAsUInt64();
        }
    }

    public async ValueTask<string> ComputeFullHashAsync(string path, HashAlgorithmKind algorithm, CancellationToken cancellationToken = default)
    {
        var stream = Open(path, FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                switch (algorithm)
                {
                    case HashAlgorithmKind.XxHash64:
                    {
                        // The fast non-cryptographic option uses the 128-bit xxHash variant: same speed class,
                        // a far lower collision probability for a confirmation hash.
                        var hasher = new XxHash128();
                        await FeedAsync(stream, buffer, hasher.Append, cancellationToken).ConfigureAwait(false);
                        return Convert.ToHexStringLower(hasher.GetCurrentHash());
                    }

                    case HashAlgorithmKind.Blake3:
                    {
                        using var hasher = Blake3.Hasher.New();
                        await FeedAsync(stream, buffer, span => hasher.Update(span), cancellationToken).ConfigureAwait(false);
                        return hasher.Finalize().ToString();
                    }

                    default:
                    {
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        await FeedAsync(stream, buffer, span => hasher.AppendData(span), cancellationToken).ConfigureAwait(false);
                        return Convert.ToHexStringLower(hasher.GetHashAndReset());
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private delegate void SpanSink(ReadOnlySpan<byte> data);

    private static async Task FeedAsync(Stream stream, byte[] buffer, SpanSink sink, CancellationToken cancellationToken)
    {
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            sink(buffer.AsSpan(0, read));
    }

    private static FileStream Open(string path, FileOptions options) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = options,
            BufferSize = 0, // we do our own buffering
        });
}
