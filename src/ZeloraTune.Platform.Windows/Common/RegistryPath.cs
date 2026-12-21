// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Win32;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Parses <c>HKLM\Software\Vendor</c>-style paths (long or short hive names) and opens them in the native view,
/// so <c>WOW6432Node</c> appears exactly where the path says and is never redirected implicitly.
/// </summary>
internal static class RegistryPath
{
    public static RegistryView NativeView => Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;

    public static bool TryParse(string path, out RegistryHive hive, out string subKey)
    {
        hive = default;
        subKey = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var trimmed = path.Trim().TrimEnd('\\');
        var separator = trimmed.IndexOf('\\', StringComparison.Ordinal);
        var hiveName = separator < 0 ? trimmed : trimmed[..separator];
        subKey = separator < 0 ? string.Empty : trimmed[(separator + 1)..];

        RegistryHive? parsed = hiveName.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
            "HKCR" or "HKEY_CLASSES_ROOT" => RegistryHive.ClassesRoot,
            "HKU" or "HKEY_USERS" => RegistryHive.Users,
            "HKCC" or "HKEY_CURRENT_CONFIG" => RegistryHive.CurrentConfig,
            _ => null,
        };
        if (parsed is null)
            return false;
        hive = parsed.Value;
        return true;
    }

    public static string ShortName(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => "HKLM",
        RegistryHive.CurrentUser => "HKCU",
        RegistryHive.ClassesRoot => "HKCR",
        RegistryHive.Users => "HKU",
        RegistryHive.CurrentConfig => "HKCC",
        _ => hive.ToString(),
    };

    public static string Combine(RegistryHive hive, string subKey) => $"{ShortName(hive)}\\{subKey}";

    /// <summary>Opens the key or returns <c>null</c> if it (or the hive) does not exist.</summary>
    public static RegistryKey? Open(string path, bool writable = false)
    {
        if (!TryParse(path, out var hive, out var subKey))
            return null;
        var root = RegistryKey.OpenBaseKey(hive, NativeView);
        if (subKey.Length == 0)
            return root;
        var key = root.OpenSubKey(subKey, writable);
        root.Dispose();
        return key;
    }
}
