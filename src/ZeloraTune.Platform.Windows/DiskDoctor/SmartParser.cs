// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.DiskDoctor;

/// <summary>Decodes S.M.A.R.T. data and turns it into a verdict with plain-language findings.</summary>
internal static class SmartParser
{
    /// <summary>Attributes whose raw value counts damaged or at-risk sectors: any non-zero value is a warning.</summary>
    internal static readonly int[] SectorCounters = [0x05, 0xC4, 0xC5, 0xC6, 0xBB];

    /// <summary>Attributes whose raw value is a temperature in °C (low byte).</summary>
    private static readonly int[] Temperatures = [0xC2, 0xBE];

    /// <summary>Plain counters (hours, cycles, bytes): informative only.</summary>
    private static readonly int[] Counters = [0x04, 0x09, 0x0C, 0xC0, 0xC1, 0xF1, 0xF2];

    private const int EntrySize = 12;
    private const int TableOffset = 2;
    private const int MaxEntries = 30;

    /// <summary>
    /// The 30-entry attribute table of <c>MSStorageDriver_FailurePredictData.VendorSpecific</c> (offset 2, 12 bytes each:
    /// id, flags×2, current, worst, raw×6, reserved) with the thresholds of <c>MSStorageDriver_FailurePredictThresholds</c>.
    /// </summary>
    public static IReadOnlyList<SmartAttributeModel> ParseAta(ReadOnlySpan<byte> data, ReadOnlySpan<byte> thresholds)
    {
        var limits = new Dictionary<int, int>();
        for (var i = 0; i < MaxEntries && TableOffset + (i + 1) * EntrySize <= thresholds.Length; i++)
        {
            var entry = thresholds.Slice(TableOffset + i * EntrySize, EntrySize);
            if (entry[0] != 0)
                limits[entry[0]] = entry[1];
        }

        var attributes = new List<SmartAttributeModel>();
        for (var i = 0; i < MaxEntries && TableOffset + (i + 1) * EntrySize <= data.Length; i++)
        {
            var entry = data.Slice(TableOffset + i * EntrySize, EntrySize);
            int id = entry[0];
            if (id == 0)
                continue;
            int current = entry[3], worst = entry[4];
            long raw = 0;
            for (var b = 5; b >= 0; b--)
                raw = (raw << 8) | entry[5 + b];
            var threshold = limits.GetValueOrDefault(id);
            attributes.Add(new SmartAttributeModel(id, current, worst, threshold, raw, Status(id, current, threshold, raw)));
        }

        return attributes;
    }

    internal static SmartStatus Status(int id, int current, int threshold, long raw)
    {
        if (threshold is > 0 and < 0xFE && current > 0 && current <= threshold)
            return SmartStatus.Failing;
        if (SectorCounters.Contains(id) && raw > 0)
            return SmartStatus.Warning;
        if (Temperatures.Contains(id) || Counters.Contains(id))
            return SmartStatus.Info;
        return SmartStatus.Ok;
    }

    /// <summary>The temperature an attribute reports (low byte of the raw value), or <c>null</c>.</summary>
    public static int? Temperature(IEnumerable<SmartAttributeModel> attributes) =>
        attributes.Where(a => Temperatures.Contains(a.Id)).Select(a => (int)(a.Raw & 0xFF)).Where(t => t is > 0 and < 120).Cast<int?>().FirstOrDefault();

