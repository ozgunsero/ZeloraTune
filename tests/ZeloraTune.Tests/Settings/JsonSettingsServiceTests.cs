// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;
using ZeloraTune.Core.Settings;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Settings;

public class JsonSettingsServiceTests
{
    [Fact]
    public async Task First_load_creates_file_with_defaults()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);

        await sut.LoadAsync();

        Assert.True(File.Exists(sut.FilePath));
        Assert.Equal(AppSettings.CurrentSchemaVersion, sut.Current.SchemaVersion);
        Assert.Equal(30, sut.Current.Safety.QuarantineRetentionDays);
        Assert.Equal(100L * 1024 * 1024, sut.Current.Storage.LargeFileThresholdBytes);
        Assert.Equal(HashAlgorithmKind.Sha256, sut.Current.DuplicateFinder.FullHashAlgorithm);
    }

    [Fact]
    public async Task Updates_persist_across_instances_and_enums_are_written_as_names()
    {
        using var dir = new TempDirectory();
        using (var first = TestFactory.CreateSettings(dir))
        {
            await first.LoadAsync();
            await first.UpdateAsync(s =>
            {
                s.General.Language = "tr-TR";
                s.General.Theme = AppTheme.Dark;
                s.Safety.ShredAlgorithm = ShredAlgorithm.DoD522022M;
                s.Automation.TimeOfDay = new TimeOnly(22, 30);
                s.Exclusions.Folders.Add(@"C:\Projects\");
            });
        }

        var json = await File.ReadAllTextAsync(Path.Combine(dir.Path, "roaming", "settings.json"));
        Assert.Contains("\"theme\": \"Dark\"", json, StringComparison.Ordinal);
        Assert.Contains("\"shredAlgorithm\": \"DoD522022M\"", json, StringComparison.Ordinal);

        using var second = TestFactory.CreateSettings(dir);
        await second.LoadAsync();
        Assert.Equal("tr-TR", second.Current.General.Language);
        Assert.Equal(AppTheme.Dark, second.Current.General.Theme);
        Assert.Equal(new TimeOnly(22, 30), second.Current.Automation.TimeOfDay);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(@"C:\Projects\")), Assert.Single(second.Current.Exclusions.Folders));
    }

    [Fact]
    public async Task Update_is_copy_on_write_and_reports_changed_sections()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();
        var before = sut.Current;

        SettingsChangedEventArgs? args = null;
        sut.SettingsChanged += (_, e) => args = e;
        var after = await sut.UpdateAsync(s => s.Booster.MinimumWorkingSetBytes = 123);

        Assert.NotSame(before, after);
        Assert.Equal(50L * 1024 * 1024, before.Booster.MinimumWorkingSetBytes);
        Assert.NotNull(args);
        Assert.Equal([SettingsSection.Booster], args.ChangedSections);
        Assert.Same(after, args.Current);
        Assert.Same(before, args.Previous);
    }

    [Fact]
    public async Task No_op_update_does_not_write_or_notify()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();
        var raised = false;
        sut.SettingsChanged += (_, _) => raised = true;
        var stamp = File.GetLastWriteTimeUtc(sut.FilePath);

        var result = await sut.UpdateAsync(s => s.General.Theme = s.General.Theme);

        Assert.False(raised);
        Assert.Same(sut.Current, result);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(sut.FilePath));
    }

    [Fact]
    public async Task Invalid_values_are_normalized_on_update()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();

        var result = await sut.UpdateAsync(s =>
        {
            s.Safety.QuarantineRetentionDays = -5;
            s.General.Language = "not-a-culture-xyz";
            s.DuplicateFinder.MinimumFileSizeBytes = 0;
            s.Automation.DayOfMonth = 31;
        });

        Assert.Equal(1, result.Safety.QuarantineRetentionDays);
        Assert.Null(result.General.Language);
        Assert.Equal(1, result.DuplicateFinder.MinimumFileSizeBytes);
        Assert.Equal(28, result.Automation.DayOfMonth);
    }

    [Fact]
    public async Task Corrupt_file_is_preserved_and_recovered_from_backup()
    {
        using var dir = new TempDirectory();
        using (var first = TestFactory.CreateSettings(dir))
        {
            await first.LoadAsync();
            await first.UpdateAsync(s => s.Safety.QuarantineRetentionDays = 90);
            await first.UpdateAsync(s => s.Safety.QuarantineRetentionDays = 60); // .bak now holds 90
        }

        var path = Path.Combine(dir.Path, "roaming", "settings.json");
        await File.WriteAllTextAsync(path, "{ this is not json");

        using var second = TestFactory.CreateSettings(dir);
        await second.LoadAsync();

        Assert.Equal(90, second.Current.Safety.QuarantineRetentionDays);
        Assert.Single(Directory.GetFiles(Path.Combine(dir.Path, "roaming"), "settings.corrupt-*.json"));
    }

    [Fact]
    public async Task One_invalid_section_resets_only_that_section()
    {
        using var dir = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(dir.Path, "roaming")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "settings.json"), """
            {
              "schemaVersion": 1,
              "general": { "theme": "Dark", "language": "de-DE" },
              "safety": { "shredAlgorithm": "NotARealAlgorithm", "quarantineRetentionDays": 7 },
            }
            """);

        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();

        Assert.Equal(AppTheme.Dark, sut.Current.General.Theme);
        Assert.Equal("de-DE", sut.Current.General.Language);
        Assert.Equal(30, sut.Current.Safety.QuarantineRetentionDays); // section reset to defaults
    }

    [Fact]
    public async Task Newer_schema_file_is_copied_aside_before_rewrite()
    {
        using var dir = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(dir.Path, "roaming")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "settings.json"), """{ "schemaVersion": 99, "general": { "theme": "Light" }, "futureSection": {} }""");

        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();

        Assert.Equal(AppTheme.Light, sut.Current.General.Theme);
        Assert.True(File.Exists(Path.Combine(root, "settings.schema99.json")));
    }

    [Fact]
    public async Task Reset_section_restores_only_that_section()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();
        await sut.UpdateAsync(s =>
        {
            s.General.Theme = AppTheme.Dark;
            s.Safety.QuarantineRetentionDays = 5;
        });

        var result = await sut.ResetAsync(SettingsSection.Safety);

        Assert.Equal(30, result.Safety.QuarantineRetentionDays);
        Assert.Equal(AppTheme.Dark, result.General.Theme);
    }

    [Fact]
    public async Task Export_then_import_round_trips()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();
        await sut.UpdateAsync(s => s.JunkCleaner.CategoryOverrides["system.prefetch"] = false);
        var exportPath = dir.Combine("export", "my-settings.json");
        await sut.ExportAsync(exportPath);
        await sut.ResetAsync();
        Assert.Empty(sut.Current.JunkCleaner.CategoryOverrides);

        var imported = await sut.ImportAsync(exportPath);

        Assert.False(imported.JunkCleaner.CategoryOverrides["SYSTEM.PREFETCH"]); // case-insensitive after normalization
    }

    [Fact]
    public async Task Import_rejects_invalid_file_and_keeps_current()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();
        var current = sut.Current;
        var bad = dir.Combine("bad.json");
        await File.WriteAllTextAsync(bad, "[1, 2");

        await Assert.ThrowsAsync<InvalidDataException>(() => sut.ImportAsync(bad));
        Assert.Same(current, sut.Current);
    }

    [Fact]
    public async Task Concurrent_updates_are_serialized_without_lost_writes()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);
        await sut.LoadAsync();

        await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            Task.Run(() => sut.UpdateAsync(s => s.Exclusions.Processes.Add($"proc{i}.exe")))));

        Assert.Equal(25, sut.Current.Exclusions.Processes.Count);
        using var reloaded = TestFactory.CreateSettings(dir);
        await reloaded.LoadAsync();
        Assert.Equal(25, reloaded.Current.Exclusions.Processes.Count);
    }

    [Fact]
    public async Task Update_before_load_throws()
    {
        using var dir = new TempDirectory();
        using var sut = TestFactory.CreateSettings(dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.UpdateAsync(_ => { }));
    }
}
