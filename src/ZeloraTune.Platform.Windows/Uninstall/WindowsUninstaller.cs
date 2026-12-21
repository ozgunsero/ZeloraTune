// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Interop;
using Windows.Management.Deployment;

namespace ZeloraTune.Platform.Windows.Uninstall;

/// <summary>
/// Installed applications: Win32/MSI from the three Uninstall registry locations (64-bit, 32-bit, per-user) and
/// MSIX/Store packages from <c>PackageManager</c>. Uninstall success is judged by the outcome (the registration is
/// gone), not by the uninstaller's exit code alone — many uninstallers relaunch themselves from %TEMP% and exit at once.
/// </summary>
public sealed partial class WindowsUninstaller(ILogger<WindowsUninstaller> logger) : IPlatformUninstaller
{
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    internal const string Uninstall32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly TimeSpan RegistrationPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RegistrationGrace = TimeSpan.FromSeconds(90);
    private static readonly HashSet<int> SuccessCodes = [0, 1605, 1641, 3010];
    private static readonly HashSet<string> UpdateReleaseTypes = new(StringComparer.OrdinalIgnoreCase) { "Update", "Hotfix", "Security Update", "Service Pack" };

    public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<InstalledApp>>(() =>
        {
            var apps = new List<InstalledApp>();
            apps.AddRange(ReadRegistry(RegistryHive.LocalMachine, UninstallKey, Environment.Is64BitOperatingSystem ? AppArchitecture.X64 : AppArchitecture.X86));
            if (Environment.Is64BitOperatingSystem)
                apps.AddRange(ReadRegistry(RegistryHive.LocalMachine, Uninstall32Key, AppArchitecture.X86));
            apps.AddRange(ReadRegistry(RegistryHive.CurrentUser, UninstallKey, AppArchitecture.Unknown));
            apps.AddRange(ReadPackages(cancellationToken));

            return apps
                .Where(a => includeSystemComponents || !a.IsSystemComponent)
                .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);

    public async Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        progress?.Report(new OperationProgress("Progress.Stage.Uninstalling", 0, CurrentItem: app.DisplayName));

        if (app.Kind == AppPackageKind.Msix)
            return await RemovePackageAsync(app, cancellationToken).ConfigureAwait(false);

        var command = BuildCommand(app, options.Silent);
        if (command is null)
            return new UninstallResult(app, false, null, false, new LocalizedMessage("Uninstaller.NoUninstaller"));

        // Commands a non-elevated process could have planted never get this process's admin rights.
        var unelevated = MustRunUnelevated(app, command.Value.Exe);
        int? exitCode;
        try
        {
            exitCode = await RunAsync(command.Value.Exe, command.Value.Arguments, unelevated, options.UninstallerTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex) when (unelevated && ex.NativeErrorCode == NativeMethods.ErrorElevationRequired)
        {
            LogUnsafeElevation(app.DisplayName, command.Value.Exe);
            return new UninstallResult(app, false, null, false, new LocalizedMessage("Uninstaller.UnsafeElevation", command.Value.Exe));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            LogUninstallerFailed(app.DisplayName, ex);
            return new UninstallResult(app, false, null, false, new LocalizedMessage("Uninstaller.UninstallerMissing"));
        }

        // Wait for the registration to disappear (covers self-relaunching uninstallers).
        var gone = await WaitForRemovalAsync(app, cancellationToken).ConfigureAwait(false);
        var succeeded = gone && (exitCode is null || SuccessCodes.Contains(exitCode.Value));
        var message = succeeded
            ? exitCode is 3010 or 1641 ? new LocalizedMessage("Uninstaller.RebootRequired") : null
            : gone ? null : new LocalizedMessage("Uninstaller.StillInstalled", exitCode ?? -1);
        return new UninstallResult(app, succeeded || gone, exitCode, gone, message);
    }

    public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.PlatformData.TryGetValue("RegistryKey", out var key) ? [new ArtifactReference(ArtifactKind.RegistryKey, key)] : [];
    }

    // ---------- enumeration ----------

    private IEnumerable<InstalledApp> ReadRegistry(RegistryHive hive, string keyPath, AppArchitecture architecture)
    {
        RegistryKey? root = null;
        try
        {
            root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView).OpenSubKey(keyPath);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            LogRegistryUnreadable(keyPath, ex);
        }

        if (root is null)
            yield break;

