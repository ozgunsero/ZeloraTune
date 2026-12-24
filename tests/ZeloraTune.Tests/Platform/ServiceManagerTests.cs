// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Services;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// The Windows service manager without creating real services: listing (read-only), request validation, command
/// lines and the refusals (protected services, services the app did not create).
/// </summary>
public sealed class ServiceManagerTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly string _exe;

    public ServiceManagerTests()
    {
        _exe = _dir.Combine("agent.exe");
        File.WriteAllBytes(_exe, [0x4D, 0x5A]);
    }

    public void Dispose() => _dir.Dispose();

    private static WindowsServiceManager Create(string? host = @"C:\Program Files\Zelora Tune\ZeloraTune.exe") =>
        new(NullLogger<WindowsServiceManager>.Instance, () => host, WindowsPerformanceBooster.IsNeverStopped);

    private ServiceCreateRequest Request(string name = "ZeloraTuneTestAgent", bool host = true, ServiceAccount account = ServiceAccount.LocalSystem, string? exe = null) =>
        new(name, "Test agent", null, exe ?? _exe, "--port 8080", null, ServiceStartMode.Automatic, account, host, true, false);

    [Fact]
    public async Task Lists_the_installed_services()
    {
        var services = await Create().GetServicesAsync();
        var rpc = Assert.Single(services, s => s.Name.Equals("RpcSs", StringComparison.OrdinalIgnoreCase));
        Assert.True(rpc.IsProtected);
        Assert.False(rpc.CanStop);
        Assert.True(rpc.IsMicrosoft);
        Assert.False(rpc.IsCreatedByApp);
        Assert.Contains(services, s => s.State == ServiceRunState.Running);
    }

    [Fact]
    public void Validates_requests()
    {
        var manager = Create();
        Assert.Null(manager.Validate(Request()));
        Assert.Equal("Services.Error.Name", manager.Validate(Request(name: "bad name")));
        Assert.Equal("Services.Error.Name", manager.Validate(Request(name: @"..\x")));
        Assert.Equal("Services.Error.Name", manager.Validate(Request(name: new string('a', 81))));
        Assert.Equal("Services.Error.Exists", manager.Validate(Request(name: "Spooler")));
        Assert.Equal("Services.Error.Program", manager.Validate(Request(exe: "agent.exe")));
        Assert.Equal("Services.Error.Program", manager.Validate(Request(exe: _dir.Combine("missing.exe"))));
        Assert.Equal("Services.Error.HostAccount", manager.Validate(Request(account: ServiceAccount.LocalService)));
        Assert.Null(manager.Validate(Request(host: false, account: ServiceAccount.NetworkService)));
        Assert.Equal("Services.Error.HostNeedsInstall", Create(host: null).Validate(Request()));

        var own = _dir.Combine("ZeloraTune.exe");
        File.WriteAllBytes(own, [0x4D, 0x5A]);
        Assert.Equal("Services.Error.OwnProgram", manager.Validate(Request(exe: own)));
        Assert.Equal("Services.Error.Arguments", manager.Validate(Request() with { Arguments = "a\r\nb" }));
    }

    [Fact]
    public void Builds_command_lines()
    {
        Assert.Equal(@"""C:\Program Files\Zelora Tune\ZeloraTune.exe"" --service-host=ZeloraTuneTestAgent",
            WindowsServiceManager.CommandLine(Request(), @"C:\Program Files\Zelora Tune\ZeloraTune.exe"));
        Assert.Equal($"\"{_exe}\" --port 8080", WindowsServiceManager.CommandLine(Request(host: false), null));
        Assert.Null(WindowsServiceManager.AccountName(ServiceAccount.LocalSystem));
        Assert.Equal(@"NT AUTHORITY\LocalService", WindowsServiceManager.AccountName(ServiceAccount.LocalService));
    }

    [Fact]
    public async Task Refuses_protected_and_foreign_services()
    {
        var manager = Create();
        Assert.Equal(ItemOutcome.Excluded, (await manager.StopAsync("WinDefend")).Outcome);
        Assert.Equal(ItemOutcome.Excluded, (await manager.RestartAsync("RpcSs")).Outcome);
        var delete = await manager.DeleteAsync("Spooler");
        Assert.Equal(ItemOutcome.Excluded, delete.Outcome);
        Assert.Equal("Services.Error.NotOurs", delete.Message?.Key);
        Assert.Equal(ItemOutcome.NotFound, (await manager.DeleteAsync("ZeloraTuneNoSuchService" + Guid.NewGuid().ToString("N")[..6])).Outcome);
    }

    [Fact]
    public void Game_mode_lists_more_idle_services_but_keeps_gaming_ones()
    {
        var list = new WindowsPerformanceBooster(new WindowsProtectionPolicy(new DefaultAppPaths()), new DefaultAppPaths(_dir.Combine("r"), _dir.Combine("l"), _dir.Combine("x")), NullLogger<WindowsPerformanceBooster>.Instance).GetDefaultSuspendableServices(BoostProfile.Game);
        foreach (var idle in new[] { "DPS", "RemoteRegistry", "WalletService", "MozillaMaintenance" })
            Assert.Contains(idle, list);
        foreach (var kept in new[] { "XblAuthManager", "XboxGipSvc", "SSDPSRV", "ClickToRunSvc", "UsoSvc", "TabletInputService", "Audiosrv" })
            Assert.DoesNotContain(kept, list, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(list.Count, list.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
