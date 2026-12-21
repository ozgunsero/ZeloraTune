// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Linux.Storage;

/// <summary>What <c>/sys/block</c> says about the physical disk behind a block device.</summary>
/// <param name="Disk">Kernel name of the whole disk ("sda", "nvme0n1").</param>
/// <param name="Media">SSD/HDD/NVMe/removable/virtual.</param>
/// <param name="Model">Vendor + model, when the driver reports it.</param>
/// <param name="Bus">nvme, sata, usb, virtio, mmc…</param>
/// <param name="SizeBytes">Capacity.</param>
internal sealed record PhysicalDisk(string Disk, DriveMediaType Media, string? Model, string? Bus, long SizeBytes);

/// <summary>Maps partitions, LUKS/LVM (device-mapper) and md RAID devices to their physical disks through sysfs.</summary>
internal static class BlockDevices
{
    private const string SysBlock = "/sys/block";
    private const string SysClassBlock = "/sys/class/block";

    /// <summary>Physical disks behind <paramref name="device"/> (several for RAID/LVM spanning disks).</summary>
    public static IReadOnlyList<PhysicalDisk> Resolve(string device, string sysRoot = "")
    {
        var name = Monitoring.LinuxSystemMonitor.DiskActivitySampler.KernelName(device);
        if (name is null)
            return [];
        var disks = new List<PhysicalDisk>();
        foreach (var disk in WholeDisks(name, sysRoot, depth: 0).Distinct(StringComparer.Ordinal))
        {
            if (Describe(disk, sysRoot) is { } physical)
                disks.Add(physical);
        }

        return disks;
    }

    /// <summary>All whole disks (not partitions, loop, ram or zram devices).</summary>
    public static IReadOnlyList<PhysicalDisk> All(string sysRoot = "")
    {
        var root = sysRoot + SysBlock;
        if (!Directory.Exists(root))
            return [];
        return Directory.EnumerateFileSystemEntries(root)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(n => !n.StartsWith("loop", StringComparison.Ordinal) && !n.StartsWith("ram", StringComparison.Ordinal)
                        && !n.StartsWith("zram", StringComparison.Ordinal) && !n.StartsWith("dm-", StringComparison.Ordinal)
                        && !n.StartsWith("md", StringComparison.Ordinal) && !n.StartsWith("sr", StringComparison.Ordinal))
            .Select(n => Describe(n, sysRoot))
            .OfType<PhysicalDisk>()
            .Where(d => d.SizeBytes > 0)
            .ToList();
    }

    private static IEnumerable<string> WholeDisks(string name, string sysRoot, int depth)
    {
        if (depth > 8)
            yield break;

        // A whole disk has its own /sys/block entry; a partition's sysfs folder sits inside its disk's folder.
        if (Directory.Exists(Path.Combine(sysRoot + SysBlock, name)))
        {
            var slaves = Path.Combine(sysRoot + SysBlock, name, "slaves");
            var children = Directory.Exists(slaves) ? Directory.EnumerateFileSystemEntries(slaves).Select(Path.GetFileName).OfType<string>().ToList() : [];
            if (children.Count == 0)
            {
                yield return name;
                yield break;
            }

            // device-mapper / md: follow the underlying devices.
            foreach (var child in children)
            {
                foreach (var disk in WholeDisks(child, sysRoot, depth + 1))
                    yield return disk;
            }

            yield break;
        }

        var classEntry = Path.Combine(sysRoot + SysClassBlock, name);
        string? parent = null;
        try
        {
            var resolved = new DirectoryInfo(classEntry).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? classEntry;
            parent = Path.GetFileName(Path.GetDirectoryName(resolved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (parent is not null && parent != name)
        {
            foreach (var disk in WholeDisks(parent, sysRoot, depth + 1))
                yield return disk;
        }
    }

    internal static PhysicalDisk? Describe(string disk, string sysRoot = "")
    {
        var dir = Path.Combine(sysRoot + SysBlock, disk);
        if (!Directory.Exists(dir))
            return null;

        var rotational = Read(Path.Combine(dir, "queue", "rotational")) == "1";
        var removable = Read(Path.Combine(dir, "removable")) == "1";
        var sectors = long.TryParse(Read(Path.Combine(dir, "size")), System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0;
        var vendor = Read(Path.Combine(dir, "device", "vendor"));
        var model = Read(Path.Combine(dir, "device", "model"));
        var fullModel = string.Join(' ', new[] { vendor, model }.Where(v => !string.IsNullOrWhiteSpace(v) && v != "ATA")).Trim();

        string? devicePath = null;
        try
        {
            devicePath = new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var bus = BusOf(disk, devicePath);
        var media = disk.StartsWith("nvme", StringComparison.Ordinal) ? DriveMediaType.Nvme
            : bus is "virtio" or "xen" || devicePath?.Contains("/virtual/", StringComparison.Ordinal) == true ? DriveMediaType.Virtual
            : bus == "usb" || removable ? DriveMediaType.Removable
            : rotational ? DriveMediaType.Hdd
            : DriveMediaType.Ssd;
        return new PhysicalDisk(disk, media, fullModel.Length > 0 ? fullModel : null, bus, sectors * 512);
    }

    private static string? BusOf(string disk, string? devicePath)
    {
        if (disk.StartsWith("nvme", StringComparison.Ordinal))
            return "nvme";
        if (disk.StartsWith("mmcblk", StringComparison.Ordinal))
            return "mmc";
        if (disk.StartsWith("vd", StringComparison.Ordinal))
            return "virtio";
        if (disk.StartsWith("xvd", StringComparison.Ordinal))
            return "xen";
        if (devicePath is null)
            return null;
        if (devicePath.Contains("/usb", StringComparison.Ordinal))
            return "usb";
        if (devicePath.Contains("/ata", StringComparison.Ordinal))
            return "sata";
        if (devicePath.Contains("/virtio", StringComparison.Ordinal))
            return "virtio";
        return devicePath.Contains("/host", StringComparison.Ordinal) ? "scsi" : null;
    }

    private static string? Read(string path)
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
}
