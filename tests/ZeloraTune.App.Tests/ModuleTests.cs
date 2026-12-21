// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using ZeloraTune.App.ViewModels.Duplicates;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.Storage;

namespace ZeloraTune.App.Tests;

public class ModuleTests
{
    [AvaloniaFact]
    public async Task Storage_page_lists_drives_and_analyzes_a_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZeloraTune.App.Tests", "storage-" + Guid.NewGuid().ToString("N"));
        foreach (var (folder, files, size) in new[] { ("Videos", 3, 3_000_000), ("Projects", 40, 40_000), ("Music", 12, 400_000), ("Downloads", 6, 900_000) })
        {
            Directory.CreateDirectory(Path.Combine(root, folder));
            for (var i = 0; i < files; i++)
                await File.WriteAllBytesAsync(Path.Combine(root, folder, $"{folder}-{i}.bin"), new byte[size]);
        }

        try
        {
            await using var app = await ShellFixture.StartAsync("tr-TR");
            await app.Settings.UpdateAsync(s => s.Storage.LargeFileThresholdBytes = 1024 * 1024);
            app.Window.Height = 1300;
            app.Shell.Navigate("Storage");
            ShellFixture.Pump();

            var storage = Assert.IsType<StorageViewModel>(app.Shell.CurrentPage);
            await ShellTests.WaitUntilAsync(app, () => storage.Volumes.Count > 0, TimeSpan.FromSeconds(10));
            Assert.Contains(storage.Volumes, v => v.Info.IsSystemVolume);

            storage.CustomFolder = root;
            await storage.ScanCommand.ExecuteAsync(null);
            ShellFixture.Pump();

            Assert.True(storage.HasResult);
            Assert.Equal(4, storage.TreemapItems.Count);
            Assert.Equal("Videos", storage.TreemapItems[0].Label);
            Assert.Equal(3, storage.LargeFiles.Count);
            app.Capture("storage-tr");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Junk_page_scans_from_the_dashboard_quick_action_and_cleans_the_sandbox()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var old = DateTime.UtcNow.AddDays(-5);
        var temp = Seed(Path.Combine(app.Sandbox.UserTemp, "setup-leftover.tmp"), 3_000_000, old);
        Seed(Path.Combine(app.Sandbox.UserTemp, "nested", "x.log"), 120_000, old);
        Seed(Path.Combine(app.Sandbox.LocalAppData, "CrashDumps", "game.exe.dmp"), 8_000_000, old);
        var profile = Path.Combine(app.Sandbox.LocalAppData, "Google", "Chrome", "User Data", "Default");
        Seed(Path.Combine(profile, "Preferences"), 10, old);
        Seed(Path.Combine(profile, "Cache", "Cache_Data", "data_1"), 25_000_000, old);
        var passwords = Seed(Path.Combine(profile, "Login Data"), 4096, old);
        await app.Settings.UpdateAsync(s => s.JunkCleaner.ConfirmBeforeCleaning = false);
        app.Window.Height = 1250;

        // Dashboard "Quick scan" navigates to the junk page and starts scanning.
        app.Shell.Navigate("Junk", "scan");
        var junk = Assert.IsType<JunkViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => junk.HasScanned && !junk.IsBusy, TimeSpan.FromSeconds(10));

        Assert.Equal(3_120_000 + 8_000_000 + 25_000_000, junk.SelectedBytes);
        app.Capture("junk-scanned-tr");

        await junk.CleanCommand.ExecuteAsync(null);
        await ShellTests.WaitUntilAsync(app, () => !junk.IsBusy, TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(passwords));
        Assert.Equal(0, junk.SelectedBytes);
        app.Capture("junk-cleaned-tr");
    }

    [AvaloniaFact]
    public async Task Duplicates_page_finds_groups_applies_smart_select_and_keeps_one_copy()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var root = Path.Combine(app.Sandbox.UserProfile, "Pictures");
        var photo = new byte[250_000];
        new Random(7).NextBytes(photo);
        Seed(Path.Combine(root, "2023", "beach.jpg"), photo, DateTime.UtcNow.AddYears(-2));
        Seed(Path.Combine(root, "Downloads", "beach (1).jpg"), photo, DateTime.UtcNow.AddDays(-1));
        Seed(Path.Combine(root, "Backup", "beach-copy.jpg"), photo, DateTime.UtcNow.AddDays(-30));
        var doc = new byte[90_000];
        new Random(8).NextBytes(doc);
        Seed(Path.Combine(root, "report.pdf"), doc, DateTime.UtcNow);
        Seed(Path.Combine(root, "Backup", "report.pdf"), doc, DateTime.UtcNow.AddDays(-3));
        await app.Settings.UpdateAsync(s => s.DuplicateFinder.DeletionMethod = Core.Models.DeletionMethod.Permanent);
        app.Window.Height = 1000;
        app.Window.Width = 1400;

        app.Shell.Navigate("Duplicates");
        var page = Assert.IsType<DuplicatesViewModel>(app.Shell.CurrentPage);
        page.Roots.Clear();
        page.Roots.Add(root);
        await page.ScanCommand.ExecuteAsync(null);
        ShellFixture.Pump();

        Assert.Equal(2, page.VisibleGroups.Count);
        page.SelectedKindFilter = page.KindFilters.Single(f => f.Kind == Core.Models.FileKind.Photo);
        Assert.Single(page.VisibleGroups);
        page.SelectedKindFilter = page.KindFilters[0];

        page.ApplySmartSelectCommand.Execute(null); // default rule: keep newest
        var photos = page.VisibleGroups.Single(g => g.Group.Kind == Core.Models.FileKind.Photo);
        Assert.Equal(2, photos.Files.Count(f => f.IsMarked));
        Assert.False(photos.Files.Single(f => f.Name == "beach (1).jpg").IsMarked);

        // Marking the last unmarked copy is refused.
        photos.Files.Single(f => f.Name == "beach (1).jpg").IsMarked = true;
        Assert.False(photos.Files.Single(f => f.Name == "beach (1).jpg").IsMarked);

        page.PreviewFile = photos.Files[0];
        ShellFixture.Pump();
        app.Capture("duplicates-tr");

        await page.RemoveCommand.ExecuteAsync(null);
        var state = string.Join(" | ", page.VisibleGroups.Select(g => string.Join(",", g.Files.Select(f => f.Name + "=" + f.IsMarked))));
        Assert.True(app.Dialogs.Confirmations.Count == 1, "status: " + page.StatusText + " groups: " + state);
        Assert.True(File.Exists(Path.Combine(root, "Downloads", "beach (1).jpg")), "status: " + page.StatusText);
        Assert.False(File.Exists(Path.Combine(root, "2023", "beach.jpg")), "status: " + page.StatusText);
        Assert.False(File.Exists(Path.Combine(root, "2023", "beach.jpg")));
        Assert.Empty(page.VisibleGroups);
    }

    [AvaloniaFact]
    public async Task Performance_page_lists_startup_entries_and_processes_read_only()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        app.Window.Height = 1000;
        app.Shell.Navigate("Performance");
        var page = Assert.IsType<PerformanceViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !page.IsLoading && page.Processes.Count > 0, TimeSpan.FromSeconds(15));

        Assert.All(page.Entries, e => Assert.False(string.IsNullOrEmpty(e.LocationText)));
        app.Capture("performance-startup-tr");

        page.SelectedTab = 1;
        ShellFixture.Pump();
        Assert.Contains(page.Processes, p => p.IsProtected);
        app.Capture("performance-booster-tr");
    }

    private static string Seed(string path, byte[] content, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private static string Seed(string path, int size, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }
}
