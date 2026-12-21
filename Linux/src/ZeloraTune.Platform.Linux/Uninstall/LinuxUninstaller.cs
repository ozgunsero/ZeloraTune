// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Junk;

namespace ZeloraTune.Platform.Linux.Uninstall;

/// <summary>
/// Installed applications on Linux: native packages that put a launcher in the application menu (apt/dpkg, dnf/rpm,
/// pacman, zypper), Flatpak and Snap apps, and AppImages integrated into the menu. Removal goes through the package
/// manager (as root, via the helper, which refuses to take essential packages or the desktop with it) or Flatpak/Snap.
/// With "show system components", every installed package is listed.
/// </summary>
public sealed partial class LinuxUninstaller(LinuxPlatformInfo platform, PrivilegedHelper helper, ILogger<LinuxUninstaller> logger) : IPlatformUninstaller
{
    internal const string ManagerKey = "Manager";
    internal const string PackageKey = "Package";
    internal const string InstallationKey = "Installation";
    internal const string DesktopFileKey = "DesktopFile";
    internal const string AppImageKey = "AppImage";

    private static readonly string[] ApplicationDirectories = ["/usr/share/applications", "/usr/local/share/applications"];

    /// <summary>Base/runtime snaps that apps depend on.</summary>
    private static readonly string[] SnapRuntimes = ["core", "bare", "snapd", "gtk-common-themes", "gnome-", "kde-frameworks", "mesa-", "gpu-", "cups", "firmware-updater", "snapd-desktop-integration", "desktop-security-center", "prompting-client"];

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromMinutes(2);

