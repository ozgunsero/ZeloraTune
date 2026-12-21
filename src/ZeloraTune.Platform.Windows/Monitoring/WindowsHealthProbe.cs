// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Monitoring;

/// <summary>
/// Read-only system health from sources Windows exposes without extra drivers:
/// <c>MSFT_PhysicalDisk</c> / <c>MSFT_StorageReliabilityCounter</c> (S.M.A.R.T., elevated), the Diagnostics-Performance
/// event log (boot times, elevated), CIM hardware classes, ACPI thermal zones, NVIDIA's NVML (installed with the driver
/// into System32), <see cref="NetworkInterface"/>, Security Center and the registry. Every source is optional: a
/// failing one yields "unknown", never an exception.
/// </summary>
public sealed partial class WindowsHealthProbe(IPlatformRestorePointService restorePoints, ILogger<WindowsHealthProbe> logger) : IPlatformHealthProbe
{
    private const string StorageNamespace = @"root\Microsoft\Windows\Storage";
    private const string BootLog = "Microsoft-Windows-Diagnostics-Performance/Operational";
    private static readonly XNamespace EventNs = "http://schemas.microsoft.com/win/2004/08/events/event";

    // ---------------- disks ----------------

    public Task<IReadOnlyList<DiskHealth>> GetDiskHealthAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<DiskHealth>>(() =>
        {
            var counters = new Dictionary<string, ManagementBaseObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var counter in Query(StorageNamespace, "SELECT DeviceId, Wear, Temperature, PowerOnHours, ReadErrorsUncorrected, WriteErrorsUncorrected FROM MSFT_StorageReliabilityCounter"))
            {
                if (counter["DeviceId"]?.ToString() is { } id)
                    counters[id] = counter;
            }

            var disks = new List<DiskHealth>();
            foreach (var disk in Query(StorageNamespace, "SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, Size FROM MSFT_PhysicalDisk"))
            {
                var busType = ToInt(disk["BusType"]);
                var media = ToInt(disk["MediaType"]) switch
                {
                    3 => DriveMediaType.Hdd,
                    4 or 5 => busType == 17 ? DriveMediaType.Nvme : DriveMediaType.Ssd,
                    _ => DriveMediaType.Unknown,
                };
                var status = ToInt(disk["HealthStatus"]) switch
                {
                    0 => DiskHealthStatus.Healthy,
                    1 => DiskHealthStatus.Warning,
                    2 => DiskHealthStatus.Unhealthy,
                    _ => DiskHealthStatus.Unknown,
                };

                int? wear = null, temperature = null;
                long? hours = null, errors = null;
                if (disk["DeviceId"]?.ToString() is { } id && counters.TryGetValue(id, out var c))
                {
                    // Drives that do not report a value return 0; for wear/temperature that means "unknown".
                    wear = media is DriveMediaType.Ssd or DriveMediaType.Nvme && c["Wear"] is not null ? ToInt(c["Wear"]) : null;
                    temperature = ToInt(c["Temperature"]) is > 0 and < 120 and var t ? t : null;
                    hours = c["PowerOnHours"] is null ? null : ToLong(c["PowerOnHours"]) is > 0 and var h ? h : null;
                    errors = c["ReadErrorsUncorrected"] is null && c["WriteErrorsUncorrected"] is null
                        ? null
                        : ToLong(c["ReadErrorsUncorrected"]) + ToLong(c["WriteErrorsUncorrected"]);
                }

                disks.Add(new DiskHealth(
                    (disk["FriendlyName"]?.ToString() ?? "Disk").Trim(), media, ToLong(disk["Size"]), status, wear, temperature, hours, errors,
                    IsExternal: busType is 7 or 12 or 13));
            }

            return disks.OrderBy(d => d.IsExternal).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, cancellationToken);

    // ---------------- boot ----------------

