// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Services;

/// <summary>
/// Single gatekeeper consulted by every scanner, cleaner and booster before touching anything.
/// Combines the user's whitelist (settings) with the platform's non-negotiable protection policy.
/// Implementations must be thread-safe and cheap: they are called once per enumerated file.
/// </summary>
public interface IExclusionPolicy
{
    bool IsPathExcluded(string fullPath);

    /// <summary>
    /// <c>true</c> when an excluded or protected path lies <em>inside</em> <paramref name="directory"/>, i.e. deleting the
    /// whole directory would also delete something that must never be touched.
    /// </summary>
    bool ContainsExcludedPaths(string directory);

    bool IsProcessExcluded(string processName);

    /// <summary>
    /// Whether the registry key (<c>HIVE\Sub\Key</c> form) must not be deleted: excluded by the user (or inside an
    /// excluded key) or protected by the platform. Always <c>false</c> on non-Windows hosts.
    /// </summary>
    bool IsRegistryKeyExcluded(string keyPath);

    /// <summary>Whether a value of the key must not be deleted (user exclusion of the key, or a sealed system tree).</summary>
    bool IsRegistryValueExcluded(string keyPath, string? valueName);
}
