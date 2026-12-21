// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// Non-negotiable safety net, independent of user settings:
/// <list type="bullet">
/// <item><b>Sealed trees</b> — nothing inside may be touched (System32, WinSxS, the MSI cache in Windows\Installer, …).</item>
/// <item><b>Anchor folders</b> — the folder itself may never be deleted, but cleaning its contents is fine
/// (drive roots, Windows, Program Files, user profiles and their known folders, Temp folders).</item>
/// <item><b>Critical processes</b> — never terminated, suspended or trimmed.</item>
/// <item><b>Registry</b> — sealed system trees and structural keys, see <see cref="RegistryProtection"/>.</item>
/// </list>
/// </summary>
public sealed class WindowsProtectionPolicy : IPlatformProtectionPolicy
{
    private static readonly string[] SealedWindowsSubfolders =
    [
        "System32", "SysWOW64", "SysArm32", "WinSxS", "servicing", "Boot", "Fonts", "assembly", "Microsoft.NET",
        "SystemApps", "SystemResources", "Installer", "INF", "PolicyDefinitions", "ImmersiveControlPanel",
        "ShellExperiences", "Branding", "apppatch", "Containers", "WaaS",
    ];

    private static readonly string[] SealedDriveFolders = ["System Volume Information", "$Recycle.Bin", "Recovery", "$WinREAgent", "EFI", "Boot"];

    private static readonly string[] ProtectedRootFiles = ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "BOOTNXT"];

    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "MemCompression", "Secure System", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "lsaiso", "svchost", "dwm", "fontdrvhost", "explorer", "sihost", "ctfmon", "audiodg",
        "spoolsv", "MsMpEng", "NisSrv", "SecurityHealthService", "SgrmBroker", "WUDFHost", "conhost", "dllhost",
        "taskhostw", "RuntimeBroker", "StartMenuExperienceHost", "ShellExperienceHost", "SearchHost", "TextInputHost",
        "LogonUI", "userinit", "wlanext", "Memory Compression",
    };

    private readonly string[] _sealedTrees;
    private readonly HashSet<string> _anchors;
    private readonly HashSet<string> _protectedFiles;

    public WindowsProtectionPolicy(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var roots = DriveInfo.GetDrives().Select(d => d.RootDirectory.FullName).ToArray();

        _sealedTrees =
        [
            .. SealedWindowsSubfolders.Select(f => Path.Combine(windows, f)),
            .. roots.SelectMany(r => SealedDriveFolders.Select(f => Path.Combine(r, f))),
            Normalize(AppContext.BaseDirectory),
            paths.DataDirectory,
            paths.QuarantineDirectory,
            paths.ProtectedDataDirectory,
        ];
        _sealedTrees = _sealedTrees.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
        var anchors = new List<string>(roots)
        {
            windows,
            Path.Combine(windows, "Temp"),
            Path.Combine(windows, "Prefetch"),
            Path.Combine(windows, "SoftwareDistribution"),
            Path.Combine(windows, "SoftwareDistribution", "Download"),
            Path.Combine(windows, "Minidump"),
            Path.Combine(windows, "Logs"),
            usersRoot,
            Path.GetTempPath(),
        };
        anchors.AddRange(KnownFolders().Select(Environment.GetFolderPath).Where(p => p.Length > 0));
        anchors.AddRange(EnumerateProfiles(usersRoot));
        _anchors = anchors.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);

        _protectedFiles = roots.SelectMany(r => ProtectedRootFiles.Select(f => Normalize(Path.Combine(r, f))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool IsProtectedPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return true;
        var path = Normalize(fullPath);
        if (_anchors.Contains(path) || _protectedFiles.Contains(path))
            return true;

        foreach (var tree in _sealedTrees)
        {
            if (IsSameOrInside(path, tree))
                return true;
        }

        return false;
    }

    public bool ContainsProtectedPath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return true;
        var path = Normalize(directory);
        return _sealedTrees.Concat(_anchors).Concat(_protectedFiles).Any(p => p.Length > path.Length && IsSameOrInside(p, path));
    }

    public bool IsCriticalProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return true;
        var name = Path.GetFileName(processName);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return CriticalProcesses.Contains(name)
            || string.Equals(name, Environment.ProcessPath is { } self ? Path.GetFileNameWithoutExtension(self) : null, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsProtectedRegistryKey(string keyPath) => RegistryProtection.IsProtectedKey(keyPath);

    public bool IsProtectedRegistryValue(string keyPath, string? valueName) => RegistryProtection.IsProtectedValue(keyPath, valueName);

    private static bool IsSameOrInside(string path, string parent)
    {
        if (!path.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
            return false;
        return path.Length == parent.Length || parent.EndsWith('\\') || path[parent.Length] == '\\';
    }

    private static string Normalize(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return full.Length > 3 ? Path.TrimEndingDirectorySeparator(full) : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static string[] EnumerateProfiles(string usersRoot)
    {
        try
        {
            return Directory.EnumerateDirectories(usersRoot).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Environment.SpecialFolder[] KnownFolders() =>
    [
        Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
        Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
        Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonProgramFiles,
        Environment.SpecialFolder.CommonProgramFilesX86, Environment.SpecialFolder.StartMenu,
        Environment.SpecialFolder.CommonStartMenu, Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms,
        Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup, Environment.SpecialFolder.CommonDesktopDirectory,
        Environment.SpecialFolder.CommonDocuments, Environment.SpecialFolder.Favorites, Environment.SpecialFolder.Fonts,
        Environment.SpecialFolder.Templates, Environment.SpecialFolder.CommonTemplates,
    ];
}