    public async Task<BootInfo> GetBootInfoAsync(CancellationToken cancellationToken = default)
    {
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var lastBoot = DateTimeOffset.Now - uptime;
        var boots = new List<BootRecord>();
        try
        {
            var result = await SystemTool.RunAsync(
                "wevtutil.exe",
                ["qe", BootLog, "/q:*[System[(EventID=100)]]", "/c:10", "/rd:true", "/f:xml"],
                TimeSpan.FromSeconds(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.Succeeded && result.Output.Length > 0)
                boots.AddRange(ParseBootEvents(result.Output));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Xml.XmlException)
        {
            LogSourceFailed("boot log", ex);
        }

        return new BootInfo(lastBoot, uptime, boots);
    }

    /// <summary>Parses <c>wevtutil /f:xml</c> output (a sequence of &lt;Event&gt; elements) into boot records.</summary>
    internal static IEnumerable<BootRecord> ParseBootEvents(string xml)
    {
        var root = XElement.Parse("<Events>" + xml + "</Events>");
        foreach (var e in root.Elements(EventNs + "Event"))
        {
            var time = e.Element(EventNs + "System")?.Element(EventNs + "TimeCreated")?.Attribute("SystemTime")?.Value;
            var bootMs = e.Element(EventNs + "EventData")?.Elements(EventNs + "Data")
                .FirstOrDefault(d => (string?)d.Attribute("Name") == "BootTime")?.Value;
            if (time is null || !long.TryParse(bootMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms <= 0)
                continue;
            if (DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                yield return new BootRecord(at, TimeSpan.FromMilliseconds(ms));
        }
    }

    // ---------------- hardware ----------------

    public Task<HardwareSummary> GetHardwareAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var system = Query(null, "SELECT Manufacturer, Model FROM Win32_ComputerSystem").FirstOrDefault();
        var cpu = Query(null, "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor").FirstOrDefault();
        var board = Query(null, "SELECT Manufacturer, Product FROM Win32_BaseBoard").FirstOrDefault();
        var bios = Query(null, "SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS").FirstOrDefault();
        var modules = Query(null, "SELECT Capacity, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory").ToList();
        var slots = Query(null, "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray").Sum(a => ToInt(a["MemoryDevices"]));
        var videoMemory = VideoMemoryByName();

        var gpus = Query(null, "SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController")
            .Select(g => (Name: (g["Name"]?.ToString() ?? string.Empty).Trim(), Gpu: g))
            .Where(x => x.Name.Length > 0 && !x.Name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
            .Select(x => new GpuInfo(
                x.Name,
                x.Gpu["DriverVersion"]?.ToString(),
                videoMemory.TryGetValue(x.Name, out var bytes) ? bytes : ToLong(x.Gpu["AdapterRAM"]) is > 0 and var ram ? ram : null))
            .ToArray();

        DateOnly? biosDate = null;
        if (bios?["ReleaseDate"] is string cim)
        {
            try
            {
                biosDate = DateOnly.FromDateTime(ManagementDateTimeConverter.ToDateTime(cim));
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        var speed = modules.Select(m => ToInt(m["ConfiguredClockSpeed"]) is > 0 and var s ? s : ToInt(m["Speed"])).Where(s => s > 0).DefaultIfEmpty(0).Max();
        return new HardwareSummary(
            Clean(system?["Manufacturer"]),
            Clean(system?["Model"]),
            cpu is null ? null : new CpuInfo((cpu["Name"]?.ToString() ?? string.Empty).Trim(), ToInt(cpu["NumberOfCores"]), ToInt(cpu["NumberOfLogicalProcessors"]), ToInt(cpu["MaxClockSpeed"])),
            gpus,
            modules.Count == 0 ? null : new MemoryInfo(modules.Count, slots, modules.Sum(m => ToLong(m["Capacity"])), speed > 0 ? speed : null),
            board is null ? null : string.Join(' ', new[] { Clean(board["Manufacturer"]), Clean(board["Product"]) }.Where(s => s is not null)),
            Clean(bios?["SMBIOSBIOSVersion"]),
            biosDate);
    }, cancellationToken);

    /// <summary>
    /// Win32_VideoController.AdapterRAM is 32-bit (caps at 4 GB); the display driver's registry entry has the real size.
    /// </summary>
    private static Dictionary<string, long> VideoMemoryByName()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var adapters = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var name in adapters?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var adapter = adapters!.OpenSubKey(name);
                    if (adapter?.GetValue("DriverDesc") is string description && adapter.GetValue("HardwareInformation.qwMemorySize") is long size && size > 0)
                        result[description.Trim()] = size;
                }
                catch (System.Security.SecurityException)
                {
                    // Properties subkey and others are admin/system only.
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
        }

        return result;
    }

    // ---------------- temperatures ----------------

    public async Task<IReadOnlyList<TemperatureReading>> GetTemperaturesAsync(CancellationToken cancellationToken = default)
    {
        var readings = new List<TemperatureReading>();
        await Task.Run(() =>
        {
            // ACPI thermal zones (tenths of Kelvin); most desktop boards do not implement them.
            foreach (var zone in Query(@"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
            {
                var celsius = (ToLong(zone["CurrentTemperature"]) / 10.0) - 273.15;
                if (celsius is > 5 and < 125)
                    readings.Add(new TemperatureReading(TemperatureSource.Cpu, "ACPI", Math.Round(celsius, 1)));
            }

            readings.AddRange(NvidiaTemperatures());
        }, cancellationToken).ConfigureAwait(false);

        foreach (var disk in await GetDiskHealthAsync(cancellationToken).ConfigureAwait(false))
        {
            if (disk.TemperatureCelsius is { } t)
                readings.Add(new TemperatureReading(TemperatureSource.Disk, disk.Name, t));
        }

        return readings;
    }

    private static readonly Lock NvmlGate = new();
    private static nint s_nvml;
    private static bool s_nvmlTried;

    /// <summary>
    /// GPU temperatures through NVML — installed by the NVIDIA driver into System32 (admin-only), loaded by full path.
    /// </summary>
    private unsafe List<TemperatureReading> NvidiaTemperatures()
    {
        lock (NvmlGate)
        {
            if (!s_nvmlTried)
            {
                s_nvmlTried = true;
                var path = Path.Combine(Environment.SystemDirectory, "nvml.dll");
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                {
                    var init = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "nvmlInit_v2");
                    if (init() == 0)
                        s_nvml = handle;
                }
            }

            if (s_nvml == 0)
                return [];

            try
            {
                var getCount = (delegate* unmanaged<uint*, int>)NativeLibrary.GetExport(s_nvml, "nvmlDeviceGetCount_v2");
                var getHandle = (delegate* unmanaged<uint, nint*, int>)NativeLibrary.GetExport(s_nvml, "nvmlDeviceGetHandleByIndex_v2");
                var getName = (delegate* unmanaged<nint, byte*, uint, int>)NativeLibrary.GetExport(s_nvml, "nvmlDeviceGetName");
                var getTemperature = (delegate* unmanaged<nint, int, uint*, int>)NativeLibrary.GetExport(s_nvml, "nvmlDeviceGetTemperature");

                uint count;
                if (getCount(&count) != 0)
                    return [];
                var readings = new List<TemperatureReading>();
                var name = stackalloc byte[96];
                for (uint i = 0; i < count; i++)
                {
                    nint device;
                    uint temperature;
                    if (getHandle(i, &device) != 0 || getTemperature(device, 0 /* NVML_TEMPERATURE_GPU */, &temperature) != 0)
                        continue;
                    var label = getName(device, name, 96) == 0 ? Marshal.PtrToStringUTF8((nint)name) ?? "NVIDIA GPU" : "NVIDIA GPU";
                    readings.Add(new TemperatureReading(TemperatureSource.Gpu, label, temperature));
                }

                return readings;
            }
            catch (EntryPointNotFoundException ex)
            {
                LogSourceFailed("NVML", ex);
                return [];
            }
        }
    }

    // ---------------- network ----------------

    public IReadOnlyList<NetworkAdapterInfo> GetNetworkAdapters()
    {
        var adapters = new List<NetworkAdapterInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var properties = nic.GetIPProperties();
                // Only connections that lead somewhere (have a gateway): skips virtual switches and host-only adapters.
                if (properties.GatewayAddresses.Count == 0)
                    continue;
                var ipv4 = properties.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
                var statistics = nic.GetIPStatistics();
                var kind = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => NetworkKind.WiFi,
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => NetworkKind.Ethernet,
                    NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => NetworkKind.Cellular,
                    _ => NetworkKind.Other,
                };
                adapters.Add(new NetworkAdapterInfo(nic.Name, kind, ipv4, nic.Speed, statistics.BytesReceived, statistics.BytesSent));
            }
        }
        catch (NetworkInformationException ex)
        {
            LogSourceFailed("network", ex);
        }

        return adapters;
    }

