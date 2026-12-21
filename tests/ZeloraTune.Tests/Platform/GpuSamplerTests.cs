// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Xunit.Abstractions;
using ZeloraTune.Platform.Windows.Monitoring;

namespace ZeloraTune.Tests.Platform;

/// <summary>GPU load from the <c>\GPU Engine(*)\Utilization Percentage</c> counter (read-only).</summary>
public sealed class GpuSamplerTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("pid_1234_luid_0x00000000_0x0000F1A2_phys_0_eng_3_engtype_3D", "luid_0x00000000_0x0000F1A2_phys_0_eng_3_engtype_3D")]
    [InlineData("pid_8_luid_0x0_0x1_phys_0_eng_0_engtype_VideoDecode", "luid_0x0_0x1_phys_0_eng_0_engtype_VideoDecode")]
    [InlineData("_Total", "_Total")]
    public void Process_shares_of_one_engine_share_a_key(string instance, string engine) =>
        Assert.Equal(engine, GpuSampler.EngineKey(instance));

    [Fact]
    public async Task Sample_is_a_percentage_or_null_when_the_machine_has_no_gpu_counters()
    {
        using var gpu = new GpuSampler();
        await Task.Delay(300);
        var value = gpu.Sample();
        output.WriteLine($"GPU load: {value?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable"}");
        Assert.True(value is null or (>= 0 and <= 100), $"GPU load {value}");
    }
}
