// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Storage;

namespace ZeloraTune.Platform.Linux.Monitoring;

/// <summary>
/// Read-only health data from sources every supported distribution exposes to a normal user: UDisks2 (drive health),
/// <c>systemd-analyze</c> (boot time), <c>/sys/class/dmi</c> and <c>/proc/cpuinfo</c> (hardware), hwmon (temperatures),
/// <c>/sys/class/net</c> and the firewall/Secure Boot/MAC state. Every source is optional.
/// </summary>
public sealed partial class LinuxHealthProbe(IPlatformRestorePointService restorePoints, LinuxPlatformInfo platform, ILogger<LinuxHealthProbe> logger) : IPlatformHealthProbe
{
    private const string Dmi = "/sys/class/dmi/id";

    private static readonly string[] ClamSignatures = ["/var/lib/clamav/daily.cvd", "/var/lib/clamav/daily.cld"];

    public async Task<IReadOnlyList<DiskHealth>> GetDiskHealthAsync(CancellationToken cancellationToken = default)
    {
        var drives = await UDisksDrives.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (drives.Count > 0)
            return drives;

        // No UDisks (minimal or server installs): what sysfs knows, without a health verdict.
        return BlockDevices.All()
            .Select(d => new DiskHealth(d.Model ?? d.Disk, d.Media, d.SizeBytes, DiskHealthStatus.Unknown, null, null, null, null, d.Media == DriveMediaType.Removable))
            .ToArray();
    }

    public async Task<BootInfo> GetBootInfoAsync(CancellationToken cancellationToken = default)
    {
        var uptime = TimeSpan.FromSeconds(ProcFs.UptimeSeconds() ?? 0);
        var lastBoot = DateTimeOffset.Now - uptime;
        var records = new List<BootRecord>();
        var analyze = await LinuxTool.TryReadAsync("systemd-analyze", ["time"], TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (analyze is not null && ParseBootDuration(analyze) is { } duration)
            records.Add(new BootRecord(lastBoot, duration));
        return new BootInfo(lastBoot, uptime, records);
    }

    /// <summary>
    /// "Startup finished in 4.1s (firmware) + 2.0s (loader) + 1.5s (kernel) + 6.2s (userspace) = 13.8s" — the time
    /// until <c>graphical.target</c> when reported (the desktop is usable), else the total.
    /// </summary>
    internal static TimeSpan? ParseBootDuration(string output)
    {
        var graphical = GraphicalRegex().Match(output);
        var total = TotalRegex().Match(output);
        if (!total.Success)
            return null;
        var sum = ParseSystemdSpan(total.Groups[1].Value);
        if (graphical.Success && ParseSystemdSpan(graphical.Groups[1].Value) is { } userspaceTarget)
        {
            // The total includes firmware + loader + kernel; "reached after" counts from the kernel's userspace start.
            var kernelAndBefore = KernelRegex().Matches(output).Select(m => ParseSystemdSpan(m.Groups[1].Value) ?? TimeSpan.Zero).Aggregate(TimeSpan.Zero, (a, b) => a + b);
            return kernelAndBefore + userspaceTarget;
        }

        return sum;
    }

    /// <summary>systemd time spans: "1min 2.345s", "870ms", "13.8s".</summary>
    internal static TimeSpan? ParseSystemdSpan(string text)
    {
        var total = TimeSpan.Zero;
        var any = false;
        foreach (Match part in SpanPartRegex().Matches(text))
        {
            var value = double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);
            total += part.Groups[2].Value switch
            {
                "h" => TimeSpan.FromHours(value),
                "min" => TimeSpan.FromMinutes(value),
                "ms" => TimeSpan.FromMilliseconds(value),
                "us" or "µs" => TimeSpan.FromMicroseconds(value),
                _ => TimeSpan.FromSeconds(value),
            };
            any = true;
        }

        return any ? total : null;
    }