        using (root)
        {
            foreach (var name in root.GetSubKeyNames())
            {
                var app = TryReadApp(root, name, hive, keyPath, architecture);
                if (app is not null)
                    yield return app;
            }
        }
    }

    private static InstalledApp? TryReadApp(RegistryKey root, string name, RegistryHive hive, string keyPath, AppArchitecture architecture)
    {
        try
        {
            using var key = root.OpenSubKey(name);
            if (key is null)
                return null;

            var displayName = Text(key, "DisplayName");
            if (displayName is null)
                return null;
            if (displayName.StartsWith('@'))
                displayName = IndirectString.Resolve(displayName) ?? displayName;
            if (Text(key, "ParentKeyName") is not null || UpdateReleaseTypes.Contains(Text(key, "ReleaseType") ?? string.Empty))
                return null;

            var uninstall = Text(key, "UninstallString");
            var quiet = Text(key, "QuietUninstallString");
            var isMsi = key.GetValue("WindowsInstaller") is int msi && msi == 1;
            var isSystem = key.GetValue("SystemComponent") is int system && system == 1;
            if (uninstall is null && quiet is null && !isMsi)
                isSystem = true; // cannot be uninstalled by anyone: treat as a component

            var registryKey = $@"{RegistryPath.ShortName(hive)}\{keyPath}\{name}";
            var data = new Dictionary<string, string>(StringComparer.Ordinal) { ["RegistryKey"] = registryKey };
            if (uninstall is not null)
                data["UninstallString"] = uninstall;
            if (quiet is not null)
                data["QuietUninstallString"] = quiet;
            if (isMsi && Guid.TryParse(name, out _))
                data["ProductCode"] = name;
            if (key.GetValue("NoRemove") is int noRemove && noRemove == 1)
                data["NoRemove"] = "1";

            return new InstalledApp(
                $"w32|{registryKey}",
                displayName,
                Text(key, "Publisher"),
                Text(key, "DisplayVersion"),
                ParseDate(Text(key, "InstallDate")),
                key.GetValue("EstimatedSize") is int kb && kb > 0 ? kb * 1024L : null,
                NormalizeFolder(Text(key, "InstallLocation")),
                IconPath(Text(key, "DisplayIcon")),
                isMsi ? AppPackageKind.Msi : AppPackageKind.Win32,
                architecture,
                isSystem,
                data);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private IEnumerable<InstalledApp> ReadPackages(CancellationToken cancellationToken)
    {
        IEnumerable<global::Windows.ApplicationModel.Package> packages;
        try
        {
            packages = new PackageManager().FindPackagesForUser(string.Empty).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            LogPackagesUnavailable(ex);
            yield break;
        }

        foreach (var package in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var app = TryReadPackage(package);
            if (app is not null)
                yield return app;
        }
    }

    private static InstalledApp? TryReadPackage(global::Windows.ApplicationModel.Package package)
    {
        try
        {
            if (package.IsFramework || package.IsResourcePackage)
                return null;
            var id = package.Id;
            var version = $"{id.Version.Major}.{id.Version.Minor}.{id.Version.Build}.{id.Version.Revision}";
            var displayName = SafeGet(() => package.DisplayName);
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = id.Name;

            return new InstalledApp(
                $"msix|{id.FullName}",
                displayName,
                SafeGet(() => package.PublisherDisplayName),
                version,
                DateOnly.FromDateTime(package.InstalledDate.LocalDateTime),
                null,
                SafeGet(() => package.InstalledPath),
                null,
                AppPackageKind.Msix,
                id.Architecture switch
                {
                    global::Windows.System.ProcessorArchitecture.X64 => AppArchitecture.X64,
                    global::Windows.System.ProcessorArchitecture.X86 => AppArchitecture.X86,
                    global::Windows.System.ProcessorArchitecture.Arm64 => AppArchitecture.Arm64,
                    global::Windows.System.ProcessorArchitecture.Neutral => AppArchitecture.Neutral,
                    _ => AppArchitecture.Unknown,
                },
                package.SignatureKind == global::Windows.ApplicationModel.PackageSignatureKind.System,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PackageFullName"] = id.FullName,
                    ["PackageFamilyName"] = id.FamilyName,
                });
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            return null;
        }
    }

    // ---------- uninstall ----------

    /// <summary>Quiet command when requested and available; MSI products always go through msiexec /x.</summary>
    internal static (string Exe, string Arguments)? BuildCommand(InstalledApp app, bool silent)
    {
        if (app.PlatformData.TryGetValue("ProductCode", out var code))
        {
            var args = silent ? $"/x {code} /qn /norestart" : $"/x {code}";
            return (SystemTool.PathOf("msiexec.exe"), args);
        }

        var raw = silent && app.PlatformData.TryGetValue("QuietUninstallString", out var quiet)
            ? quiet
            : app.PlatformData.GetValueOrDefault("UninstallString");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // "MsiExec.exe /I{GUID}" (repair/modify) → uninstall.
        var msi = MsiInstallRegex().Match(raw);
        if (msi.Success)
            return (SystemTool.PathOf("msiexec.exe"), silent ? $"/x {msi.Groups[1].Value} /qn /norestart" : $"/x {msi.Groups[1].Value}");

        var (exe, arguments) = CommandLines.Split(raw);
        return exe is null ? null : (exe, arguments);
    }

    /// <summary>
    /// Per-user registrations (HKCU) can be written by any process of the user, and an uninstaller stored where a
    /// standard user can write can be swapped; both run with the user's normal rights. Per-user installs never need
    /// admin rights to uninstall.
    /// </summary>
    internal static bool MustRunUnelevated(InstalledApp app, string exe)
    {
        var key = app.PlatformData.GetValueOrDefault("RegistryKey") ?? string.Empty;
        if (key.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.Equals(exe, SystemTool.PathOf("msiexec.exe"), StringComparison.OrdinalIgnoreCase) && UnelevatedProcess.IsWritableByStandardUser(exe);
    }

    private static async Task<int?> RunAsync(string exe, string arguments, bool unelevated, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDirectory = Path.GetDirectoryName(exe) ?? string.Empty;
        using var process = unelevated
            ? UnelevatedProcess.Start(exe, arguments, workingDirectory)
            : Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, WorkingDirectory = workingDirectory })
              ?? throw new InvalidOperationException("Uninstaller did not start.");
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // still running (waiting for the user); judged by the registration below
        }
    }

    private static async Task<bool> WaitForRemovalAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        var key = app.PlatformData.GetValueOrDefault("RegistryKey");
        if (key is null)
            return false;
        var deadline = DateTime.UtcNow + RegistrationGrace;
        while (true)
        {
            using (var open = RegistryPath.Open(key))
            {
                if (open is null)
                    return true;
            }

            if (DateTime.UtcNow > deadline)
                return false;
            await Task.Delay(RegistrationPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<UninstallResult> RemovePackageAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        var fullName = app.PlatformData["PackageFullName"];
        try
        {
            var result = await new PackageManager().RemovePackageAsync(fullName).AsTask(cancellationToken).ConfigureAwait(false);
            var ok = result.ExtendedErrorCode is null || result.ExtendedErrorCode.HResult == 0;
            return new UninstallResult(app, ok, result.ExtendedErrorCode?.HResult, ok, ok ? null : new LocalizedMessage("Common.ErrorDetail", result.ErrorText));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            LogUninstallerFailed(app.DisplayName, ex);
            return new UninstallResult(app, false, ex.HResult, false, new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
    }

    // ---------- helpers ----------

    private static string? Text(RegistryKey key, string name)
    {
        var value = key.GetValue(name)?.ToString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static DateOnly? ParseDate(string? text) =>
        text is not null && DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? NormalizeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var trimmed = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return Path.IsPathFullyQualified(trimmed) ? Path.TrimEndingDirectorySeparator(trimmed) : null;
    }

    private static string? IconPath(string? displayIcon)
    {
        if (displayIcon is null)
            return null;
        var path = displayIcon.Trim('"');
        var comma = path.LastIndexOf(',');
        if (comma > 2)
            path = path[..comma];
        return Environment.ExpandEnvironmentVariables(path.Trim('"'));
    }

    private static string? SafeGet(Func<string?> getter)
    {
        try
        {
            return getter();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"msiexec(?:\.exe)?\s+/[IX]\s*(\{[0-9A-Fa-f\-]{36}\})", RegexOptions.IgnoreCase)]
    private static partial Regex MsiInstallRegex();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not running the uninstaller of {App} with admin rights: {Exe} is in a location a standard user can modify.")]
    private partial void LogUnsafeElevation(string app, string exe);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Uninstall registry key '{Key}' is unreadable.")]
    private partial void LogRegistryUnreadable(string key, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Store/MSIX packages could not be enumerated.")]
    private partial void LogPackagesUnavailable(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Uninstalling {App} failed.")]
    private partial void LogUninstallerFailed(string app, Exception exception);
}
