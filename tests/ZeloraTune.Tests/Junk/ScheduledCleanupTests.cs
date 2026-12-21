// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;
using ZeloraTune.Infrastructure.Junk;
using ZeloraTune.Platform.Windows.Startup;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Junk;

public sealed class ScheduledCleanupTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private sealed class FakeCleaner : IJunkCleanerService
    {
        private static JunkCategory Category(string id, JunkRisk risk, bool enabled) =>
            new(id, JunkGroup.System, new LocalizedMessage(id), new LocalizedMessage(id), risk, enabled, false);

        public IReadOnlyList<JunkCategory> Categories { get; } =
        [
            Category("sys.temp", JunkRisk.Safe, enabled: true),
            Category("sys.dumps", JunkRisk.Safe, enabled: false),
            Category("browser.cookies", JunkRisk.Moderate, enabled: true),
        ];

        public IReadOnlySet<string>? Scanned { get; private set; }

        public CleanupSource? Source { get; private set; }

        public bool IsEnabled(JunkCategory category) => category.EnabledByDefault;

        public async IAsyncEnumerable<JunkCategoryResult> ScanAsync(IReadOnlySet<string> categoryIds, IProgress<OperationProgress>? progress = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Scanned = categoryIds;
            await Task.Yield();
            foreach (var category in Categories.Where(c => categoryIds.Contains(c.Id)))
                yield return new JunkCategoryResult(category, [new JunkItem(category.Id, $@"C:\fake\{category.Id}.tmp", 1000, DateTimeOffset.UtcNow, false, @"C:\fake")], []);
        }

        public Task<BatchResult> CleanAsync(IReadOnlyList<JunkItem> items, IProgress<OperationProgress>? progress = null, CleanupSource source = CleanupSource.JunkCleaner, CancellationToken cancellationToken = default)
        {
            Source = source;
            return Task.FromResult(new BatchResult(items.Select(i => new ItemResult(i.Path, ItemOutcome.Succeeded, i.SizeBytes)).ToArray()));
        }
    }

    private async Task<(ScheduledCleanupRunner Runner, FakeCleaner Cleaner)> CreateAsync(Action<AutomationSettings> configure)
    {
        var settings = TestFactory.CreateSettings(_dir);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => configure(s.Automation));
        var cleaner = new FakeCleaner();
        return (new ScheduledCleanupRunner(cleaner, settings, NullLogger<ScheduledCleanupRunner>.Instance), cleaner);
    }

    [Fact]
    public async Task Scheduled_run_cleans_only_safe_and_enabled_categories_and_records_as_scheduled()
    {
        var (runner, cleaner) = await CreateAsync(a => a.ScheduledCleanupEnabled = true);

        var (outcome, result) = await runner.RunAsync(lowDiskCheckOnly: false);

        Assert.Equal(ScheduledRunOutcome.Cleaned, outcome);
        Assert.Equal(["sys.temp"], cleaner.Scanned!.ToArray());
        Assert.Equal(CleanupSource.Scheduled, cleaner.Source);
        Assert.Equal(1000, result.BytesFreed);
    }

    [Fact]
    public async Task Disabled_schedule_does_nothing()
    {
        var (runner, cleaner) = await CreateAsync(a => a.ScheduledCleanupEnabled = false);

        var (outcome, _) = await runner.RunAsync(lowDiskCheckOnly: false);

        Assert.Equal(ScheduledRunOutcome.Disabled, outcome);
        Assert.Null(cleaner.Scanned);
    }

    [Fact]
    public async Task Low_disk_check_skips_when_free_space_is_above_the_threshold()
    {
        var (runner, cleaner) = await CreateAsync(a =>
        {
            a.LowDiskSpaceTriggerEnabled = true;
            a.LowDiskSpaceThresholdGb = 1; // the system drive of a test machine has more than 1 GB free
        });

        var (outcome, _) = await runner.RunAsync(lowDiskCheckOnly: true);

        Assert.Equal(ScheduledRunOutcome.SkippedEnoughSpace, outcome);
        Assert.Null(cleaner.Scanned);
    }

    [Theory]
    [InlineData(ScheduleFrequency.Daily, "ScheduleByDay")]
    [InlineData(ScheduleFrequency.Weekly, "ScheduleByWeek")]
    [InlineData(ScheduleFrequency.Monthly, "ScheduleByMonth")]
    public void Task_xml_is_well_formed_and_honours_the_settings(ScheduleFrequency frequency, string element)
    {
        var schedule = new AutomationSettings
        {
            ScheduledCleanupEnabled = true,
            Frequency = frequency,
            DayOfWeek = DayOfWeek.Wednesday,
            DayOfMonth = 15,
            TimeOfDay = new TimeOnly(4, 30),
            OnlyWhenIdle = true,
            OnlyOnAcPower = false,
        };

        var xml = XDocument.Parse(WindowsTaskScheduler.BuildXml(schedule, @"C:\Program Files\Zelora Tune & Co\ZeloraTune.exe", "--scheduled-clean", lowDisk: false));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.NotNull(xml.Descendants(ns + element).SingleOrDefault());
        Assert.EndsWith("T04:30:00", xml.Descendants(ns + "StartBoundary").Single().Value, StringComparison.Ordinal);
        Assert.Equal(@"C:\Program Files\Zelora Tune & Co\ZeloraTune.exe", xml.Descendants(ns + "Command").Single().Value);
        Assert.Equal("--scheduled-clean", xml.Descendants(ns + "Arguments").Single().Value);
        Assert.Equal("true", xml.Descendants(ns + "RunOnlyIfIdle").Single().Value);
        Assert.Equal("false", xml.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("HighestAvailable", xml.Descendants(ns + "RunLevel").Single().Value);
        if (frequency == ScheduleFrequency.Weekly)
            Assert.NotNull(xml.Descendants(ns + "Wednesday").SingleOrDefault());
        if (frequency == ScheduleFrequency.Monthly)
            Assert.Equal("15", xml.Descendants(ns + "Day").Single().Value);
    }

    [Fact]
    public void Low_disk_task_repeats_every_four_hours()
    {
        var xml = XDocument.Parse(WindowsTaskScheduler.BuildXml(new AutomationSettings { LowDiskSpaceTriggerEnabled = true }, @"C:\ZeloraTune.exe", "--low-disk-check", lowDisk: true));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("PT4H", xml.Descendants(ns + "Interval").Single().Value);
    }

    public void Dispose() => _dir.Dispose();
}
