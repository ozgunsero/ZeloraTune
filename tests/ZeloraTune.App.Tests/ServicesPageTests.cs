// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels.SystemServices;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

/// <summary>The services page with an in-memory service manager: list, filters, stop/delete rules and adding a service.</summary>
public sealed class ServicesPageTests
{
    private sealed class FakeServiceManager : IPlatformServiceManager
    {
        public List<SystemServiceInfo> Services { get; } =
        [
            Info("Spooler", "Yazdırma Biriktiricisi", ServiceRunState.Running, microsoft: true),
            Info("WinDefend", "Microsoft Defender Antivirus", ServiceRunState.Running, microsoft: true, isProtected: true),
            Info("FabrikamAgent", "Fabrikam Agent", ServiceRunState.Stopped),
            Info("MyBot", "My Bot", ServiceRunState.Running, created: true, hosted: @"C:\Bots\bot.exe"),
        ];

        public List<string> Calls { get; } = [];

        public ServiceCreateRequest? Created { get; private set; }

        public bool IsSupported => true;

        public bool CanHostApplications => true;

        private static SystemServiceInfo Info(string name, string display, ServiceRunState state, bool microsoft = false, bool isProtected = false, bool created = false, string? hosted = null) =>
            new(name, display, $"{display} description", state, ServiceStartMode.Automatic, $@"C:\Windows\{name}.exe", $@"C:\Windows\{name}.exe",
                "LocalSystem", microsoft, isProtected, !isProtected && state == ServiceRunState.Running, created, hosted);

        public Task<IReadOnlyList<SystemServiceInfo>> GetServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SystemServiceInfo>>([.. Services]);

        private Task<ItemResult> Set(string call, string name, ServiceRunState? state)
        {
            Calls.Add($"{call}:{name}");
            var index = Services.FindIndex(s => s.Name == name);
            if (state is { } s && index >= 0)
                Services[index] = Services[index] with { State = s, CanStop = s == ServiceRunState.Running };
            return Task.FromResult(new ItemResult(name, ItemOutcome.Succeeded));
        }

        public Task<ItemResult> StartAsync(string name, CancellationToken cancellationToken = default) => Set("start", name, ServiceRunState.Running);

        public Task<ItemResult> StopAsync(string name, CancellationToken cancellationToken = default) => Set("stop", name, ServiceRunState.Stopped);

        public Task<ItemResult> RestartAsync(string name, CancellationToken cancellationToken = default) => Set("restart", name, ServiceRunState.Running);

        public string? Validate(ServiceCreateRequest request) =>
            string.IsNullOrWhiteSpace(request.ExecutablePath) ? "Services.Error.Program" :
            Services.Any(s => s.Name.Equals(request.Name, StringComparison.OrdinalIgnoreCase)) ? "Services.Error.Exists" : null;

        public bool IsWritableByStandardUsers(string executablePath) => false;

        public Task<ItemResult> CreateAsync(ServiceCreateRequest request, CancellationToken cancellationToken = default)
        {
            Created = request;
            Services.Add(new SystemServiceInfo(request.Name, request.DisplayName, request.Description, ServiceRunState.Running, request.StartMode,
                "host", request.ExecutablePath, "LocalSystem", false, false, true, true, request.ExecutablePath));
            return Task.FromResult(new ItemResult(request.Name, ItemOutcome.Succeeded));
        }

