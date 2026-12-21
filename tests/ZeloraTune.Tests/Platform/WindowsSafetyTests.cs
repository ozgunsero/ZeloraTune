// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Files;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

public class WindowsProtectionPolicyTests
{
    private static readonly WindowsProtectionPolicy Policy = new(new DefaultAppPaths());

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static TheoryData<string, bool> Paths() => new()
    {
        { Path.Combine(Windows, "System32", "drivers", "etc", "hosts"), true },
        { Path.Combine(Windows, "WinSxS", "x"), true },
        { Path.Combine(Windows, "Installer", "abc.msi"), true },
        { Windows, true },
        { Path.GetPathRoot(Windows)!, true },
        { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true },
        { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), true },
        { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SomeVendor"), false },
        { Path.Combine(Windows, "Temp"), true },
        { Path.Combine(Windows, "Temp", "setup.log"), false },
        { Path.Combine(Path.GetTempPath(), "x.tmp"), false },
        { Path.Combine(Path.GetPathRoot(Windows)!, "pagefile.sys"), true },
    };

    [Theory]
    [MemberData(nameof(Paths))]
    public void Protects_system_locations_but_not_their_cleanable_content(string path, bool isProtected)
    {
        Assert.Equal(isProtected, Policy.IsProtectedPath(path));
    }

    [Fact]
    public void Parents_of_protected_locations_contain_protected_paths()
    {
        Assert.True(Policy.ContainsProtectedPath(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!));
        Assert.False(Policy.ContainsProtectedPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SomeVendor")));
    }

    [Theory]
    [InlineData("csrss.exe", true)]
    [InlineData("LSASS", true)]
    [InlineData("explorer", true)]
    [InlineData("notepad.exe", false)]
    public void Critical_processes(string name, bool critical) => Assert.Equal(critical, Policy.IsCriticalProcess(name));
}

public class WindowsFileOperationsTests
{
    private static WindowsFileOperations Create() =>
        new(new WindowsProtectionPolicy(new DefaultAppPaths()), NullLogger<WindowsFileOperations>.Instance);

    [Fact]
    public async Task Permanent_delete_reports_freed_bytes_and_missing_items()
    {
        using var dir = new TempDirectory();
        var a = dir.Combine("a.bin");
        File.WriteAllBytes(a, new byte[2048]);
        var folder = Directory.CreateDirectory(dir.Combine("folder")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), new byte[1024]);

        var result = await Create().DeleteAsync(new DeletionRequest([a, folder, dir.Combine("missing")], DeletionMethod.Permanent));

        Assert.Equal(3072, result.BytesFreed);
        Assert.Equal(1, result.Count(ItemOutcome.NotFound));
        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Locked_file_is_skipped_and_names_the_owning_process()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("locked.dat");
        File.WriteAllText(path, "busy");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Create().DeleteAsync(new DeletionRequest([path], DeletionMethod.Permanent, LockedFilePolicy.Skip));

        var item = Assert.Single(result.Items);
        Assert.Equal(ItemOutcome.Locked, item.Outcome);
        Assert.Equal("Messages.LockedSkipped", item.Message?.Key);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Restart_manager_finds_the_current_process_as_owner()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("held.dat");
        File.WriteAllText(path, "x");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var owners = await Create().GetLockingProcessesAsync(path);

        Assert.Contains(owners, o => o.ProcessId == Environment.ProcessId);
    }

    [Theory]
    [InlineData(ShredAlgorithm.ZeroFill)]
    [InlineData(ShredAlgorithm.Random)]
    [InlineData(ShredAlgorithm.DoD522022M)]
    public void Shred_overwrites_and_removes_the_file(ShredAlgorithm algorithm)
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("secret.txt");
        File.WriteAllText(path, new string('S', 5000));

        var result = WindowsFileOperations.Shred(path, algorithm, CancellationToken.None);

        Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
        Assert.Equal(5000, result.BytesAffected);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Shred_refuses_a_hard_link_so_the_other_name_keeps_its_content()
    {
        using var dir = new TempDirectory();
        var original = dir.Combine("important.docx");
        File.WriteAllText(original, "do not destroy");
        var link = dir.Combine("junk.tmp");
        Assert.True(CreateHardLink(link, original, 0));

        var result = WindowsFileOperations.Shred(link, ShredAlgorithm.ZeroFill, CancellationToken.None);

        Assert.Equal(ItemOutcome.Skipped, result.Outcome);
        Assert.Equal("Files.ShredLinked", result.Message?.Key);
        Assert.Equal("do not destroy", File.ReadAllText(original));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);

