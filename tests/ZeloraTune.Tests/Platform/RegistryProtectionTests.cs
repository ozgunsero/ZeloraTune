// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Tests.Platform;

/// <summary>The registry safety net: structural and system keys can never be deleted, whatever a scanner proposes.</summary>
public class RegistryProtectionTests
{
    [Theory]
    // Hive roots and keys directly under a hive.
    [InlineData(@"HKLM", true)]
    [InlineData(@"HKLM\SOFTWARE", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software", true)]
    [InlineData(@"HKCU\Control Panel", true)]
    // Sealed system trees, in any spelling and registry view.
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", true)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Fonts", true)]
    [InlineData(@"HKCU\Software\Policies\Vendor", true)]
    [InlineData(@"HKCR\Interface\{00000000-0000-0000-C000-000000000046}", true)]
    // Structural keys stay, their entries may go.
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{1234}", false)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\tool.exe", false)]
    [InlineData(@"HKLM\SOFTWARE\Classes", true)]
    [InlineData(@"HKCR\CLSID", true)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Classes\CLSID", true)]
    [InlineData(@"HKCR\CLSID\{DEADBEEF-0000-0000-0000-000000000000}", false)]
    [InlineData(@"HKCU\Software\Classes\.txt", true)]
    [InlineData(@"HKCU\Software\Classes\Vendor.Document", false)]
    [InlineData(@"HKCR\exefile\shell\open\command", true)]
    [InlineData(@"HKCR\Directory\shell", true)]
    [InlineData(@"HKCR\Directory\shell\VendorScan", false)]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Products", true)]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Products\68AB67CA7DA73301B744CAF070E41400", false)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\68AB67CA7DA73301B744CAF070E41400", false)]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\Run", true)]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\CLSID", true)]
    // Microsoft's own product keys are never claimed; vendors' keys are.
    [InlineData(@"HKCU\Software\Microsoft\Office", true)]
    [InlineData(@"HKCU\Software\Vendor", false)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Vendor\App", false)]
    // Unknown hive: refused.
    [InlineData(@"HKXX\Software\Vendor", true)]
    public void Keys(string key, bool isProtected) => Assert.Equal(isProtected, RegistryProtection.IsProtectedKey(key));

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false)]          // a Run entry may go
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", false)]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", false)] // the one exception
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts", true)]
    public void Values(string key, bool isProtected) => Assert.Equal(isProtected, RegistryProtection.IsProtectedValue(key, "Name"));
}
