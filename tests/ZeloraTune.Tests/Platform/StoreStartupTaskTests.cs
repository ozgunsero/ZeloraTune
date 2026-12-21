// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Startup;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// Store app startup tasks (e.g. the ChatGPT desktop app): switched like Settings and Task Manager do. Writes go to a
/// throwaway key under <c>HKCU\Software\ZeloraTune.Tests</c>; the real tasks are only read.
/// </summary>
public sealed class StoreStartupTaskTests : IDisposable
{
    private const string Family = "Contoso.Notes_8wekyb3d8bbwe";
    private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";
    private readonly RegistryKey _user;

    public StoreStartupTaskTests() => _user = Registry.CurrentUser.CreateSubKey(_root);

    private RegistryKey Task(string id, int state)
    {
        var key = _user.CreateSubKey($@"{StoreStartupTasks.SystemAppData}\{Family}\{id}");
        key.SetValue("State", state, RegistryValueKind.DWord);
        return key;
    }

    [Fact]
    public void Switching_off_writes_disabled_by_user_with_the_time_and_switching_on_writes_enabled()
    {
        using var task = Task("NotesStartup", StoreStartupTasks.Enabled);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        StoreStartupTasks.SetEnabled(_user, Family, "NotesStartup", enabled: false);
        Assert.Equal(StoreStartupTasks.DisabledByUser, task.GetValue("State"));
        Assert.Equal(RegistryValueKind.QWord, task.GetValueKind("LastDisabledTime"));
        Assert.InRange((long)task.GetValue("LastDisabledTime")!, before, before + 60);

        StoreStartupTasks.SetEnabled(_user, Family, "NotesStartup", enabled: true);
        Assert.Equal(StoreStartupTasks.Enabled, task.GetValue("State"));
        Assert.Equal(1, task.GetValue("UserEnabledStartupOnce"));
    }

    [Fact]
    public void A_task_controlled_by_policy_is_left_alone()
    {
        using var task = Task("Managed", StoreStartupTasks.EnabledByPolicy);
        Assert.Throws<UnauthorizedAccessException>(() => StoreStartupTasks.SetEnabled(_user, Family, "Managed", enabled: false));
        Assert.Equal(StoreStartupTasks.EnabledByPolicy, task.GetValue("State"));
        Assert.False(new StoreStartupTask(Family, "Managed", "Notes", null, null, StoreStartupTasks.EnabledByPolicy).CanToggle);
    }

    [Fact]
    public void A_missing_task_is_reported()
    {
        Assert.Throws<InvalidOperationException>(() => StoreStartupTasks.SetEnabled(_user, Family, "Nope", enabled: false));
    }

    [Theory]
    [InlineData(StoreStartupTasks.Disabled, false)]
    [InlineData(StoreStartupTasks.DisabledByUser, false)]
    [InlineData(StoreStartupTasks.Enabled, true)]
    [InlineData(StoreStartupTasks.DisabledByPolicy, false)]
    [InlineData(StoreStartupTasks.EnabledByPolicy, true)]
    public void State_maps_to_on_or_off(int state, bool enabled) =>
        Assert.Equal(enabled, new StoreStartupTask(Family, "T", "Notes", null, null, state).IsEnabled);

    /// <summary>Read-only: the startup page lists this PC's Store startup tasks with ids it can toggle by.</summary>
    [Fact]
    public async Task Startup_manager_lists_store_app_startup_tasks_with_parsable_ids()
    {
        using var dir = new TempDirectory();
        var manager = new WindowsStartupManager(new DefaultAppPaths(dir.Combine("roaming"), dir.Combine("local"), dir.Combine("locales")), NullLogger<WindowsStartupManager>.Instance);
        var entries = (await manager.GetEntriesAsync(includeOsComponents: true)).Where(e => e.Location == StartupLocationKind.StoreApp).ToList();

        foreach (var entry in entries)
        {
            var id = WindowsStartupManager.EntryId.Parse(entry.Id);
            Assert.Equal("appx", id.Kind);
            Assert.Equal(entry.LocationDetail, id.Key);
            Assert.False(string.IsNullOrWhiteSpace(entry.Name));
            Assert.False(entry.CanRemove);
        }

        Assert.Equal(entries.Count, entries.Select(e => e.Id).Distinct().Count());
    }

    [Theory]
    [InlineData(@"C:\Program Files\Microsoft OneDrive\OneDrive.exe", "Microsoft Corporation", false)]
    [InlineData(@"%windir%\system32\SecurityHealthSystray.exe", "Microsoft Corporation", true)]
    [InlineData(@"C:\Program Files\Contoso\tray.exe", "Contoso", false)]
    [InlineData(null, "Microsoft Corporation", true)]
    public void Only_microsoft_programs_in_the_windows_folder_count_as_part_of_windows(string? exe, string publisher, bool expected)
    {
        if (exe is not null && !exe.StartsWith('%'))
            exe = exe.Replace(@"C:\", Path.GetPathRoot(Environment.SystemDirectory), StringComparison.Ordinal);
        Assert.Equal(expected, WindowsStartupManager.IsOsComponent(exe, publisher));
    }

    public void Dispose()
    {
        _user.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
    }
}
