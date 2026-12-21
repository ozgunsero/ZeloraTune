// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Read-only health data from the OS. Windows: <c>MSFT_PhysicalDisk</c> + <c>MSFT_StorageReliabilityCounter</c>
/// (S.M.A.R.T.) and the Diagnostics-Performance event log (boot durations).
/// </summary>
public interface IPlatformHealthProbe
{
    Task<IReadOnlyList<DiskHealth>> GetDiskHealthAsync(CancellationToken cancellationToken = default);

    Task<BootInfo> GetBootInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>Static hardware facts (read once per session).</summary>
    Task<HardwareSummary> GetHardwareAsync(CancellationToken cancellationToken = default);

    /// <summary>Temperatures the OS exposes (ACPI thermal zones, NVIDIA GPUs, drives). May be empty.</summary>
    Task<IReadOnlyList<TemperatureReading>> GetTemperaturesAsync(CancellationToken cancellationToken = default);

    /// <summary>Connected adapters with cumulative counters (cheap; called on every sample).</summary>
    IReadOnlyList<NetworkAdapterInfo> GetNetworkAdapters();

    Task<SecuritySummary> GetSecurityAsync(CancellationToken cancellationToken = default);
}
