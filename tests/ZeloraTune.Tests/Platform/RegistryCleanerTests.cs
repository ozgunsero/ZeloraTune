// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.RegistryCare;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Uninstall;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

/// <summary>Excludes the keys/values listed; everything else (the throwaway test key) is fair game.</summary>
internal sealed class ListExclusions(params string[] excludedKeys) : IExclusionPolicy
{
    public bool IsPathExcluded(string fullPath) => false;

    public bool ContainsExcludedPaths(string directory) => false;

    public bool IsProcessExcluded(string processName) => false;

    public bool IsRegistryKeyExcluded(string keyPath) => excludedKeys.Contains(keyPath, StringComparer.OrdinalIgnoreCase);

    public bool IsRegistryValueExcluded(string keyPath, string? valueName) => IsRegistryKeyExcluded(keyPath);
}

public class PathProbeTests
{
    [Fact]
    public void Only_a_definite_not_found_on_a_local_drive_counts_as_missing()
    {
        using var dir = new TempDirectory();
        var file = dir.Combine("present.dll");
        File.WriteAllBytes(file, [1]);

        Assert.Equal(PathState.Exists, PathProbe.Check(file, wow64: false));
        Assert.Equal(PathState.Exists, PathProbe.Check($"\"{file}\"", wow64: false));
        Assert.Equal(PathState.Missing, PathProbe.Check(dir.Combine("gone.dll"), wow64: false));
        Assert.Equal(PathState.Missing, PathProbe.Check(dir.Combine("gone", "deeper", "x.exe"), wow64: false));
        Assert.Equal(PathState.Unknown, PathProbe.Check("relative.dll", wow64: false));
        Assert.Equal(PathState.Unknown, PathProbe.Check(@"\\server\share\app.exe", wow64: false));
        Assert.Equal(PathState.Unknown, PathProbe.Check(string.Empty, wow64: false));

        var free = "DEFGHIJKLMNOPQRSTUVWXYZ".Select(c => $@"{c}:\").FirstOrDefault(r => !Directory.Exists(r));
        if (free is not null)
            Assert.Equal(PathState.Unknown, PathProbe.Check(free + @"Apps\app.exe", wow64: false)); // unplugged drive ≠ missing
    }

    [Fact]
    public void Commands_and_32_bit_views_are_resolved_like_the_program_would()
    {
        using var dir = new TempDirectory();
        Assert.Equal(PathState.Missing, PathProbe.CheckCommand($"\"{dir.Combine("tray.exe")}\" /min", wow64: false).State);
        Assert.Equal(PathState.Exists, PathProbe.CheckCommand(@"%SystemRoot%\System32\notepad.exe %1", wow64: false).State);

        if (Environment.Is64BitOperatingSystem)
        {
            // In WOW6432Node, System32 means SysWOW64 and %ProgramFiles% means Program Files (x86).
            Assert.Equal(PathState.Exists, PathProbe.Check(@"%SystemRoot%\System32\kernel32.dll", wow64: true));
            Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), PathProbe.Expand(@"%ProgramFiles%\App", wow64: true), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Msi_product_codes_are_packed_like_windows_installer_does()
    {
        Assert.Equal("68AB67CA7DA73301B744CAF070E41400", MsiGuid.Pack("{AC76BA86-7AD7-1033-7B44-AC0F074E4100}"));
        Assert.Null(MsiGuid.Pack("not a guid"));
    }
}

/// <summary>The registry cleaner on a throwaway HKCU key laid out like the real locations.</summary>
public sealed class RegistryCleanerTests : IDisposable
{
    private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly TempDirectory _dir = new();

    private string Key(string relative) => $@"HKCU\{_root}\{relative}";

    private void Set(string relative, string name, object value)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_root}\{relative}");
        key.SetValue(name, value);
    }

    private RegistryCleanerLocations Locations() => new(
        [Key("SharedDLLs")], [Key("Uninstall")], [Key("App Paths")], [Key("Run")], [Key("MuiCache")], [Key("Folders")],
        [Key("Installer\\Products")], [Key("Classes")], [Key("CLSID")], Key("FirewallRules"), null);