        public Task<ItemResult> DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            Calls.Add($"delete:{name}");
            Services.RemoveAll(s => s.Name == name);
            return Task.FromResult(new ItemResult(name, ItemOutcome.Succeeded));
        }
    }

    private static async Task<(ShellFixture App, ServicesViewModel Page, FakeServiceManager Manager)> OpenAsync(string language)
    {
        var manager = new FakeServiceManager();
        var app = await ShellFixture.StartAsync(language, configure: s => s.AddSingleton<IPlatformServiceManager>(manager));
        app.Window.Width = 1400;
        app.Window.Height = 900;
        app.Shell.Navigate("Services");
        var page = Assert.IsType<ServicesViewModel>(app.Shell.CurrentPage);
        for (var i = 0; i < 200 && page.VisibleServices.Count == 0; i++)
        {
            ShellFixture.Pump();
            await Task.Delay(10);
        }

        return (app, page, manager);
    }

    [AvaloniaFact]
    public async Task Lists_filters_and_controls_services()
    {
        var (app, page, manager) = await OpenAsync("tr-TR");
        await using var _app = app;

        Assert.Equal(4, page.VisibleServices.Count);
        Assert.Contains("4", page.SummaryText, StringComparison.Ordinal);

        page.SelectedView = page.Views[(int)ServiceView.ThirdParty];
        Assert.Equal(["Fabrikam Agent", "My Bot"], page.VisibleServices.Select(s => s.DisplayName));
        page.SelectedView = page.Views[(int)ServiceView.CreatedByApp];
        Assert.Equal("MyBot", Assert.Single(page.VisibleServices).Name);
        page.SelectedView = page.Views[0];
        page.SearchText = "spool";
        var spooler = Assert.Single(page.VisibleServices);
        page.SearchText = null;

        // Protected services offer no stop; deleting is only for services added here.
        var defender = page.VisibleServices.Single(s => s.Name == "WinDefend");
        Assert.False(defender.CanStop);
        Assert.False(defender.IsCreatedByApp);
        Assert.False(page.VisibleServices.Single(s => s.Name == "Spooler").IsCreatedByApp);

        // Stopping a Windows component asks first.
        await page.StopCommand.ExecuteAsync(spooler);
        Assert.Contains("stop:Spooler", manager.Calls);
        Assert.Contains(app.Dialogs.Confirmations, m => m.Contains("Yazdırma Biriktiricisi", StringComparison.Ordinal));

        await page.StartCommand.ExecuteAsync(page.VisibleServices.Single(s => s.Name == "FabrikamAgent"));
        Assert.Contains("start:FabrikamAgent", manager.Calls);

        var bot = page.VisibleServices.Single(s => s.Name == "MyBot");
        Assert.Contains(@"C:\Bots\bot.exe", bot.Command, StringComparison.Ordinal);
        page.SelectedView = page.Views[(int)ServiceView.CreatedByApp];
        app.Capture("services-tr");
        await page.DeleteCommand.ExecuteAsync(bot);
        Assert.Contains("delete:MyBot", manager.Calls);
        Assert.DoesNotContain(page.VisibleServices, s => s.Name == "MyBot");
    }

    [AvaloniaFact]
    public async Task Adds_a_program_as_a_hosted_service()
    {
        var (app, page, manager) = await OpenAsync("en-US");
        await using var _app = app;

        page.OpenAddCommand.Execute(null);
        Assert.True(page.IsAddOpen);
        Assert.True(page.NewUseHost); // the installed copy can host
        Assert.False(page.CanChooseAccount);

        await page.CreateCommand.ExecuteAsync(null);
        Assert.Equal(app.Localization["Services.Error.Program"], page.FormErrorText);

        page.NewExecutable = @"C:\Tools\Sync Agent.exe";
        Assert.Equal("SyncAgent", page.NewName);
        Assert.Equal("Sync Agent", page.NewDisplayName);
        page.NewArguments = "--port 8080";
        app.Capture("services-add-en");

        await page.CreateCommand.ExecuteAsync(null);
        var request = Assert.IsType<ServiceCreateRequest>(manager.Created);
        Assert.True(request.UseHost);
        Assert.Equal(ServiceAccount.LocalSystem, request.Account);
        Assert.Equal("--port 8080", request.Arguments);
        Assert.False(page.IsAddOpen);
        Assert.Contains(page.VisibleServices, s => s.Name == "SyncAgent");
    }

    [AvaloniaFact]
    public void Every_service_text_exists_in_every_language()
    {
        var root = AppContext.BaseDirectory;
        var dir = Path.Combine(root, "Locales");
        var reference = System.Text.Json.JsonElement.Parse(File.ReadAllText(Path.Combine(dir, "en-US.json"))).GetProperty("Services");
        foreach (var lang in new[] { "tr-TR", "de-DE", "fr-FR", "it-IT" })
        {
            var other = System.Text.Json.JsonElement.Parse(File.ReadAllText(Path.Combine(dir, lang + ".json"))).GetProperty("Services");
            Assert.Equal(Keys(reference), Keys(other));
        }

        static List<string> Keys(System.Text.Json.JsonElement e, string prefix = "") =>
            [.. e.EnumerateObject().SelectMany(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Object ? Keys(p.Value, prefix + p.Name + ".") : [prefix + p.Name]).Order(StringComparer.Ordinal)];
    }
}
