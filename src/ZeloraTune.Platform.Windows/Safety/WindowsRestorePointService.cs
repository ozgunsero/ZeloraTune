// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Management;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// System Restore through <c>SRSetRestorePointW</c> (BEGIN + END system change, "modify settings" type).
/// Windows may skip creating a point when one was made recently (default: once per 24 h); that is still reported as
/// success because the existing point already covers the change.
/// </summary>
public sealed partial class WindowsRestorePointService(ILogger<WindowsRestorePointService> logger) : IPlatformRestorePointService
{
    private const int ErrorServiceDisabled = 1058;
    private const int ErrorDiskFull = 112;
    private const int ErrorAccessDenied = 5;

    public bool IsSupported { get; } = DetectSupport();

    public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(description);
        // SRSetRestorePoint blocks while the volume snapshot is taken (can take minutes).
        return Task.Run(() => Create(description), cancellationToken);
    }

    public Task<IReadOnlyList<RestorePointEntry>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<RestorePointEntry>>(
            () =>
            {
                if (!IsSupported)
                    return [];
                try
                {
                    using var searcher = new ManagementObjectSearcher(@"root\default", "SELECT SequenceNumber, CreationTime, Description FROM SystemRestore");
                    using var results = searcher.Get();
                    var points = new List<RestorePointEntry>();
                    foreach (var item in results.Cast<ManagementObject>())
                    {
                        using (item)
                        {
                            var sequence = Convert.ToInt64(item["SequenceNumber"], CultureInfo.InvariantCulture);
                            var created = item["CreationTime"] is string cim ? new DateTimeOffset(ManagementDateTimeConverter.ToDateTime(cim)).ToUniversalTime() : DateTimeOffset.MinValue;
                            points.Add(new RestorePointEntry(sequence, created, item["Description"] as string ?? string.Empty));
                        }
                    }

                    return points.OrderByDescending(p => p.CreatedUtc).ToArray();
                }
                catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    LogListFailed(ex);
                    return [];
                }
            },
            cancellationToken);

    private unsafe RestorePointResult Create(string description)
    {
        var text = description.Length > 63 ? description[..63] : description;
        var info = new NativeMethods.RestorePointInfo
        {
            EventType = NativeMethods.BeginSystemChange,
            RestorePointType = NativeMethods.ModifySettings,
        };
        text.AsSpan().CopyTo(new Span<char>(info.Description, NativeMethods.MaxRestorePointDescription - 1));

        NativeMethods.StateManagerStatus status;
        if (!NativeMethods.SRSetRestorePoint(&info, &status))
        {
            LogFailed(status.Status);
            return new RestorePointResult(false, null, ErrorMessage(status.Status));
        }

        var end = new NativeMethods.RestorePointInfo
        {
            EventType = NativeMethods.EndSystemChange,
            RestorePointType = NativeMethods.ModifySettings,
            SequenceNumber = status.SequenceNumber,
        };
        NativeMethods.StateManagerStatus endStatus;
        NativeMethods.SRSetRestorePoint(&end, &endStatus);

        return new RestorePointResult(true, status.SequenceNumber, new LocalizedMessage("Messages.RestorePointCreated"));
    }

    private static LocalizedMessage ErrorMessage(int status) => status switch
    {
        ErrorServiceDisabled => new LocalizedMessage("Safety.SystemProtectionOff"),
        ErrorDiskFull => new LocalizedMessage("Safety.RestorePointDiskFull"),
        ErrorAccessDenied => new LocalizedMessage("Messages.AccessDenied", "System Restore"),
        _ => new LocalizedMessage("Messages.RestorePointFailed", status),
    };

    /// <summary>Client editions only, and not disabled by group policy.</summary>
    private static bool DetectSupport()
    {
        try
        {
            using var productOptions = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
            if (!string.Equals(productOptions?.GetValue("ProductType") as string, "WinNT", StringComparison.OrdinalIgnoreCase))
                return false;

            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore");
            return policy?.GetValue("DisableSR") is not int disabled || disabled == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore points could not be listed.")]
    private partial void LogListFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SRSetRestorePoint failed with status {Status}.")]
    private partial void LogFailed(int status);
}