    [Fact]
    public async Task Finds_entries_pointing_at_missing_files_and_nothing_else()
    {
        var ok = _dir.Combine("ok.exe");
        File.WriteAllBytes(ok, [0x4D, 0x5A]);
        var gone = _dir.Combine("gone");

        Set("SharedDLLs", ok, 1);
        Set("SharedDLLs", $@"{gone}\shared.dll", 1);
        Set("Uninstall\\Broken", "DisplayName", "Broken App");
        Set("Uninstall\\Broken", "UninstallString", $"\"{gone}\\unins000.exe\"");
        Set("Uninstall\\Broken", "InstallLocation", gone);
        Set("Uninstall\\FolderStillThere", "DisplayName", "Half Removed");
        Set("Uninstall\\FolderStillThere", "UninstallString", $"\"{gone}\\unins001.exe\"");
        Set("Uninstall\\FolderStillThere", "InstallLocation", _dir.Path); // folder exists: kept
        Set("Uninstall\\Working", "DisplayName", "Working App");
        Set("Uninstall\\Working", "UninstallString", ok);
        Set("App Paths\\gone.exe", string.Empty, $@"{gone}\gone.exe");
        Set("App Paths\\ok.exe", string.Empty, ok);
        Set("App Paths\\excluded.exe", string.Empty, $@"{gone}\excluded.exe");
        Set("Run", "Gone", $"\"{gone}\\tray.exe\" /min");
        Set("Run", "Ok", $"\"{ok}\"");
        Set("Run", "Relative", "relative.exe --start"); // cannot be judged: kept
        Set("MuiCache", $@"{gone}\app.exe.FriendlyAppName", "Gone App");
        Set("MuiCache", $"{ok}.FriendlyAppName", "Ok");
        Set("MuiCache", "@%SystemRoot%\\system32\\shell32.dll,-1", "x");
        Set("Folders", $@"{gone}\", string.Empty);
        Set("Folders", $@"{_dir.Path}\", string.Empty);
        Set("Classes\\Vendor.Document\\shell\\open\\command", string.Empty, $"\"{gone}\\viewer.exe\" \"%1\"");
        Set("Classes\\Mixed.Document\\shell\\open\\command", string.Empty, $"\"{gone}\\viewer.exe\" \"%1\"");
        Set("Classes\\Mixed.Document\\shell\\edit\\command", string.Empty, $"\"{ok}\" \"%1\""); // one verb still works: kept
        Set("Classes\\.vdoc", string.Empty, "Vendor.Document"); // extension keys are never touched
        Set("Classes\\Applications\\viewer.exe\\shell\\open\\command", string.Empty, $"\"{gone}\\viewer.exe\" \"%1\"");
        Set("CLSID\\{11111111-0000-0000-0000-000000000001}\\InprocServer32", string.Empty, $@"{gone}\ext.dll");
        Set("CLSID\\{11111111-0000-0000-0000-000000000002}\\InprocServer32", string.Empty, "mscoree.dll"); // relative: kept
        Set("FirewallRules", "{RULE-1}", $"v2.31|Action=Allow|Active=TRUE|Dir=In|App={gone}\\server.exe|Name=Gone Server|");
        Set("FirewallRules", "{RULE-2}", $"v2.31|Action=Allow|Active=TRUE|Dir=In|App={ok}|Name=Ok|");

        var cleaner = new WindowsRegistryCleaner(Locations());
        var issues = await cleaner.ScanAsync(cleaner.Categories.Select(c => c.Category).ToHashSet(), new ListExclusions(Key("App Paths\\excluded.exe")));
        var found = issues.Select(i => (i.Category, i.Artifact.ToString())).ToHashSet();

        Assert.Equal(
            new HashSet<(RegistryIssueCategory, string)>
            {
                (RegistryIssueCategory.SharedDlls, new ArtifactReference(ArtifactKind.RegistryValue, Key("SharedDLLs"), $@"{gone}\shared.dll").ToString()),
                (RegistryIssueCategory.ObsoleteSoftware, new ArtifactReference(ArtifactKind.RegistryKey, Key("Uninstall\\Broken")).ToString()),
                (RegistryIssueCategory.AppPaths, new ArtifactReference(ArtifactKind.RegistryKey, Key("App Paths\\gone.exe")).ToString()),
                (RegistryIssueCategory.StartupEntries, new ArtifactReference(ArtifactKind.RegistryValue, Key("Run"), "Gone").ToString()),
                (RegistryIssueCategory.MuiCache, new ArtifactReference(ArtifactKind.RegistryValue, Key("MuiCache"), $@"{gone}\app.exe.FriendlyAppName").ToString()),
                (RegistryIssueCategory.InstallerFolders, new ArtifactReference(ArtifactKind.RegistryValue, Key("Folders"), $@"{gone}\").ToString()),
                (RegistryIssueCategory.FileAssociations, new ArtifactReference(ArtifactKind.RegistryKey, Key("Classes\\Vendor.Document")).ToString()),
                (RegistryIssueCategory.FileAssociations, new ArtifactReference(ArtifactKind.RegistryKey, Key("Classes\\Applications\\viewer.exe")).ToString()),
                (RegistryIssueCategory.ComClasses, new ArtifactReference(ArtifactKind.RegistryKey, Key("CLSID\\{11111111-0000-0000-0000-000000000001}")).ToString()),
                (RegistryIssueCategory.FirewallRules, new ArtifactReference(ArtifactKind.FirewallRule, Key("FirewallRules"), "{RULE-1}").ToString()),
            },
            found);
        Assert.Contains(issues, i => i.Problem.Key == "Registry.Problem.ObsoleteSoftware" && Equals(i.Problem.Args[0], "Broken App"));
        Assert.Contains(issues, i => i.Problem.Key == "Registry.Problem.FirewallRule" && Equals(i.Problem.Args[0], "Gone Server"));
    }

    [Fact]
    public async Task Only_selected_categories_are_scanned_and_cancellation_is_honoured()
    {
        Set("Run", "Gone", $"\"{_dir.Combine("gone", "tray.exe")}\"");
        Set("App Paths\\gone.exe", string.Empty, _dir.Combine("gone", "gone.exe"));
        var cleaner = new WindowsRegistryCleaner(Locations());

        var issues = await cleaner.ScanAsync(new HashSet<RegistryIssueCategory> { RegistryIssueCategory.StartupEntries }, new ListExclusions());

        Assert.Equal(RegistryIssueCategory.StartupEntries, Assert.Single(issues).Category);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleaner.ScanAsync(new HashSet<RegistryIssueCategory> { RegistryIssueCategory.AppPaths }, new ListExclusions(), cancellationToken: cancelled.Token));
    }

    [Fact]
    public void Preview_shows_values_and_sub_keys_for_review()
    {
        Set("Vendor\\App", string.Empty, "default text");
        Set("Vendor\\App", "Count", 42);
        Set("Vendor\\App", "Paths", new[] { "a", "b" });
        Set("Vendor\\App", "Blob", new byte[] { 0xDE, 0xAD });
        Set("Vendor\\App\\Sub", "x", "y");

        var preview = new WindowsRegistryBrowser().Preview(Key("Vendor\\App"));

        Assert.True(preview.Exists);
        Assert.Equal(1, preview.SubKeyCount);
        Assert.Equal(string.Empty, preview.Values[0].Name); // default value first
        Assert.Contains(preview.Values, v => v is { Name: "Count", Kind: "REG_DWORD" } && v.Data.Contains("(42)", StringComparison.Ordinal));
        Assert.Contains(preview.Values, v => v is { Name: "Paths", Data: "a | b" });
        Assert.Contains(preview.Values, v => v is { Name: "Blob", Kind: "REG_BINARY", Data: "DE AD" });
        Assert.False(new WindowsRegistryBrowser().Preview(Key("Nope")).Exists);
    }

    public void Dispose()
    {
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        _dir.Dispose();
    }
}

/// <summary>Force uninstall analysis: Windows Installer records and processes running from the program's folder.</summary>
public sealed class ForceUninstallerTests : IDisposable
{
    private const string ProductCode = "{AC76BA86-7AD7-1033-7B44-AC0F074E4100}";
    private const string Packed = "68AB67CA7DA73301B744CAF070E41400";
    private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly TempDirectory _dir = new();

    private sealed class NoLeftovers : IPlatformLeftoverScanner
    {
        public Task<IReadOnlyList<Leftover>> ScanAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Leftover>>([]);
    }

    private string Key(string relative) => $@"HKCU\{_root}\{relative}";

    private void Create(string relative, string? value = null)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_root}\{relative}");
        if (value is not null)
            key.SetValue(value, string.Empty);
    }

    private sealed class NoUninstaller : IPlatformUninstaller
    {
        public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledApp>>([]);

        public Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app) => [];
    }

