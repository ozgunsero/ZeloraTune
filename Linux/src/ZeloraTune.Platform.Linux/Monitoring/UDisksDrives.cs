// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using ZeloraTune.Core.Models;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Monitoring;

/// <summary>
/// Drive health from UDisks2 — the storage daemon behind GNOME Disks and KDE Partition Manager, present on all
/// supported desktops — read over D-Bus with <c>busctl</c>. UDisks keeps S.M.A.R.T. data for SATA disks and NVMe health
/// for SSDs and hands it to unprivileged users, so the dashboard needs no password prompt.
/// </summary>
internal static class UDisksDrives
{
    private const string Ata = "org.freedesktop.UDisks2.Drive.Ata";
    private const string Drive = "org.freedesktop.UDisks2.Drive";
    private const string Nvme = "org.freedesktop.UDisks2.NVMe.Controller";

    public static async Task<IReadOnlyList<DiskHealth>> ReadAsync(CancellationToken cancellationToken)
    {
        var json = await LinuxTool.TryReadAsync(
            "busctl",
            ["--system", "--json=short", "call", "org.freedesktop.UDisks2", "/org/freedesktop/UDisks2", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects"],
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        return json is null ? [] : Parse(json);
    }

    /// <summary>Parses busctl's JSON for <c>GetManagedObjects</c> (<c>a{oa{sa{sv}}}</c>).</summary>
    internal static IReadOnlyList<DiskHealth> Parse(string json)
    {
        var result = new List<DiskHealth>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
                return result;
            foreach (var obj in data[0].EnumerateObject())
            {
                if (!obj.Name.StartsWith("/org/freedesktop/UDisks2/drives/", StringComparison.Ordinal) || !obj.Value.TryGetProperty(Drive, out var drive))
                    continue;

                var size = Long(drive, "Size") ?? 0;
                if (size <= 0)
                    continue; // empty card reader / optical drive
                var vendor = String(drive, "Vendor");
                var model = String(drive, "Model");
                var name = string.Join(' ', new[] { vendor, model }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                var bus = String(drive, "ConnectionBus") ?? string.Empty;
                var rotation = Long(drive, "RotationRate") ?? -1;
                var external = bus is "usb" or "ieee1394" || Bool(drive, "Removable") == true;
                var media = obj.Value.TryGetProperty(Nvme, out _) ? DriveMediaType.Nvme
                    : rotation == 0 ? DriveMediaType.Ssd
                    : rotation > 0 ? DriveMediaType.Hdd
                    : external ? DriveMediaType.Removable
                    : DriveMediaType.Unknown;

                var status = DiskHealthStatus.Unknown;
                int? temperature = null;
                long? hours = null;
                long? errors = null;
                int? wear = null;

                if (obj.Value.TryGetProperty(Ata, out var ata) && Bool(ata, "SmartSupported") == true && Bool(ata, "SmartEnabled") == true)
                {
                    var failing = Bool(ata, "SmartFailing") == true;
                    var badSectors = Long(ata, "SmartNumBadSectors") ?? 0;
                    status = failing ? DiskHealthStatus.Unhealthy : badSectors > 0 ? DiskHealthStatus.Warning : DiskHealthStatus.Healthy;
                    temperature = Kelvin(Double(ata, "SmartTemperature"));
                    hours = Long(ata, "SmartPowerOnSeconds") is { } seconds and > 0 ? seconds / 3600 : null;
                    errors = badSectors > 0 ? badSectors : null;
                }
                else if (obj.Value.TryGetProperty(Nvme, out var nvme))
                {
                    var warnings = nvme.TryGetProperty("SmartCriticalWarning", out var w) && w.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array
                        ? list.GetArrayLength()
                        : 0;
                    var updated = Long(nvme, "SmartUpdated") ?? 0;
                    status = updated == 0 ? DiskHealthStatus.Unknown : warnings > 0 ? DiskHealthStatus.Warning : DiskHealthStatus.Healthy;
                    temperature = Kelvin(Double(nvme, "SmartTemperature"));
                    hours = Long(nvme, "SmartPowerOnHours") is { } h and > 0 ? h : null;
                }

                result.Add(new DiskHealth(name.Length > 0 ? name : Path.GetFileName(obj.Name), media, size, status, wear, temperature, hours, errors, external));
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    private static int? Kelvin(double? kelvin) => kelvin is > 0 ? (int)Math.Round(kelvin.Value - 273.15) : null;

    private static JsonElement? Value(JsonElement iface, string property) =>
        iface.TryGetProperty(property, out var variant) && variant.TryGetProperty("data", out var data) ? data : null;

    private static string? String(JsonElement iface, string property) =>
        Value(iface, property) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static long? Long(JsonElement iface, string property) =>
        Value(iface, property) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : null;

    private static double? Double(JsonElement iface, string property) =>
        Value(iface, property) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    private static bool? Bool(JsonElement iface, string property) =>
        Value(iface, property) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
