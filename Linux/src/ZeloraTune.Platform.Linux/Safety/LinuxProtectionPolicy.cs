// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Safety;

/// <summary>
/// Hard-coded safety net for Linux. Sealed trees allow no deletion inside (the OS, package-managed files, kernel
/// interfaces, the user's keys and keyrings, the app's own data); anchors may be emptied but never removed themselves
/// (/, /home, the home folder, XDG folders, /tmp…). Paths are case-sensitive, as the file systems are.
/// </summary>
public sealed class LinuxProtectionPolicy : IPlatformProtectionPolicy
{
    /// <summary>System trees: owned by the package manager, the kernel or systemd.</summary>
    private static readonly string[] SealedSystemTrees =
    [
        "/bin", "/sbin", "/lib", "/lib32", "/lib64", "/libx32", "/usr", "/etc", "/boot", "/efi", "/proc", "/sys", "/dev",
        "/snap", "/var/lib", "/var/spool", "/var/mail", "/var/db", "/srv", "/root", "/lost+found", "/nix",
        "/gnu", "/sysroot", "/ostree", "/swapfile", "/swap.img",
    ];

    /// <summary>Inside the home folder: credentials, keyrings and encryption keys.</summary>
    private static readonly string[] SealedHomeTrees =
    [
        ".ssh", ".gnupg", ".pki", ".password-store", ".local/share/keyrings", ".local/share/kwalletd", ".config/kwalletrc",
        ".mozilla/firefox/profiles.ini", ".config/autostart/zeloratune.desktop", ".local/share/Trash/info",
    ];

    private static readonly string[] AnchorFolders =
    [
        "/", "/home", "/tmp", "/var", "/var/tmp", "/var/log", "/var/cache", "/var/crash", "/opt", "/media", "/mnt", "/run/media",
    ];

    private static readonly string[] HomeAnchors =
    [
        ".config", ".local", ".local/share", ".local/state", ".local/bin", ".cache", ".mozilla", ".var", ".var/app", "snap",
        ".local/share/Trash", ".local/share/Trash/files", ".config/autostart", ".config/systemd", ".config/systemd/user",
        ".local/share/applications", ".local/share/flatpak",
    ];

    private static readonly string[] DefaultUserFolders = ["Desktop", "Downloads", "Documents", "Music", "Pictures", "Videos", "Templates", "Public"];