    private WindowsForceUninstaller Create() => new(
        new NoUninstaller(),
        new NoLeftovers(),
        new WindowsProtectionPolicy(new DefaultAppPaths()),
        new ForceUninstallLocations([Key("Products")], [Key("Features")], [Key("UpgradeCodes")], [Key("UserData")], _dir.Combine("Packages")),
        NullLogger<WindowsForceUninstaller>.Instance);

    private static InstalledApp App(string? installLocation, Dictionary<string, string> data) =>
        new("id", "Force Demo App", "Demo Vendor", "1.0", null, null, installLocation, null, AppPackageKind.Msi, AppArchitecture.X64, false, data);

    [Fact]
    public async Task Windows_installer_registration_of_an_msi_product_is_found()
    {
        Create($@"Products\{Packed}");
        Create($@"Features\{Packed}");
        Create($@"UserData\S-1-5-18\Products\{Packed}");
        Create(@"UserData\S-1-5-18\Products\00000000000000000000000000000000"); // another product
        Create(@"UpgradeCodes\Only", Packed);
        Create(@"UpgradeCodes\Shared", Packed);
        Create(@"UpgradeCodes\Shared", "11111111111111111111111111111111");

        var analysis = await Create().AnalyzeAsync(App(null, new() { ["ProductCode"] = ProductCode }), new ListExclusions());

        Assert.Equal(
            new[]
            {
                new ArtifactReference(ArtifactKind.RegistryKey, Key($@"Features\{Packed}")),
                new ArtifactReference(ArtifactKind.RegistryKey, Key($@"Products\{Packed}")),
                new ArtifactReference(ArtifactKind.RegistryKey, Key(@"UpgradeCodes\Only")),
                new ArtifactReference(ArtifactKind.RegistryValue, Key(@"UpgradeCodes\Shared"), Packed),
                new ArtifactReference(ArtifactKind.RegistryKey, Key($@"UserData\S-1-5-18\Products\{Packed}")),
            }.Select(a => a.ToString()).Order(),
            analysis.Items.Select(i => i.Artifact.ToString()).Order());
        Assert.All(analysis.Items, i => Assert.Equal(LeftoverConfidence.High, i.Confidence));
    }

    [Fact]
    public async Task Processes_running_from_the_program_folder_are_listed_and_can_be_ended()
    {
        var folder = _dir.Combine("Force Demo App");
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "forcedemo.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
        using var running = Process.Start(new ProcessStartInfo(exe, "/d /c ping -n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var forced = Create();
            var analysis = await forced.AnalyzeAsync(App(folder, []), new ListExclusions());

            var process = Assert.Single(analysis.Processes);
            Assert.Equal(running.Id, process.ProcessId);
            Assert.Equal(exe, process.Path, ignoreCase: true);

            var result = Assert.Single(await forced.EndProcessesAsync(analysis.Processes));
            Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
            Assert.True(running.HasExited);
        }
        finally
        {
            if (!running.HasExited)
                running.Kill(entireProcessTree: true);
        }
    }

    public void Dispose()
    {
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        _dir.Dispose();
    }
}
