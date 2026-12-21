// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Platform;
using ZeloraTune.Infrastructure.Settings;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Settings;

public class SettingsExclusionPolicyTests
{
    private sealed class FakeProtection : IPlatformProtectionPolicy
    {
        public bool IsProtectedPath(string fullPath) => fullPath.StartsWith(@"C:\Windows\System32", StringComparison.OrdinalIgnoreCase);

        public bool ContainsProtectedPath(string directory) => @"C:\Windows\System32".StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase);

        public bool IsCriticalProcess(string processName) => processName.Equals("csrss", StringComparison.OrdinalIgnoreCase);

        public bool IsProtectedRegistryKey(string keyPath) => keyPath.StartsWith(@"HKLM\SYSTEM", StringComparison.OrdinalIgnoreCase);

        public bool IsProtectedRegistryValue(string keyPath, string? valueName) => IsProtectedRegistryKey(keyPath);
    }

    private static async Task<(JsonSettingsService Settings, SettingsExclusionPolicy Policy)> CreateAsync(TempDirectory dir)
    {
        var settings = TestFactory.CreateSettings(dir);
        await settings.LoadAsync();
        await settings.UpdateAsync(s =>
        {
            s.Exclusions.Folders = [@"C:\Work\Projects"];
            s.Exclusions.FileExtensions = ["psd"];
            s.Exclusions.Processes = ["obs64.exe", "Microsoft.Photos"];
            s.Exclusions.RegistryKeys = [@"HKEY_CURRENT_USER\Software\Keep"];
        });
        return (settings, new SettingsExclusionPolicy(settings, [new FakeProtection()]));
    }

    [Theory]
    [InlineData(@"C:\Work\Projects", true)]
    [InlineData(@"C:\Work\Projects\a\b.txt", true)]
    [InlineData(@"c:\work\projects\x", true)]
    [InlineData(@"C:\Work\ProjectsOld\x.txt", false)]
    [InlineData(@"D:\Art\poster.PSD", true)]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts", true)]
    [InlineData(@"C:\Temp\file.tmp", false)]
    public async Task Paths(string path, bool excluded)
    {
        using var dir = new TempDirectory();
        var (settings, policy) = await CreateAsync(dir);
        using (settings)
        using (policy)
        {
            Assert.Equal(excluded, policy.IsPathExcluded(path));
        }
    }

    [Theory]
    [InlineData("obs64", true)]
    [InlineData("OBS64.exe", true)]
    [InlineData("Microsoft.Photos", true)]
    [InlineData("Microsoft.Photos.exe", true)]
    [InlineData("csrss", true)]
    [InlineData("notepad", false)]
    public async Task Processes(string name, bool excluded)
    {
        using var dir = new TempDirectory();
        var (settings, policy) = await CreateAsync(dir);
        using (settings)
        using (policy)
        {
            Assert.Equal(excluded, policy.IsProcessExcluded(name));
        }
    }

    [Theory]
    [InlineData(@"HKCU\Software\Keep", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Keep\Sub", true)]
    [InlineData(@"HKCU\Software\Keeper", false)]
    [InlineData(@"HKLM\Software\Keep", false)]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\x", true)] // platform protection
    public async Task RegistryKeys(string key, bool excluded)
    {
        using var dir = new TempDirectory();
        var (settings, policy) = await CreateAsync(dir);
        using (settings)
        using (policy)
        {
            Assert.Equal(excluded, policy.IsRegistryKeyExcluded(key));
            Assert.Equal(excluded, policy.IsRegistryValueExcluded(key, "Value"));
        }
    }

    [Theory]
    [InlineData(@"C:\Work", true)]                  // contains an excluded folder
    [InlineData(@"C:\Work\Projects\Sub", false)]   // inside (IsPathExcluded covers it), contains nothing
    [InlineData(@"C:\Windows", true)]               // contains a protected folder
    [InlineData(@"D:\Games", false)]
    public async Task Directories_containing_excluded_paths(string directory, bool expected)
    {
        using var dir = new TempDirectory();
        var (settings, policy) = await CreateAsync(dir);
        using (settings)
        using (policy)
        {
            Assert.Equal(expected, policy.ContainsExcludedPaths(directory));
        }
    }

    [Fact]
    public async Task Rules_refresh_when_exclusions_change()
    {
        using var dir = new TempDirectory();
        var (settings, policy) = await CreateAsync(dir);
        using (settings)
        using (policy)
        {
            Assert.False(policy.IsPathExcluded(@"E:\Media\movie.mkv"));
            await settings.UpdateAsync(s => s.Exclusions.Folders.Add(@"E:\Media"));
            Assert.True(policy.IsPathExcluded(@"E:\Media\movie.mkv"));
        }
    }
}
