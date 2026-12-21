// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Monitoring;

namespace ZeloraTune.Tests.Platform;

/// <summary>Read-only probes against the real machine; elevated-only sources may legitimately be empty.</summary>
public class HealthProbeTests
{
    private sealed class NoRestorePoints : IPlatformRestorePointService
    {
        public bool IsSupported => false;

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorePointEntry>>([]);
    }

    private static WindowsHealthProbe Probe() => new(new NoRestorePoints(), NullLogger<WindowsHealthProbe>.Instance);

    [Fact]
    public async Task Physical_disks_are_listed_with_their_status()
    {
        var disks = await Probe().GetDiskHealthAsync();

        Assert.NotEmpty(disks);
        Assert.All(disks, d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.All(disks, d => Assert.True(d.SizeBytes > 0));
    }

    [Fact]
    public async Task Hardware_summary_names_the_processor_and_memory()
    {
        var hardware = await Probe().GetHardwareAsync();

        Assert.NotNull(hardware.Cpu);
        Assert.True(hardware.Cpu!.Cores > 0);
        Assert.Equal(Environment.ProcessorCount, hardware.Cpu.LogicalProcessors);
        Assert.True(hardware.Memory?.TotalBytes > 0);
        Assert.NotEmpty(hardware.Gpus);
    }

    [Fact]
    public async Task Uptime_and_security_are_read_without_errors()
    {
        var probe = Probe();

        var boot = await probe.GetBootInfoAsync();
        var security = await probe.GetSecurityAsync();
        var temperatures = await probe.GetTemperaturesAsync();
        var adapters = probe.GetNetworkAdapters();

        Assert.True(boot.Uptime > TimeSpan.Zero);
        Assert.True(boot.LastBoot < DateTimeOffset.Now);
        Assert.NotNull(security.Antivirus);
        Assert.All(temperatures, t => Assert.InRange(t.Celsius, 1, 125));
        Assert.All(adapters, a => Assert.True(a.BytesReceived >= 0));
    }

    [Fact]
    public void Boot_events_are_parsed_from_the_event_log_xml()
    {
        const string xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>100</EventID><TimeCreated SystemTime='2026-10-17T07:12:03.1234567Z'/></System><EventData><Data Name='BootTsVersion'>2</Data><Data Name='BootTime'>38250</Data></EventData></Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>100</EventID><TimeCreated SystemTime='2026-10-15T08:00:00.0000000Z'/></System><EventData><Data Name='BootTime'>21000</Data></EventData></Event>
            """;

        var boots = WindowsHealthProbe.ParseBootEvents(xml).ToList();

        Assert.Equal(2, boots.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(38250), boots[0].Duration);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 7, 12, 3, TimeSpan.Zero).AddTicks(1234567), boots[0].Time);
        Assert.Equal(TimeSpan.FromSeconds(21), boots[1].Duration);
    }
}
