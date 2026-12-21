// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Frozen;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Settings;

/// <summary>
/// <see cref="IExclusionPolicy"/> backed by the user's whitelist plus the platform protection policy.
/// Rules are compiled into an immutable snapshot that is rebuilt only when the Exclusions section changes,
/// so per-file checks during multi-million-file scans are lock-free.
/// </summary>
public sealed class SettingsExclusionPolicy : IExclusionPolicy, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IReadOnlyList<IPlatformProtectionPolicy> _protection;
    private volatile Rules _rules;

    public SettingsExclusionPolicy(ISettingsService settings, IEnumerable<IPlatformProtectionPolicy> protectionPolicies)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(protectionPolicies);

        _settings = settings;
        _protection = protectionPolicies.ToArray();
        _rules = Rules.From(settings.Current.Exclusions);
        _settings.SettingsChanged += OnSettingsChanged;
    }

    public bool IsPathExcluded(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return true;

        foreach (var policy in _protection)
        {
            if (policy.IsProtectedPath(fullPath))
                return true;
        }

        var rules = _rules;
        var extension = Path.GetExtension(fullPath.AsSpan());
        if (extension.Length > 1 && rules.ExtensionLookup.Contains(extension))
            return true;

        foreach (var folder in rules.Folders)
        {
            if (IsSameOrChild(fullPath, folder, '\\', '/', SettingsNormalizer.PathComparison))
                return true;
        }

        return false;
    }

    public bool ContainsExcludedPaths(string directory)
    {
        if (string.IsNullOrEmpty(directory))
            return true;

        foreach (var policy in _protection)
        {
            if (policy.ContainsProtectedPath(directory))
                return true;
        }

        foreach (var folder in _rules.Folders)
        {
            if (folder.Length > directory.Length && IsSameOrChild(folder, directory, '\\', '/', SettingsNormalizer.PathComparison))
                return true;
        }

        return false;
    }

    public bool IsProcessExcluded(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        foreach (var policy in _protection)
        {
            if (policy.IsCriticalProcess(processName))
                return true;
        }

        return _rules.Processes.Contains(StripExe(Path.GetFileName(processName)));
    }

    public bool IsRegistryKeyExcluded(string keyPath)
    {
        foreach (var policy in _protection)
        {
            if (policy.IsProtectedRegistryKey(keyPath))
                return true;
        }

        return IsUserExcludedKey(keyPath);
    }

    public bool IsRegistryValueExcluded(string keyPath, string? valueName)
    {
        foreach (var policy in _protection)
        {
            if (policy.IsProtectedRegistryValue(keyPath, valueName))
                return true;
        }

        return IsUserExcludedKey(keyPath);
    }

    private bool IsUserExcludedKey(string keyPath)
    {
        var normalized = SettingsNormalizer.NormalizeRegistryKey(keyPath);
        if (normalized is null)
            return false;

        foreach (var key in _rules.RegistryKeys)
        {
            if (IsSameOrChild(normalized, key, '\\', '\\', StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsSameOrChild(string candidate, string parent, char separator, char altSeparator, StringComparison comparison)
    {
        if (!candidate.StartsWith(parent, comparison))
            return false;
        if (candidate.Length == parent.Length)
            return true;

        // Parent roots such as "C:\" already end with a separator.
        var lastOfParent = parent[^1];
        if (lastOfParent == separator || lastOfParent == altSeparator)
            return true;

        var next = candidate[parent.Length];
        return next == separator || next == altSeparator;
    }

    private static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Changed(SettingsSection.Exclusions))
            _rules = Rules.From(e.Current.Exclusions);
    }

    public void Dispose() => _settings.SettingsChanged -= OnSettingsChanged;

    private sealed record Rules(string[] Folders, FrozenSet<string> Extensions, string[] RegistryKeys, FrozenSet<string> Processes)
    {
        /// <summary>Span-keyed view so per-file extension checks don't allocate.</summary>
        public FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> ExtensionLookup { get; } = Extensions.GetAlternateLookup<ReadOnlySpan<char>>();

        public static Rules From(ExclusionSettings exclusions) => new(
            exclusions.Folders.ToArray(),
            exclusions.FileExtensions.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            exclusions.RegistryKeys.ToArray(),
            exclusions.Processes.Select(StripExe).ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }
}
