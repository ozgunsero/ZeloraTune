// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>The drive's own verdict (S.M.A.R.T. / storage driver).</summary>
public enum DiskHealthStatus
{
    Unknown,
    Healthy,
    Warning,
    Unhealthy,
}

/// <summary>
/// Health of one physical disk. Reliability counters are only available elevated and only for drives that report
/// them (many USB enclosures do not); missing values are <c>null</c>.
/// </summary>
/// <param name="Name">Model name, e.g. "Samsung SSD 990 EVO Plus 2TB".</param>
/// <param name="MediaType">SSD / HDD / NVMe.</param>
/// <param name="SizeBytes">Capacity.</param>
/// <param name="Status">Overall status reported by the drive.</param>
/// <param name="WearPercent">SSD wear used (0 = new, 100 = rated endurance reached).</param>
/// <param name="TemperatureCelsius">Current temperature.</param>
/// <param name="PowerOnHours">Total power-on time.</param>
/// <param name="UncorrectedErrors">Read + write errors the drive could not correct.</param>
/// <param name="IsExternal">Connected over USB/Thunderbolt.</param>
public sealed record DiskHealth(
    string Name,
    DriveMediaType MediaType,
    long SizeBytes,
    DiskHealthStatus Status,
    int? WearPercent,
    int? TemperatureCelsius,
    long? PowerOnHours,
    long? UncorrectedErrors,
    bool IsExternal)
{
    /// <summary>Remaining rated life for SSDs (100 − wear).</summary>
    public int? LifeRemainingPercent => WearPercent is { } wear ? Math.Clamp(100 - wear, 0, 100) : null;
}

/// <summary>Start-up timing from the OS boot performance log.</summary>
/// <param name="Time">When the boot happened.</param>
/// <param name="Duration">Time from power-on until the desktop was usable.</param>
public sealed record BootRecord(DateTimeOffset Time, TimeSpan Duration);

/// <param name="LastBoot">Time of the last (re)start.</param>
/// <param name="Uptime">Time since then.</param>
/// <param name="RecentBoots">Newest first; empty when the log is unavailable (not elevated).</param>
public sealed record BootInfo(DateTimeOffset LastBoot, TimeSpan Uptime, IReadOnlyList<BootRecord> RecentBoots);

/// <summary>Where a health issue can be fixed.</summary>
/// <param name="Page">Navigation key of the page.</param>
/// <param name="Action">Optional page action (e.g. "scan").</param>
public sealed record HealthAction(string Page, string? Action = null);

/// <summary>One thing that lowers the health score, with the points it costs and how to fix it.</summary>
public sealed record HealthIssue(string Id, LocalizedMessage Message, int Penalty, HealthAction? Fix);

public enum HealthGrade
{
    Poor,
    Fair,
    Good,
    Excellent,
}

/// <summary>Overall system health: 100 minus the penalties of the issues found.</summary>
public sealed record HealthReport(int Score, HealthGrade Grade, IReadOnlyList<HealthIssue> Issues);

/// <summary>Everything the health score is computed from (gathered by the health service).</summary>
public sealed record HealthInputs(
    long SystemDriveTotalBytes,
    long SystemDriveFreeBytes,
    long? ReclaimableJunkBytes,
    int EnabledStartupItems,
    int HighImpactStartupItems,
    TimeSpan? LastBootDuration,
    TimeSpan Uptime,
    IReadOnlyList<DiskHealth> Disks,
    DateTimeOffset? LastCleanup,
    DateTimeOffset Now)
{
    /// <summary>Security state; <c>null</c> when it could not be read.</summary>
    public SecuritySummary? Security { get; init; }
}

// ---------------- Hardware ----------------

public sealed record CpuInfo(string Name, int Cores, int LogicalProcessors, int MaxClockMhz);

/// <param name="Name">Adapter name.</param>
/// <param name="DriverVersion">Installed driver version.</param>
/// <param name="MemoryBytes">Dedicated video memory, when the driver reports it.</param>
public sealed record GpuInfo(string Name, string? DriverVersion, long? MemoryBytes);

/// <param name="Modules">Installed memory modules.</param>
/// <param name="Slots">Memory slots on the board (0 = unknown).</param>
/// <param name="TotalBytes">Installed memory.</param>
/// <param name="SpeedMhz">Configured speed of the modules.</param>
public sealed record MemoryInfo(int Modules, int Slots, long TotalBytes, int? SpeedMhz);

public sealed record HardwareSummary(
    string? Manufacturer,
    string? Model,
    CpuInfo? Cpu,
    IReadOnlyList<GpuInfo> Gpus,
    MemoryInfo? Memory,
    string? Motherboard,
    string? BiosVersion,
    DateOnly? BiosDate);

// ---------------- Temperatures ----------------

public enum TemperatureSource
{
    Cpu,
    Gpu,
    Disk,
}

/// <summary>One sensor reading; only sources the OS exposes without kernel drivers.</summary>
public sealed record TemperatureReading(TemperatureSource Source, string Name, double Celsius);

// ---------------- Network ----------------

public enum NetworkKind
{
    Ethernet,
    WiFi,
    Cellular,
    Other,
}

/// <summary>An active network connection with its cumulative byte counters (the UI derives the rate).</summary>
public sealed record NetworkAdapterInfo(string Name, NetworkKind Kind, string? IPv4Address, long LinkSpeedBitsPerSecond, long BytesReceived, long BytesSent);

// ---------------- Security ----------------

/// <param name="Name">Antivirus product (Windows Defender or a third-party one).</param>
/// <param name="Enabled">Real-time protection on.</param>
/// <param name="UpToDate">Signatures current.</param>
public sealed record AntivirusInfo(string Name, bool Enabled, bool UpToDate);

/// <param name="Antivirus">Registered products; empty = none found.</param>
/// <param name="FirewallEnabled">All firewall profiles on (<c>null</c> = unknown).</param>
/// <param name="UacEnabled">User Account Control on.</param>
/// <param name="SecureBoot">UEFI Secure Boot on (<c>null</c> = legacy BIOS / unknown).</param>
/// <param name="RebootPending">Updates wait for a restart.</param>
/// <param name="LastUpdateInstalled">Most recent installed Windows update.</param>
/// <param name="LastRestorePoint">Most recent system restore point.</param>
public sealed record SecuritySummary(
    IReadOnlyList<AntivirusInfo> Antivirus,
    bool? FirewallEnabled,
    bool UacEnabled,
    bool? SecureBoot,
    bool RebootPending,
    DateTimeOffset? LastUpdateInstalled,
    DateTimeOffset? LastRestorePoint);