    public Task<HardwareSummary> GetHardwareAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var manufacturer = Clean(ReadSys(Path.Combine(Dmi, "sys_vendor")));
        var model = Clean(ReadSys(Path.Combine(Dmi, "product_name")));
        var board = string.Join(' ', new[] { Clean(ReadSys(Path.Combine(Dmi, "board_vendor"))), Clean(ReadSys(Path.Combine(Dmi, "board_name"))) }.OfType<string>());
        var biosDate = DateOnly.TryParseExact(ReadSys(Path.Combine(Dmi, "bios_date")), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateOnly?)null;
        var (memoryTotal, _, _) = ProcFs.MemoryInfo();
        return new HardwareSummary(
            manufacturer,
            model,
            ReadCpu(),
            ReadGpus(),
            memoryTotal > 0 ? new MemoryInfo(0, 0, memoryTotal, null) : null,
            board.Length > 0 ? board : null,
            Clean(ReadSys(Path.Combine(Dmi, "bios_version"))),
            biosDate);
    }, cancellationToken);

    internal static CpuInfo? ReadCpu(string? cpuinfo = null, string? maxFrequencyKhz = null)
    {
        cpuinfo ??= ProcFs.Read("/proc/cpuinfo");
        if (cpuinfo is null)
            return null;
        string? name = null;
        var logical = 0;
        var cores = new HashSet<string>(StringComparer.Ordinal);
        string physical = "0";
        foreach (var line in cpuinfo.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "processor":
                    logical++;
                    break;
                case "model name" or "Model" when name is null:
                    name = value;
                    break;
                case "physical id":
                    physical = value;
                    break;
                case "core id":
                    cores.Add(physical + ":" + value);
                    break;
            }
        }

        if (logical == 0)
            return null;
        maxFrequencyKhz ??= ReadSys("/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq");
        var mhz = long.TryParse(maxFrequencyKhz, NumberStyles.Integer, CultureInfo.InvariantCulture, out var khz) ? (int)(khz / 1000) : 0;
        return new CpuInfo(Regex.Replace(name ?? "CPU", @"\s+", " "), cores.Count > 0 ? cores.Count : logical, logical, mhz);
    }

    private static List<GpuInfo> ReadGpus()
    {
        var gpus = new List<GpuInfo>();
        const string Drm = "/sys/class/drm";
        if (!Directory.Exists(Drm))
            return gpus;
        var ids = PciIds.Load();
        foreach (var card in Directory.EnumerateFileSystemEntries(Drm, "card*").Where(c => !Path.GetFileName(c).Contains('-', StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var device = Path.Combine(card, "device");
            var vendorId = ReadSys(Path.Combine(device, "vendor"))?.Replace("0x", string.Empty, StringComparison.Ordinal);
            var deviceId = ReadSys(Path.Combine(device, "device"))?.Replace("0x", string.Empty, StringComparison.Ordinal);
            if (vendorId is null || deviceId is null)
                continue;
            string? driver = null;
            try
            {
                driver = new DirectoryInfo(Path.Combine(device, "driver")).ResolveLinkTarget(true)?.Name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            var version = driver is null ? null : ReadSys($"/sys/module/{driver}/version");
            long? vram = long.TryParse(ReadSys(Path.Combine(device, "mem_info_vram_total")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
            var name = ids.Name(vendorId, deviceId) ?? $"GPU {vendorId}:{deviceId}";
            gpus.Add(new GpuInfo(name, version ?? driver, vram));
        }

        return gpus;
    }

    public Task<IReadOnlyList<TemperatureReading>> GetTemperaturesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<TemperatureReading>>(() => ReadHwmon("/sys/class/hwmon"), cancellationToken);

    /// <summary>
    /// hwmon chips: coretemp/k10temp/zenpower (CPU package), amdgpu/nouveau/i915/xe (GPU), nvme/drivetemp (disks).
    /// One reading per chip — the package/Tctl/edge/composite sensor — in °C (sysfs gives millidegrees).
    /// </summary>
    internal static List<TemperatureReading> ReadHwmon(string root)
    {
        var result = new List<TemperatureReading>();
        if (!Directory.Exists(root))
            return result;
        foreach (var chip in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            var name = ReadSys(Path.Combine(chip, "name"));
            TemperatureSource? source = name switch
            {
                "coretemp" or "k10temp" or "zenpower" or "cpu_thermal" or "x86_pkg_temp" => TemperatureSource.Cpu,
                "amdgpu" or "nouveau" or "radeon" or "i915" or "xe" => TemperatureSource.Gpu,
                "nvme" or "drivetemp" => TemperatureSource.Disk,
                _ => null,
            };
            if (source is null)
                continue;

            var inputs = Directory.EnumerateFiles(chip, "temp*_input").Order(StringComparer.Ordinal).ToList();
            string? chosen = null;
            foreach (var input in inputs)
            {
                var label = ReadSys(input.Replace("_input", "_label", StringComparison.Ordinal));
                if (label is "Package id 0" or "Tctl" or "Tdie" or "edge" or "Composite")
                {
                    chosen = input;
                    break;
                }
            }

            chosen ??= inputs.FirstOrDefault();
            if (chosen is not null && long.TryParse(ReadSys(chosen), NumberStyles.Integer, CultureInfo.InvariantCulture, out var milli) && milli is > 0 and < 150_000)
            {
                var display = source switch
                {
                    TemperatureSource.Cpu => "CPU",
                    TemperatureSource.Gpu => "GPU",
                    _ => ReadSys(Path.Combine(chip, "device", "model")) ?? name!,
                };
                result.Add(new TemperatureReading(source.Value, display, Math.Round(milli / 1000d, 1)));
            }
        }

        return result;
    }

    public IReadOnlyList<NetworkAdapterInfo> GetNetworkAdapters()
    {
        var result = new List<NetworkAdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var name = nic.Name;
                // Virtual bridges and container links are not the user's connection.
                if (name.StartsWith("docker", StringComparison.Ordinal) || name.StartsWith("veth", StringComparison.Ordinal)
                    || name.StartsWith("br-", StringComparison.Ordinal) || name.StartsWith("virbr", StringComparison.Ordinal)
                    || name.StartsWith("lxc", StringComparison.Ordinal) || name.StartsWith("tailscale", StringComparison.Ordinal))
                    continue;
                var kind = Directory.Exists($"/sys/class/net/{name}/wireless") ? NetworkKind.WiFi
                    : name.StartsWith("ww", StringComparison.Ordinal) ? NetworkKind.Cellular
                    : name.StartsWith("en", StringComparison.Ordinal) || name.StartsWith("eth", StringComparison.Ordinal) ? NetworkKind.Ethernet
                    : NetworkKind.Other;
                var ipv4 = nic.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
                if (ipv4 is null && kind == NetworkKind.Other)
                    continue;
                var stats = nic.GetIPStatistics();
                var speedMbps = long.TryParse(ReadSys($"/sys/class/net/{name}/speed"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 0;
                result.Add(new NetworkAdapterInfo(name, kind, ipv4, speedMbps * 1_000_000, stats.BytesReceived, stats.BytesSent));
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
            }
        }

        return result;
    }

    public async Task<SecuritySummary> GetSecurityAsync(CancellationToken cancellationToken = default)
    {
        var protection = new List<AntivirusInfo>();
        // Mandatory access control is the baseline protection on Linux desktops (AppArmor: Ubuntu, Debian, Mint,
        // openSUSE; SELinux: Fedora).
        var selinux = ReadSys("/sys/fs/selinux/enforce");
        if (selinux is not null)
            protection.Add(new AntivirusInfo("SELinux", selinux == "1", true));
        else if (ReadSys("/sys/module/apparmor/parameters/enabled") is { } apparmor)
            protection.Add(new AntivirusInfo("AppArmor", apparmor == "Y", true));
        if (LinuxTool.Exists("clamscan") || LinuxTool.Exists("clamdscan"))
        {
            var signatures = ClamSignatures.Where(File.Exists).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();
            protection.Add(new AntivirusInfo("ClamAV", true, signatures != default && DateTime.UtcNow - signatures < TimeSpan.FromDays(7)));
        }

        var firewall = await FirewallEnabledAsync(cancellationToken).ConfigureAwait(false);
        var restore = await LastRestorePointAsync(cancellationToken).ConfigureAwait(false);
        return new SecuritySummary(
            protection,
            firewall,
            UacEnabled: true, // every privileged action needs polkit/sudo authentication
            SecureBoot(),
            RebootPending(),
            LastPackageUpdate(),
            restore);
    }

    /// <summary>ufw (Ubuntu/Mint), firewalld (Fedora/openSUSE) or a plain nftables/iptables service (Arch, Debian).</summary>
    private static async Task<bool?> FirewallEnabledAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists("/etc/ufw/ufw.conf"))
            {
                var config = LinuxDistribution.ParseKeyValues(await File.ReadAllTextAsync("/etc/ufw/ufw.conf", cancellationToken).ConfigureAwait(false));
                if (config.TryGetValue("ENABLED", out var enabled) && enabled.Equals("yes", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        string[] services = ["firewalld", "ufw", "nftables", "iptables", "netfilter-persistent"];
        var known = false;
        foreach (var unit in services)
        {
            var state = (await LinuxTool.TryReadAsync("systemctl", ["is-enabled", unit + ".service"], TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))?.Trim();
            if (state is null)
                continue;
            known = true;
            var active = (await LinuxTool.TryReadAsync("systemctl", ["is-active", unit + ".service"], TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))?.Trim();
            if (active == "active" && unit != "ufw")
                return true;
        }

        return known || File.Exists("/etc/ufw/ufw.conf") ? false : null;
    }

    /// <summary>The SecureBoot EFI variable: 4 attribute bytes, then the value (1 = on). <c>null</c> on legacy BIOS.</summary>
    private static bool? SecureBoot()
    {
        const string Variable = "/sys/firmware/efi/efivars/SecureBoot-8be4df61-93ca-11d2-aa0d-00e098032b8c";
        try
        {
            if (!Directory.Exists("/sys/firmware/efi"))
                return null;
            if (!File.Exists(Variable))
                return false;
            var bytes = File.ReadAllBytes(Variable);
            return bytes.Length >= 5 ? bytes[4] == 1 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Debian/Ubuntu/Mint write <c>/run/reboot-required</c>; elsewhere the running kernel's modules disappear once a
    /// newer kernel replaced it (Arch) — either way a restart is needed.
    /// </summary>
    private static bool RebootPending()
    {
        if (File.Exists("/run/reboot-required") || File.Exists("/var/run/reboot-required"))
            return true;
        var release = LinuxPlatformInfo.ReadFirstLine("/proc/sys/kernel/osrelease");
        return release is not null && Directory.Exists("/usr/lib/modules") && !Directory.Exists(Path.Combine("/usr/lib/modules", release))
               && !Directory.Exists(Path.Combine("/lib/modules", release));
    }

    /// <summary>When the package database last changed: dpkg status, the rpm database or pacman's local db.</summary>
    private DateTimeOffset? LastPackageUpdate()
    {
        string[] candidates = platform.Distribution.PackageManager switch
        {
            PackageManagerKind.Apt => ["/var/lib/dpkg/status", "/var/log/apt/history.log"],
            PackageManagerKind.Dnf => ["/var/lib/rpm/rpmdb.sqlite", "/usr/lib/sysimage/rpm/rpmdb.sqlite", "/var/lib/dnf/history.sqlite"],
            PackageManagerKind.Zypper => ["/usr/lib/sysimage/rpm/rpmdb.sqlite", "/var/lib/rpm/rpmdb.sqlite", "/var/log/zypp/history"],
            PackageManagerKind.Pacman => ["/var/log/pacman.log", "/var/lib/pacman/local"],
            _ => [],
        };
        var times = candidates.Where(p => File.Exists(p) || Directory.Exists(p)).Select(p => (DateTimeOffset)File.GetLastWriteTimeUtc(p)).ToList();
        return times.Count > 0 ? times.Max() : null;
    }

    private async Task<DateTimeOffset?> LastRestorePointAsync(CancellationToken cancellationToken)
    {
        if (!restorePoints.IsSupported)
            return null;
        try
        {
            var points = await restorePoints.ListAsync(cancellationToken).ConfigureAwait(false);
            return points.Count > 0 ? points[0].CreatedUtc : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogRestorePointsFailed(ex);
            return null;
        }
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) || value is "To Be Filled By O.E.M." or "Default string" or "System Product Name" or "System manufacturer" or "Not Applicable"
            ? null
            : value.Trim();

    private static string? ReadSys(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"=\s*([0-9][0-9a-zµ. ]*?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TotalRegex();

    [GeneratedRegex(@"graphical\.target reached after\s+([0-9][0-9a-zµ. ]*?)\s+in userspace", RegexOptions.CultureInvariant)]
    private static partial Regex GraphicalRegex();

    [GeneratedRegex(@"([0-9][0-9a-zµ. ]*?)\s+\((?:firmware|loader|kernel|initrd)\)", RegexOptions.CultureInvariant)]
    private static partial Regex KernelRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)(h|min|ms|us|µs|s)(?![a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex SpanPartRegex();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Snapshots could not be listed for the security summary.")]
    private partial void LogRestorePointsFailed(Exception exception);
}

/// <summary>Vendor/device names from the pci.ids database shipped by hwdata/pciutils (when installed).</summary>
internal sealed class PciIds
{
    private static readonly string[] Locations = ["/usr/share/hwdata/pci.ids", "/usr/share/misc/pci.ids", "/usr/share/pci.ids"];

    private readonly Dictionary<string, string> _vendors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);

    public static PciIds Load()
    {
        var ids = new PciIds();
        var file = Locations.FirstOrDefault(File.Exists);
        if (file is null)
            return ids;
        try
        {
            string? vendor = null;
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length < 6 || line[0] == '#')
                    continue;
                if (line[0] != '\t')
                {
                    if (line.StartsWith("C ", StringComparison.Ordinal))
                        break; // device classes follow; no more vendors
                    vendor = line[..4];
                    ids._vendors[vendor] = line[4..].Trim();
                }
                else if (vendor is not null && line.Length > 6 && line[1] != '\t')
                {
                    ids._devices[string.Concat(vendor, ":", line.AsSpan(1, 4))] = line[5..].Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return ids;
    }

    public string? Name(string vendor, string device)
    {
        var vendorName = _vendors.GetValueOrDefault(vendor);
        var deviceName = _devices.GetValueOrDefault(vendor + ":" + device);
        if (vendorName is null && deviceName is null)
            return null;
        vendorName = vendorName?.Replace(" Corporation", string.Empty, StringComparison.Ordinal)
            .Replace("Advanced Micro Devices, Inc. [AMD/ATI]", "AMD", StringComparison.Ordinal);
        return string.Join(' ', new[] { vendorName, deviceName }.OfType<string>());
    }
}