    /// <summary>The NVMe health log page (02h, 512 bytes).</summary>
    public static NvmeHealth ParseNvme(ReadOnlySpan<byte> log)
    {
        if (log.Length < NativeDiskInterop.NvmeHealthLogSize)
            throw new ArgumentException("The NVMe health log is 512 bytes.", nameof(log));
        int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        return new NvmeHealth(
            log[0],
            kelvin is > 200 and < 400 ? kelvin - 273 : null,
            log[3],
            log[4],
            log[5],
            Units(log[32..]) * 512_000m,
            Units(log[48..]) * 512_000m,
            Counter(log[112..]),
            Counter(log[128..]),
            Counter(log[144..]),
            Counter(log[160..]),
            Counter(log[176..]));

        // 128-bit counters: the low 64 bits are far beyond any real drive's life.
        static decimal Units(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt64LittleEndian(value);

        static long Counter(ReadOnlySpan<byte> value) => (long)Math.Min(long.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(value));
    }

    /// <summary>The verdict and its findings from everything the drive reported.</summary>
    /// <param name="attributes">ATA attributes.</param>
    /// <param name="nvme">NVMe health log.</param>
    /// <param name="windowsHealth">MSFT_PhysicalDisk.HealthStatus (0 healthy, 1 warning, 2 unhealthy).</param>
    /// <param name="media">Drive type (decides the temperature limit).</param>
    /// <param name="temperature">Current temperature.</param>
    public static (DiskVerdict Verdict, IReadOnlyList<LocalizedMessage> Findings) Evaluate(
        IReadOnlyList<SmartAttributeModel> attributes,
        NvmeHealth? nvme,
        int? windowsHealth,
        DiskMediaKind media,
        int? temperature)
    {
        var findings = new List<LocalizedMessage>();
        var verdict = attributes.Count > 0 || nvme is not null || windowsHealth is not null ? DiskVerdict.Good : DiskVerdict.Unknown;

        void Raise(DiskVerdict level, LocalizedMessage finding)
        {
            findings.Add(finding);
            if (level > verdict)
                verdict = level;
        }

        foreach (var attribute in attributes.Where(a => a.Status == SmartStatus.Failing))
            Raise(DiskVerdict.Bad, new LocalizedMessage("Disk.Finding.ThresholdExceeded", new LocalizedMessage($"Disk.Smart.{attribute.Id:X2}.Name")));

        Count(0x05, "Disk.Finding.Reallocated");
        Count(0xC5, "Disk.Finding.Pending");
        Count(0xC6, "Disk.Finding.Uncorrectable");
        Count(0xBB, "Disk.Finding.ReportedUncorrectable");

        if (nvme is not null)
        {
            if (nvme.CriticalWarning != 0)
                Raise(DiskVerdict.Bad, new LocalizedMessage("Disk.Finding.NvmeCritical", nvme.CriticalWarning));
            if (nvme.AvailableSpare < nvme.AvailableSpareThreshold)
                Raise(DiskVerdict.Bad, new LocalizedMessage("Disk.Finding.NvmeSpare", nvme.AvailableSpare));
            if (nvme.PercentageUsed >= 90)
                Raise(DiskVerdict.Caution, new LocalizedMessage("Disk.Finding.Worn", nvme.PercentageUsed));
            if (nvme.MediaErrors > 0)
                Raise(DiskVerdict.Caution, new LocalizedMessage("Disk.Finding.NvmeMediaErrors", nvme.MediaErrors));
        }

        if (windowsHealth == 2)
            Raise(DiskVerdict.Bad, new LocalizedMessage("Disk.Finding.WindowsUnhealthy"));
        else if (windowsHealth == 1)
            Raise(DiskVerdict.Caution, new LocalizedMessage("Disk.Finding.WindowsWarning"));

        if (temperature is { } t && t > OverheatLimit(media))
            Raise(DiskVerdict.Caution, new LocalizedMessage("Disk.Finding.Hot", t, OverheatLimit(media)));

        if (attributes.Count == 0 && nvme is null)
            findings.Add(new LocalizedMessage("Disk.Finding.NoSmart")); // e.g. a USB enclosure that does not pass S.M.A.R.T. through
        else if (verdict == DiskVerdict.Good)
            findings.Add(new LocalizedMessage("Disk.Finding.AllGood"));
        return (verdict, findings);

        void Count(int id, string key)
        {
            if (attributes.FirstOrDefault(a => a.Id == id) is { Raw: > 0 } attribute)
                Raise(id is 0xC5 or 0xC6 ? DiskVerdict.Bad : DiskVerdict.Caution, new LocalizedMessage(key, attribute.Raw));
        }
    }

    /// <summary>Above this the drive runs too hot: 55 °C for hard disks, 70 °C for flash.</summary>
    public static int OverheatLimit(DiskMediaKind media) => media == DiskMediaKind.Hdd ? 55 : 70;
}
