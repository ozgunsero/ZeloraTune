// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.Safety;
using ZeloraTune.Infrastructure.Settings;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Safety;

public class FileSystemUtilitiesTests
{
    [Fact]
    public void DeleteDirectory_removes_readonly_hidden_and_nested_content()
    {
        using var dir = new TempDirectory();
        var target = Directory.CreateDirectory(dir.Combine("victim", "a", "b")).Parent!.Parent!.FullName;
        var readOnly = dir.Combine("victim", "a", "ro.txt");
        File.WriteAllText(readOnly, "12345");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var hidden = dir.Combine("victim", "a", "b", "hidden.bin");
        File.WriteAllBytes(hidden, new byte[100]);
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);

        var result = FileSystemUtilities.DeleteDirectory(target);

        Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
        Assert.Equal(105, result.BytesAffected);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void DeleteDirectory_never_follows_a_junction_out_of_the_tree()
    {
        using var dir = new TempDirectory();
        var outside = Directory.CreateDirectory(dir.Combine("precious")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "do not delete");
        var victim = Directory.CreateDirectory(dir.Combine("victim")).FullName;
        File.WriteAllText(Path.Combine(victim, "junk.tmp"), "x");
        CreateJunction(Path.Combine(victim, "link"), outside);

        var result = FileSystemUtilities.DeleteDirectory(victim);

        Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
        Assert.False(Directory.Exists(victim));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public void DeleteFile_reports_locked_files()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("open.txt");
        File.WriteAllText(path, "busy");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal(ItemOutcome.Locked, FileSystemUtilities.DeleteFile(path).Outcome);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void PruneEmptyDirectories_stops_at_root_and_at_non_empty_folders()
    {
        using var dir = new TempDirectory();
        var root = Directory.CreateDirectory(dir.Combine("root")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "keep"));
        File.WriteAllText(Path.Combine(root, "keep", "f.txt"), "x");
        var deep = Directory.CreateDirectory(Path.Combine(root, "keep", "empty1", "empty2")).FullName;

        FileSystemUtilities.PruneEmptyDirectories(deep, root);

        Assert.False(Directory.Exists(Path.Combine(root, "keep", "empty1")));
        Assert.True(Directory.Exists(Path.Combine(root, "keep")));
        Assert.True(Directory.Exists(root));
    }

    internal static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(link), "junction could not be created");
    }
}

public class QuarantineAndSafetyEngineTests
{
    private sealed class FakeRestorePoints : IPlatformRestorePointService
    {
        public int Calls { get; private set; }

