// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux;

public sealed class LinuxPlatformInfo : IPlatformInfo
{
    private readonly Lazy<string> _description;

    public LinuxPlatformInfo()
        : this(LinuxDistribution.Current)
    {
    }

    internal LinuxPlatformInfo(LinuxDistribution distribution)
    {
        Distribution = distribution;
        _description = new(() => Describe(distribution));
    }

    public LinuxDistribution Distribution { get; }

    public OperatingSystemFamily Family => OperatingSystemFamily.Linux;

    public string OsDescription => _description.Value;

    public Architecture OsArchitecture => RuntimeInformation.OSArchitecture;

    /// <summary>Running as root. The normal case is a user process that asks polkit for the few root operations.</summary>
    public bool IsElevated => LibC.IsRoot;

    /// <summary>"Ubuntu 24.04.3 LTS · kernel 6.8.0-49 · GNOME (Wayland)".</summary>
    private static string Describe(LinuxDistribution distribution)
    {
        var parts = new List<string> { distribution.PrettyName };
        var kernel = ReadFirstLine("/proc/sys/kernel/osrelease");
        if (kernel is not null)
            parts.Add("kernel " + kernel);
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        if (!string.IsNullOrWhiteSpace(desktop))
            parts.Add(string.IsNullOrWhiteSpace(session) ? desktop : $"{desktop} ({Capitalize(session)})");
        return string.Join(" · ", parts);
    }

    private static string Capitalize(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    internal static string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