    public async Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(bool includeSystemComponents, CancellationToken cancellationToken = default)
    {
        var apps = new List<InstalledApp>();
        var manager = platform.Distribution.PackageManager;
        try
        {
            apps.AddRange(await NativePackagesAsync(manager, includeSystemComponents, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            LogQueryFailed("packages", ex);
        }

        if (LinuxDistribution.HasFlatpak)
            apps.AddRange(await FlatpaksAsync(cancellationToken).ConfigureAwait(false));
        if (LinuxDistribution.HasSnap)
            apps.AddRange((await SnapsAsync(cancellationToken).ConfigureAwait(false)).Where(a => includeSystemComponents || !a.IsSystemComponent));
        apps.AddRange(AppImages());

        return apps
            .Where(a => includeSystemComponents || !a.IsSystemComponent)
            .GroupBy(a => a.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<UninstallResult> UninstallAsync(InstalledApp app, UninstallOptions options, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        progress?.Report(new OperationProgress("Progress.Stage.Uninstalling", 0, CurrentItem: app.DisplayName));

        var manager = app.PlatformData.GetValueOrDefault(ManagerKey);
        var package = app.PlatformData.GetValueOrDefault(PackageKey);
        if (manager is null || package is null)
            return new UninstallResult(app, false, null, false, new LocalizedMessage("Uninstaller.NoUninstaller"));

        int exitCode;
        string output;
        switch (manager)
        {
            case "appimage":
                // An AppImage is just a file: force removal (backed up) or the leftover scan removes it.
                return new UninstallResult(app, false, null, false, new LocalizedMessage("Linux.AppImageNoUninstaller"));

            case "flatpak" when app.PlatformData.GetValueOrDefault(InstallationKey) == "user":
            {
                var run = await LinuxTool.RunAsync("flatpak", ["uninstall", "--user", "--noninteractive", "-y", package], options.UninstallerTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
                (exitCode, output) = (run.ExitCode, run.Combined);
                break;
            }

            default:
            {
                var verb = manager switch
                {
                    "flatpak" => "flatpak-remove",
                    "snap" => "snap-remove",
                    _ => "pkg-remove",
                };
                var run = await helper.RunAsync(verb, [package], cancellationToken: cancellationToken).ConfigureAwait(false);
                if (run == HelperResult.Unavailable)
                    return new UninstallResult(app, false, null, false, new LocalizedMessage("Linux.HelperMissing"));
                if (run.Denied)
                    return new UninstallResult(app, false, run.ExitCode, false, run.DeniedMessage);
                if (run.ExitCode == 3)
                    return new UninstallResult(app, false, run.ExitCode, false, new LocalizedMessage("Linux.RemovalWouldBreakSystem"));
                (exitCode, output) = (run.ExitCode, run.Output);
                break;
            }
        }

        var gone = !await IsInstalledAsync(manager, package, app.PlatformData.GetValueOrDefault(InstallationKey), cancellationToken).ConfigureAwait(false);
        if (!gone)
            LogUninstallFailed(app.DisplayName, exitCode, output);
        return new UninstallResult(app, gone, exitCode, gone, gone ? null : new LocalizedMessage("Uninstaller.StillInstalled", exitCode));
    }

    /// <summary>Package registrations belong to the package manager; only an AppImage's menu entry and file are "registration".</summary>
    public IReadOnlyList<ArtifactReference> GetRegistrationArtifacts(InstalledApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.PlatformData.GetValueOrDefault(ManagerKey) != "appimage")
            return [];
        var artifacts = new List<ArtifactReference>();
        if (app.PlatformData.GetValueOrDefault(DesktopFileKey) is { } desktop)
            artifacts.Add(new ArtifactReference(ArtifactKind.File, desktop));
        if (app.PlatformData.GetValueOrDefault(AppImageKey) is { } image)
            artifacts.Add(new ArtifactReference(ArtifactKind.File, image));
        return artifacts;
    }

    // ---------- native packages ----------

    private static async Task<IReadOnlyList<InstalledApp>> NativePackagesAsync(PackageManagerKind manager, bool all, CancellationToken cancellationToken)
    {
        if (manager == PackageManagerKind.None)
            return [];

        // Launchers in the menu, keyed by the package that owns them.
        var launchers = ApplicationDirectories.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.desktop"))
            .Select(DesktopEntry.TryLoad)
            .OfType<DesktopEntry>()
            .Where(e => e.Type == "Application" && !e.NoDisplay && !e.Hidden && e.AppliesTo(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")))
            .ToList();
        var owners = await OwnersAsync(manager, launchers.Select(l => l.Path).ToList(), cancellationToken).ConfigureAwait(false);
        var byPackage = launchers
            .Where(l => owners.ContainsKey(l.Path))
            .GroupBy(l => owners[l.Path], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(l => l.Name.Length).First(), StringComparer.Ordinal);

        var details = await PackageDetailsAsync(manager, all ? null : byPackage.Keys.ToList(), cancellationToken).ConfigureAwait(false);
        var managerName = manager.ToString().ToLowerInvariant();
        var kind = manager switch
        {
            PackageManagerKind.Apt => AppPackageKind.Deb,
            PackageManagerKind.Pacman => AppPackageKind.Pacman,
            _ => AppPackageKind.Rpm,
        };

        var result = new List<InstalledApp>();
        foreach (var info in details)
        {
            byPackage.TryGetValue(info.Name, out var launcher);
            var system = launcher is null || IsCorePackage(info.Name);
            var data = new Dictionary<string, string>(StringComparer.Ordinal) { [ManagerKey] = managerName, [PackageKey] = info.Name };
            if (launcher is not null)
                data[DesktopFileKey] = launcher.Path;
            result.Add(new InstalledApp(
                $"{managerName}:{info.Name}",
                launcher?.Name ?? info.Name,
                info.Publisher,
                info.Version,
                info.Installed,
                info.SizeBytes,
                InstallLocation(launcher),
                launcher?.Icon,
                kind,
                Architecture(info.Architecture),
                system,
                data));
        }

        return result;
    }

    /// <summary>Desktop file → owning package (one batched query).</summary>
    private static async Task<Dictionary<string, string>> OwnersAsync(PackageManagerKind manager, List<string> files, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (files.Count == 0)
            return result;
        foreach (var chunk in files.Chunk(200))
        {
            switch (manager)
            {
                case PackageManagerKind.Apt:
                {
                    // "pkg1, pkg2: /usr/share/applications/x.desktop" (diversions print other lines too).
                    var output = await RunLenientAsync("dpkg-query", ["-S", .. chunk], cancellationToken).ConfigureAwait(false);
                    foreach (var line in output.Split('\n'))
                    {
                        var colon = line.IndexOf(": /", StringComparison.Ordinal);
                        if (colon > 0 && !line.StartsWith("diversion", StringComparison.Ordinal))
                            result[line[(colon + 2)..].Trim()] = line[..colon].Split(',')[0].Split(':')[0].Trim();
                    }

                    break;
                }

                case PackageManagerKind.Pacman:
                {
                    // "/usr/share/applications/x.desktop is owned by pkg 1.2-3"
                    var output = await RunLenientAsync("pacman", ["-Qo", .. chunk], cancellationToken).ConfigureAwait(false);
                    foreach (var line in output.Split('\n'))
                    {
                        var marker = line.IndexOf(" is owned by ", StringComparison.Ordinal);
                        if (marker > 0)
                            result[line[..marker].Trim()] = line[(marker + 13)..].Split(' ')[0].Trim();
                    }

                    break;
                }

                default:
                {
                    var output = await RunLenientAsync("rpm", ["-qf", "--qf", "%{NAME}\n", .. chunk], cancellationToken).ConfigureAwait(false);
                    var lines = output.Split('\n');
                    // rpm prints one line per file argument, in order.
                    for (var i = 0; i < chunk.Length && i < lines.Length; i++)
                    {
                        var name = lines[i].Trim();
                        if (name.Length > 0 && !name.Contains(' ', StringComparison.Ordinal))
                            result[chunk[i]] = name;
                    }

                    break;
                }
            }
        }

        return result;
    }

    internal sealed record PackageInfo(string Name, string? Version, long? SizeBytes, string? Publisher, string? Architecture, DateOnly? Installed);

    /// <summary>Details of the given packages (or of all installed packages when <paramref name="names"/> is <c>null</c>).</summary>
    private static async Task<List<PackageInfo>> PackageDetailsAsync(PackageManagerKind manager, List<string>? names, CancellationToken cancellationToken)
    {
        if (names is { Count: 0 })
            return [];
        var list = names ?? [];
        switch (manager)
        {
            case PackageManagerKind.Apt:
            {
                var output = await RunLenientAsync("dpkg-query", ["-W", "-f=${db:Status-Abbrev}\t${Package}\t${Version}\t${Installed-Size}\t${Maintainer}\t${Architecture}\n", .. list], cancellationToken).ConfigureAwait(false);
                return ParseDpkg(output);
            }

            case PackageManagerKind.Pacman:
            {
                var output = await RunLenientAsync("pacman", ["-Qi", .. list], cancellationToken).ConfigureAwait(false);
                return ParsePacmanInfo(output);
            }

            default:
            {
                List<string> args = names is null ? ["-qa"] : ["-q", .. list];
                var output = await RunLenientAsync("rpm", [.. args, "--qf", "%{NAME}\t%{VERSION}-%{RELEASE}\t%{SIZE}\t%{VENDOR}\t%{ARCH}\t%{INSTALLTIME}\n"], cancellationToken).ConfigureAwait(false);
                return ParseRpm(output);
            }
        }
    }

    internal static List<PackageInfo> ParseDpkg(string output)
    {
        var result = new List<PackageInfo>();
        foreach (var line in output.Split('\n'))
        {
            var f = line.Split('\t');
            if (f.Length < 6 || !f[0].StartsWith("ii", StringComparison.Ordinal))
                continue;
            long? size = long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null;
            var installed = InstallDate($"/var/lib/dpkg/info/{f[1]}.list") ?? InstallDate($"/var/lib/dpkg/info/{f[1]}:{f[5]}.list");
            result.Add(new PackageInfo(f[1], f[2], size, Maintainer(f[4]), f[5], installed));
        }

        return result;
    }

    internal static List<PackageInfo> ParseRpm(string output)
    {
        var result = new List<PackageInfo>();
        foreach (var line in output.Split('\n'))
        {
            var f = line.Split('\t');
            if (f.Length < 6 || f[0].Length == 0 || f[0].StartsWith("gpg-pubkey", StringComparison.Ordinal))
                continue;
            long? size = long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
            DateOnly? installed = long.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
                ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(epoch).LocalDateTime)
                : null;
            result.Add(new PackageInfo(f[0], f[1], size, f[3] is "(none)" or "" ? null : f[3], f[4], installed));
        }

        return result;
    }

    internal static List<PackageInfo> ParsePacmanInfo(string output)
    {
        var result = new List<PackageInfo>();
        string? name = null, version = null, packager = null, arch = null;
        long? size = null;
        DateOnly? installed = null;
        foreach (var raw in output.Split('\n').Append(string.Empty))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                if (name is not null)
                    result.Add(new PackageInfo(name, version, size, packager, arch, installed));
                name = version = packager = arch = null;
                size = null;
                installed = null;
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "Name":
                    name = value;
                    break;
                case "Version":
                    version = value;
                    break;
                case "Packager":
                    packager = Maintainer(value);
                    break;
                case "Architecture":
                    arch = value;
                    break;
                case "Installed Size":
                    size = PackageCaches.ParsePacmanSize(value);
                    break;
                case "Install Date":
                    installed = DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date) ? DateOnly.FromDateTime(date) : null;
                    break;
            }
        }

        return result;
    }

    // ---------- Flatpak / Snap / AppImage ----------

    private static async Task<IReadOnlyList<InstalledApp>> FlatpaksAsync(CancellationToken cancellationToken)
    {
        var output = await LinuxTool.TryReadAsync("flatpak", ["list", "--app", "--columns=application,name,version,size,installation,origin,arch"], QueryTimeout, cancellationToken).ConfigureAwait(false);
        return ParseFlatpakList(output ?? string.Empty);
    }

    internal static List<InstalledApp> ParseFlatpakList(string output)
    {
        var result = new List<InstalledApp>();
        foreach (var line in output.Split('\n'))
        {
            var f = line.Split('\t');
            if (f.Length < 5 || !PackageCaches.SafeName().IsMatch(f[0]))
                continue;
            var installation = f[4].Trim();
            var data = new Dictionary<string, string>(StringComparer.Ordinal) { [ManagerKey] = "flatpak", [PackageKey] = f[0], [InstallationKey] = installation };
            result.Add(new InstalledApp(
                $"flatpak:{f[0]}@{installation}",
                f[1].Length > 0 ? f[1] : f[0],
                f.Length > 5 && f[5].Length > 0 ? f[5] : null,
                f[2].Length > 0 ? f[2] : null,
                null,
                ParseHumanSize(f[3]),
                Path.Combine(installation == "user" ? Path.Combine(XdgDirectories.Current.Data, "flatpak") : "/var/lib/flatpak", "app", f[0]),
                f[0],
                AppPackageKind.Flatpak,
                Architecture(f.Length > 6 ? f[6] : null),
                false,
                data));
        }

        return result;
    }

    private static async Task<IReadOnlyList<InstalledApp>> SnapsAsync(CancellationToken cancellationToken)
    {
        var output = await LinuxTool.TryReadAsync("snap", ["list", "--unicode=never", "--color=never"], QueryTimeout, cancellationToken).ConfigureAwait(false);
        var result = new List<InstalledApp>();
        foreach (var line in (output ?? string.Empty).Split('\n').Skip(1))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 5 || !PackageCaches.SafeName().IsMatch(f[0]))
                continue;
            var name = f[0];
            var file = $"/var/lib/snapd/snaps/{name}_{f[2]}.snap";
            var desktop = Directory.Exists("/var/lib/snapd/desktop/applications")
                ? Directory.EnumerateFiles("/var/lib/snapd/desktop/applications", name + "_*.desktop").Select(DesktopEntry.TryLoad).OfType<DesktopEntry>().FirstOrDefault()
                : null;
            var runtime = SnapRuntimes.Any(r => r.EndsWith('-') ? name.StartsWith(r, StringComparison.Ordinal) : name == r || name.StartsWith(r, StringComparison.Ordinal) && name[r.Length..].All(char.IsAsciiDigit))
                          || f[^1].Contains("base", StringComparison.Ordinal) || f[^1].Contains("core", StringComparison.Ordinal);
            var data = new Dictionary<string, string>(StringComparer.Ordinal) { [ManagerKey] = "snap", [PackageKey] = name };
            result.Add(new InstalledApp(
                $"snap:{name}",
                desktop?.Name ?? name,
                f[4].TrimEnd('*', '✓', '✪'),
                f[1],
                File.Exists(file) ? DateOnly.FromDateTime(File.GetLastWriteTime(file)) : null,
                File.Exists(file) ? new FileInfo(file).Length : null,
                $"/snap/{name}/current",
                desktop?.Icon,
                AppPackageKind.Snap,
                AppArchitecture.Unknown,
                runtime || desktop is null,
                data));
        }

        return result;
    }

