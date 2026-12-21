// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>
/// Real-time progress snapshot reported through <see cref="IProgress{T}"/> by every long-running
/// operation (scans, hashing, cleaning, optimization). Value type to keep high-frequency reporting allocation-free.
/// </summary>
/// <param name="StageKey">Localization key describing the current stage (e.g. <c>Progress.Stage.Hashing</c>).</param>
/// <param name="ItemsProcessed">Items handled so far.</param>
/// <param name="ItemsTotal">Total items if known up-front; <c>null</c> for indeterminate operations.</param>
/// <param name="BytesProcessed">Bytes handled so far.</param>
/// <param name="CurrentItem">Path or name of the item being processed, for display only.</param>
public readonly record struct OperationProgress(
    string StageKey,
    long ItemsProcessed,
    long? ItemsTotal = null,
    long BytesProcessed = 0,
    string? CurrentItem = null)
{
    /// <summary>Completion ratio in <c>[0, 1]</c>, or <c>null</c> when the total is unknown.</summary>
    public double? Fraction => ItemsTotal is > 0 ? Math.Clamp((double)ItemsProcessed / ItemsTotal.Value, 0d, 1d) : null;
}