        public bool IsSupported => true;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new RestorePointResult(true, 42, null));
        }

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>([]);
    }

    /// <summary>A handler whose backups always fail — proves nothing is deleted without a backup.</summary>
    private sealed class FailingBackupHandler : IPlatformArtifactHandler
    {
        public bool Deleted { get; private set; }

        public bool CanHandle(ArtifactKind kind) => kind == ArtifactKind.Service;

        public Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default) =>
            throw new IOException("backup medium unavailable");

        public Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
        {
            Deleted = true;
            return Task.FromResult(new ItemResult(artifact.Location, ItemOutcome.Succeeded));
        }

        public Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(TempDirectory dir, ManualTimeProvider time, params IPlatformArtifactHandler[] extraHandlers)
        {
            var paths = new DefaultAppPaths(dir.Combine("roaming"), dir.Combine("local"), dir.Combine("locales"));
            Settings = TestFactory.CreateSettings(dir);
            Handlers = [new FileArtifactHandler(), .. extraHandlers];
            Vault = new QuarantineVault(paths, Handlers, time, NullLogger<QuarantineVault>.Instance);
            Exclusions = new SettingsExclusionPolicy(Settings, []);
            Engine = new SafetyEngine(Settings, RestorePoints, Vault, Handlers, Exclusions, time, NullLogger<SafetyEngine>.Instance);
        }

        public JsonSettingsService Settings { get; }

        public IPlatformArtifactHandler[] Handlers { get; }

        public QuarantineVault Vault { get; }

        public SettingsExclusionPolicy Exclusions { get; }

        public FakeRestorePoints RestorePoints { get; } = new();

        public SafetyEngine Engine { get; }

        public ValueTask DisposeAsync()
        {
            Exclusions.Dispose();
            Vault.Dispose();
            Settings.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Quarantine_delete_and_one_click_restore_round_trip()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();

        var file = dir.Combine("data", "settings.ini");
        Directory.CreateDirectory(dir.Combine("data"));
        File.WriteAllText(file, "a=1");
        var folder = Directory.CreateDirectory(dir.Combine("data", "Vendor", "App")).FullName;
        File.WriteAllText(Path.Combine(folder, "cache.db"), new string('x', 1000));
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "sub", "log.txt"), "log");

        var (entry, result) = await h.Engine.QuarantineAndDeleteAsync(
            SafetyOperation.LeftoverRemoval, "Test app leftovers",
            [new ArtifactReference(ArtifactKind.File, file), new ArtifactReference(ArtifactKind.Directory, folder)]);

        Assert.NotNull(entry);
        Assert.Equal(2, entry.Backups.Count);
        Assert.Equal(2, result.Count(ItemOutcome.Succeeded));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(folder));

        var listed = Assert.Single(await h.Vault.ListAsync());
        Assert.Equal(entry.Id, listed.Id);

        var restore = await h.Vault.RestoreAsync(entry.Id);

        Assert.Equal(2, restore.Count(ItemOutcome.Succeeded));
        Assert.Equal("a=1", File.ReadAllText(file));
        Assert.Equal("log", File.ReadAllText(Path.Combine(folder, "sub", "log.txt")));
    }

    [Fact]
    public async Task Restore_never_overwrites_a_file_that_exists_again()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();
        var file = dir.Combine("f.txt");
        File.WriteAllText(file, "old");
        var (entry, _) = await h.Engine.QuarantineAndDeleteAsync(SafetyOperation.LeftoverRemoval, "x", [new ArtifactReference(ArtifactKind.File, file)]);
        File.WriteAllText(file, "new");

        var restore = await h.Vault.RestoreAsync(entry!.Id);

        Assert.Equal(ItemOutcome.Skipped, Assert.Single(restore.Items).Outcome);
        Assert.Equal("new", File.ReadAllText(file));
    }

    [Fact]
    public async Task Excluded_artifacts_and_parents_of_excluded_folders_are_never_deleted()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();
        var parent = Directory.CreateDirectory(dir.Combine("Vendor")).FullName;
        var keep = Directory.CreateDirectory(Path.Combine(parent, "Keep")).FullName;
        File.WriteAllText(Path.Combine(keep, "important.txt"), "x");
        await h.Settings.UpdateAsync(s => s.Exclusions.Folders.Add(keep));

        var (_, result) = await h.Engine.QuarantineAndDeleteAsync(SafetyOperation.LeftoverRemoval, "x", [new ArtifactReference(ArtifactKind.Directory, parent)]);

        Assert.Equal(ItemOutcome.Excluded, Assert.Single(result.Items).Outcome);
        Assert.True(File.Exists(Path.Combine(keep, "important.txt")));
    }

    [Fact]
    public async Task Artifact_whose_backup_fails_is_not_deleted()
    {
        using var dir = new TempDirectory();
        var failing = new FailingBackupHandler();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow), failing);
        await h.Settings.LoadAsync();

        var (entry, result) = await h.Engine.QuarantineAndDeleteAsync(SafetyOperation.ServiceChange, "x", [new ArtifactReference(ArtifactKind.Service, "SomeSvc")]);

        Assert.Null(entry);
        Assert.Equal(ItemOutcome.Failed, Assert.Single(result.Items).Outcome);
        Assert.False(failing.Deleted);
    }

    [Fact]
    public async Task With_quarantine_disabled_items_are_deleted_without_backup()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();
        await h.Settings.UpdateAsync(s => s.Safety.QuarantineEnabled = false);
        var file = dir.Combine("x.tmp");
        File.WriteAllText(file, "x");

        var (entry, result) = await h.Engine.QuarantineAndDeleteAsync(SafetyOperation.LeftoverRemoval, "x", [new ArtifactReference(ArtifactKind.File, file)]);

        Assert.Null(entry);
        Assert.Equal(ItemOutcome.Succeeded, Assert.Single(result.Items).Outcome);
        Assert.Empty(await h.Vault.ListAsync());
    }

    [Fact]
    public async Task Backup_saves_a_restorable_entry_without_deleting_anything()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();
        var file = dir.Combine("settings.ini");
        File.WriteAllText(file, "before");

        var entry = await h.Engine.BackupAsync(SafetyOperation.SystemTweaks, "tweaks", [new ArtifactReference(ArtifactKind.File, file)]);

        Assert.NotNull(entry);
        Assert.Equal(SafetyOperation.SystemTweaks, entry.Operation);
        Assert.True(File.Exists(file));
        Assert.Single(await h.Vault.ListAsync());
    }

    [Fact]
    public async Task Backup_returns_nothing_when_quarantine_is_off_or_every_backup_fails()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow), new FailingBackupHandler());
        await h.Settings.LoadAsync();

        Assert.Null(await h.Engine.BackupAsync(SafetyOperation.SystemTweaks, "x", [new ArtifactReference(ArtifactKind.Service, "SomeSvc")]));
        Assert.Empty(await h.Vault.ListAsync());

        await h.Settings.UpdateAsync(s => s.Safety.QuarantineEnabled = false);
        var file = dir.Combine("a.txt");
        File.WriteAllText(file, "x");
        Assert.Null(await h.Engine.BackupAsync(SafetyOperation.SystemTweaks, "x", [new ArtifactReference(ArtifactKind.File, file)]));
        Assert.Empty(await h.Vault.ListAsync());
    }

    [Fact]
    public async Task Restore_point_is_created_only_when_settings_ask_for_it()
    {
        using var dir = new TempDirectory();
        await using var h = new Harness(dir, new ManualTimeProvider(DateTimeOffset.UtcNow));
        await h.Settings.LoadAsync();

        var checkpoint = await h.Engine.PrepareAsync(SafetyOperation.ForceUninstall, "before force uninstall");
        Assert.True(checkpoint.RestorePoint?.Created);

        await h.Settings.UpdateAsync(s => s.Safety.CreateRestorePointBeforeRegistryChanges = false);
        var none = await h.Engine.PrepareAsync(SafetyOperation.RegistryCleanup, "x");

        Assert.Null(none.RestorePoint);
        Assert.Equal(1, h.RestorePoints.Calls);
    }

    [Fact]
    public async Task Expired_entries_are_purged_by_retention()
    {
        using var dir = new TempDirectory();
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var h = new Harness(dir, time);
        await h.Settings.LoadAsync();

        foreach (var name in new[] { "old.txt", "new.txt" })
        {
            var file = dir.Combine(name);
            File.WriteAllText(file, name);
            await h.Engine.QuarantineAndDeleteAsync(SafetyOperation.LeftoverRemoval, name, [new ArtifactReference(ArtifactKind.File, file)]);
            time.Advance(TimeSpan.FromDays(20));
        }

        // now = Jan 41; "old" is 40 days old, "new" 20 days.
        var purged = await h.Vault.PurgeExpiredAsync(TimeSpan.FromDays(30));

        Assert.Equal(1, purged);
        Assert.Equal("new.txt", Assert.Single(await h.Vault.ListAsync()).Description);
    }
}
