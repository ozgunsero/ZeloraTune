// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.App.Hosting;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

/// <summary>CommandCenter's local control pipe, with a fake booster and a private pipe name (never the real app's).</summary>
public class RemoteControlTests
{
    private sealed class FakeBooster : IPlatformPerformanceBooster
    {
        public List<BoostProfile> Boosts { get; } = [];

        public int Restored { get; private set; }

        public Task<IReadOnlyList<ProcessSnapshot>> GetProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProcessSnapshot>>([]);

        public IReadOnlyList<string> GetDefaultSuspendableServices(BoostProfile profile) => ["WSearch"];

        public IReadOnlyList<string> GetDefaultClosableApps() => ["OneDrive"];

        public Task<IBoostSession> BoostAsync(BoostOptions options, CancellationToken cancellationToken = default)
        {
            Boosts.Add(options.Profile);
            var result = new BoostResult(256L << 20, 3, options.ServicesToSuspend, []) { ClosedApps = options.AppsToClose ?? [] };
            return Task.FromResult<IBoostSession>(new Session(result, () => Restored++));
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

    private static RemoteControlServer Server(ShellFixture app, string pipeName = "unused") => new(
        app.Services.GetRequiredService<BoostModeController>(),
        app.Services.GetRequiredService<IPlatformPerformanceBooster>(),
        app.Settings,
        app.Services.GetRequiredService<ILocalizationService>(),
        NullLogger<RemoteControlServer>.Instance,
        work => work(),
        pipeName);

    private static JsonElement Json(RemoteResponse response) => JsonElement.Parse(response.ToJson());

    [Theory]
    [InlineData("""{"op":"status"}""", true)]
    [InlineData("""{"op":"boost"}""", true)]
    [InlineData("""{"op":"mode","mode":"game","on":true}""", true)]
    [InlineData("""{"op":"mode","mode":"work","on":false}""", true)]
    [InlineData("""{"op":"mode","mode":"quick","on":true}""", false)]
    [InlineData("""{"op":"mode","mode":"game"}""", false)]
    [InlineData("""{"op":"mode","mode":"game","on":"yes"}""", false)]
    [InlineData("""{"op":"uninstall"}""", false)]
    [InlineData("""["status"]""", false)]
    [InlineData("not json", false)]
    public void Parses_only_the_three_commands(string line, bool valid) =>
        Assert.Equal(valid, RemoteControlServer.TryParse(line, out _, out _, out _));

    [AvaloniaFact]
    public async Task Commands_are_refused_until_the_user_allows_them()
    {
        var booster = new FakeBooster();
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(booster));
        Assert.False(app.Settings.Current.Booster.AllowRemoteControl);
        var server = Server(app);

        var refused = Json(await server.HandleAsync("""{"op":"mode","mode":"game","on":true}"""));
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("disabled", refused.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, refused.GetProperty("mode").ValueKind);
        Assert.Empty(booster.Boosts);
        Assert.Equal("bad_request", Json(await server.HandleAsync("{}")).GetProperty("error").GetString());
    }

    [AvaloniaFact]
    public async Task Game_and_work_mode_switch_and_quick_boost_runs()
    {
        var booster = new FakeBooster();
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(booster));
        await app.Settings.UpdateAsync(s => s.Booster.AllowRemoteControl = true);
        var server = Server(app);
        var modes = app.Services.GetRequiredService<BoostModeController>();

