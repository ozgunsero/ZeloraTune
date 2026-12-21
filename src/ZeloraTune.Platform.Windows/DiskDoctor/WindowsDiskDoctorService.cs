// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>
/// Disk Doctor on Windows. Disks come from <c>MSFT_PhysicalDisk</c> (media and bus type, health) and the drive
/// geometry; volumes are placed on their disk with <c>IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS</c>. S.M.A.R.T. is read
/// from <c>MSStorageDriver_FailurePredictData</c> (ATA) or the NVMe health log page, with
/// <c>MSFT_StorageReliabilityCounter</c> as a fallback. The surface scan only reads, bypassing the cache.
/// </summary>
public sealed partial class WindowsDiskDoctorService(ILogger<WindowsDiskDoctorService> logger) : IDiskDoctorService
{
    private const string StorageNamespace = @"root\Microsoft\Windows\Storage";
    private const string WmiNamespace = @"root\wmi";

    private readonly BootTimeCheck _bootCheck = BootTimeCheck.System;

    public bool IsSupported => true;

    // ---------- disks ----------

    public Task<IReadOnlyList<DoctorDisk>> GetDisksAsync(CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<DoctorDisk>>(() =>
    {
        var volumes = ReadVolumes();
        var disks = new List<DoctorDisk>();
        foreach (var row in Query(StorageNamespace, "SELECT DeviceId, FriendlyName, SerialNumber, MediaType, BusType, Size, LogicalSectorSize FROM MSFT_PhysicalDisk"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!int.TryParse(row["DeviceId"]?.ToString(), out var number))
                continue;
            var bus = ToInt(row["BusType"]);
            var media = ToInt(row["MediaType"]) switch
            {
                3 => DiskMediaKind.Hdd,
                4 or 5 => bus == 17 ? DiskMediaKind.Nvme : DiskMediaKind.Ssd,
                _ => bus == 17 ? DiskMediaKind.Nvme : DiskMediaKind.Unknown,
            };
            var (size, sector) = Geometry(number);
            var own = volumes.Where(v => v.Disk == number).Select(v => v.Volume).OrderBy(v => v.DiskOffset).ToArray();
            disks.Add(new DoctorDisk(
                number,
                (row["FriendlyName"]?.ToString() ?? $"Disk {number}").Trim(),
                row["SerialNumber"]?.ToString()?.Trim() is { Length: > 0 } serial ? serial : null,
                size > 0 ? size : ToLong(row["Size"]),
                media,
                BusName(bus),
                sector > 0 ? sector : Math.Max(512, ToInt(row["LogicalSectorSize"])),
                own.Any(v => v.IsSystem),
                own));
        }

        return disks.OrderByDescending(d => d.IsSystemDisk).ThenBy(d => d.Number).ToArray();
    }, cancellationToken);

    private static unsafe (long Size, int SectorSize) Geometry(int number)
    {
        using var handle = NativeDiskInterop.OpenForQuery($@"\\.\PhysicalDrive{number}");
        if (handle.IsInvalid)
            return (0, 0);
        NativeDiskInterop.DiskGeometryEx geometry;
        return NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.IoctlDiskGetDriveGeometryEx, null, 0, &geometry, (uint)sizeof(NativeDiskInterop.DiskGeometryEx), out _, 0)
            ? (geometry.DiskSize, (int)geometry.BytesPerSector)
            : (0, 0);
    }

    /// <summary>Every mounted fixed/removable volume that lies in one piece on one disk.</summary>
    private static unsafe List<(int Disk, DoctorVolume Volume)> ReadVolumes()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var result = new List<(int, DoctorVolume)>();
        var buffer = stackalloc byte[8 + 24 * 4];
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
                    continue;
                var letter = drive.Name.TrimEnd('\\');
                using var handle = NativeDiskInterop.OpenForQuery($@"\\.\{letter}");
                if (handle.IsInvalid)
                    continue;

