// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Models;

/// <summary>Hash used for the final (stage 3) duplicate confirmation.</summary>
public enum HashAlgorithmKind
{
    XxHash64,
    Sha256,
    Blake3,
}

/// <summary>Coarse media classification used for grouping and preview.</summary>
public enum FileKind
{
    Other,
    Photo,
    Video,
    Audio,
    Document,
    Archive,
}

/// <summary>Automatic "which copy to keep" rules.</summary>
public enum SmartSelectRule
{
    KeepNewest,
    KeepOldest,
    KeepShortestPath,
    KeepLongestPath,
    KeepFirstInPreferredFolder,
}

public sealed record DuplicateScanOptions(
    IReadOnlyList<string> Roots,
    long MinimumFileSizeBytes,
    long? MaximumFileSizeBytes,
    HashAlgorithmKind FullHashAlgorithm,
    IReadOnlySet<string> IgnoredExtensions,
    bool IncludeHidden,
    bool FollowReparsePoints,
    int MaxDegreeOfParallelism,
    int PartialBlockSize = 4096);

public sealed record DuplicateFile(string Path, long SizeBytes, DateTimeOffset CreatedUtc, DateTimeOffset LastWriteUtc);

/// <summary>Set of byte-identical files (confirmed by full hash).</summary>
public sealed record DuplicateGroup(string Hash, long FileSizeBytes, FileKind Kind, IReadOnlyList<DuplicateFile> Files)
{
    /// <summary>Space reclaimable by keeping exactly one copy.</summary>
    public long WastedBytes => FileSizeBytes * Math.Max(0, Files.Count - 1);
}