        var status = Json(await server.HandleAsync("""{"op":"status"}"""));
        Assert.True(status.GetProperty("ok").GetBoolean());
        Assert.Equal("none", status.GetProperty("mode").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", status.GetProperty("version").GetString());

        var game = Json(await server.HandleAsync("""{"op":"mode","mode":"game","on":true}"""));
        Assert.True(game.GetProperty("ok").GetBoolean());
        Assert.Equal("game", game.GetProperty("mode").GetString());
        Assert.Equal(BoostProfile.Game, modes.ActiveMode);
        Assert.False(string.IsNullOrEmpty(game.GetProperty("message").GetString()));

        // Turning on game mode again does nothing; work mode replaces it (game is restored first).
        await server.HandleAsync("""{"op":"mode","mode":"game","on":true}""");
        Assert.Equal([BoostProfile.Game], booster.Boosts);
        var work = Json(await server.HandleAsync("""{"op":"mode","mode":"work","on":true}"""));
        Assert.Equal("work", work.GetProperty("mode").GetString());
        Assert.Equal(1, booster.Restored);

        // "Game off" while work runs leaves work alone; "work off" ends it.
        Assert.Equal("work", Json(await server.HandleAsync("""{"op":"mode","mode":"game","on":false}""")).GetProperty("mode").GetString());
        Assert.Equal("none", Json(await server.HandleAsync("""{"op":"mode","mode":"work","on":false}""")).GetProperty("mode").GetString());
        Assert.Equal(2, booster.Restored);
        Assert.Null(modes.ActiveMode);

        var boost = Json(await server.HandleAsync("""{"op":"boost"}"""));
        Assert.True(boost.GetProperty("ok").GetBoolean());
        Assert.Equal(BoostProfile.Quick, booster.Boosts[^1]);
        Assert.Contains("256", boost.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Null(modes.ActiveMode);
    }

    [AvaloniaFact]
    public async Task Keeps_answering_over_the_pipe()
    {
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(new FakeBooster()));
        var name = "ZeloraTune.Remote.Test." + Guid.NewGuid().ToString("N");
        await using var server = Server(app, name);
        server.Start();

        // One after another: the pipe must survive every client, and its name must never disappear in between.
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal("disabled", JsonElement.Parse(await Task.Run(() => AskAsync(name))).GetProperty("error").GetString());
            Assert.NotEmpty(Directory.GetFiles(@"\\.\pipe\", name));
        }

        // Several widgets ask at once, more than there are connections.
        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => AskAsync(name))));
        Assert.All(answers, a => Assert.Contains("disabled", a, StringComparison.Ordinal));

        // A client that connects and leaves without a word does not take it down either.
        await using (var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            await silent.ConnectAsync(5000);
        Assert.Contains("disabled", await Task.Run(() => AskAsync(name)), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Waits_for_its_name_instead_of_sharing_it()
    {
        await using var app = await ShellFixture.StartAsync("en-US", configure: s => s.AddSingleton<IPlatformPerformanceBooster>(new FakeBooster()));
        var name = "ZeloraTune.Remote.Test." + Guid.NewGuid().ToString("N");
        await using var server = Server(app, name);
        await using (var other = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            server.Start();
            await Task.Delay(300);
            Assert.Single(Directory.GetFiles(@"\\.\pipe\", name));
        }

        // The name is free again: the server takes it without a restart.
        Assert.Contains("disabled", await Task.Run(() => AskAsync(name)), StringComparison.Ordinal);
    }

    private static async Task<string> AskAsync(string name)
    {
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await client.WriteAsync(Encoding.UTF8.GetBytes("{\"op\":\"status\"}\n"));
        using var reader = new StreamReader(client, Encoding.UTF8);
        return await reader.ReadLineAsync() ?? string.Empty;
    }

    [Fact]
    public async Task Long_or_unterminated_requests_are_dropped()
    {
        using var tooLong = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 2000) + "\n"));
        Assert.Null(await RemoteControlServer.ReadLineAsync(tooLong, CancellationToken.None));
        using var unterminated = new MemoryStream(Encoding.UTF8.GetBytes("{\"op\":\"status\"}"));
        Assert.Null(await RemoteControlServer.ReadLineAsync(unterminated, CancellationToken.None));
        using var ok = new MemoryStream(Encoding.UTF8.GetBytes("{\"op\":\"status\"}\r\n"));
        Assert.Equal("{\"op\":\"status\"}", await RemoteControlServer.ReadLineAsync(ok, CancellationToken.None));
    }
}
