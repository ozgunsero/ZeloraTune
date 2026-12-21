// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Startup;

/// <summary>
/// Auto-start on Linux: XDG autostart entries (<c>~/.config/autostart</c>, <c>/etc/xdg/autostart</c>) that every
/// desktop honours, the user's systemd units and enabled system services. Toggles are reversible: an autostart entry is
/// disabled with <c>Hidden=true</c> (for a system entry, in a per-user override of the same name — no root needed), a
/// unit with <c>systemctl [--user] disable</c>. Boot cost comes from <c>systemd-analyze blame</c>.
/// </summary>
public sealed partial class LinuxStartupManager(PrivilegedHelper helper, ILogger<LinuxStartupManager> logger) : IPlatformStartupManager
{
    internal const string SystemAutostart = "/etc/xdg/autostart";

    private static readonly string[] SystemUnitDirectories = ["/etc/systemd/system", "/usr/lib/systemd/system", "/lib/systemd/system"];

    /// <summary>Services the desktop cannot work without: shown, but never toggled from here.</summary>
    private static readonly HashSet<string> ProtectedUnits = new(StringComparer.Ordinal)
    {
        "dbus.service", "dbus-broker.service", "gdm.service", "gdm3.service", "sddm.service", "lightdm.service", "display-manager.service",
        "NetworkManager.service", "polkit.service", "systemd-logind.service", "udisks2.service", "accounts-daemon.service",
        "systemd-resolved.service", "systemd-timesyncd.service", "systemd-networkd.service", "apparmor.service",
        "firewalld.service", "ufw.service", "getty@.service", "wpa_supplicant.service", "iwd.service", "zeloratune.service",
    };

    /// <summary>Names that belong to the OS or the desktop (hidden unless "show OS components" is on).</summary>
    private static readonly string[] OsPrefixes =
    [
        "systemd-", "dbus", "gdm", "sddm", "lightdm", "NetworkManager", "ModemManager", "wpa_supplicant", "polkit", "udisks", "upower",
        "accounts-daemon", "bluetooth", "cups", "avahi", "rsyslog", "cron", "crond", "anacron", "atd", "apparmor", "ufw", "firewalld",
        "snapd", "packagekit", "power-profiles", "tuned", "thermald", "irqbalance", "switcheroo", "fwupd", "getty", "e2scrub", "fstrim",
        "plymouth", "rtkit", "colord", "kerneloops", "whoopsie", "apport", "unattended-upgrades", "chronyd", "auditd", "lvm2",
        "mdmonitor", "multipathd", "smartd", "abrt", "sssd", "gssproxy", "nfs", "rpc", "iscsi", "zram", "dm-event", "blk-availability",
        "console-setup", "keyboard-setup", "setvtrgb", "grub", "secureboot", "kmod", "ssh", "sshd", "openvpn", "networkd-dispatcher",
        "pipewire", "wireplumber", "pulseaudio", "xdg-", "at-spi", "gnome-", "org.gnome.", "org.freedesktop.", "kde", "plasma", "org.kde.",
        "cinnamon", "mate-", "xfce", "nemo", "nautilus", "tracker", "localsearch", "evolution", "gvfs", "ibus", "fcitx", "nm-applet",
        "blueman", "print-applet", "mintupdate", "mintreport", "mintwelcome", "update-notifier", "geoclue", "spice-vdagent", "orca",
        "user-dirs", "xdg-user-dirs", "baloo", "kaccess", "powerdevil", "polkit-", "gsd-", "zeloratune",
        "pcscd", "uuidd", "libvirt", "virt", "qemu", "lm_sensors", "hddtemp", "haveged", "rngd", "low-memory-monitor", "iio-sensor",
        "fprintd", "bolt", "alsa", "sysstat", "dkms", "ldconfig", "man-db", "logrotate", "plocate", "mlocate", "updatedb", "selinux",
        "dnf-makecache", "pamac", "reflector", "paccache", "archlinux-keyring", "pacman-filesdb", "btrfs", "snapper", "timeshift",
    ];

