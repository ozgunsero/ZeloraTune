// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels;
using ZeloraTune.Core.Common;

namespace ZeloraTune.App.Tests;

/// <summary>The shell-wide "restart needed" banner. The machine is never restarted: tests use <see cref="TestRestart"/>.</summary>
public sealed class RestartBannerTests
{
    [AvaloniaFact]
    public async Task A_request_shows_the_banner_and_restart_asks_first_then_counts_down_and_can_be_cancelled()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var banner = app.Shell.Restart;
        Assert.False(banner.IsVisible);

        banner.Request(RestartReason.SystemSettings);
        banner.Request(RestartReason.PendingDeletes);
        ShellFixture.Pump();
        Assert.True(banner.IsVisible);
        Assert.Contains(app.Localization["Restart.Title"], app.VisibleTexts());
        Assert.Contains(app.Localization["Restart.Reason.PendingDeletes"], banner.ReasonsText);
        app.Capture("restart-banner-tr");

        var restart = banner.RestartNowCommand.ExecuteAsync(null);
        await ShellTests.WaitUntilAsync(app, () => banner.IsScheduled);
        Assert.Single(app.Dialogs.Confirmations);
        Assert.Equal([RestartBannerViewModel.Countdown], app.Restart.Scheduled);
        Assert.NotNull(banner.CountdownText);

        await banner.CancelCommand.ExecuteAsync(null);
        await restart;
        Assert.Equal(1, app.Restart.Cancelled);
        Assert.False(banner.IsScheduled);
        Assert.Equal(app.Localization["Restart.Cancelled"], banner.StatusText);
    }

    [AvaloniaFact]
    public async Task Later_hides_the_banner_until_the_next_request()
    {
        await using var app = await ShellFixture.StartAsync();
        var banner = app.Shell.Restart;
        banner.Request(RestartReason.Uninstall);
        banner.LaterCommand.Execute(null);
        Assert.False(banner.IsVisible);

        banner.Request(RestartReason.Restore);
        Assert.True(banner.IsVisible);
    }

    [AvaloniaFact]
    public async Task The_request_survives_closing_the_app_but_not_a_restart()
    {
        await using var app = await ShellFixture.StartAsync();
        var paths = app.Services.GetRequiredService<IAppPaths>();
        var boot = new TestRestart { BootTimeUtc = DateTimeOffset.UtcNow.AddHours(-3) };

        var before = new RestartBannerViewModel(boot, app.Dialogs, paths, app.Localization);
        before.Request(RestartReason.SystemSettings);
        before.Dispose();

        // The app is opened again during the same boot: the banner is back.
        var reopened = new RestartBannerViewModel(new TestRestart { BootTimeUtc = boot.BootTimeUtc.AddSeconds(20) }, app.Dialogs, paths, app.Localization);
        Assert.Equal([RestartReason.SystemSettings], reopened.Reasons);

        // After a restart (a later boot time) it is gone.
        var afterRestart = new RestartBannerViewModel(new TestRestart { BootTimeUtc = DateTimeOffset.UtcNow }, app.Dialogs, paths, app.Localization);
        Assert.False(afterRestart.IsVisible);
    }

    [AvaloniaFact]
    public async Task A_file_from_before_the_last_restart_is_ignored_and_removed()
    {
        await using var app = await ShellFixture.StartAsync();
        var data = app.Services.GetRequiredService<IAppPaths>().DataDirectory;
        var file = Path.Combine(data, "restart-required.txt");
        Directory.CreateDirectory(data);

        // Written during an earlier boot: the restart has happened since.
        File.WriteAllLines(file, [DateTimeOffset.UtcNow.AddDays(-2).UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture), "SystemSettings"]);
        var stale = new RestartBannerViewModel(new TestRestart(), app.Dialogs, app.Services.GetRequiredService<IAppPaths>(), app.Localization);
        Assert.False(stale.IsVisible);
        Assert.False(File.Exists(file));

        // Written during this boot (unknown lines are ignored).
        var restart = new TestRestart();
        File.WriteAllLines(file, [restart.BootTimeUtc.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture), "PendingDeletes", "Format C:"]);
        var current = new RestartBannerViewModel(restart, app.Dialogs, app.Services.GetRequiredService<IAppPaths>(), app.Localization);
        Assert.True(current.IsVisible);
        Assert.Equal([RestartReason.PendingDeletes], current.Reasons);
    }
}
