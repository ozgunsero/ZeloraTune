// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Platform.Windows.Setup;

/// <summary>
/// Self-installing single executable. <b>Installed</b>: the full application folder (<c>ZeloraTune.exe</c>, its
/// assemblies and native libraries, translations, license texts) in <c>%ProgramFiles%\Zelora Tune</c>, unpacked from
/// the install layout the portable executable carries; a Start menu shortcut and an "Apps &amp; features" entry whose
/// uninstall command is the installed executable with <c>--uninstall</c>. <b>Portable</b>: the single executable runs
/// as it is, nothing is registered; settings live in <c>ZeloraTune.Data</c> next to it.
/// </summary>
public sealed partial class WindowsInstallation(
    IPlatformTaskScheduler scheduler,
    IPlatformAutoLaunch autoLaunch,
    IAppPaths paths,
    ILogger<WindowsInstallation> logger) : IPlatformInstallation
{
    /// <summary>Name shown to the user: Start menu, desktop, "Apps &amp; features".</summary>
    public const string DisplayName = "Zelora Tune";

    /// <summary>Program folder name; unchanged since 1.1 so existing installations update in place.</summary>
    public const string FolderName = "Zelora Tune";
    public const string Publisher = "Sero Yazılım";
    public const string ExecutableName = "ZeloraTune.exe";
    public const string PortableDataFolderName = "ZeloraTune.Data";
    public const string UninstallArgument = "--uninstall";
    public const string QuietArgument = "--quiet";
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ZeloraTune";

    /// <summary>Resource of the portable executable holding the zipped install layout (see the App project).</summary>
    public const string InstallPayloadResource = "Setup/InstallPayload.zip";

    /// <summary>Files the installation laid out, one relative path per line; an update removes the ones it no longer ships.</summary>
    public const string ManifestFileName = "install.manifest";

    /// <summary>Default program folder: <c>%ProgramFiles%\Zelora Tune</c>.</summary>
    public static string DefaultDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), FolderName);

    /// <summary>Program folder of the registered installation (any location the user chose), else the default.</summary>
    public static string InstallDirectory => RegisteredDirectory() ?? DefaultDirectory;

    public static string InstalledExecutable => Path.Combine(InstallDirectory, ExecutableName);

    public static string CurrentExecutable { get; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExecutableName);

    private static string StartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), DisplayName + ".lnk");

    private static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), DisplayName + ".lnk");

    /// <summary>Display name of 1.2–2.0.0.4; their shortcuts are replaced on update and removed on uninstall.</summary>
    internal const string LegacyDisplayName = "Zelora Tune with AI";

    /// <summary>Shortcuts created by versions whose display name was "Zelora Tune with AI" (removed on update/uninstall).</summary>
    private static string[] LegacyShortcuts =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), LegacyDisplayName + ".lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), LegacyDisplayName + ".lnk"),
    ];

    /// <summary>Settings folder of a portable copy.</summary>
    public static string PortableDataDirectoryFor(string executablePath) =>
        Path.Combine(Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory, PortableDataFolderName);

    /// <summary>
    /// Mode of the copy at <paramref name="executablePath"/>, or <c>null</c> on the first run of a downloaded copy
    /// (neither installed nor marked portable) — the caller then asks the user.
    /// </summary>
    public static InstallationMode? Detect(string executablePath)
    {
        if (string.Equals(Path.GetFullPath(executablePath), InstalledExecutable, StringComparison.OrdinalIgnoreCase))
            return InstallationMode.Installed;
        return Directory.Exists(PortableDataDirectoryFor(executablePath)) ? InstallationMode.Portable : null;
    }

    public InstallationMode Mode => Detect(ExecutablePath) ?? InstallationMode.Portable;

    public string ExecutablePath => CurrentExecutable;

    public bool IsExecutableProtected => !UnelevatedProcess.IsWritableByStandardUser(ExecutablePath);

    public string Version { get; } = CurrentVersion;

    public string DefaultInstallDirectory => DefaultDirectory;

    public string? ValidateInstallDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal))
            return "Setup.InvalidPath";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty), StringComparison.OrdinalIgnoreCase))
            return "Setup.PathIsDriveRoot";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (full.StartsWith(windows, StringComparison.OrdinalIgnoreCase) ||
            full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) ||
            full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), StringComparison.OrdinalIgnoreCase))
            return "Setup.PathIsSystemFolder";
        try
        {
            var drive = new DriveInfo(full);
            if (drive.DriveType is not (DriveType.Fixed) || !drive.IsReady)
                return "Setup.PathNotLocal";
        }
        catch (ArgumentException)
        {
            return "Setup.InvalidPath";
        }

        return null;
    }

    public static string CurrentVersion { get; } =
        typeof(WindowsInstallation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public InstalledCopy? FindInstalled()
    {
        using var key = OpenUninstallKey(writable: false);
        var location = key?.GetValue("InstallLocation") as string;
        var version = key?.GetValue("DisplayVersion") as string;
        if (location is null || version is null)
            return null;
        var exe = Path.Combine(location, ExecutableName);
        return File.Exists(exe) ? new InstalledCopy(exe, version) : null;
    }

    public Task<string> InstallAsync(InstallOptions options, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(options);
        if (ValidateInstallDirectory(options.Directory) is { } problem)
            throw new ArgumentException(problem, nameof(options));

        // An existing installation is always updated in place; a different folder would leave an orphan behind.
        var directory = RegisteredDirectory() ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Directory));
        var target = Path.Combine(directory, ExecutableName);
        var desktopShortcut = options.DesktopShortcut;
        if (string.Equals(ExecutablePath, target, StringComparison.OrdinalIgnoreCase))
            return target;
        // Running copies (window, tray, other sessions, a scheduled cleanup) are asked to exit, then ended.
        // Services that run programs through the installed executable's host are stopped for the update and
        // started again with the new executable.
        var hostedServices = Services.HostedServices.StopAll(target);
        try
        {
        if (!RunningCopies.Close(target))
            throw new InvalidOperationException("The installed copy is running.");

        // Program Files already lets only administrators write. Any other folder gets the same protection, the
        // precondition for scheduled tasks that start the app elevated without a prompt.
        if (!IsUnder(directory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            SecureProgramFolder(directory);
        else
            Directory.CreateDirectory(directory);
        long installedBytes;
        using (var payload = Assembly.GetEntryAssembly()?.GetManifestResourceStream(InstallPayloadResource))
        {
            if (payload is not null)
            {
                installedBytes = LayOut(payload, directory, cancellationToken);
            }
            else
            {
                // A build without the install layout (development): the executable alone.
                var staging = target + ".new";
                File.Copy(ExecutablePath, staging, overwrite: true);
                File.Move(staging, target, overwrite: true);
                installedBytes = new FileInfo(target).Length;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        using (var key = Registry.LocalMachine.CreateSubKey(UninstallKey, writable: true))
        {
            key.SetValue("DisplayName", DisplayName);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", Publisher);
            key.SetValue("DisplayIcon", target + ",0");
            key.SetValue("InstallLocation", directory);
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            key.SetValue("UninstallString", $"\"{target}\" {UninstallArgument}");
            key.SetValue("QuietUninstallString", $"\"{target}\" {UninstallArgument} {QuietArgument}");
            key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, installedBytes / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        // An update from an older version replaces its shortcuts (and keeps a desktop shortcut the user had).
        var hadLegacyDesktopShortcut = File.Exists(LegacyShortcuts[1]);
        foreach (var legacy in LegacyShortcuts)
            TryDelete(() => File.Delete(legacy));
        ShellLinkWriter.Create(StartMenuShortcut, target, string.Empty, DisplayName);
        if (desktopShortcut || hadLegacyDesktopShortcut)
            ShellLinkWriter.Create(DesktopShortcut, target, string.Empty, DisplayName);

        LogInstalled(Version, directory);
        return target;
        }
        finally
        {
            Services.HostedServices.StartAll(hostedServices);
        }
    }, cancellationToken);

    public async Task UninstallAsync(bool removeUserData, CancellationToken cancellationToken = default)
    {
        // OS integration first: nothing may keep pointing at files that are about to disappear.
        await TryAsync(() => scheduler.UnregisterAsync(cancellationToken)).ConfigureAwait(false);
        await TryAsync(() => autoLaunch.SetEnabledAsync(false, InstalledExecutable, string.Empty, cancellationToken)).ConfigureAwait(false);

        foreach (var shortcut in (string[])[StartMenuShortcut, DesktopShortcut, .. LegacyShortcuts])
            TryDelete(() => File.Delete(shortcut));
        // Hosted services run the executable that is about to be removed.
        TryDelete(() => Services.HostedServices.DeleteAll(InstalledExecutable));
        var installDirectory = InstallDirectory; // read before the registration is deleted
        TryDelete(() => Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false));

        var leftovers = new List<string> { installDirectory };
        if (removeUserData)
        {
            foreach (var folder in new[] { paths.DataDirectory, Path.GetDirectoryName(paths.LogsDirectory)!, paths.ProtectedDataDirectory })
            {
                if (FileSystemUtilities.DeleteDirectory(folder, cancellationToken).Outcome is not (ItemOutcome.Succeeded or ItemOutcome.NotFound))
                    leftovers.Add(folder); // e.g. runtime files still loaded by this process
            }
        }

        var runningFromInstallFolder = IsUnder(ExecutablePath, installDirectory);
        if (!runningFromInstallFolder)
            TryDelete(() => Directory.Delete(installDirectory, recursive: true));
        ScheduleRemovalAfterExit(leftovers.Where(Directory.Exists).ToArray());
        LogUninstalled(removeUserData);
    }

    /// <summary>
    /// Unpacks the install layout into <paramref name="directory"/>: every file is written next to its target and then
    /// moved over it, files an earlier version laid out but this one no longer ships are removed (only those listed in
    /// its manifest: nothing else in the folder is touched), and the new manifest is written last. Returns the bytes laid out.
    /// </summary>
    /// <param name="payload">The zipped install layout.</param>
    /// <param name="directory">Program folder (must exist).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static long LayOut(Stream payload, string directory, CancellationToken cancellationToken = default)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var previous = ReadManifest(root);
        var written = new List<string>();
        long bytes = 0;
        using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith(Path.DirectorySeparatorChar))
                    continue; // folder entry
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                // Never write outside the program folder, whatever the archive says.
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || string.Equals(target, root + ManifestFileName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid entry in the install layout: " + entry.FullName);

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var staging = target + ".new";
                entry.ExtractToFile(staging, overwrite: true);
                File.Move(staging, target, overwrite: true);
                written.Add(target[root.Length..]);
                bytes += entry.Length;
            }
        }

        var current = written.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in previous.Where(p => !current.Contains(p)))
        {
            var path = Path.GetFullPath(Path.Combine(root, stale));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                File.Delete(path);
                if (Path.GetDirectoryName(path) is { } folder && folder.Length >= root.Length && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use or already gone: harmless, the new version does not load it.
            }
        }

        File.WriteAllLines(root + ManifestFileName, written);
        return bytes;
    }

    private static string[] ReadManifest(string root)
    {
        try
        {
            var path = root + ManifestFileName;
            return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Deletes folders this process still uses (its own executable, loaded runtime files) once it has exited.</summary>
    private static void ScheduleRemovalAfterExit(string[] folders)
    {
        if (folders.Length == 0)
            return;
        var commands = string.Join(" & ", folders.Select(f => $"rmdir /s /q \"{f}\""));
        Process.Start(new ProcessStartInfo(SystemTool.PathOf("cmd.exe"), $"/d /c ping -n 4 127.0.0.1 >nul & {commands}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        })?.Dispose();
    }

    private static RegistryKey? OpenUninstallKey(bool writable) => Registry.LocalMachine.OpenSubKey(UninstallKey, writable);

    private static string? RegisteredDirectory()
    {
        try
        {
            using var key = OpenUninstallKey(writable: false);
            return key?.GetValue("InstallLocation") is string location && location.Length > 0
                ? Path.TrimEndingDirectorySeparator(location)
                : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A program folder outside Program Files: same rights as Program Files (administrators and SYSTEM may change it,
    /// users may only read and run), not inherited from a parent that users can write to.
    /// </summary>
    private static void SecureProgramFolder(string directory)
    {
        var security = ProtectedDirectory.CreateSecurity();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.ReadAndExecute,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Allow));
        var info = new DirectoryInfo(directory);
        if (!info.Exists)
            info.Create(security);
        else
            info.SetAccessControl(security);
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogStepFailed(ex);
        }
    }

    private void TryDelete(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogStepFailed(ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Installed version {Version} into {Directory}.")]
    private partial void LogInstalled(string version, string directory);

    [LoggerMessage(Level = LogLevel.Information, Message = "Uninstalled (user data removed: {RemoveUserData}).")]
    private partial void LogUninstalled(bool removeUserData);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A setup step failed; continuing.")]
    private partial void LogStepFailed(Exception exception);
}
