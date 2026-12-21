// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;
using ZeloraTune.Platform.Linux.Startup;

namespace ZeloraTune.Platform.Linux.Setup;

/// <summary>
/// How a Linux copy runs. The distribution packages (.deb, .rpm, PKGBUILD) install machine-wide into
/// <c>/usr/lib/zeloratune</c> and are updated and removed by the package manager. The downloadable build
/// (tar.gz) installs itself per user — no root needed — into <c>~/.local/share/zeloratune/app</c> with a menu entry,
/// or runs portable with <c>ZeloraTune.Data</c> next to it.
/// </summary>
public sealed partial class LinuxInstallation(IAppPaths paths, PrivilegedHelper helper, ILogger<LinuxInstallation> logger) : IPlatformInstallation
{
    public const string DisplayName = "Zelora Tune with AI";
    public const string ExecutableName = "ZeloraTune";
    public const string PortableDataFolderName = "ZeloraTune.Data";
    public const string UninstallArgument = "--uninstall";
    public const string QuietArgument = "--quiet";
    public const string PackagedDirectory = "/usr/lib/zeloratune";
    public const string PackageName = "zeloratune";
    internal const string VersionFile = "version";
    internal const string DesktopId = "zeloratune.desktop";
    internal const string IconName = "zeloratune.png";

    public static string UserInstallDirectory => Path.Combine(XdgDirectories.Current.Data, "zeloratune", "app");

    public static string CurrentExecutable { get; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExecutableName);

    public static string CurrentVersion { get; } =
        typeof(LinuxInstallation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Settings folder of a portable copy.</summary>
    public static string PortableDataDirectoryFor(string executablePath) =>
        Path.Combine(Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory, PortableDataFolderName);

    /// <summary>Installed (package or per-user), portable, or <c>null</c> on the first run of a download.</summary>
    public static InstallationMode? Detect(string executablePath)
    {
        var full = Path.GetFullPath(executablePath);
        if (IsInside(full, PackagedDirectory) || IsInside(full, UserInstallDirectory))
            return InstallationMode.Installed;
        return Directory.Exists(PortableDataDirectoryFor(executablePath)) ? InstallationMode.Portable : null;
    }

    /// <summary>Installed by the distribution's package manager.</summary>
    public static bool IsPackaged => IsInside(Path.GetFullPath(CurrentExecutable), PackagedDirectory);

    public InstallationMode Mode => Detect(ExecutablePath) ?? InstallationMode.Portable;

    public string ExecutablePath => CurrentExecutable;

    /// <summary>
    /// The executable and its folders are writable only by root or the user it runs as: on Linux the scheduled cleanup
    /// and autostart run with the user's own rights, so only other users must be unable to replace the file.
    /// </summary>
    public bool IsExecutableProtected => IsOwnedSafely(ExecutablePath);

    public string Version { get; } = CurrentVersion;

    public string DefaultInstallDirectory => UserInstallDirectory;

    public string? ValidateInstallDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return "Setup.InvalidPath";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (full == "/" || full == XdgDirectories.Current.Home)
            return "Setup.PathIsDriveRoot";
        string[] system = ["/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc", "/boot", "/proc", "/sys", "/dev", "/run", "/var", "/snap"];
        if (system.Any(s => full == s || full.StartsWith(s + "/", StringComparison.Ordinal)))
            return "Setup.PathIsSystemFolder";
        var mount = Mounts.Read().Where(m => full == m.MountPoint || full.StartsWith(m.MountPoint.TrimEnd('/') + "/", StringComparison.Ordinal)).MaxBy(m => m.MountPoint.Length);
        if (mount is not null && (mount.IsNetwork || !mount.IsDiskFileSystem || mount.FileSystem is "vfat" or "exfat" or "ntfs" or "ntfs3" or "fuseblk"))
            return "Setup.PathNotLocal"; // no exec permission bits / not a local Linux file system
        return null;
    }

    public InstalledCopy? FindInstalled()
    {
        foreach (var directory in new[] { PackagedDirectory, UserInstallDirectory })
        {
            var exe = Path.Combine(directory, ExecutableName);
            if (!File.Exists(exe))
                continue;
            var version = ReadVersion(directory) ?? (string.Equals(Path.GetFullPath(CurrentExecutable), exe, StringComparison.Ordinal) ? CurrentVersion : "0.0.0");
            return new InstalledCopy(exe, version);
        }

        return null;
    }

