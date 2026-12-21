// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Uninstall;

/// <summary>Windows Installer registration roots and the Store package data folder. Injectable for tests.</summary>
public sealed record ForceUninstallLocations(
    IReadOnlyList<string> MsiProductKeys,
    IReadOnlyList<string> MsiFeatureKeys,
    IReadOnlyList<string> MsiUpgradeCodeKeys,
    IReadOnlyList<string> MsiUserDataKeys,
    string? PackagesFolder)
{
    public static ForceUninstallLocations FromEnvironment() => new(
        [@"HKLM\SOFTWARE\Classes\Installer\Products", @"HKCU\Software\Microsoft\Installer\Products"],
        [@"HKLM\SOFTWARE\Classes\Installer\Features", @"HKCU\Software\Microsoft\Installer\Features"],
        [@"HKLM\SOFTWARE\Classes\Installer\UpgradeCodes", @"HKCU\Software\Microsoft\Installer\UpgradeCodes"],
        [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData"],
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages"));
}

/// <summary>
/// Deep analysis for removing a program whose own uninstaller is missing or fails: everything the leftover scanner
/// finds (registration, registry keys, files, services, tasks, firewall rules, COM classes, Run entries…), the Windows
/// Installer product registration of MSI programs, the data folder of Store apps, and the processes still running
/// from the program's folder. Nothing is removed here — the review screen decides, the safety engine removes.
/// </summary>
public sealed partial class WindowsForceUninstaller(
    IPlatformUninstaller uninstaller,
    IPlatformLeftoverScanner leftovers,
    IPlatformProtectionPolicy protection,
    ForceUninstallLocations locations,
    ILogger<WindowsForceUninstaller> logger) : IPlatformForceUninstaller
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(10);

    public async Task<ForceUninstallAnalysis> AnalyzeAsync(
        InstalledApp app,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(exclusions);

        var found = new Dictionary<string, Leftover>(StringComparer.OrdinalIgnoreCase);
        void Add(Leftover item)
        {
            if (!found.TryGetValue(item.Artifact.ToString(), out var existing) || existing.Confidence < item.Confidence)
                found[item.Artifact.ToString()] = item;
        }

        foreach (var item in await leftovers.ScanAsync(app, exclusions, progress, cancellationToken).ConfigureAwait(false))
            Add(item);

        await Task.Run(() =>
        {
            // The "Apps & features" registration itself — the one thing a forced removal must always offer.
            foreach (var registration in uninstaller.GetRegistrationArtifacts(app))
            {
                if (KeyExists(registration.Location) && !exclusions.IsRegistryKeyExcluded(registration.Location))
                    Add(new Leftover(registration, 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.Registration")));
            }

            foreach (var item in InstallerRegistration(app, exclusions))
                Add(item);
            if (StorePackageData(app, exclusions) is { } data)
                Add(data);
        }, cancellationToken).ConfigureAwait(false);

        var processes = await Task.Run(() => RunningFrom(app), cancellationToken).ConfigureAwait(false);
        var items = found.Values
            .OrderBy(i => i.Artifact.Kind is ArtifactKind.RegistryKey or ArtifactKind.RegistryValue ? 0 : 1)
            .ThenByDescending(i => i.Confidence)
            .ThenBy(i => i.Artifact.Location, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new ForceUninstallAnalysis(app, processes, items);
    }

    public Task<IReadOnlyList<ItemResult>> EndProcessesAsync(IReadOnlyList<RunningProcessInfo> processes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processes);
        return Task.Run<IReadOnlyList<ItemResult>>(() => processes.Select(End).ToArray(), cancellationToken);
    }

    /// <summary>Windows Installer's own records of an MSI product (product, features, per-user data, upgrade code).</summary>
    internal IEnumerable<Leftover> InstallerRegistration(InstalledApp app, IExclusionPolicy exclusions)
    {
        if (!app.PlatformData.TryGetValue("ProductCode", out var code) || MsiGuid.Pack(code) is not { } packed)
            yield break;
        var reason = new LocalizedMessage("Leftover.Reason.InstallerRegistration");

        foreach (var root in locations.MsiProductKeys.Concat(locations.MsiFeatureKeys))
        {
            if (KeyExists($@"{root}\{packed}") && !exclusions.IsRegistryKeyExcluded($@"{root}\{packed}"))
                yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryKey, $@"{root}\{packed}"), 0, LeftoverConfidence.High, reason);
        }

        foreach (var root in locations.MsiUserDataKeys)
        {
            foreach (var user in SubKeyNames(root))
            {
                var product = $@"{root}\{user}\Products\{packed}";
                if (KeyExists(product) && !exclusions.IsRegistryKeyExcluded(product))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryKey, product), 0, LeftoverConfidence.High, reason);
            }
        }

        // Upgrade codes list their products as values; the whole key goes only when this product is the last one.
        foreach (var root in locations.MsiUpgradeCodeKeys)
        {
            foreach (var upgrade in SubKeyNames(root))
            {
                var path = $@"{root}\{upgrade}";
                var names = ValueNames(path);
                if (!names.Contains(packed, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (names.Length == 1 && !exclusions.IsRegistryKeyExcluded(path))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryKey, path), 0, LeftoverConfidence.High, reason);
                else if (!exclusions.IsRegistryValueExcluded(path, packed))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryValue, path, packed), 0, LeftoverConfidence.High, reason);
            }
        }
    }

    /// <summary>The per-user data folder of a Store app (%LOCALAPPDATA%\Packages\&lt;family name&gt;).</summary>
    private Leftover? StorePackageData(InstalledApp app, IExclusionPolicy exclusions)
    {
        if (locations.PackagesFolder is not { } root || !app.PlatformData.TryGetValue("PackageFamilyName", out var family)
            || family.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        var folder = Path.Combine(root, family);
        if (!Directory.Exists(folder) || exclusions.IsPathExcluded(folder) || exclusions.ContainsExcludedPaths(folder))
            return null;
        return new Leftover(new ArtifactReference(ArtifactKind.Directory, folder), FileSystemUtilities.GetDirectorySize(folder), LeftoverConfidence.High,
            new LocalizedMessage("Leftover.Reason.AppData"));
    }

    /// <summary>Processes whose program file lies in the program's install folder.</summary>
    private List<RunningProcessInfo> RunningFrom(InstalledApp app)
    {
        var folder = WindowsLeftoverScanner.MatchProfile.For(app, []).InstallFolder;
        if (folder is null)
            return [];
        var result = new List<RunningProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || protection.IsCriticalProcess(process.ProcessName))
                        continue;
                    var path = process.MainModule?.FileName;
                    if (path is not null && path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
                        result.Add(new RunningProcessInfo(process.Id, process.ProcessName, path));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Exited, or a protected process we could not read: not ours to end.
                }
            }
        }

        return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private ItemResult End(RunningProcessInfo info)
    {
        try
        {
            using var process = Process.GetProcessById(info.ProcessId);
            // The id may have been reused since the analysis: only end the same program.
            if (!string.Equals(process.MainModule?.FileName, info.Path, StringComparison.OrdinalIgnoreCase) || protection.IsCriticalProcess(process.ProcessName))
                return new ItemResult(info.Name, ItemOutcome.Skipped);
            process.Kill();
            return process.WaitForExit(ExitTimeout)
                ? new ItemResult(info.Name, ItemOutcome.Succeeded)
                : new ItemResult(info.Name, ItemOutcome.Failed);
        }
        catch (ArgumentException)
        {
            return new ItemResult(info.Name, ItemOutcome.NotFound); // already exited
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            LogEndFailed(info.Name, ex);
            return new ItemResult(info.Name, ItemOutcome.AccessDenied);
        }
    }

    private static bool KeyExists(string path)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static string[] SubKeyNames(string path)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    private static string[] ValueNames(string path)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key?.GetValueNames() ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Process {Name} could not be ended.")]
    private partial void LogEndFailed(string name, Exception exception);
}
