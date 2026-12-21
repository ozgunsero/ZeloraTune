// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Platform.Windows.RegistryCare;

/// <summary>Read-only key previews for the review screens, and "open in Registry Editor".</summary>
public sealed class WindowsRegistryBrowser : IPlatformRegistryBrowser
{
    private const int MaxDataLength = 300;
    private const int MaxBinaryBytes = 48;
    private const string RegeditLastKey = @"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit";

    public RegistryKeyPreview Preview(string keyPath, int maxValues = 64)
    {
        try
        {
            using var key = RegistryPath.Open(keyPath);
            if (key is null)
                return new RegistryKeyPreview(keyPath, false, 0, [], false);

            var names = key.GetValueNames().OrderBy(n => n.Length == 0 ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
            var values = names.Take(maxValues).Select(n => Describe(key, n)).ToArray();
            return new RegistryKeyPreview(keyPath, true, key.SubKeyCount, values, names.Length > maxValues);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return new RegistryKeyPreview(keyPath, true, 0, [], false);
        }
    }

    public bool OpenInEditor(string keyPath)
    {
        // Registry Editor opens at the key stored as "LastKey" (in its long, "Computer\HKEY_…" form).
        if (RegistryProtection.Canonical(keyPath) is null || !RegistryPath.TryParse(keyPath, out var hive, out var subKey))
            return false;
        var longHive = hive switch
        {
            RegistryHive.LocalMachine => "HKEY_LOCAL_MACHINE",
            RegistryHive.CurrentUser => "HKEY_CURRENT_USER",
            RegistryHive.ClassesRoot => "HKEY_CLASSES_ROOT",
            RegistryHive.Users => "HKEY_USERS",
            _ => "HKEY_CURRENT_CONFIG",
        };
        try
        {
            using (var settings = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegeditLastKey, writable: true))
                settings.SetValue("LastKey", subKey.Length == 0 ? $@"Computer\{longHive}" : $@"Computer\{longHive}\{subKey}");
            var regedit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "regedit.exe");
            using var process = Process.Start(new ProcessStartInfo(regedit, "/m") { UseShellExecute = false });
            return process is not null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static RegistryValueInfo Describe(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var data = value switch
        {
            null => string.Empty,
            string text => text,
            string[] lines => string.Join(" | ", lines),
            int number => string.Create(CultureInfo.InvariantCulture, $"0x{number:X8} ({unchecked((uint)number)})"),
            long number => string.Create(CultureInfo.InvariantCulture, $"0x{number:X16} ({number})"),
            byte[] bytes => string.Join(' ', Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, MaxBinaryBytes))).Chunk(2).Select(c => new string(c)))
                            + (bytes.Length > MaxBinaryBytes ? " …" : string.Empty),
            _ => value.ToString() ?? string.Empty,
        };
        if (data.Length > MaxDataLength)
            data = data[..MaxDataLength] + " …";
        var type = kind switch
        {
            RegistryValueKind.String => "REG_SZ",
            RegistryValueKind.ExpandString => "REG_EXPAND_SZ",
            RegistryValueKind.MultiString => "REG_MULTI_SZ",
            RegistryValueKind.DWord => "REG_DWORD",
            RegistryValueKind.QWord => "REG_QWORD",
            RegistryValueKind.Binary => "REG_BINARY",
            RegistryValueKind.None => "REG_NONE",
            _ => kind.ToString(),
        };
        return new RegistryValueInfo(name, type, data);
    }
}