                // VOLUME_DISK_EXTENTS: count (4) + padding (4), then DISK_EXTENT { DiskNumber (4) + padding, StartingOffset, ExtentLength }.
                if (!NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.IoctlVolumeGetVolumeDiskExtents, null, 0, buffer, 8 + 24 * 4, out _, 0))
                    continue;
                if (*(uint*)buffer != 1)
                    continue; // spanned/striped volumes cannot be mapped to one disk range
                var disk = *(int*)(buffer + 8);
                var start = *(long*)(buffer + 16);
                var length = *(long*)(buffer + 24);
                var cluster = NativeDiskInterop.GetDiskFreeSpace(drive.Name, out var sectorsPerCluster, out var bytesPerSector, out _, out _)
                    ? (int)(sectorsPerCluster * bytesPerSector)
                    : 4096;
                var isSystem = string.Equals(drive.Name, system, StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(drive.Name, "pagefile.sys"));
                result.Add((disk, new DoctorVolume(drive.Name, string.IsNullOrWhiteSpace(drive.VolumeLabel) ? null : drive.VolumeLabel, drive.DriveFormat, start, length, cluster, isSystem)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

    // ---------- S.M.A.R.T. ----------

    public Task<SmartReport> ReadSmartAsync(DoctorDisk disk, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(disk);
        IReadOnlyList<SmartAttributeModel> attributes = disk.Media == DiskMediaKind.Nvme ? [] : ReadAtaAttributes(disk.Number);
        var nvme = disk.Media == DiskMediaKind.Nvme || attributes.Count == 0 ? ReadNvmeHealth(disk.Number) : null;
        var (wear, temperature, hours, windowsHealth) = ReadReliability(disk.Number);

        temperature = nvme?.TemperatureC ?? SmartParser.Temperature(attributes) ?? temperature;
        hours = nvme?.PowerOnHours is > 0 and var nvmeHours ? nvmeHours : attributes.FirstOrDefault(a => a.Id == 0x09)?.Raw is > 0 and var ataHours ? ataHours & 0xFFFFFFFF : hours;
        wear = nvme?.PercentageUsed ?? wear;
        var (verdict, findings) = SmartParser.Evaluate(attributes, nvme, windowsHealth, disk.Media, temperature);
        return new SmartReport(verdict, attributes, nvme, temperature, hours, wear, findings);
    }, cancellationToken);

    public Task<int?> ReadTemperatureAsync(DoctorDisk disk, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (disk.Media == DiskMediaKind.Nvme && ReadNvmeHealth(disk.Number)?.TemperatureC is { } nvme)
            return nvme;
        return SmartParser.Temperature(ReadAtaAttributes(disk.Number)) ?? ReadReliability(disk.Number).Temperature;
    }, cancellationToken);

    private IReadOnlyList<SmartAttributeModel> ReadAtaAttributes(int number)
    {
        var pnp = Query(null, $"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {number}").Select(r => r["PNPDeviceID"]?.ToString()).FirstOrDefault();
        if (string.IsNullOrEmpty(pnp))
            return [];

        byte[]? Match(string wql) => Query(WmiNamespace, wql)
            .FirstOrDefault(r => r["InstanceName"]?.ToString() is { } instance && instance.StartsWith(pnp, StringComparison.OrdinalIgnoreCase))
            ?["VendorSpecific"] as byte[];

        var data = Match("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData");
        if (data is null)
            return [];
        var thresholds = Match("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds") ?? [];
        return SmartParser.ParseAta(data, thresholds);
    }

    /// <summary>The NVMe health log page through <c>IOCTL_STORAGE_QUERY_PROPERTY</c> (protocol-specific property).</summary>
    private NvmeHealth? ReadNvmeHealth(int number)
    {
        // The query needs no access rights on most drivers; some want a read handle.
        using (var query = NativeDiskInterop.OpenForQuery($@"\\.\PhysicalDrive{number}"))
        {
            if (!query.IsInvalid && QueryNvmeHealth(query, number, log: false) is { } health)
                return health;
        }

        using var handle = NativeDiskInterop.OpenForRead($@"\\.\PhysicalDrive{number}", unbuffered: false);
        return handle.IsInvalid ? null : QueryNvmeHealth(handle, number, log: true);
    }

    private unsafe NvmeHealth? QueryNvmeHealth(SafeFileHandle handle, int number, bool log)
    {

        // STORAGE_PROPERTY_QUERY (PropertyId, QueryType) + STORAGE_PROTOCOL_SPECIFIC_DATA + the 512-byte log.
        var dataOffset = sizeof(NativeDiskInterop.StorageProtocolSpecificData);
        var size = 8 + dataOffset + NativeDiskInterop.NvmeHealthLogSize;
        var buffer = stackalloc byte[size];
        new Span<byte>(buffer, size).Clear();
        *(int*)buffer = NativeDiskInterop.StorageDeviceProtocolSpecificProperty;
        var request = (NativeDiskInterop.StorageProtocolSpecificData*)(buffer + 8);
        request->ProtocolType = NativeDiskInterop.ProtocolTypeNvme;
        request->DataType = NativeDiskInterop.NvmeDataTypeLogPage;
        request->ProtocolDataRequestValue = NativeDiskInterop.NvmeLogPageHealthInfo;
        request->ProtocolDataOffset = (uint)dataOffset;
        request->ProtocolDataLength = NativeDiskInterop.NvmeHealthLogSize;

        if (!NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.IoctlStorageQueryProperty, buffer, (uint)size, buffer, (uint)size, out _, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            if (log)
                LogNvmeUnavailable(number, error);
            return null;
        }

        // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version, Size, then the protocol data header whose offset locates the log.
        var reply = (NativeDiskInterop.StorageProtocolSpecificData*)(buffer + 8);
        var offset = 8 + (int)reply->ProtocolDataOffset;
        if (reply->ProtocolDataLength < NativeDiskInterop.NvmeHealthLogSize || offset + NativeDiskInterop.NvmeHealthLogSize > size)
            return null;
        return SmartParser.ParseNvme(new ReadOnlySpan<byte>(buffer + offset, NativeDiskInterop.NvmeHealthLogSize));
    }

    private (int? Wear, int? Temperature, long? Hours, int? WindowsHealth) ReadReliability(int number)
    {
        int? wear = null, temperature = null, health = null;
        long? hours = null;
        if (Query(StorageNamespace, $"SELECT Wear, Temperature, PowerOnHours FROM MSFT_StorageReliabilityCounter WHERE DeviceId = '{number}'").FirstOrDefault() is { } counter)
        {
            wear = counter["Wear"] is null ? null : ToInt(counter["Wear"]);
            temperature = ToInt(counter["Temperature"]) is > 0 and < 120 and var t ? t : null;
            hours = ToLong(counter["PowerOnHours"]) is > 0 and var h ? h : null;
        }

        if (Query(StorageNamespace, $"SELECT HealthStatus FROM MSFT_PhysicalDisk WHERE DeviceId = '{number}'").FirstOrDefault() is { } disk && disk["HealthStatus"] is not null)
            health = ToInt(disk["HealthStatus"]) is var status and <= 2 ? status : null;
        return (wear, temperature, hours, health);
    }

    // ---------- volume state ----------

    public Task<bool?> IsVolumeDirtyAsync(DoctorVolume volume, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return Task.Run(() => IsDirty(volume), cancellationToken);
    }

    private static unsafe bool? IsDirty(DoctorVolume volume)
    {
        foreach (var open in new Func<SafeFileHandle>[]
                 {
                     () => NativeDiskInterop.OpenForQuery($@"\\.\{volume.Letter}"),
                     () => NativeDiskInterop.OpenForRead($@"\\.\{volume.Letter}", unbuffered: false),
                 })
        {
            using var handle = open();
            uint flags;
            if (!handle.IsInvalid && NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.FsctlIsVolumeDirty, null, 0, &flags, sizeof(uint), out _, 0))
                return (flags & NativeDiskInterop.VolumeIsDirty) != 0;
        }

        return null;
    }

    // ---------- surface scan ----------

    public Task<SurfaceScanResult> ScanSurfaceAsync(DoctorDisk disk, SurfaceScanOptions options, IProgress<SurfaceScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() =>
        {
            ArgumentNullException.ThrowIfNull(disk);
            using var raw = WindowsRawDisk.Open(disk.Number);
            return SurfaceScanner.Scan(raw, options, progress, cancellationToken);
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // ---------- disk location → file ----------

    public Task<SectorFileInfo> FindFileAsync(DoctorDisk disk, long byteOffset, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(disk);
        var volume = disk.Volumes.FirstOrDefault(v => byteOffset >= v.DiskOffset && byteOffset < v.DiskOffset + v.Length);
        if (volume is null)
            return new SectorFileInfo(null, null, null);
        var cluster = (byteOffset - volume.DiskOffset) / volume.ClusterSize;
        if (!volume.IsNtfs)
            return new SectorFileInfo(volume, cluster, null);
        var (path, system) = LookupCluster(volume, cluster);
        return new SectorFileInfo(volume, cluster, path, system);
    }, cancellationToken);

    /// <summary><c>FSCTL_LOOKUP_STREAM_FROM_CLUSTER</c>: the file whose data uses the cluster (NTFS).</summary>
    private static unsafe (string? Path, bool IsSystem) LookupCluster(DoctorVolume volume, long cluster)
    {
        using var handle = NativeDiskInterop.OpenForRead($@"\\.\{volume.Letter}", unbuffered: false);
        if (handle.IsInvalid)
            return (null, false);

        // Input: Flags, NumberOfClusters, Reserved (8), Cluster[1].
        var input = stackalloc byte[24];
        new Span<byte>(input, 24).Clear();
        *(uint*)(input + 4) = 1;
        *(long*)(input + 16) = cluster;
        const int OutputSize = 64 * 1024;
        var output = (byte*)NativeMemory.Alloc(OutputSize);
        try
        {
            if (!NativeDiskInterop.DeviceIoControl(handle, NativeDiskInterop.FsctlLookupStreamFromCluster, input, 24, output, OutputSize, out var returned, 0) || returned < 12)
                return (null, false);
            // Output: Offset, NumberOfMatches, BufferSizeRequired; entry: OffsetToNext, Flags, Reserved (8), Cluster (8), FileName.
            var first = *(uint*)output;
            var matches = *(uint*)(output + 4);
            if (matches == 0 || first + 24 >= returned)
                return (null, false);
            var entry = output + first;
            var flags = *(uint*)(entry + 4);
            var name = new string((char*)(entry + 24), 0, (int)((returned - first - 24) / 2)).Split('\0')[0];
            var stream = name.IndexOf(':', StringComparison.Ordinal);
            if (stream > 0)
                name = name[..stream];
            var isSystem = (flags & 0x0000000F) != 0; // page file, defrag-denied, file-system or TxF system file
            return (Path.Combine(volume.Root, name.TrimStart('\\')), isSystem);
        }
        finally
        {
            NativeMemory.Free(output);
        }
    }

    // ---------- salvage ----------

    public Task<SalvageResult> SalvageFileAsync(string path, string destinationFolder, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() =>
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            ArgumentException.ThrowIfNullOrEmpty(destinationFolder);
            Directory.CreateDirectory(destinationFolder);
            var name = Path.GetFileNameWithoutExtension(path);
            var extension = Path.GetExtension(path);
            var target = Path.Combine(destinationFolder, $"{name} (recovered){extension}");
            for (var n = 2; File.Exists(target); n++)
                target = Path.Combine(destinationFolder, $"{name} (recovered {n}){extension}");

            using var source = new UnbufferedFile(path);
            long recovered, unreadable;
            IReadOnlyList<(long Offset, long Length)> ranges;
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                (recovered, unreadable, ranges) = FileSalvager.Salvage(source, output, progress, cancellationToken);

            if (ranges.Count > 0)
            {
                var log = new StringBuilder().AppendLine(path);
                foreach (var (offset, length) in ranges)
                    log.Append("0x").Append(offset.ToString("X", System.Globalization.CultureInfo.InvariantCulture)).Append(" +").Append(length).AppendLine();
                File.WriteAllText(target + ".unreadable.txt", log.ToString());
            }

            return new SalvageResult(target, recovered, unreadable, ranges.Count);
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // ---------- volume check ----------

    public async Task<VolumeCheckResult> CheckVolumeAsync(DoctorVolume volume, DiskMediaKind media, VolumeCheckMode mode, IProgress<string>? output = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (!IsCheckable(volume))
            return new VolumeCheckResult(-1, false, new LocalizedMessage("Disk.Check.NotSupported", volume.FileSystem));

        if (mode == VolumeCheckMode.RepairBadSectors)
        {
            if (media != DiskMediaKind.Hdd)
                return new VolumeCheckResult(-1, false, new LocalizedMessage("Disk.Check.RepairLocked"));
            if (volume.IsSystem)
            {
                _bootCheck.Schedule(volume.Letter);
                return new VolumeCheckResult(0, true, new LocalizedMessage("Disk.Check.Scheduled", volume.Letter));
            }
        }

        string[] arguments = mode == VolumeCheckMode.RepairBadSectors
            ? [volume.Letter, "/r", "/x"]
            : volume.IsNtfs ? [volume.Letter, "/scan"] : [volume.Letter];
        var exitCode = await ChkdskRunner.RunAsync(arguments, output, allowCancel: mode == VolumeCheckMode.OnlineScan, cancellationToken).ConfigureAwait(false);
        return new VolumeCheckResult(exitCode, false, exitCode switch
        {
            0 => new LocalizedMessage("Disk.Check.Clean"),
            1 => new LocalizedMessage("Disk.Check.Fixed"),
            2 => new LocalizedMessage("Disk.Check.Cleaned"),
            3 => new LocalizedMessage("Disk.Check.Failed"),
            _ => new LocalizedMessage("Disk.Check.ExitCode", exitCode),
        });
    }

    public Task<BenchmarkResult> BenchmarkAsync(DoctorVolume volume, BenchmarkOptions options, IProgress<BenchmarkProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() =>
        {
            ArgumentNullException.ThrowIfNull(volume);
            ArgumentNullException.ThrowIfNull(options);
            var free = new DriveInfo(volume.Root).AvailableFreeSpace;
            if (free < options.FileBytes + DiskBenchmark.Reserve)
                throw new IOException($"Not enough free space on {volume.Letter} for the speed test.");
            return DiskBenchmark.Run(Path.Combine(volume.Root, DiskBenchmark.FolderName), volume.Letter, options, progress, cancellationToken);
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public Task<bool> CancelScheduledCheckAsync(DoctorVolume volume, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return Task.FromResult(_bootCheck.Cancel(volume.Letter));
    }

    public bool IsCheckScheduled(DoctorVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return _bootCheck.IsScheduled(volume.Letter);
    }

    /// <summary>chkdsk handles NTFS and the FAT family; ReFS repairs itself.</summary>
    internal static bool IsCheckable(DoctorVolume volume) =>
        volume.FileSystem.ToUpperInvariant() is "NTFS" or "FAT" or "FAT32" or "EXFAT";

    // ---------- helpers ----------

    private List<ManagementBaseObject> Query(string? scope, string wql)
    {
        try
        {
            using var searcher = scope is null ? new ManagementObjectSearcher(wql) : new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            return results.Cast<ManagementBaseObject>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            LogQueryFailed(wql, ex);
            return [];
        }
    }

    private static string BusName(int bus) => bus switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        15 => "Virtual",
        16 => "Storage Spaces",
        17 => "NVMe",
        _ => "—",
    };

    private static int ToInt(object? value) => value is null ? 0 : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);

    private static long ToLong(object? value) => value is null ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Query failed: {Query}")]
    private partial void LogQueryFailed(string query, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NVMe health log of disk {Disk} unavailable ({Error}).")]
    private partial void LogNvmeUnavailable(int disk, int error);
}
