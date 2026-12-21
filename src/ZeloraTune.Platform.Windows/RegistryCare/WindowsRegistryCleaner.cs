// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Platform.Windows.RegistryCare;

/// <summary>Where the registry cleaner looks. Injectable so tests use a throwaway HKCU key.</summary>
public sealed record RegistryCleanerLocations(
    IReadOnlyList<string> SharedDllKeys,
    IReadOnlyList<string> UninstallKeys,
    IReadOnlyList<string> AppPathsKeys,
    IReadOnlyList<string> RunKeys,
    IReadOnlyList<string> MuiCacheKeys,
    IReadOnlyList<string> InstallerFolderKeys,
    IReadOnlyList<string> InstallerProductKeys,
    IReadOnlyList<string> ClassesRoots,
    IReadOnlyList<string> ClsidKeys,
    string? FirewallRulesKey,
    string? ServicesKey)
{
    private const string Hklm = @"HKLM\SOFTWARE";
    private const string Wow = @"HKLM\SOFTWARE\WOW6432Node";
    private const string Hkcu = @"HKCU\Software";
    private const string CurrentVersion = @"Microsoft\Windows\CurrentVersion";

    public static RegistryCleanerLocations FromEnvironment() => new(
        [$@"{Hklm}\{CurrentVersion}\SharedDLLs", $@"{Wow}\{CurrentVersion}\SharedDLLs"],
        [$@"{Hklm}\{CurrentVersion}\Uninstall", $@"{Wow}\{CurrentVersion}\Uninstall", $@"{Hkcu}\{CurrentVersion}\Uninstall"],
        [$@"{Hklm}\{CurrentVersion}\App Paths", $@"{Wow}\{CurrentVersion}\App Paths", $@"{Hkcu}\{CurrentVersion}\App Paths"],
        [
            $@"{Hkcu}\{CurrentVersion}\Run", $@"{Hkcu}\{CurrentVersion}\RunOnce",
            $@"{Hklm}\{CurrentVersion}\Run", $@"{Hklm}\{CurrentVersion}\RunOnce",
            $@"{Wow}\{CurrentVersion}\Run", $@"{Wow}\{CurrentVersion}\RunOnce",
        ],
        [$@"{Hkcu}\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"],
        [$@"{Hklm}\{CurrentVersion}\Installer\Folders"],
        [$@"{Hklm}\Classes\Installer\Products", $@"{Hkcu}\Microsoft\Installer\Products"],
        [$@"{Hkcu}\Classes", $@"{Hklm}\Classes"],
        [$@"{Hklm}\Classes\CLSID", $@"{Wow}\Classes\CLSID", $@"{Hkcu}\Classes\CLSID"],
        RegistryArtifactHandler.FirewallRulesKey,
        @"HKLM\SYSTEM\CurrentControlSet\Services");
}

/// <summary>
/// Finds registry entries that point at files, folders or programs that no longer exist. Every check goes through
/// <see cref="PathProbe"/>, so only references that are certainly broken on a local fixed drive are reported, never
/// ones that merely cannot be checked; system components inside the Windows folder are never judged; protected and
/// user-excluded keys are never offered.
/// </summary>
public sealed partial class WindowsRegistryCleaner(RegistryCleanerLocations locations) : IPlatformRegistryCleaner
{
    /// <summary>Classes keys that are infrastructure, not one program's file type.</summary>
    private static readonly HashSet<string> ClassesInfrastructure = new(StringComparer.OrdinalIgnoreCase)
    {
        "CLSID", "Interface", "TypeLib", "AppID", "Installer", "Local Settings", "MIME", "SystemFileAssociations", "Wow6432Node",
        "PackagedCom", "Extensions", "ActivatableClasses", "DirectShow", "Media Type", "MediaFoundation", "Component Categories",
        "Protocols", "CID", "FileType", "Record", "Unknown", "*", "Directory", "Folder", "Drive", "AllFilesystemObjects",
    };

    public IReadOnlyList<RegistryCategoryInfo> Categories { get; } =
    [
        new(RegistryIssueCategory.SharedDlls, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.ObsoleteSoftware, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.AppPaths, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.StartupEntries, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.MuiCache, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.InstallerFolders, RegistryRisk.Moderate, true),
        new(RegistryIssueCategory.FirewallRules, RegistryRisk.Safe, true),
        new(RegistryIssueCategory.FileAssociations, RegistryRisk.Moderate, false),
        new(RegistryIssueCategory.ComClasses, RegistryRisk.High, false),
        new(RegistryIssueCategory.Services, RegistryRisk.High, false),
    ];

