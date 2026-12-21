// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Uninstall;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

public class UninstallCommandTests
{
    private static InstalledApp App(Dictionary<string, string> data, AppPackageKind kind = AppPackageKind.Win32) =>
        new("id", "Test", null, null, null, null, null, null, kind, AppArchitecture.X64, false, data);

    [Fact]
    public void Msi_products_are_removed_with_msiexec_x()
    {
        var command = WindowsUninstaller.BuildCommand(App(new() { ["ProductCode"] = "{11111111-2222-3333-4444-555555555555}" }, AppPackageKind.Msi), silent: true);

        Assert.EndsWith("msiexec.exe", command!.Value.Exe, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/x {11111111-2222-3333-4444-555555555555} /qn /norestart", command.Value.Arguments);
    }

    [Fact]
    public void Msiexec_install_switch_in_uninstall_string_is_turned_into_uninstall()
    {
        var command = WindowsUninstaller.BuildCommand(App(new() { ["UninstallString"] = "MsiExec.exe /I{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}" }), silent: false);

        Assert.Equal("/x {AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}", command!.Value.Arguments);
    }

    [Fact]
    public void Quiet_string_is_preferred_only_in_silent_mode()
    {
        var data = new Dictionary<string, string>
        {
            ["UninstallString"] = "\"C:\\Program Files\\Foo\\unins000.exe\"",
            ["QuietUninstallString"] = "\"C:\\Program Files\\Foo\\unins000.exe\" /VERYSILENT",
        };

        Assert.Equal("/VERYSILENT", WindowsUninstaller.BuildCommand(App(data), silent: true)!.Value.Arguments);
        Assert.Equal(string.Empty, WindowsUninstaller.BuildCommand(App(data), silent: false)!.Value.Arguments);
    }

    [Theory]
    [InlineData("7-Zip 23.01 (x64)", "7-Zip")]
    [InlineData("Foo Studio 2024 64-bit", "Foo Studio")]
    [InlineData("Bar Player v2.3.1", "Bar Player")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++")]
    public void Display_names_are_normalized_for_matching(string displayName, string expected)
    {
        Assert.Equal(expected, WindowsLeftoverScanner.MatchProfile.CleanName(displayName));
    }

    [Theory]
    [InlineData("Acme Software, Inc.", "acme")]
    [InlineData("Contoso GmbH", "contoso")]
    [InlineData("Fabrikam Technologies Ltd.", "fabrikam")]
    public void Publisher_legal_suffixes_are_ignored(string publisher, string expected)
    {
        Assert.Equal(expected, WindowsLeftoverScanner.MatchProfile.CleanPublisher(publisher));
    }

    [Fact]
    public void Per_user_registrations_never_run_with_admin_rights()
    {
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var perUser = App(new() { ["RegistryKey"] = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Foo" });
        var machine = App(new() { ["RegistryKey"] = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Foo" });

        Assert.True(WindowsUninstaller.MustRunUnelevated(perUser, notepad));
        Assert.False(WindowsUninstaller.MustRunUnelevated(machine, notepad)); // System32 is admin-only
    }

    [Fact]
    public void Uninstallers_in_user_writable_folders_are_detected()
    {
        using var dir = new TempDirectory();
        var planted = dir.Combine("unins000.exe");
        File.WriteAllBytes(planted, [0x4D, 0x5A]);
        var machine = App(new() { ["RegistryKey"] = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Foo" });

        Assert.True(WindowsUninstaller.MustRunUnelevated(machine, planted));
    }

    [Fact]
    public async Task Installed_apps_can_be_enumerated_read_only()
    {
        var apps = await new WindowsUninstaller(NullLogger<WindowsUninstaller>.Instance).GetInstalledAppsAsync(includeSystemComponents: false);

        Assert.NotEmpty(apps);
        Assert.All(apps, a => Assert.False(string.IsNullOrWhiteSpace(a.DisplayName)));
        Assert.All(apps.Where(a => a.Kind is AppPackageKind.Win32 or AppPackageKind.Msi), a => Assert.True(a.PlatformData.ContainsKey("RegistryKey")));
    }
}

/// <summary>Leftover detection in a sandbox (folders) and a throwaway HKCU key (registry). Nothing real is scanned for deletion.</summary>
public sealed class LeftoverScannerTests : IDisposable
{
    private sealed class FakeUninstaller(params InstalledApp[] installed) : IPlatformUninstaller
    {
        public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledApp>>(installed);

        public Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app) => [];
    }

    private sealed class NoExclusions : IExclusionPolicy
    {
        public bool IsPathExcluded(string fullPath) => false;

        public bool ContainsExcludedPaths(string directory) => false;

        public bool IsProcessExcluded(string processName) => false;

        public bool IsRegistryKeyExcluded(string keyPath) => false;

        public bool IsRegistryValueExcluded(string keyPath, string? valueName) => false;
    }

    private readonly TempDirectory _dir = new();
    private readonly string _softwareKey = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly LeftoverLocations _locations;

    public LeftoverScannerTests()
    {
        _locations = new LeftoverLocations(
            [_dir.Combine("ProgramFiles"), _dir.Combine("AppData")],
            [_dir.Combine("StartMenu")],
            [$@"HKCU\{_softwareKey}"],
            ScanSystemRegistrations: false);

        Directory.CreateDirectory(_dir.Combine("ProgramFiles", "Contoso", "Photo Studio", "bin"));
        File.WriteAllBytes(_dir.Combine("ProgramFiles", "Contoso", "Photo Studio", "bin", "app.dll"), new byte[5000]);
        Directory.CreateDirectory(_dir.Combine("AppData", "PhotoStudio"));             // same name, no space
        File.WriteAllText(_dir.Combine("AppData", "PhotoStudio", "settings.json"), "{}");
        Directory.CreateDirectory(_dir.Combine("AppData", "Contoso", "Shared"));        // publisher folder used by another app
        Directory.CreateDirectory(_dir.Combine("AppData", "Microsoft", "Photo Studio")); // shared root: never claimed
        Directory.CreateDirectory(_dir.Combine("AppData", "Unrelated App"));
        Directory.CreateDirectory(_dir.Combine("StartMenu", "Photo Studio"));

        using var software = Registry.CurrentUser.CreateSubKey(_softwareKey);
        software.CreateSubKey(@"Contoso\Photo Studio").Dispose();
        software.CreateSubKey("Unrelated").Dispose();
    }

    private InstalledApp Target(string? installLocation = null) => new(
        "w32|x", "Photo Studio 3.2 (x64)", "Contoso, Inc.", "3.2", null, null,
        installLocation ?? _dir.Combine("ProgramFiles", "Contoso", "Photo Studio"),
        null, AppPackageKind.Win32, AppArchitecture.X64, false, new Dictionary<string, string>());

    [Fact]
    public async Task Finds_install_folder_name_matches_and_publisher_subkeys_but_never_shared_folders()
    {
        var other = new InstalledApp("w32|y", "Contoso Viewer", "Contoso Inc", "1.0", null, null, null, null, AppPackageKind.Win32, AppArchitecture.X64, false, new Dictionary<string, string>());
        var scanner = new WindowsLeftoverScanner(new FakeUninstaller(other), _locations);

        var leftovers = await scanner.ScanAsync(Target(), new NoExclusions());
        var paths = leftovers.Select(l => l.Artifact.Location).ToList();

        Assert.Contains(_dir.Combine("ProgramFiles", "Contoso", "Photo Studio"), paths);
        Assert.Contains(_dir.Combine("AppData", "PhotoStudio"), paths);
        Assert.Contains(_dir.Combine("StartMenu", "Photo Studio"), paths);
        Assert.Contains($@"HKCU\{_softwareKey}\Contoso\Photo Studio", paths);
        Assert.All(leftovers.Where(l => l.Artifact.Location.Contains("Photo", StringComparison.OrdinalIgnoreCase)), l => Assert.Equal(LeftoverConfidence.High, l.Confidence));

        // Another Contoso app is still installed: the publisher folder/key must not be claimed.
        Assert.DoesNotContain(_dir.Combine("AppData", "Contoso"), paths);
        Assert.DoesNotContain($@"HKCU\{_softwareKey}\Contoso", paths);
        Assert.DoesNotContain(paths, p => p.Contains("Microsoft", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("Unrelated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Exclusive_publisher_folder_is_offered_with_medium_confidence()
    {
        var scanner = new WindowsLeftoverScanner(new FakeUninstaller(), _locations);

        var leftovers = await scanner.ScanAsync(Target(), new NoExclusions());

        var publisher = Assert.Single(leftovers, l => l.Artifact.Location == _dir.Combine("AppData", "Contoso"));
        Assert.Equal(LeftoverConfidence.Medium, publisher.Confidence);
    }

    [Fact]
    public async Task Bogus_install_locations_such_as_a_drive_root_are_ignored()
    {
        var scanner = new WindowsLeftoverScanner(new FakeUninstaller(), _locations);

        var leftovers = await scanner.ScanAsync(Target(installLocation: Path.GetPathRoot(_dir.Path)), new NoExclusions());

        Assert.DoesNotContain(leftovers, l => l.Artifact.Location == Path.GetPathRoot(_dir.Path));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_softwareKey, throwOnMissingSubKey: false);
        using (var parent = Registry.CurrentUser.OpenSubKey(@"Software\ZeloraTune.Tests", writable: true))
        {
            if (parent is { SubKeyCount: 0, ValueCount: 0 })
                Registry.CurrentUser.DeleteSubKey(@"Software\ZeloraTune.Tests", throwOnMissingSubKey: false);
        }

        _dir.Dispose();
    }
}
