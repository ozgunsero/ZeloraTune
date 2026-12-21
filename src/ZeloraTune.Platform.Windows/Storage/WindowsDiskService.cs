// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Storage;

/// <summary>
/// Volumes and hardware-aware optimization.
/// <list type="bullet">
/// <item>Media type: <c>IOCTL_STORAGE_QUERY_PROPERTY</c> → seek penalty + bus type (the signal Windows' own optimizer uses).</item>
/// <item>Fragmentation: WMI <c>Win32_Volume.DefragAnalysis</c> (structured, locale-independent).</item>
/// <item>Optimization: <c>defrag.exe /L</c> (re-TRIM) or <c>/D</c> (defragment), gated by <see cref="DriveOptimizationPolicy"/>.</item>
/// </list>
/// </summary>
public sealed partial class WindowsDiskService(ILogger<WindowsDiskService> logger) : IPlatformDiskService
{
    private const int BusTypeVirtual = 0x0E;
    private const int BusTypeFileBackedVirtual = 0x0F;
    private const int BusTypeNvme = 0x11;
    private static readonly TimeSpan OptimizeTimeout = TimeSpan.FromHours(8);

    public Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<VolumeInfo>>(() =>
        {
            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            var volumes = new List<VolumeInfo>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!drive.IsReady)
                        continue;

                    var root = drive.RootDirectory.FullName;
                    var (media, model, bus) = drive.DriveType switch
                    {
                        DriveType.Fixed => DetectMedia(root),
                        DriveType.Removable => (DriveMediaType.Removable, null, null),
                        DriveType.Network => (DriveMediaType.Network, null, null),
                        DriveType.Ram => (DriveMediaType.Virtual, null, null),
                        _ => (DriveMediaType.Unknown, null, null),
                    };
                    if (drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown)
                        continue;

                    volumes.Add(new VolumeInfo(
                        root,
                        drive.VolumeLabel,
                        drive.DriveFormat,
                        drive.TotalSize,
                        drive.AvailableFreeSpace,
                        media,
                        string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase),
                        model,
                        bus));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogVolumeSkipped(drive.Name, ex);
                }
            }

            return volumes;
        }, cancellationToken);

    public Task<FragmentationReport> AnalyzeAsync(string rootPath, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        progress?.Report(new OperationProgress("Storage.Analyzing", 0));
        return Task.Run(() => Analyze(rootPath), cancellationToken);
    }

    public async Task<DriveOptimizationResult> OptimizeAsync(
        string rootPath,
        DriveOptimizationKind kind,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var fileSystem = new DriveInfo(rootPath).DriveFormat;
        if (kind != DriveOptimizationKind.None && fileSystem is not ("NTFS" or "ReFS"))
            throw new InvalidOperationException($"{fileSystem} volumes cannot be optimized by Windows.");

        var (media, _, _) = DetectMedia(rootPath);
        DriveOptimizationPolicy.EnsureAllowed(media, kind);
        if (kind == DriveOptimizationKind.None)
            return new DriveOptimizationResult(rootPath, kind, true, TimeSpan.Zero, null, null);

        var stopwatch = Stopwatch.StartNew();
        double? before = null;
        if (kind == DriveOptimizationKind.Defragment)
            before = (await AnalyzeAsync(rootPath, progress, cancellationToken).ConfigureAwait(false)).FragmentedPercent;

        var drive = rootPath.TrimEnd('\\');
        var mode = kind == DriveOptimizationKind.Retrim ? "/L" : "/D";
        var stage = kind == DriveOptimizationKind.Retrim ? "Storage.Retrimming" : "Storage.Defragmenting";
        progress?.Report(new OperationProgress(stage, 0, 100));

        var result = await SystemTool.RunAsync(
            "defrag.exe",
            [drive, mode, "/U", "/V"],
            OptimizeTimeout,
            line =>
            {
                if (TryParsePercent(line, out var percent))
                    progress?.Report(new OperationProgress(stage, percent, 100, CurrentItem: drive));
            },
            cancellationToken).ConfigureAwait(false);

        double? after = null;
        if (result.Succeeded && kind == DriveOptimizationKind.Defragment)
            after = (await AnalyzeAsync(rootPath, null, cancellationToken).ConfigureAwait(false)).FragmentedPercent;

        if (!result.Succeeded)
            LogOptimizeFailed(drive, kind, result.ExitCode, result.Combined);

        return new DriveOptimizationResult(
            rootPath,
            kind,
            result.Succeeded,
            stopwatch.Elapsed,
            before,
            after,
            result.Succeeded ? null : new LocalizedMessage("Storage.OptimizeFailed", result.ExitCode));
    }

    /// <summary>Accepts "45%", "45 %" and the Turkish/German-style "%45" emitted by localized defrag builds.</summary>
    internal static bool TryParsePercent(string line, out long percent)
    {
        percent = 0;
        var match = PercentRegex().Match(line);
        if (!match.Success)
            return false;
        var digits = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out percent) && percent is >= 0 and <= 100;
    }

    private FragmentationReport Analyze(string rootPath)
    {
        var letter = rootPath.TrimEnd('\\');
        using var searcher = new ManagementObjectSearcher(
            new ManagementScope(@"\\.\root\cimv2"),
            new ObjectQuery($"SELECT * FROM Win32_Volume WHERE DriveLetter = '{letter.Replace("'", string.Empty, StringComparison.Ordinal)}'"));
        using var results = searcher.Get();
        using var volume = results.Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException($"Volume {letter} was not found.");

        using var output = volume.InvokeMethod("DefragAnalysis", null, null);
        var code = Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
        if (code != 0 || output["DefragAnalysis"] is not ManagementBaseObject analysis)
        {
            LogAnalyzeFailed(letter, code);
            throw new InvalidOperationException($"DefragAnalysis failed for {letter} (code {code}).");
        }

        using (analysis)
        {
            var percent = Convert.ToDouble(analysis["FilePercentFragmentation"], CultureInfo.InvariantCulture);
            var media = DetectMedia(rootPath).Media;
            return new FragmentationReport(
                rootPath,
                percent,
                Convert.ToInt64(analysis["TotalFragmentedFiles"], CultureInfo.InvariantCulture),
                Convert.ToInt64(analysis["TotalFiles"], CultureInfo.InvariantCulture),
                Convert.ToInt64(analysis["TotalMFTSize"], CultureInfo.InvariantCulture),
                Convert.ToInt64(analysis["TotalMFTFragments"], CultureInfo.InvariantCulture),
                DriveOptimizationPolicy.Recommend(media, percent));
        }
    }

    /// <summary>Media type of the physical disk behind a volume (first extent for spanned volumes).</summary>
    internal static unsafe (DriveMediaType Media, string? Model, string? Bus) DetectMedia(string rootPath)
    {
        var letter = rootPath.TrimEnd('\\');
        using var volume = NativeMethods.CreateFile($@"\\.\{letter}", 0, NativeMethods.FileShareRead | NativeMethods.FileShareWrite, 0, NativeMethods.OpenExisting, 0, 0);
        if (volume.IsInvalid)
            return (DriveMediaType.Unknown, null, null);

        var extents = stackalloc byte[256];
        if (!NativeMethods.DeviceIoControl(volume, NativeMethods.IoctlVolumeGetVolumeDiskExtents, null, 0, extents, 256, out _, 0))
            return (DriveMediaType.Unknown, null, null);

        // VOLUME_DISK_EXTENTS: DWORD count; (pad); DISK_EXTENT { DWORD DiskNumber; ... } at offset 8.
        var diskNumber = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(extents + 8, 4));

        using var disk = NativeMethods.CreateFile($@"\\.\PhysicalDrive{diskNumber}", 0, NativeMethods.FileShareRead | NativeMethods.FileShareWrite, 0, NativeMethods.OpenExisting, 0, 0);
        if (disk.IsInvalid)
            return (DriveMediaType.Unknown, null, null);

        var (busType, model) = QueryDevice(disk);
        var busName = BusName(busType);
        if (busType is BusTypeVirtual or BusTypeFileBackedVirtual)
            return (DriveMediaType.Virtual, model, busName);

        var query = new NativeMethods.StoragePropertyQuery { PropertyId = NativeMethods.StorageDeviceSeekPenaltyProperty, QueryType = NativeMethods.PropertyStandardQuery };
        NativeMethods.DeviceSeekPenaltyDescriptor penalty;
        if (!NativeMethods.DeviceIoControl(disk, NativeMethods.IoctlStorageQueryProperty, &query, (uint)sizeof(NativeMethods.StoragePropertyQuery), &penalty, (uint)sizeof(NativeMethods.DeviceSeekPenaltyDescriptor), out _, 0))
            return (DriveMediaType.Unknown, model, busName);

        var media = penalty.IncursSeekPenalty != 0
            ? DriveMediaType.Hdd
            : busType == BusTypeNvme ? DriveMediaType.Nvme : DriveMediaType.Ssd;
        return (media, model, busName);
    }

    private static unsafe (int BusType, string? Model) QueryDevice(Microsoft.Win32.SafeHandles.SafeFileHandle disk)
    {
        var query = new NativeMethods.StoragePropertyQuery { PropertyId = NativeMethods.StorageDeviceProperty, QueryType = NativeMethods.PropertyStandardQuery };
        const int size = 1024;
        var buffer = stackalloc byte[size];
        if (!NativeMethods.DeviceIoControl(disk, NativeMethods.IoctlStorageQueryProperty, &query, (uint)sizeof(NativeMethods.StoragePropertyQuery), buffer, size, out var returned, 0) || returned < 32)
            return (-1, null);

        // STORAGE_DEVICE_DESCRIPTOR: ProductIdOffset @16, BusType @28.
        var span = new ReadOnlySpan<byte>(buffer, (int)returned);
        var productOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[16..]);
        var busType = BinaryPrimitives.ReadInt32LittleEndian(span[28..]);
        string? model = null;
        if (productOffset > 0 && productOffset < span.Length)
        {
            var tail = span[productOffset..];
            var end = tail.IndexOf((byte)0);
            model = Encoding.ASCII.GetString(end < 0 ? tail : tail[..end]).Trim();
        }

        return (busType, string.IsNullOrEmpty(model) ? null : model);
    }

    private static string? BusName(int busType) => busType switch
    {
        0x01 => "SCSI", 0x03 => "ATA", 0x07 => "USB", 0x08 => "RAID", 0x09 => "iSCSI", 0x0A => "SAS", 0x0B => "SATA",
        0x0C => "SD", 0x0D => "MMC", 0x0E or 0x0F => "Virtual", 0x10 => "Storage Spaces", 0x11 => "NVMe", 0x12 => "SCM", 0x13 => "UFS",
        _ => null,
    };

    [GeneratedRegex(@"(?:(\d{1,3})\s?%|%\s?(\d{1,3}))")]
    private static partial Regex PercentRegex();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Volume {Drive} skipped.")]
    private partial void LogVolumeSkipped(string drive, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fragmentation analysis of {Drive} failed with code {Code}.")]
    private partial void LogAnalyzeFailed(string drive, uint code);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Kind} of {Drive} failed ({ExitCode}): {Output}")]
    private partial void LogOptimizeFailed(string drive, DriveOptimizationKind kind, int exitCode, string output);
}
