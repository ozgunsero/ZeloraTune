// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>
/// Kinds of system artifacts the engine can back up, delete and restore. Platform implementations
/// declare which kinds they support (e.g. Windows: registry; Linux: systemd units; macOS: launchd plists).
/// </summary>
public enum ArtifactKind
{
    File,
    Directory,
    RegistryKey,
    RegistryValue,
    Service,
    ScheduledTask,
    FirewallRule,
    StartupEntry,
}

/// <summary>Portable pointer to something on the system that may be removed or quarantined.</summary>
/// <param name="Kind">Artifact type.</param>
/// <param name="Location">Path, registry key path (<c>HKLM\Software\Vendor</c>), service name, task path, …</param>
/// <param name="ValueName">Sub-item name where applicable (registry value name).</param>
public sealed record ArtifactReference(ArtifactKind Kind, string Location, string? ValueName = null)
{
    public override string ToString() => ValueName is null ? $"{Kind}:{Location}" : $"{Kind}:{Location}::{ValueName}";
}

public static class ArtifactSet
{
    /// <summary>
    /// Drops artifacts that disappear with another one in the set anyway — sub-keys and values of a registry key that is
    /// removed, files and folders inside a folder that is removed — and duplicates. Removing them separately would
    /// only report spurious "not found" results.
    /// </summary>
    public static IReadOnlyList<ArtifactReference> WithoutNested(IEnumerable<ArtifactReference> artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        var list = artifacts.Distinct().ToList();
        var keys = list.Where(a => a.Kind == ArtifactKind.RegistryKey).Select(a => a.Location.TrimEnd('\\')).ToList();
        var folders = list.Where(a => a.Kind == ArtifactKind.Directory).Select(a => a.Location.TrimEnd('\\')).ToList();

        return list.Where(a => a.Kind switch
        {
            ArtifactKind.RegistryKey => !keys.Any(k => IsInside(a.Location, k)),
            ArtifactKind.RegistryValue or ArtifactKind.FirewallRule => !keys.Any(k => IsSameOrInside(a.Location, k)),
            ArtifactKind.Directory => !folders.Any(f => IsInside(a.Location, f)),
            ArtifactKind.File => !folders.Any(f => IsInside(a.Location, f)),
            _ => true,
        }).ToList();
    }

    private static bool IsInside(string path, string parent) =>
        path.Length > parent.Length + 1 && path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrInside(string path, string parent) =>
        string.Equals(path.TrimEnd('\\'), parent, StringComparison.OrdinalIgnoreCase) || IsInside(path, parent);
}
