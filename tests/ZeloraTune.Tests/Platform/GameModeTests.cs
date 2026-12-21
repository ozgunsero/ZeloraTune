// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// Game mode closes and reopens background apps. The "app" is a copy of cmd.exe with a unique name, so no real
/// program of the user is ever touched; nothing is trimmed (threshold = max) and no service is stopped.
/// </summary>
public sealed class GameModeTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly string _name = "ZeloraTuneGameModeTest" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _exe;

    public GameModeTests()
    {
        _exe = _dir.Combine(_name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), _exe);
    }

    private const string Arguments = "/d /c ping -n 120 127.0.0.1";

    private Process StartApp() => Process.Start(new ProcessStartInfo(_exe, Arguments) { UseShellExecute = false, CreateNoWindow = true })!;

    private WindowsPerformanceBooster CreateBooster() =>
        new(new WindowsProtectionPolicy(new DefaultAppPaths()), new DefaultAppPaths(_dir.Combine("r"), _dir.Combine("l"), _dir.Combine("x")), NullLogger<WindowsPerformanceBooster>.Instance);

    private BoostOptions GameOptions() =>
        new(BoostProfile.Game, long.MaxValue, new HashSet<string>(), [], [_name]);

    private Process[] Running() => Process.GetProcessesByName(_name);

    [Fact]
    public async Task Game_mode_closes_the_app_and_reopens_it_with_its_arguments()
    {
        using (StartApp())
        {
            await WaitAsync(() => Running().Length > 0);
            var booster = CreateBooster();

            await using (var session = await booster.BoostAsync(GameOptions()))
            {
                Assert.True(session.IsActive);
                Assert.Equal([_name], session.Result.ClosedApps);
                await WaitAsync(() => Running().Length == 0);

                // Journaled before closing: a crash now would still reopen it at the next launch.
                var journal = await File.ReadAllTextAsync(_dir.Combine("l", "Protected", "boost-session.json"));
                Assert.Contains(_name, journal, StringComparison.Ordinal);
                Assert.Contains("ping -n 120", journal, StringComparison.Ordinal);
            }

            // Session ended → the app runs again, with the same command line.
            await WaitAsync(() => Running().Length > 0);
            Assert.False(File.Exists(_dir.Combine("l", "Protected", "boost-session.json")));
        }
    }

    [Fact]
    public async Task Excluded_apps_are_never_closed()
    {
        using (StartApp())
        {
            await WaitAsync(() => Running().Length > 0);
            var options = GameOptions() with { ExcludedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _name } };

            await using var session = await CreateBooster().BoostAsync(options);

            Assert.Empty(session.Result.ClosedApps);
            Assert.NotEmpty(Running());
        }
    }

    [Fact]
    public async Task Apps_of_an_interrupted_session_are_reopened_at_next_launch()
    {
        Directory.CreateDirectory(_dir.Combine("l", "Protected"));
        var journal = $$"""{"Services":[],"Apps":[{"Name":"{{_name}}","Path":{{System.Text.Json.JsonSerializer.Serialize(_exe)}},"Arguments":"{{Arguments}}"}]}""";
        await File.WriteAllTextAsync(_dir.Combine("l", "Protected", "boost-session.json"), journal);

        var restarted = await CreateBooster().RecoverInterruptedSessionAsync();

        Assert.Equal([_name], restarted);
        await WaitAsync(() => Running().Length > 0);
    }

    [Fact]
    public void Store_app_ids_are_read_and_validated_before_they_reach_a_command_line()
    {
        Assert.Null(BackgroundApps.AppUserModelIdOf(Environment.ProcessId)); // a classic desktop process
        Assert.True(BackgroundApps.IsValidAppUserModelId("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App"));
        Assert.True(BackgroundApps.IsValidAppUserModelId("MSTeams_8wekyb3d8bbwe!MSTeams"));
        Assert.False(BackgroundApps.IsValidAppUserModelId("x!App\" & calc"));
        Assert.False(BackgroundApps.IsValidAppUserModelId("NoAppSeparator"));
        Assert.False(BackgroundApps.IsValidAppUserModelId(@"..\..\evil!App"));
    }

    [Fact]
    public void Default_list_keeps_voice_chat_browsers_and_this_assistant_open()
    {
        var apps = BackgroundApps.DefaultGameModeApps;
        Assert.Contains("WhatsApp.Root", apps);
        Assert.Contains("CrossDeviceService", apps);
        foreach (var kept in new[] { "Discord", "msedge", "chrome", "firefox", "Spotify", "claude", "steam", "explorer" })
            Assert.DoesNotContain(kept, apps, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition not met in time.");
            await Task.Delay(100);
        }
    }

    public void Dispose()
    {
        foreach (var process in Running())
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        _dir.Dispose();
    }
}