    private static readonly string[] UserDirectoryNames = ["DESKTOP", "DOWNLOAD", "DOCUMENTS", "MUSIC", "PICTURES", "VIDEOS", "TEMPLATES", "PUBLICSHARE"];

    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.Ordinal)
    {
        "systemd", "init", "kthreadd", "Xorg", "Xwayland", "X", "gnome-shell", "gnome-session-binary", "gnome-session-ctl",
        "mutter", "kwin_wayland", "kwin_x11", "kwin_wayland_wrapper", "plasmashell", "ksmserver", "kded5", "kded6",
        "cinnamon", "cinnamon-session", "cinnamon-session-binary", "muffin", "xfwm4", "xfce4-session", "xfce4-panel",
        "xfdesktop", "mate-session", "marco", "budgie-wm", "sway", "Hyprland", "labwc", "wayfire", "weston",
        "gdm", "gdm3", "gdm-session-worker", "sddm", "sddm-helper", "lightdm", "greetd",
        "dbus-daemon", "dbus-broker", "dbus-broker-launch", "pipewire", "pipewire-pulse", "wireplumber", "pulseaudio",
        "NetworkManager", "wpa_supplicant", "iwd", "polkitd", "polkit-agent-helper-1", "sshd", "login", "agetty",
        "udisksd", "upowerd", "accounts-daemon", "bluetoothd", "rtkit-daemon", "at-spi-bus-launcher", "at-spi2-registryd",
        "ibus-daemon", "fcitx5", "xdg-desktop-portal", "xdg-desktop-portal-gnome", "xdg-desktop-portal-kde",
        "xdg-desktop-portal-gtk", "xdg-document-portal", "xdg-permission-store", "gvfsd", "gnome-keyring-daemon",
        "kwalletd5", "kwalletd6", "auditd", "firewalld", "ufw", "apparmor", "containerd", "dockerd", "snapd",
        "packagekitd", "apt", "apt-get", "dpkg", "dnf", "dnf5", "rpm", "pacman", "zypper", "flatpak", "ZeloraTune",
        "zeloratune", "zeloratune-helper",
    };

    private readonly string[] _sealedTrees;
    private readonly HashSet<string> _anchors;

    public LinuxProtectionPolicy(IAppPaths paths)
        : this(paths, XdgDirectories.Current)
    {
    }

    internal LinuxProtectionPolicy(IAppPaths paths, XdgDirectories xdg)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(xdg);
        var home = xdg.Home;

        _sealedTrees =
        [
            .. SealedSystemTrees,
            .. SealedHomeTrees.Select(p => Path.Combine(home, p)),
            Normalize(AppContext.BaseDirectory),
            paths.DataDirectory,
            paths.QuarantineDirectory,
            paths.ProtectedDataDirectory,
        ];
        _sealedTrees = _sealedTrees.Select(Normalize).Distinct(StringComparer.Ordinal).ToArray();

        var anchors = new List<string>(AnchorFolders)
        {
            home,
            xdg.Config,
            xdg.Data,
            xdg.Cache,
            xdg.State,
            Path.GetTempPath(),
        };
        anchors.AddRange(HomeAnchors.Select(p => Path.Combine(home, p)));
        anchors.AddRange(UserDirectoryNames.Select(xdg.UserDirectory).OfType<string>());
        anchors.AddRange(DefaultUserFolders.Select(p => Path.Combine(home, p)));
        anchors.AddRange(EnumerateHomes());
        _anchors = anchors.Select(Normalize).ToHashSet(StringComparer.Ordinal);
    }

    public bool IsProtectedPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !Path.IsPathRooted(fullPath))
            return true;
        var path = Normalize(fullPath);
        if (_anchors.Contains(path))
            return true;
        // /run is runtime state (systemd, dbus, user sessions) — except removable media mounted below /run/media.
        if (IsSameOrInside(path, "/run") && !IsInside(path, "/run/media"))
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
        if (IsSameOrInside("/run", path))
            return true;
        return _sealedTrees.Concat(_anchors).Any(p => p.Length > path.Length && IsSameOrInside(p, path));
    }

    public bool IsCriticalProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return true;
        var name = Path.GetFileName(processName);
        return CriticalProcesses.Contains(name)
            || name.StartsWith("systemd-", StringComparison.Ordinal)
            || name.StartsWith("kworker", StringComparison.Ordinal)
            || name.StartsWith("ksoftirqd", StringComparison.Ordinal)
            || string.Equals(name, Environment.ProcessPath is { } self ? Path.GetFileName(self) : null, StringComparison.Ordinal);
    }

    /// <summary>There is no registry on Linux: nothing to protect, and nothing will ever be asked.</summary>
    public bool IsProtectedRegistryKey(string keyPath) => false;

    public bool IsProtectedRegistryValue(string keyPath, string? valueName) => false;

    internal static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 1 ? full.TrimEnd('/') : full;
    }

    private static bool IsSameOrInside(string path, string parent)
    {
        if (parent == "/")
            return true;
        return path.Length == parent.Length
            ? string.Equals(path, parent, StringComparison.Ordinal)
            : path.Length > parent.Length && path[parent.Length] == '/' && path.StartsWith(parent, StringComparison.Ordinal);
    }

    private static bool IsInside(string path, string parent) => path.Length > parent.Length && IsSameOrInside(path, parent);

    private static List<string> EnumerateHomes()
    {
        try
        {
            return Directory.Exists("/home")
                ? Directory.EnumerateDirectories("/home", "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