    // ---------------- security ----------------

    public async Task<SecuritySummary> GetSecurityAsync(CancellationToken cancellationToken = default)
    {
        var summary = await Task.Run(() =>
        {
            var antivirus = new List<AntivirusInfo>();
            foreach (var product in Query(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct"))
            {
                var state = ToInt(product["productState"]);
                // productState: byte 1 = on/off (0x10/0x11 = on), byte 0 = signatures (0x00 = up to date).
                var enabled = ((state >> 8) & 0xFF) is 0x10 or 0x11;
                var upToDate = (state & 0xFF) == 0;
                antivirus.Add(new AntivirusInfo(product["displayName"]?.ToString() ?? "Antivirus", enabled, upToDate));
            }

            return new SecuritySummary(
                antivirus,
                FirewallEnabled(),
                RegistryInt(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA") != 0,
                RegistryInt(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") is { } secure ? secure == 1 : null,
                KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") ||
                KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"),
                LastUpdateInstalled(),
                null);
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            var points = await restorePoints.ListAsync(cancellationToken).ConfigureAwait(false);
            return summary with { LastRestorePoint = points.Count > 0 ? points.Max(p => p.CreatedUtc) : null };
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
        {
            return summary;
        }
    }

    /// <summary>On when every Windows Firewall profile is on, or a third-party firewall reports itself active.</summary>
    private static bool? FirewallEnabled()
    {
        foreach (var product in Query(@"root\SecurityCenter2", "SELECT productState FROM FirewallProduct"))
        {
            if (((ToInt(product["productState"]) >> 8) & 0xFF) is 0x10 or 0x11)
                return true;
        }

        const string policy = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\";
        var profiles = FirewallProfiles
            .Select(p => RegistryInt(policy + p, "EnableFirewall"))
            .ToArray();
        return profiles.All(p => p is null) ? null : profiles.All(p => p == 1);
    }

    private static readonly string[] FirewallProfiles = ["DomainProfile", "StandardProfile", "PublicProfile"];

    private static DateTimeOffset? LastUpdateInstalled()
    {
        DateTimeOffset? latest = null;
        foreach (var fix in Query(null, "SELECT InstalledOn FROM Win32_QuickFixEngineering"))
        {
            // InstalledOn is M/d/yyyy regardless of the UI culture.
            if (fix["InstalledOn"]?.ToString() is { Length: > 0 } text &&
                DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date) &&
                (latest is null || date > latest))
                latest = new DateTimeOffset(date);
        }

        return latest;
    }

    // ---------------- helpers ----------------

    private static List<ManagementBaseObject> Query(string? scope, string wql)
    {
        try
        {
            using var searcher = scope is null ? new ManagementObjectSearcher(wql) : new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            return results.Cast<ManagementBaseObject>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            return []; // not supported here, or needs elevation
        }
    }

    private static int? RegistryInt(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue(name) is int value ? value : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool KeyExists(string path)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? Clean(object? value) =>
        value?.ToString()?.Trim() is { Length: > 0 } text && !text.Equals("System manufacturer", StringComparison.OrdinalIgnoreCase) &&
        !text.Equals("System Product Name", StringComparison.OrdinalIgnoreCase) && !text.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase)
            ? text
            : null;

    private static int ToInt(object? value) => value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    private static long ToLong(object? value) => value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Health source {Source} unavailable.")]
    private partial void LogSourceFailed(string source, Exception exception);
}