    /// <summary>Per-user install: copies the app, writes the menu entry and icon. Returns the installed executable.</summary>
    public Task<string> InstallAsync(InstallOptions options, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(options);
        if (ValidateInstallDirectory(options.Directory) is { } reason)
            throw new ArgumentException(reason, nameof(options));

        var target = Path.GetFullPath(options.Directory);
        Directory.CreateDirectory(target);
        var source = Path.GetDirectoryName(CurrentExecutable)!;
#pragma warning disable IL3000 // The empty Location of a bundled assembly is exactly what is being tested here.
        var singleFile = string.IsNullOrEmpty(typeof(LinuxInstallation).Assembly.Location);
#pragma warning restore IL3000
        var files = singleFile
            ? [CurrentExecutable, .. new[] { IconName, "LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.txt" }.Select(f => Path.Combine(source, f)).Where(File.Exists)]
            : Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains("/" + PortableDataFolderName + "/", StringComparison.Ordinal))
                .ToList();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // Next to the target, then renamed over it: a running old version keeps its open inode.
            var staging = destination + ".new";
            File.Copy(file, staging, overwrite: true);
            File.Move(staging, destination, overwrite: true);
        }

        var exe = Path.Combine(target, ExecutableName);
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.WriteAllText(Path.Combine(target, VersionFile), CurrentVersion);
        WriteMenuEntry(exe, target, options.DesktopShortcut);
        LogInstalled(target);
        return exe;
    }, cancellationToken);

    public async Task UninstallAsync(bool removeUserData, CancellationToken cancellationToken = default)
    {
        if (IsPackaged)
        {
            // Package files belong to the package manager.
            var result = await helper.RunAsync("pkg-remove", [PackageName], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                throw new InvalidOperationException(result.Output);
        }
        else
        {
            var directory = UserInstallDirectory;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            var parent = Path.GetDirectoryName(directory)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }

        var xdg = XdgDirectories.Current;
        foreach (var file in new[]
        {
            Path.Combine(xdg.Applications, DesktopId),
            Path.Combine(xdg.Data, "icons", "hicolor", "256x256", "apps", IconName),
            Path.Combine(xdg.Autostart, LinuxAutoLaunch.FileName),
            DesktopShortcutPath(),
        })
        {
            if (File.Exists(file))
                File.Delete(file);
        }

        try
        {
            await new SystemdTimerScheduler().UnregisterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or TimeoutException)
        {
            LogTimersNotRemoved(ex);
        }

        if (removeUserData)
        {
            foreach (var folder in new[] { paths.DataDirectory, Path.GetDirectoryName(paths.LogsDirectory)!, paths.ProtectedDataDirectory })
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
        }

        _ = await LinuxTool.TryReadAsync("update-desktop-database", [xdg.Applications], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
    }

    private static void WriteMenuEntry(string exe, string directory, bool desktopShortcut)
    {
        var xdg = XdgDirectories.Current;
        var iconSource = Path.Combine(directory, IconName);
        var iconTarget = Path.Combine(xdg.Data, "icons", "hicolor", "256x256", "apps", IconName);
        if (File.Exists(iconSource))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(iconTarget)!);
            File.Copy(iconSource, iconTarget, overwrite: true);
        }

        var entry = BuildDesktopEntry(exe);
        Directory.CreateDirectory(xdg.Applications);
        File.WriteAllText(Path.Combine(xdg.Applications, DesktopId), entry);
        if (desktopShortcut)
        {
            var shortcut = DesktopShortcutPath();
            Directory.CreateDirectory(Path.GetDirectoryName(shortcut)!);
            File.WriteAllText(shortcut, entry);
            File.SetUnixFileMode(shortcut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            // GNOME (desktop-icons-ng) and Nemo only launch shortcuts marked trusted.
            _ = LinuxTool.TryReadAsync("gio", ["set", shortcut, "metadata::trusted", "true"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        _ = LinuxTool.TryReadAsync("update-desktop-database", [xdg.Applications], TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
    }

    internal static string BuildDesktopEntry(string exe) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name={DisplayName}
        GenericName=System Cleaner
        GenericName[tr]=Sistem Temizleyici
        GenericName[de]=Systembereinigung
        GenericName[fr]=Nettoyeur de système
        GenericName[it]=Pulizia del sistema
        Comment=Clean up, optimize and keep your PC healthy
        Comment[tr]=Bilgisayarınızı temizleyin, hızlandırın ve sağlıklı tutun
        Exec={LinuxAutoLaunch.QuoteExec(exe)}
        Icon=zeloratune
        Terminal=false
        Categories=System;Utility;Settings;
        Keywords=cleaner;junk;cache;duplicates;startup;uninstall;disk;temizlik;
        StartupWMClass=ZeloraTune
        StartupNotify=true

        """;

    private static string DesktopShortcutPath() =>
        Path.Combine(XdgDirectories.Current.UserDirectory("DESKTOP") ?? Path.Combine(XdgDirectories.Current.Home, "Desktop"), DesktopId);

    private static string? ReadVersion(string directory)
    {
        try
        {
            var file = Path.Combine(directory, VersionFile);
            return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsOwnedSafely(string path)
    {
        var uid = LibC.UserId;
        try
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current) && current != "/"; current = Path.GetDirectoryName(current)!)
            {
                var mode = File.GetUnixFileMode(current);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    return false;
                var owner = LinuxTool.TryReadAsync("stat", ["-c", "%u", current], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()?.Trim();
                if (!uint.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || (id != 0 && id != uid))
                    return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Installed for the current user into {Directory}.")]
    private partial void LogInstalled(string directory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled cleanup timers could not be removed.")]
    private partial void LogTimersNotRemoved(Exception exception);
}
