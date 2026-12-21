// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>Top-level grouping shown in the junk cleaner UI.</summary>
public enum JunkGroup
{
    System,
    Browser,
    Application,
    Developer,
}

/// <summary>How risky it is to clean a category; drives default selection and warnings.</summary>
public enum JunkRisk
{
    /// <summary>Pure cache/temp data; regenerated transparently.</summary>
    Safe,

    /// <summary>Removal has a visible side effect (e.g. slower first launch, signed-out sessions).</summary>
    Moderate,

    /// <summary>Irreversible or removes rollback ability (e.g. Windows.old, cookies, history).</summary>
    High,
}

/// <summary>
/// Describes one cleanable category. Name and description are localizable messages (not rendered text) so that
/// parameterized names such as "{0} cache" for each browser re-localize on a language switch.
/// </summary>
public sealed record JunkCategory(
    string Id,
    JunkGroup Group,
    LocalizedMessage Name,
    LocalizedMessage Description,
    JunkRisk Risk,
    bool EnabledByDefault,
    bool RequiresElevation,
    bool SystemManaged = false);

/// <summary>One file (or whole directory) found by a junk scan.</summary>
/// <param name="CategoryId">Owning category.</param>
/// <param name="Path">Full path.</param>
/// <param name="SizeBytes">Size (recursive for directories).</param>
/// <param name="LastWriteUtc">Last write time.</param>
/// <param name="IsDirectory">Whole-directory item (e.g. Windows.old).</param>
/// <param name="Root">The scanned location the item was found under; emptied sub-folders are pruned up to (not including) it.</param>
public sealed record JunkItem(
    string CategoryId,
    string Path,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    bool IsDirectory,
    string Root);

/// <summary>Scan result for a single category.</summary>
public sealed record JunkCategoryResult(
    JunkCategory Category,
    IReadOnlyList<JunkItem> Items,
    IReadOnlyList<LocalizedMessage> Warnings)
{
    public long TotalBytes => Items.Sum(i => i.SizeBytes);
}

/// <summary>Parameters for a junk scan. Age/size thresholds apply to the temporary-file categories only.</summary>
public sealed record JunkScanOptions(
    IReadOnlySet<string> CategoryIds,
    TimeSpan TempMinimumAge,
    long TempMinimumSizeBytes);

/// <summary>Detected browser profile (multi-profile aware).</summary>
public sealed record BrowserProfile(string BrowserId, string BrowserName, string ProfileName, string ProfilePath, bool IsRunning);