    public async Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default)
    {
        var blame = await BootBlameAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<StartupEntry>();
        entries.AddRange(ReadAutostart());
        entries.AddRange(await ReadUserUnitsAsync(cancellationToken).ConfigureAwait(false));
        entries.AddRange(await ReadSystemUnitsAsync(blame, cancellationToken).ConfigureAwait(false));
        return entries
            .Where(e => includeOsComponents || !e.IsOsComponent)
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.CanToggle)
            throw new InvalidOperationException("This entry cannot be changed.");
        var id = EntryId.Parse(entry.Id);
        switch (id.Kind)
        {
            case "xdg":
                SetAutostartEnabled(id, enabled);
                break;

            case "unit" when id.Scope == "user":
            {
                var result = await LinuxTool.RunAsync("systemctl", ["--user", enabled ? "enable" : "disable", id.Name], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                    throw new InvalidOperationException(result.Combined);
                break;
            }

            case "unit":
            {
                var result = await helper.RunAsync(enabled ? "unit-enable" : "unit-disable", [id.Name], cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                    throw new UnauthorizedAccessException(result.Denied ? "Authorization was denied." : result.Output);
                break;
            }
        }

        LogToggled(entry.Name, enabled);
        var refreshed = await GetEntriesAsync(includeOsComponents: true, cancellationToken).ConfigureAwait(false);
        return refreshed.FirstOrDefault(e => e.Id == entry.Id) ?? entry with { IsEnabled = enabled };
    }

    public async Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.CanRemove)
            throw new InvalidOperationException("This entry cannot be removed.");
        var id = EntryId.Parse(entry.Id);
        if (id.Kind == "xdg" && id.Scope == "user")
        {
            File.Delete(Path.Combine(XdgDirectories.Current.Autostart, id.Name));
        }
        else if (id.Kind == "unit" && id.Scope == "user")
        {
            _ = await LinuxTool.RunAsync("systemctl", ["--user", "disable", "--now", id.Name], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
            File.Delete(Path.Combine(XdgDirectories.Current.SystemdUser, id.Name));
            _ = await LinuxTool.RunAsync("systemctl", ["--user", "daemon-reload"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("System entries are disabled, never removed.");
        }
    }

    public IReadOnlyList<ArtifactReference> GetArtifacts(StartupEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = EntryId.Parse(entry.Id);
        return (id.Kind, id.Scope) switch
        {
            ("xdg", "user") => [new ArtifactReference(ArtifactKind.File, Path.Combine(XdgDirectories.Current.Autostart, id.Name))],
            ("unit", "user") => [new ArtifactReference(ArtifactKind.Service, SystemdUnitArtifactHandler.UserPrefix + id.Name)],
            _ => [],
        };
    }

    // ---------- XDG autostart ----------

    private static IEnumerable<StartupEntry> ReadAutostart()
    {
        var xdg = XdgDirectories.Current;
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        var user = Files(xdg.Autostart).ToDictionary(f => Path.GetFileName(f), StringComparer.Ordinal);
        var system = Files(SystemAutostart).ToDictionary(f => Path.GetFileName(f), StringComparer.Ordinal);

        foreach (var name in user.Keys.Union(system.Keys, StringComparer.Ordinal))
        {
            var userEntry = user.TryGetValue(name, out var u) ? DesktopEntry.TryLoad(u) : null;
            var systemEntry = system.TryGetValue(name, out var s) ? DesktopEntry.TryLoad(s) : null;
            var effective = userEntry ?? systemEntry;
            if (effective is null || effective.Type is not (null or "Application"))
                continue;
            // A user file that only says Hidden=true is a disabled override of the system entry.
            var display = systemEntry is not null && userEntry is not null && userEntry.Exec is null ? systemEntry : effective;
            if (!display.AppliesTo(desktop))
                continue;

            var isSystem = systemEntry is not null;
            var program = display.Program;
            var executable = program is null ? null : ResolveProgram(program);
            var osComponent = isSystem && IsOsName(name, executable);
            var enabled = !effective.Hidden && effective.AutostartEnabled;
            yield return new StartupEntry(
                EntryId.Format("xdg", isSystem ? "system" : "user", name),
                display.Name,
                display.Exec ?? string.Empty,
                executable,
                Publisher: null,
                StartupLocationKind.XdgAutostart,
                isSystem ? StartupScope.AllUsers : StartupScope.CurrentUser,
                isSystem ? Path.Combine(SystemAutostart, name) : Path.Combine(xdg.Autostart, name),
                enabled,
                osComponent,
                StartupImpact.NotMeasured,
                null,
                CanToggle: true,
                CanRemove: !isSystem);
        }
    }

    private static void SetAutostartEnabled(EntryId id, bool enabled)
    {
        var xdg = XdgDirectories.Current;
        Directory.CreateDirectory(xdg.Autostart);
        var userFile = Path.Combine(xdg.Autostart, id.Name);
        var systemFile = Path.Combine(SystemAutostart, id.Name);

        if (id.Scope == "system" && !File.Exists(userFile))
        {
            if (enabled)
                return; // no override: the system entry is already active
            // Minimal override: the system entry stays as shipped, the user copy hides it.
            File.WriteAllText(userFile, "[Desktop Entry]\nType=Application\nName=" + (DesktopEntry.TryLoad(systemFile)?.Name ?? id.Name) + "\nHidden=true\n");
            return;
        }

        var content = File.ReadAllText(userFile);
        if (id.Scope == "system" && enabled && DesktopEntry.Parse(userFile, content).Exec is null)
        {
            File.Delete(userFile); // drop our override; the system entry applies again
            return;
        }

        content = DesktopEntry.WithKey(content, "Hidden", enabled ? "false" : "true");
        content = DesktopEntry.WithKey(content, "X-GNOME-Autostart-enabled", enabled ? "true" : "false");
        var staging = userFile + ".zeloratune-tmp";
        File.WriteAllText(staging, content);
        File.Move(staging, userFile, overwrite: true);
    }

    // ---------- systemd ----------

    private static async Task<List<StartupEntry>> ReadUserUnitsAsync(CancellationToken cancellationToken)
    {
        var folder = XdgDirectories.Current.SystemdUser;
        if (!Directory.Exists(folder))
            return [];
        var states = await UnitStatesAsync(["--user"], cancellationToken).ConfigureAwait(false);
        var result = new List<StartupEntry>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.service"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("zeloratune", StringComparison.Ordinal))
                continue; // our own scheduled-cleanup units
            var (description, exec) = ReadUnit(file);
            var state = states.GetValueOrDefault(name, "disabled");
            if (state is "static" or "generated" or "transient" or "masked")
                continue;
            var executable = exec is null ? null : DesktopEntry.SplitExec(exec.TrimStart('-', '@', '+', '!', ':')).FirstOrDefault();
            result.Add(new StartupEntry(
                EntryId.Format("unit", "user", name),
                description ?? name,
                exec ?? string.Empty,
                executable,
                null,
                StartupLocationKind.SystemdUnit,
                StartupScope.CurrentUser,
                file,
                state is "enabled" or "enabled-runtime",
                false,
                StartupImpact.NotMeasured,
                null,
                CanToggle: true,
                CanRemove: true));
        }

        return result;
    }

    private static async Task<List<StartupEntry>> ReadSystemUnitsAsync(Dictionary<string, TimeSpan> blame, CancellationToken cancellationToken)
    {
        var states = await UnitStatesAsync([], cancellationToken).ConfigureAwait(false);
        var result = new List<StartupEntry>();
        foreach (var (name, state) in states)
        {
            if (!name.EndsWith(".service", StringComparison.Ordinal) || name.Contains('@', StringComparison.Ordinal) || state is not ("enabled" or "disabled"))
                continue;
            var path = SystemUnitDirectories.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
            if (path is null)
                continue;
            var (description, exec) = ReadUnit(path);
            // A disabled vendor service that nobody turned on is not "startup" — only list disabled ones that are
            // third-party (the user may want them back on).
            var os = IsOsName(name, null);
            if (state == "disabled" && os)
                continue;
            var executable = exec is null ? null : DesktopEntry.SplitExec(exec.TrimStart('-', '@', '+', '!', ':')).FirstOrDefault();
            var (impact, delay) = Impact(blame.TryGetValue(name, out var time) ? time : null);
            result.Add(new StartupEntry(
                EntryId.Format("unit", "system", name),
                description ?? name,
                exec ?? string.Empty,
                executable,
                null,
                StartupLocationKind.SystemdUnit,
                StartupScope.AllUsers,
                path,
                state == "enabled",
                os,
                impact,
                delay,
                CanToggle: !ProtectedUnits.Contains(name),
                CanRemove: false,
                IsProtected: ProtectedUnits.Contains(name)));
        }

        return result;
    }

    /// <summary><c>systemctl list-unit-files --type=service</c>: unit → state.</summary>
    private static async Task<Dictionary<string, string>> UnitStatesAsync(string[] scope, CancellationToken cancellationToken)
    {
        var output = await LinuxTool.TryReadAsync("systemctl", [.. scope, "list-unit-files", "--type=service", "--no-legend", "--no-pager", "--plain"], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return ParseUnitFiles(output ?? string.Empty);
    }

    internal static Dictionary<string, string> ParseUnitFiles(string output)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2)
                result[fields[0]] = fields[1];
        }

        return result;
    }

    /// <summary>"  12.345s NetworkManager-wait-online.service" → unit → time spent starting.</summary>
    private static async Task<Dictionary<string, TimeSpan>> BootBlameAsync(CancellationToken cancellationToken)
    {
        var output = await LinuxTool.TryReadAsync("systemd-analyze", ["blame", "--no-pager"], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return ParseBlame(output ?? string.Empty);
    }

    internal static Dictionary<string, TimeSpan> ParseBlame(string output)
    {
        var result = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (Match match in BlameRegex().Matches(output))
        {
            if (Monitoring.LinuxHealthProbe.ParseSystemdSpan(match.Groups["time"].Value) is { } time)
                result.TryAdd(match.Groups["unit"].Value, time);
        }

        return result;
    }

    internal static (StartupImpact Impact, TimeSpan? Delay) Impact(TimeSpan? time) => time switch
    {
        null => (StartupImpact.NotMeasured, null),
        { TotalSeconds: >= 3 } t => (StartupImpact.High, t),
        { TotalSeconds: >= 1 } t => (StartupImpact.Medium, t),
        { TotalMilliseconds: >= 200 } t => (StartupImpact.Low, t),
        var t => (StartupImpact.None, t),
    };

    /// <summary>Description= and ExecStart= of a unit file.</summary>
    private static (string? Description, string? Exec) ReadUnit(string path)
    {
        try
        {
            string? description = null, exec = null;
            foreach (var line in File.ReadLines(path))
            {
                if (description is null && line.StartsWith("Description=", StringComparison.Ordinal))
                    description = line[12..].Trim();
                else if (exec is null && line.StartsWith("ExecStart=", StringComparison.Ordinal) && line.Length > 10)
                    exec = line[10..].Trim();
            }

            return (description, exec);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    internal static bool IsOsName(string name, string? executable) =>
        OsPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        || executable?.StartsWith("/usr/libexec/", StringComparison.Ordinal) == true
        || executable?.StartsWith("/usr/lib/", StringComparison.Ordinal) == true;

    private static string? ResolveProgram(string program)
    {
        if (Path.IsPathRooted(program))
            return program;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, program)).FirstOrDefault(File.Exists);
    }

    private static List<string> Files(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.desktop").ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>"xdg:user:app.desktop", "unit:system:docker.service".</summary>
    internal readonly record struct EntryId(string Kind, string Scope, string Name)
    {
        public static string Format(string kind, string scope, string name) => $"{kind}:{scope}:{name}";

        public static EntryId Parse(string id)
        {
            var parts = id.Split(':', 3);
            if (parts.Length != 3 || parts[2].Contains('/', StringComparison.Ordinal) || parts[2].StartsWith('.'))
                throw new ArgumentException("Unknown startup entry.", nameof(id));
            return new EntryId(parts[0], parts[1], parts[2]);
        }
    }

    [GeneratedRegex(@"^\s*(?<time>(?:\d+(?:\.\d+)?(?:h|min|ms|us|µs|s)\s*)+)\s+(?<unit>\S+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BlameRegex();

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup entry '{Name}' set to {Enabled}.")]
    private partial void LogToggled(string name, bool enabled);
}
