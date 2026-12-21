// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Management.Deployment;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Interop;
using ZeloraTune.Platform.Windows.Startup;

namespace ZeloraTune.Platform.Windows.Debloat;

/// <summary>The real system: registry, Service Control Manager, Task Scheduler, <c>powercfg</c>, <c>PackageManager</c>.</summary>
internal sealed partial class WindowsDebloatHost : IDebloatHost
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";
    private static readonly TimeSpan ServiceWait = TimeSpan.FromSeconds(20);

    public int BuildNumber => Environment.OSVersion.Version.Build;

    public RegistryKey OpenBaseKey(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);

    public async Task SetServiceStartAsync(string name, ServiceStart start, CancellationToken cancellationToken)
    {
        var mode = start switch
        {
            ServiceStart.Automatic => "auto",
            ServiceStart.AutomaticDelayed => "delayed-auto",
            ServiceStart.Manual => "demand",
            _ => "disabled",
        };
        var result = await SystemTool.RunAsync("sc.exe", ["config", name, "start=", mode], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
            return;

        // The service's own security descriptor may refuse the Service Control Manager while its registry key still
        // accepts the start type from administrators (it applies from the next boot).
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKey}\{name}", writable: true)
                ?? throw new InvalidOperationException(result.Combined);
            key.SetValue("Start", start switch
            {
                ServiceStart.Automatic or ServiceStart.AutomaticDelayed => 2,
                ServiceStart.Manual => 3,
                _ => 4,
            }, RegistryValueKind.DWord);
            if (start == ServiceStart.AutomaticDelayed)
                key.SetValue("DelayedAutostart", 1, RegistryValueKind.DWord);
            else
                key.DeleteValue("DelayedAutostart", throwOnMissingValue: false);
        }
        catch (System.Security.SecurityException ex)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }

    public Task SetServiceRunningAsync(string name, bool run, CancellationToken cancellationToken) => Task.Run(() =>
    {
        try
        {
            using var service = new ServiceController(name);
            if (!run && service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending) && service.CanStop)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceWait);
            }
            else if (run && service.Status == ServiceControllerStatus.Stopped)
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, ServiceWait);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
        {
            // Best effort: the start type is what persists; a service that refuses to stop now stays off after a restart.
        }
    }, cancellationToken);

    public async Task<bool?> IsTaskEnabledAsync(string path, CancellationToken cancellationToken)
    {
        var result = await SystemTool.RunAsync("schtasks.exe", ["/Query", "/TN", path, "/XML"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            return null;
        try
        {
            // <Settings><Enabled>false</Enabled> — absent means enabled. The XML is language-neutral, unlike the table output.
            var xml = XDocument.Parse(result.Output);
            var enabled = xml.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value;
            return !string.Equals(enabled?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    public Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken) =>
        WindowsStartupManager.SetTaskEnabledAsync(path, enabled, cancellationToken);

    public async Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken)
    {
        var result = await SystemTool.RunAsync("powercfg.exe", ["/getactivescheme"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded && GuidPattern().Match(result.Output) is { Success: true } match ? Guid.Parse(match.Value) : null;
    }

    public async Task<IReadOnlyList<Guid>> ListPowerSchemesAsync(CancellationToken cancellationToken)
    {
        var result = await SystemTool.RunAsync("powercfg.exe", ["/list"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? GuidPattern().Matches(result.Output).Select(m => Guid.Parse(m.Value)).ToArray() : [];
    }

    public async Task RunPowerCfgAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await SystemTool.RunAsync("powercfg.exe", arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Combined) ? $"powercfg exit code {result.ExitCode}" : result.Combined.Trim());
    }

    public unsafe void RefreshMouseSettings(int speed, int threshold1, int threshold2)
    {
        var values = stackalloc int[3] { threshold1, threshold2, speed };
        SystemParametersInfo(SpiSetMouse, 0, values, SpifSendChange);
    }

    public IReadOnlyList<AppxPackageInfo> FindInstalledPackages()
    {
        try
        {
            return Map(new PackageManager().FindPackagesForUser(string.Empty));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException)
        {
            return [];
        }
    }

    public IReadOnlyList<AppxPackageInfo> FindProvisionedPackages()
    {
        try
        {
            return Map(new PackageManager().FindProvisionedPackages());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException)
        {
            return [];
        }
    }

    public async Task RemovePackageAsync(string fullName, CancellationToken cancellationToken)
    {
        var result = await new PackageManager().RemovePackageAsync(fullName).AsTask(cancellationToken).ConfigureAwait(false);
        if (result.ExtendedErrorCode is { HResult: not 0 } error)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorText) ? error.Message : result.ErrorText);
    }

    public async Task DeprovisionPackageAsync(string familyName, CancellationToken cancellationToken)
    {
        var result = await new PackageManager().DeprovisionPackageForAllUsersAsync(familyName).AsTask(cancellationToken).ConfigureAwait(false);
        if (result.ExtendedErrorCode is { HResult: not 0 } error)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorText) ? error.Message : result.ErrorText);
    }

    public bool OpenUri(string uri)
    {
        try
        {
            UnelevatedProcess.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), uri, null).Dispose();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Ends every Explorer process of this session and waits for the shell to come back. Windows normally restarts the
    /// shell by itself; when it does not, Explorer is started with the token copied from the old shell beforehand, so
    /// it never runs with this app's administrator rights.
    /// </summary>
    public async Task<bool> RestartExplorerAsync(CancellationToken cancellationToken)
    {
        Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token;
        try
        {
            token = UnelevatedProcess.DuplicateShellToken();
        }
        catch (Win32Exception)
        {
            return false; // no shell to restart (or no way to start it again with normal rights)
        }

        using (token)
        {
            var session = Process.GetCurrentProcess().SessionId;
            foreach (var explorer in Process.GetProcessesByName("explorer"))
            {
                using (explorer)
                {
                    try
                    {
                        if (explorer.SessionId != session)
                            continue;
                        explorer.Kill();
                        await explorer.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or System.TimeoutException)
                    {
                    }
                }
            }

            if (await WaitForShellAsync(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false))
                return true;

            try
            {
                UnelevatedProcess.Start(token, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), string.Empty, null).Dispose();
            }
            catch (Win32Exception)
            {
                return false;
            }

            return await WaitForShellAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForShellAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (NativeMethods.GetShellWindow() != 0)
                return true;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        return NativeMethods.GetShellWindow() != 0;
    }

    private static AppxPackageInfo[] Map(IEnumerable<global::Windows.ApplicationModel.Package> packages)
    {
        var list = new List<AppxPackageInfo>();
        foreach (var package in packages)
        {
            try
            {
                if (package.IsFramework || package.IsResourcePackage)
                    continue;
                var id = package.Id;
                string displayName;
                try
                {
                    displayName = package.DisplayName;
                }
                catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException)
                {
                    displayName = id.Name;
                }

                string? publisher;
                try
                {
                    publisher = package.PublisherDisplayName;
                }
                catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException)
                {
                    publisher = null;
                }

                list.Add(new AppxPackageInfo(
                    id.Name,
                    id.FamilyName,
                    id.FullName,
                    string.IsNullOrWhiteSpace(displayName) ? id.Name : displayName,
                    string.IsNullOrWhiteSpace(publisher) ? null : publisher,
                    $"{id.Version.Major}.{id.Version.Minor}.{id.Version.Build}.{id.Version.Revision}"));
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or FileNotFoundException)
            {
            }
        }

        return [.. list];
    }

    private const uint SpiSetMouse = 0x0004;
    private const uint SpifSendChange = 0x0002;

    // LibraryImport does not probe for the A/W suffix.
    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SystemParametersInfo(uint action, uint param, int* value, uint winIni);

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}
