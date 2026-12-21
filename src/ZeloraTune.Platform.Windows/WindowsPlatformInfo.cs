// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.Platform.Windows;

public sealed class WindowsPlatformInfo : IPlatformInfo
{
    private readonly Lazy<string> _description = new(BuildDescription);
    private readonly Lazy<bool> _isElevated = new(CheckElevation);

    public OperatingSystemFamily Family => OperatingSystemFamily.Windows;

    public string OsDescription => _description.Value;

    public Architecture OsArchitecture => RuntimeInformation.OSArchitecture;

    public bool IsElevated => _isElevated.Value;

    private static bool CheckElevation()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>"Windows 11 Pro 25H2 (build 26300)".</summary>
    private static string BuildDescription()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName") as string ?? "Windows";
            var displayVersion = key?.GetValue("DisplayVersion") as string;
            var buildText = key?.GetValue("CurrentBuildNumber") as string ?? Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);

            // ProductName still says "Windows 10" on Windows 11; build 22000+ is Windows 11.
            if (int.TryParse(buildText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var build) && build >= 22000)
                product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);

            return displayVersion is null ? $"{product} (build {buildText})" : $"{product} {displayVersion} (build {buildText})";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return RuntimeInformation.OSDescription;
        }
    }
}