    [Fact]
    public async Task Move_to_folder_avoids_name_collisions()
    {
        using var dir = new TempDirectory();
        var backup = Directory.CreateDirectory(dir.Combine("backup")).FullName;
        File.WriteAllText(Path.Combine(backup, "photo.jpg"), "existing");
        var source = dir.Combine("photo.jpg");
        File.WriteAllText(source, "moved");

        var result = await Create().DeleteAsync(new DeletionRequest([source], DeletionMethod.MoveToFolder, DestinationFolder: backup));

        Assert.Equal(ItemOutcome.Succeeded, Assert.Single(result.Items).Outcome);
        Assert.Equal("moved", File.ReadAllText(Path.Combine(backup, "photo (2).jpg")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(backup, "photo.jpg")));
    }

    [Fact]
    public async Task Protected_paths_are_refused_without_being_touched()
    {
        var hosts = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

        var result = await Create().DeleteAsync(new DeletionRequest([hosts, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)], DeletionMethod.Permanent));

        Assert.All(result.Items, i => Assert.Equal(ItemOutcome.Excluded, i.Outcome));
        Assert.True(File.Exists(hosts));
    }
}

/// <summary>Uses a throwaway key under HKCU\Software\ZeloraTune.Tests that is removed afterwards.</summary>
public sealed class RegistryArtifactHandlerTests : IDisposable
{
    private readonly string _keyPath = $@"HKCU\Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly string _subKey;

    public RegistryArtifactHandlerTests()
    {
        _subKey = _keyPath["HKCU\\".Length..];
        using var key = Registry.CurrentUser.CreateSubKey(_subKey);
        key.SetValue("Text", "hello");
        key.SetValue("Number", 7, RegistryValueKind.DWord);
        key.SetValue("Multi", new[] { "a", "b" }, RegistryValueKind.MultiString);
        using var child = key.CreateSubKey("Child");
        child.SetValue("Bytes", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
    }

    [Fact]
    public async Task Key_backup_delete_and_restore()
    {
        using var dir = new TempDirectory();
        var handler = new RegistryArtifactHandler();
        var artifact = new ArtifactReference(ArtifactKind.RegistryKey, _keyPath);

        var backup = await handler.BackupAsync(artifact, dir.Path);
        var deleted = await handler.DeleteAsync(artifact);

        Assert.Equal(ItemOutcome.Succeeded, deleted.Outcome);
        Assert.Null(Registry.CurrentUser.OpenSubKey(_subKey));

        var restored = await handler.RestoreAsync(backup, dir.Path);

        Assert.Equal(ItemOutcome.Succeeded, restored.Outcome);
        using var key = Registry.CurrentUser.OpenSubKey(_subKey)!;
        Assert.Equal("hello", key.GetValue("Text"));
        using var child = key.OpenSubKey("Child")!;
        Assert.Equal(new byte[] { 1, 2, 3 }, child.GetValue("Bytes"));
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Number")]
    [InlineData("Multi")]
    public async Task Value_backup_delete_and_restore_preserves_type(string valueName)
    {
        using var dir = new TempDirectory();
        var handler = new RegistryArtifactHandler();
        var artifact = new ArtifactReference(ArtifactKind.RegistryValue, _keyPath, valueName);
        object original;
        RegistryValueKind kind;
        using (var key = Registry.CurrentUser.OpenSubKey(_subKey)!)
        {
            original = key.GetValue(valueName)!;
            kind = key.GetValueKind(valueName);
        }

        var backup = await handler.BackupAsync(artifact, dir.Path);
        Assert.Equal(ItemOutcome.Succeeded, (await handler.DeleteAsync(artifact)).Outcome);
        Assert.Equal(ItemOutcome.Succeeded, (await handler.RestoreAsync(backup, dir.Path)).Outcome);

        using var after = Registry.CurrentUser.OpenSubKey(_subKey)!;
        Assert.Equal(kind, after.GetValueKind(valueName));
        Assert.Equal(original, after.GetValue(valueName));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_subKey, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(@"Software\ZeloraTune.Tests", writable: true);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
            Registry.CurrentUser.DeleteSubKey(@"Software\ZeloraTune.Tests", throwOnMissingSubKey: false);
    }
}