    /// <summary>AppImages integrated into the menu (AppImageLauncher, Gear Lever, appimaged) or kept in ~/Applications.</summary>
    private static List<InstalledApp> AppImages()
    {
        var xdg = XdgDirectories.Current;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<InstalledApp>();
        if (Directory.Exists(xdg.Applications))
        {
            foreach (var entry in Directory.EnumerateFiles(xdg.Applications, "*.desktop").Select(DesktopEntry.TryLoad).OfType<DesktopEntry>())
            {
                var program = entry.Program;
                if (program is null || !program.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) || !File.Exists(program))
                    continue;
                if (seen.Add(program))
                    result.Add(AppImage(program, entry));
            }
        }

        foreach (var folder in new[] { Path.Combine(xdg.Home, "Applications"), Path.Combine(xdg.Home, ".local", "bin") }.Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.AppImage", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }))
            {
                if (seen.Add(file))
                    result.Add(AppImage(file, null));
            }
        }

        return result;

        static InstalledApp AppImage(string file, DesktopEntry? entry)
        {
            var info = new FileInfo(file);
            var data = new Dictionary<string, string>(StringComparer.Ordinal) { [ManagerKey] = "appimage", [PackageKey] = info.Name, [AppImageKey] = file };
            if (entry is not null)
                data[DesktopFileKey] = entry.Path;
            var name = entry?.Name ?? Path.GetFileNameWithoutExtension(file).Split('-', '_')[0];
            return new InstalledApp($"appimage:{file}", name, null, null, DateOnly.FromDateTime(info.LastWriteTime), info.Length, Path.GetDirectoryName(file), entry?.Icon,
                AppPackageKind.AppImage, AppArchitecture.Unknown, false, data);
        }
    }

    // ---------- helpers ----------

    private static async Task<bool> IsInstalledAsync(string manager, string package, string? installation, CancellationToken cancellationToken)
    {
        string tool;
        string[] args;
        switch (manager)
        {
            case "apt":
                tool = "dpkg-query";
                args = ["-W", "-f=${db:Status-Abbrev}", package];
                break;
            case "pacman":
                tool = "pacman";
                args = ["-Q", package];
                break;
            case "flatpak":
                tool = "flatpak";
                args = ["info", installation == "user" ? "--user" : "--system", package];
                break;
            case "snap":
                tool = "snap";
                args = ["list", package];
                break;
            default:
                tool = "rpm";
                args = ["-q", package];
                break;
        }

        var output = await LinuxTool.TryReadAsync(tool, args, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return manager == "apt" ? output?.StartsWith("ii", StringComparison.Ordinal) == true : output is not null;
    }

    /// <summary>Query tools exit non-zero when some argument is unknown but still print the rest.</summary>
    private static async Task<string> RunLenientAsync(string tool, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (!LinuxTool.Exists(tool))
            return string.Empty;
        try
        {
            return (await LinuxTool.RunAsync(tool, args, QueryTimeout, cancellationToken: cancellationToken).ConfigureAwait(false)).Output;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>The desktop's own packages: removing them would take the desktop or the OS with them.</summary>
    internal static bool IsCorePackage(string name) =>
        Startup.LinuxStartupManager.IsOsName(name, null)
        || name.StartsWith("linux-", StringComparison.Ordinal) || name.StartsWith("kernel", StringComparison.Ordinal)
        || name is "sudo" or "bash" or "coreutils" or "systemd" or "xorg" or "xwayland" or "xserver-xorg" or "mutter" or "kwin"
            or "plasma-desktop" or "plasma-workspace" or "cinnamon" or "nemo" or "yelp" or "software-properties-gtk" or "synaptic"
            or "mintinstall" or "mintsources" or "mintdrivers" or "gnome-software" or "discover" or "pamac-gtk" or "dnfdragora";

    private static string? InstallLocation(DesktopEntry? launcher)
    {
        var program = launcher?.Program;
        if (program is null || !Path.IsPathRooted(program))
            return null;
        // /opt/vendor/app/bin/app → /opt/vendor/app; /usr/bin/app → no own folder.
        if (program.StartsWith("/opt/", StringComparison.Ordinal))
        {
            var parts = program.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? "/" + string.Join('/', parts.Take(Math.Min(3, parts.Length - 1))) : null;
        }

        return null;
    }

    private static DateOnly? InstallDate(string file) => File.Exists(file) ? DateOnly.FromDateTime(File.GetLastWriteTime(file)) : null;

    /// <summary>"Jane Doe &lt;jane@example.org&gt;" → "Jane Doe".</summary>
    private static string? Maintainer(string value)
    {
        var lt = value.IndexOf('<', StringComparison.Ordinal);
        var name = (lt > 0 ? value[..lt] : value).Trim();
        return name.Length == 0 || name == "Unknown Packager" ? null : name;
    }

    private static AppArchitecture Architecture(string? arch) => arch switch
    {
        "amd64" or "x86_64" => AppArchitecture.X64,
        "arm64" or "aarch64" => AppArchitecture.Arm64,
        "i386" or "i686" or "i586" => AppArchitecture.X86,
        "all" or "noarch" or "any" => AppArchitecture.Neutral,
        _ => AppArchitecture.Unknown,
    };

    /// <summary>"1.2 GB", "345.6 MB", "12 kB" (decimal, as flatpak prints).</summary>
    internal static long? ParseHumanSize(string text)
    {
        var parts = text.Replace(' ', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;
        var factor = parts[1].ToUpperInvariant() switch
        {
            "KB" => 1e3,
            "MB" => 1e6,
            "GB" => 1e9,
            "TB" => 1e12,
            _ => 1,
        };
        return (long)(value * factor);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Installed {Source} could not be listed.")]
    private partial void LogQueryFailed(string source, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "'{App}' is still installed after removal (exit code {ExitCode}): {Output}")]
    private partial void LogUninstallFailed(string app, int exitCode, string output);
}
