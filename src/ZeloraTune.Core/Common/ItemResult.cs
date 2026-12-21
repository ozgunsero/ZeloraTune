// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>Outcome of a single destructive or mutating action on one target.</summary>
public enum ItemOutcome
{
    Succeeded,
    Skipped,
    Excluded,
    Locked,
    ScheduledForReboot,
    AccessDenied,
    NotFound,
    Failed,
}

/// <summary>Result for one target (file, registry key, service, …) inside a batch operation.</summary>
public sealed record ItemResult(
    string Target,
    ItemOutcome Outcome,
    long BytesAffected = 0,
    LocalizedMessage? Message = null);

/// <summary>Aggregated result of a batch operation such as cleaning or uninstall leftover removal.</summary>
public sealed class BatchResult
{
    public BatchResult(IReadOnlyList<ItemResult> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
    }

    public static BatchResult Empty { get; } = new([]);

    public IReadOnlyList<ItemResult> Items { get; }

    public long BytesFreed => Items.Where(i => i.Outcome == ItemOutcome.Succeeded).Sum(i => i.BytesAffected);

    public long BytesPendingReboot => Items.Where(i => i.Outcome == ItemOutcome.ScheduledForReboot).Sum(i => i.BytesAffected);

    public int Count(ItemOutcome outcome) => Items.Count(i => i.Outcome == outcome);

    public bool HasFailures => Items.Any(i => i.Outcome is ItemOutcome.Failed or ItemOutcome.AccessDenied or ItemOutcome.Locked);
}