    public Task<IReadOnlyList<RegistryIssue>> ScanAsync(
        IReadOnlySet<RegistryIssueCategory> categories,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categories);
        ArgumentNullException.ThrowIfNull(exclusions);
        return Task.Run<IReadOnlyList<RegistryIssue>>(() =>
        {
            var selected = Categories.Select(c => c.Category).Where(categories.Contains).ToList();
            var issues = new List<RegistryIssue>();
            var context = new ScanContext(exclusions, issues, cancellationToken);
            for (var i = 0; i < selected.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new OperationProgress("Registry.Stage.Scanning", i, selected.Count, CurrentItem: selected[i].ToString()));
                Scan(selected[i], context);
            }

            progress?.Report(new OperationProgress("Registry.Stage.Scanning", selected.Count, selected.Count));
            return issues;
        }, cancellationToken);
    }

    private void Scan(RegistryIssueCategory category, ScanContext context)
    {
        switch (category)
        {
            case RegistryIssueCategory.SharedDlls:
                ScanValueNamesAsPaths(locations.SharedDllKeys, category, "Registry.Problem.MissingFile", context);
                break;
            case RegistryIssueCategory.InstallerFolders:
                ScanValueNamesAsPaths(locations.InstallerFolderKeys, category, "Registry.Problem.MissingFolder", context);
                break;
            case RegistryIssueCategory.ObsoleteSoftware:
                ScanObsoleteSoftware(context);
                break;
            case RegistryIssueCategory.AppPaths:
                ScanAppPaths(context);
                break;
            case RegistryIssueCategory.StartupEntries:
                ScanRunKeys(context);
                break;
            case RegistryIssueCategory.MuiCache:
                ScanMuiCache(context);
                break;
            case RegistryIssueCategory.FirewallRules:
                ScanFirewallRules(context);
                break;
            case RegistryIssueCategory.FileAssociations:
                ScanFileAssociations(context);
                break;
            case RegistryIssueCategory.ComClasses:
                ScanComClasses(context);
                break;
            case RegistryIssueCategory.Services:
                ScanServices(context);
                break;
        }
    }

    // ---------- categories ----------

    /// <summary>SharedDLLs and Installer\Folders: the value names themselves are the paths.</summary>
    private static void ScanValueNamesAsPaths(IReadOnlyList<string> keys, RegistryIssueCategory category, string problem, ScanContext context)
    {
        foreach (var keyPath in keys)
        {
            var wow = IsWow(keyPath);
            foreach (var name in ValueNames(keyPath))
            {
                context.Token.ThrowIfCancellationRequested();
                if (name.Length > 0 && PathProbe.Check(name, wow) == PathState.Missing)
                    context.AddValue(category, keyPath, name, new LocalizedMessage(problem, name));
            }
        }
    }

    private void ScanObsoleteSoftware(ScanContext context)
    {
        foreach (var root in locations.UninstallKeys)
        {
            var wow = IsWow(root);
            foreach (var name in SubKeyNames(root))
            {
                context.Token.ThrowIfCancellationRequested();
                var path = $@"{root}\{name}";
                using var key = RegistryPath.Open(path);
                if (key is null || Text(key, "DisplayName") is not { } displayName)
                    continue;
                var location = Text(key, "InstallLocation");

                if (key.GetValue("WindowsInstaller") is int msi && msi == 1)
                {
                    // An MSI entry is orphaned when Windows Installer no longer knows the product and its folder is gone.
                    if (MsiGuid.Pack(name) is { } packed && !locations.InstallerProductKeys.Any(p => KeyExists($@"{p}\{packed}"))
                        && location is not null && PathProbe.Check(location, wow) == PathState.Missing)
                        context.AddKey(RegistryIssueCategory.ObsoleteSoftware, path, new LocalizedMessage("Registry.Problem.ObsoleteSoftware", displayName));
                    continue;
                }

                var uninstall = Text(key, "UninstallString") ?? Text(key, "QuietUninstallString");
                if (uninstall is null)
                    continue;
                var (_, state) = PathProbe.CheckCommand(uninstall, wow);
                if (state == PathState.Missing && (location is null || PathProbe.Check(location, wow) == PathState.Missing))
                    context.AddKey(RegistryIssueCategory.ObsoleteSoftware, path, new LocalizedMessage("Registry.Problem.ObsoleteSoftware", displayName));
            }
        }
    }

    private void ScanAppPaths(ScanContext context)
    {
        foreach (var root in locations.AppPathsKeys)
        {
            var wow = IsWow(root);
            foreach (var name in SubKeyNames(root))
            {
                context.Token.ThrowIfCancellationRequested();
                var path = $@"{root}\{name}";
                var target = ReadString(path, string.Empty);
                if (target is not null && PathProbe.Check(target, wow) == PathState.Missing)
                    context.AddKey(RegistryIssueCategory.AppPaths, path, new LocalizedMessage("Registry.Problem.MissingFile", Clean(target)));
            }
        }
    }

    private void ScanRunKeys(ScanContext context)
    {
        foreach (var keyPath in locations.RunKeys)
        {
            var wow = IsWow(keyPath);
            foreach (var name in ValueNames(keyPath))
            {
                var command = ReadString(keyPath, name);
                var (exe, state) = PathProbe.CheckCommand(command, wow);
                if (state == PathState.Missing)
                    context.AddValue(RegistryIssueCategory.StartupEntries, keyPath, name, new LocalizedMessage("Registry.Problem.MissingProgram", exe!));
            }
        }
    }

    /// <summary>"C:\…\app.exe.FriendlyAppName" / ".ApplicationCompany" values cached by Explorer.</summary>
    private void ScanMuiCache(ScanContext context)
    {
        foreach (var keyPath in locations.MuiCacheKeys)
        {
            foreach (var name in ValueNames(keyPath))
            {
                var path = name;
                foreach (var suffix in new[] { ".FriendlyAppName", ".ApplicationCompany" })
                {
                    if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        path = path[..^suffix.Length];
                }

                if (Path.IsPathFullyQualified(path) && PathProbe.Check(path, wow64: false) == PathState.Missing)
                    context.AddValue(RegistryIssueCategory.MuiCache, keyPath, name, new LocalizedMessage("Registry.Problem.MissingFile", path));
            }
        }
    }

    private void ScanFirewallRules(ScanContext context)
    {
        if (locations.FirewallRulesKey is not { } keyPath)
            return;
        foreach (var name in ValueNames(keyPath))
        {
            var rule = ReadString(keyPath, name) ?? string.Empty;
            var app = AppFieldRegex().Match(rule);
            if (!app.Success)
                continue;
            var program = PathProbe.Expand(app.Groups[1].Value, wow64: false);
            if (PathProbe.IsInWindowsFolder(program) || PathProbe.Check(program, wow64: false) != PathState.Missing)
                continue;
            var title = NameFieldRegex().Match(rule) is { Success: true } named && !named.Groups[1].Value.StartsWith('@')
                ? named.Groups[1].Value
                : Path.GetFileName(program);
            context.AddFirewallRule(keyPath, name, new LocalizedMessage("Registry.Problem.FirewallRule", title, program));
        }
    }

    /// <summary>File types and "Open with" applications whose every command starts a missing program.</summary>
    private void ScanFileAssociations(ScanContext context)
    {
        foreach (var root in locations.ClassesRoots)
        {
            foreach (var name in SubKeyNames(root))
            {
                context.Token.ThrowIfCancellationRequested();
                if (name.StartsWith('.') || ClassesInfrastructure.Contains(name) || name.StartsWith("AppX", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (name.Equals("Applications", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var application in SubKeyNames($@"{root}\{name}"))
                        CheckShellCommands($@"{root}\{name}\{application}", context);
                }
                else
                {
                    CheckShellCommands($@"{root}\{name}", context);
                }
            }
        }
    }

    private static void CheckShellCommands(string classKey, ScanContext context)
    {
        string? missing = null;
        foreach (var verb in SubKeyNames($@"{classKey}\shell"))
        {
            using var command = RegistryPath.Open($@"{classKey}\shell\{verb}\command");
            if (command is null)
                continue;
            if (command.GetValue("DelegateExecute") is not null)
                return; // started through COM, not a program path
            var (exe, state) = PathProbe.CheckCommand(command.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, wow64: false);
            if (exe is null)
                continue;
            if (state != PathState.Missing || PathProbe.IsInWindowsFolder(exe))
                return; // at least one verb still works (or cannot be judged): keep the type
            missing ??= exe;
        }

        if (missing is not null)
            context.AddKey(RegistryIssueCategory.FileAssociations, classKey, new LocalizedMessage("Registry.Problem.MissingProgram", missing));
    }

    private void ScanComClasses(ScanContext context)
    {
        foreach (var root in locations.ClsidKeys)
        {
            var wow = IsWow(root);
            foreach (var clsid in SubKeyNames(root))
            {
                context.Token.ThrowIfCancellationRequested();
                string? missing = null;
                var keep = false;
                foreach (var server in new[] { "InprocServer32", "LocalServer32", "InprocHandler32" })
                {
                    var raw = ReadString($@"{root}\{clsid}\{server}", string.Empty);
                    if (raw is null)
                        continue;
                    var (path, state) = server == "LocalServer32" ? PathProbe.CheckCommand(raw, wow) : (PathProbe.Expand(raw, wow).Trim('"'), PathProbe.Check(raw, wow));
                    if (state != PathState.Missing || PathProbe.IsInWindowsFolder(path!))
                    {
                        keep = true;
                        break;
                    }

                    missing ??= path;
                }

                if (!keep && missing is not null)
                    context.AddKey(RegistryIssueCategory.ComClasses, $@"{root}\{clsid}", new LocalizedMessage("Registry.Problem.MissingFile", missing));
            }
        }
    }

    /// <summary>Own- or shared-process services (never drivers, never per-user templates) whose program is gone.</summary>
    private void ScanServices(ScanContext context)
    {
        if (locations.ServicesKey is not { } root)
            return;
        foreach (var name in SubKeyNames(root))
        {
            context.Token.ThrowIfCancellationRequested();
            using var key = RegistryPath.Open($@"{root}\{name}");
            if (key?.GetValue("Type") is not int type || (type & 0x0F) != 0 || (type & 0x30) == 0 || (type & 0x40) != 0)
                continue;
            var (exe, state) = PathProbe.CheckCommand(key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, wow64: false);
            if (exe is not null && state == PathState.Missing && !PathProbe.IsInWindowsFolder(exe))
                context.Issues.Add(new RegistryIssue(RegistryIssueCategory.Services, new ArtifactReference(ArtifactKind.Service, name), new LocalizedMessage("Registry.Problem.MissingProgram", exe)));
        }
    }

    // ---------- helpers ----------

    private sealed record ScanContext(IExclusionPolicy Exclusions, List<RegistryIssue> Issues, CancellationToken Token)
    {
        public void AddKey(RegistryIssueCategory category, string keyPath, LocalizedMessage problem)
        {
            if (!Exclusions.IsRegistryKeyExcluded(keyPath))
                Issues.Add(new RegistryIssue(category, new ArtifactReference(ArtifactKind.RegistryKey, keyPath), problem));
        }

        public void AddValue(RegistryIssueCategory category, string keyPath, string valueName, LocalizedMessage problem)
        {
            if (!Exclusions.IsRegistryValueExcluded(keyPath, valueName))
                Issues.Add(new RegistryIssue(category, new ArtifactReference(ArtifactKind.RegistryValue, keyPath, valueName), problem));
        }

        public void AddFirewallRule(string keyPath, string valueName, LocalizedMessage problem)
        {
            if (!Exclusions.IsRegistryValueExcluded(keyPath, valueName))
                Issues.Add(new RegistryIssue(RegistryIssueCategory.FirewallRules, new ArtifactReference(ArtifactKind.FirewallRule, keyPath, valueName), problem));
        }
    }

    private static bool IsWow(string keyPath) => keyPath.Contains(@"\WOW6432Node", StringComparison.OrdinalIgnoreCase);

    private static string Clean(string path) => path.Trim().Trim('"');

    private static string? Text(RegistryKey key, string name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;

    private static bool KeyExists(string path)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true; // cannot tell: assume it exists (never report on a guess)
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

    private static string? ReadString(string path, string name)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\|App=([^|]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AppFieldRegex();

    [GeneratedRegex(@"\|Name=([^|]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NameFieldRegex();
}
