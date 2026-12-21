// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

/// <summary>Game mode switch in Settings, with a fake booster: no real app or service is touched.</summary>
public class GameModeUiTests
{
    private sealed class FakeBooster : IPlatformPerformanceBooster
    {
        public List<BoostOptions> Boosts { get; } = [];

        public int Restored { get; private set; }

        /// <summary>When set, the boost waits for it (the real one takes seconds) — or fails with its exception.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProcessSnapshot>>([]);

        public IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile) => ["WSearch", "SysMain"];

        public IReadOnlyList<string> GetDefaultClosableApps() => ["OneDrive", "Teams"];

        public async Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default)
        {
            Boosts.Add(options);
            if (Gate is { } gate)
                await gate.Task;
            var result = new BoostResult(512L << 20, 7, options.ServicesToSuspend, []) { ClosedApps = options.AppsToClose ?? [] };
            return new Session(result, () => Restored++);
        }

        public Task<IReadOnlyList<string>> RecoverInterruptedSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        private sealed class Session(BoostResult result, Action restored) : IBoostSession
        {
            public BoostResult Result { get; } = result;

            public bool IsActive { get; private set; } = true;

            public ValueTask DisposeAsync()
            {
                IsActive = false;
                restored();
                return ValueTask.CompletedTask;
            }
        }
    }

    [AvaloniaFact]
    public async Task One_click_in_settings_turns_game_mode_on_and_off()
    {
        var booster = new FakeBooster();
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(booster));
        app.Shell.Navigate("Settings");
        var settings = Assert.IsType<SettingsViewModel>(app.Shell.CurrentPage);

        settings.GameMode.IsOn = true;
        await ShellTests.WaitUntilAsync(app, () => settings.GameMode.IsOn && !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));

        var options = Assert.Single(booster.Boosts);
        Assert.Equal(BoostProfile.Game, options.Profile);
        Assert.Equal(["OneDrive", "Teams"], options.AppsToClose);
        Assert.Equal(["WSearch", "SysMain"], options.ServicesToSuspend);
        Assert.StartsWith("Açık · 2 hizmet durduruldu, 2 uygulama kapatıldı", settings.GameMode.StatusText, StringComparison.Ordinal);
        Assert.Contains("OneDrive, Teams", settings.GameMode.ClosedAppsText, StringComparison.Ordinal);
        app.Capture("settings-gamemode-tr");

        // The Speed & startup page only reports it (and cannot start work mode meanwhile).
        var performance = app.Services.GetRequiredService<PerformanceViewModel>();
        Assert.Equal("Oyun modu açık. Ayarlar sayfasından kapatabilirsiniz.", performance.ModeText);
        Assert.False(performance.StartWorkModeCommand.CanExecute(null));

        settings.GameMode.IsOn = false;
        await ShellTests.WaitUntilAsync(app, () => !settings.GameMode.IsOn && !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));
        Assert.Equal(1, booster.Restored);
        Assert.Equal("Kapalı", settings.GameMode.StatusText);
    }

    [AvaloniaFact]
    public async Task Switch_stays_on_while_game_mode_starts_and_failures_are_shown()
    {
        var booster = new FakeBooster { Gate = new TaskCompletionSource() };
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(booster));
        var settings = app.Services.GetRequiredService<SettingsViewModel>();

        settings.GameMode.IsOn = true;
        ShellFixture.Pump();
        Assert.True(settings.GameMode.IsOn); // does not jump back while apps close and services stop
        Assert.True(settings.GameMode.IsBusy);
        Assert.False(settings.GameMode.CanToggle);
        Assert.Equal("Oyun modu açılıyor…", settings.GameMode.StatusText);

        settings.GameMode.IsOn = false; // clicks meanwhile are refused
        Assert.True(settings.GameMode.IsOn);

        booster.Gate.SetResult();
        await ShellTests.WaitUntilAsync(app, () => !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));
        Assert.True(settings.GameMode.IsOn);
        settings.GameMode.IsOn = false;
        await ShellTests.WaitUntilAsync(app, () => !settings.GameMode.IsOn && !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));

        // A failure leaves the switch off and says why.
        booster.Gate = new TaskCompletionSource();
        booster.Gate.SetException(new UnauthorizedAccessException("Erişim engellendi."));
        settings.GameMode.IsOn = true;
        await ShellTests.WaitUntilAsync(app, () => !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));
        Assert.False(settings.GameMode.IsOn);
        Assert.Equal("Oyun modu değiştirilemedi: Erişim engellendi.", settings.GameMode.StatusText);
    }

    [AvaloniaFact]
    public async Task User_list_replaces_the_default_apps()
    {
        var booster = new FakeBooster();
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(booster));
        await app.Settings.UpdateAsync(s =>
        {
            s.Booster.GameModeApps = ["Spotify.exe", "Discord"];
            s.Exclusions.Processes = ["discord.exe"];
        });
        var settings = app.Services.GetRequiredService<SettingsViewModel>();

        settings.GameMode.IsOn = true;
        await ShellTests.WaitUntilAsync(app, () => settings.GameMode.IsOn && !settings.GameMode.IsBusy, TimeSpan.FromSeconds(5));

        var options = Assert.Single(booster.Boosts);
        Assert.Equal(["Spotify", "Discord"], options.AppsToClose);   // ".exe" normalized away
        Assert.Contains("discord", options.ExcludedProcesses);      // exclusions still win inside the booster
        settings.GameMode.IsOn = false;
    }
}
