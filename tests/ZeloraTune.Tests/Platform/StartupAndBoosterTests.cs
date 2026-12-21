// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Startup;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

public class CommandLineTests
{
    private static readonly string Notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");

    [Fact]
    public void Quoted_path_with_arguments()
    {
        var (exe, args) = CommandLines.Split("\"C:\\Program Files\\Vendor App\\app.exe\" --minimized /x");
        Assert.Equal(@"C:\Program Files\Vendor App\app.exe", exe);
        Assert.Equal("--minimized /x", args);
    }

    [Fact]
    public void Unquoted_path_with_spaces_is_probed()
    {
        var (exe, args) = CommandLines.Split(@"C:\Program Files\Vendor App\app.exe -silent");
        Assert.Equal(@"C:\Program Files\Vendor App\app.exe", exe);
        Assert.Equal("-silent", args);
    }

    [Fact]
    public void Environment_variables_and_rundll32_targets()
    {
        var (exe, _) = CommandLines.Split(@"%windir%\notepad.exe");
        Assert.Equal(Notepad, exe, ignoreCase: true);

        var (dll, _) = CommandLines.Split(@"rundll32.exe C:\Vendor\helper.dll,Start");
        Assert.Equal(@"C:\Vendor\helper.dll", dll);
    }

    [Fact]
    public void Shortcut_target_and_arguments_are_read_without_the_shell()
    {
        using var dir = new TempDirectory();
        var lnk = dir.Combine("Notepad.lnk");
        var script = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{lnk}'); $s.TargetPath='{Notepad}'; $s.Arguments='/A file.txt'; $s.Save()";
        using (var ps = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
               {
                   ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
                   CreateNoWindow = true,
                   UseShellExecute = false,
               })!)
        {
            ps.WaitForExit();
        }

        var (target, arguments) = ShellLink.Read(lnk);

        Assert.Equal(Notepad, target, ignoreCase: true);
        Assert.Equal("/A file.txt", arguments);
    }
}

/// <summary>Uses a temporary HKCU Run value that points at a non-existent program (nothing can launch) and removes it.</summary>
public sealed class WindowsStartupManagerTests : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private readonly string _name = $"ZeloraTune.Test.{Guid.NewGuid():N}";
    private readonly TempDirectory _dir = new();
    private readonly WindowsStartupManager _manager;

    public WindowsStartupManagerTests()
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        run.SetValue(_name, @"""C:\ZeloraTune.Tests.DoesNotExist\agent.exe"" --tray");
        _manager = new WindowsStartupManager(new DefaultAppPaths(_dir.Combine("r"), _dir.Combine("l"), _dir.Combine("x")), NullLogger<WindowsStartupManager>.Instance);
    }

    [Fact]
    public async Task Run_entries_are_listed_toggled_reversibly_and_mapped_to_artifacts()
    {
        var entry = Assert.Single(await _manager.GetEntriesAsync(includeOsComponents: true), e => e.Name == _name);
        Assert.True(entry.IsEnabled);
        Assert.Equal(StartupLocationKind.RegistryRun, entry.Location);
        Assert.Equal(StartupImpact.NotMeasured, entry.Impact);

        var disabled = await _manager.SetEnabledAsync(entry, enabled: false);
        Assert.False(disabled.IsEnabled);
        Assert.False(Assert.Single(await _manager.GetEntriesAsync(true), e => e.Name == _name).IsEnabled);
        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey)!)
            Assert.Equal(0x03, ((byte[])approved.GetValue(_name)!)[0]);

        await _manager.SetEnabledAsync(entry, enabled: true);
        Assert.True(Assert.Single(await _manager.GetEntriesAsync(true), e => e.Name == _name).IsEnabled);

        var artifacts = _manager.GetArtifacts(entry);
        Assert.Equal(2, artifacts.Count); // the Run value and its StartupApproved flag
        Assert.All(artifacts, a => Assert.Equal(_name, a.ValueName));
    }

    [Fact]
    public async Task Removing_an_entry_deletes_the_run_value()
    {
        var entry = Assert.Single(await _manager.GetEntriesAsync(true), e => e.Name == _name);

        await _manager.RemoveAsync(entry);

        Assert.DoesNotContain(await _manager.GetEntriesAsync(true), e => e.Name == _name);
    }

    public void Dispose()
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue(_name, throwOnMissingValue: false);
        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true))
            approved?.DeleteValue(_name, throwOnMissingValue: false);
        _dir.Dispose();
    }
}

public class WindowsPerformanceBoosterTests
{
    private static WindowsPerformanceBooster Create(TempDirectory dir) =>
        new(new WindowsProtectionPolicy(new DefaultAppPaths()), new DefaultAppPaths(dir.Combine("r"), dir.Combine("l"), dir.Combine("x")), NullLogger<WindowsPerformanceBooster>.Instance);

    [Fact]
    public async Task Processes_are_listed_with_memory_and_criticality()
    {
        using var dir = new TempDirectory();
        var processes = await Create(dir).GetProcessesAsync();

        Assert.Contains(processes, p => p.ProcessId == Environment.ProcessId && p.WorkingSetBytes > 0);
        Assert.Contains(processes, p => p.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase) && p.IsCritical);
    }

    [Fact]
    public async Task Quick_boost_above_every_threshold_changes_nothing()
    {
        using var dir = new TempDirectory();
        await using var session = await Create(dir).BoostAsync(new BoostOptions(BoostProfile.Quick, long.MaxValue, new HashSet<string>(), []));

        Assert.Equal(0, session.Result.ProcessesTrimmed);
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task Interrupted_session_journal_is_recovered_and_cleared()
    {
        using var dir = new TempDirectory();
        // The journal lives in the protected (admin-only) data folder; for tests that is <local>\Protected.
        Directory.CreateDirectory(dir.Combine("l", "Protected"));
        await File.WriteAllTextAsync(dir.Combine("l", "Protected", "boost-session.json"), "[\"ZeloraTune.Tests.NoSuchService\"]");

        var restarted = await Create(dir).RecoverInterruptedSessionAsync();

        Assert.Empty(restarted);
        Assert.False(File.Exists(dir.Combine("l", "Protected", "boost-session.json")));
    }

    [Fact]
    public void Default_suspend_lists_never_contain_core_services()
    {
        using var dir = new TempDirectory();
        var booster = Create(dir);
        foreach (var profile in new[] { BoostProfile.Game, BoostProfile.Work })
        {
            var list = booster.GetDefaultSuspendableServices(profile);
            Assert.DoesNotContain("WinDefend", list);
            Assert.DoesNotContain("wuauserv", list);
            Assert.DoesNotContain("AudioSrv", list);
        }
    }
}
