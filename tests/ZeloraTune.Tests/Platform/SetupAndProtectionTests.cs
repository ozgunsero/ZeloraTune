// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Startup;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Setup;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

public class SetupAndProtectionTests
{
    [Fact]
    public void Protected_folder_acl_admits_only_system_and_administrators()
    {
        var security = ProtectedDirectory.CreateSecurity();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();

        Assert.True(security.AreAccessRulesProtected); // nothing inherited from %ProgramData%
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), security.GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(2, rules.Count);
        Assert.All(rules, r => Assert.True(
            r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)) ||
            r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null))));
    }

    [Fact]
    public void Only_administrators_or_system_count_as_trusted_owners()
    {
        using var me = WindowsIdentity.GetCurrent();

        Assert.True(ProtectedDirectory.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.True(ProtectedDirectory.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.False(ProtectedDirectory.IsTrustedOwner(me.User));               // a squatter owns what they create
        Assert.False(ProtectedDirectory.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
        Assert.False(ProtectedDirectory.IsTrustedOwner(null));
    }

    [Fact]
    public void A_folder_created_by_a_standard_user_is_refused()
    {
        if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            return; // elevated test runs own the folder legitimately

        using var dir = new TempDirectory();
        var squatted = dir.Combine("ZeloraTune");
        Directory.CreateDirectory(squatted);

        Assert.Throws<UntrustedDirectoryException>(() => ProtectedDirectory.Ensure(squatted));
    }

    [Fact]
    public void Mode_is_installed_in_program_files_portable_with_a_data_folder_and_unknown_otherwise()
    {
        using var dir = new TempDirectory();
        var exe = dir.Combine(WindowsInstallation.ExecutableName);

        Assert.Equal(InstallationMode.Installed, WindowsInstallation.Detect(WindowsInstallation.InstalledExecutable));
        Assert.Null(WindowsInstallation.Detect(exe)); // first run of a download → setup screen

        Directory.CreateDirectory(WindowsInstallation.PortableDataDirectoryFor(exe));
        Assert.Equal(InstallationMode.Portable, WindowsInstallation.Detect(exe));
        Assert.Equal(dir.Combine("ZeloraTune.Data"), WindowsInstallation.PortableDataDirectoryFor(exe));
    }

    [Fact]
    public void Install_folders_must_be_real_sub_folders_on_a_fixed_drive()
    {
        using var dir = new TempDirectory();
        var paths = new DefaultAppPaths(dir.Combine("r"), dir.Combine("l"), dir.Combine("x"));
        var installation = new WindowsInstallation(new WindowsTaskScheduler(paths), new WindowsAutoLaunch(paths, NullLogger<WindowsAutoLaunch>.Instance), paths, NullLogger<WindowsInstallation>.Instance);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;

        Assert.Null(installation.ValidateInstallDirectory(Path.Combine(programFiles, "Zelora Tune")));
        Assert.Null(installation.ValidateInstallDirectory(Path.Combine(system, "Apps", "Zelora Tune")));
        Assert.Equal("Setup.PathIsDriveRoot", installation.ValidateInstallDirectory(system));
        Assert.Equal("Setup.PathIsSystemFolder", installation.ValidateInstallDirectory(programFiles));
        Assert.Equal("Setup.PathIsSystemFolder", installation.ValidateInstallDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Zelora")));
        Assert.Equal("Setup.InvalidPath", installation.ValidateInstallDirectory(@"Apps\Zelora Tune"));
        Assert.Equal("Setup.InvalidPath", installation.ValidateInstallDirectory(@"\\server\share\Zelora")); // network share
        Assert.Equal(Path.Combine(programFiles, "Zelora Tune"), installation.DefaultInstallDirectory);
    }

    private static MemoryStream Payload(params (string Name, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void Install_layout_is_unpacked_and_an_update_removes_only_what_it_laid_out_before()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.Combine("user-notes.txt"), "not ours");

        using (var v1 = Payload(("ZeloraTune.exe", "v1"), ("ZeloraTune.dll", "v1"), ("Locales/tr-TR.json", "{}"), ("old-only.dll", "v1")))
            Assert.Equal(8, WindowsInstallation.LayOut(v1, dir.Path));

        Assert.Equal("v1", File.ReadAllText(dir.Combine("ZeloraTune.exe")));
        Assert.True(File.Exists(dir.Combine("Locales", "tr-TR.json")));
        Assert.Contains(Path.Combine("Locales", "tr-TR.json"), File.ReadAllLines(dir.Combine(WindowsInstallation.ManifestFileName)));

        using (var v2 = Payload(("ZeloraTune.exe", "v2"), ("ZeloraTune.dll", "v2"), ("Locales/tr-TR.json", "{}")))
            WindowsInstallation.LayOut(v2, dir.Path);

        Assert.Equal("v2", File.ReadAllText(dir.Combine("ZeloraTune.exe")));
        Assert.False(File.Exists(dir.Combine("old-only.dll")));      // laid out by v1, no longer shipped
        Assert.True(File.Exists(dir.Combine("user-notes.txt")));     // never ours: untouched
        Assert.Empty(Directory.GetFiles(dir.Path, "*.new", SearchOption.AllDirectories));
    }

    [Fact]
    public void Install_layout_never_writes_outside_the_program_folder()
    {
        using var dir = new TempDirectory();
        var target = dir.Combine("Program");
        Directory.CreateDirectory(target);

        using var evil = Payload(("../escaped.txt", "x"));
        Assert.Throws<InvalidDataException>(() => WindowsInstallation.LayOut(evil, target));
        Assert.False(File.Exists(dir.Combine("escaped.txt")));
    }
}
