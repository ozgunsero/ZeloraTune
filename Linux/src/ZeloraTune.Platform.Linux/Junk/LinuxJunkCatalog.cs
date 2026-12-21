// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Junk;

/// <summary>Where a category's files are found.</summary>
/// <param name="Root">Folder to scan.</param>
/// <param name="Pattern">File name pattern.</param>
/// <param name="Recursive">Include sub-folders.</param>
/// <param name="WholeDirectory">The root itself is one item instead of its files.</param>
/// <param name="Filter">Extra file filter (e.g. minimum age for logs).</param>
/// <param name="OwnedOnly">Only the user's own files (shared, sticky folders such as /tmp: other users' files are theirs).</param>
internal sealed record JunkSource(string Root, string Pattern = "*", bool Recursive = true, bool WholeDirectory = false, Func<FileInfo, bool>? Filter = null, bool OwnedOnly = false);

/// <summary>How a category is cleaned when it is not deleted file by file.</summary>
internal enum NativeCleanup
{
    None,

    /// <summary>The desktop trash (home and every mounted volume), emptied per the freedesktop spec.</summary>
    Trash,

    /// <summary>systemd journal: <c>journalctl --vacuum-time</c> (root).</summary>
    Journal,

    /// <summary>Downloaded packages of apt/dnf/pacman/zypper (root).</summary>
    PackageCache,

    /// <summary>Packages installed only as dependencies and no longer needed (root).</summary>
    OrphanPackages,

    /// <summary>Disabled snap revisions kept for rollback (root).</summary>
    SnapRevisions,

    /// <summary>Flatpak runtimes no application uses any more (user installation directly, system one as root).</summary>
    FlatpakUnused,

    /// <summary>systemd-coredump and apport crash files (root).</summary>
    CrashDumps,
}

/// <summary>A category plus everything the scanner needs to find and safely clean it.</summary>
internal sealed record JunkDefinition(
    JunkCategory Category,
    IReadOnlyList<JunkSource> Sources,
    bool IsTemporary = false,
    string? BrowserProcess = null,
    string? BrowserName = null,
    NativeCleanup Native = NativeCleanup.None);

/// <summary>Detected browser with its profiles' settings and cache folders.</summary>
internal sealed record BrowserInstall(
    string Id,
    string Name,
    string Process,
    IReadOnlyList<(string Name, string Config, string Cache)> Profiles,
    string? UserDataRoot,
    BrowserEngine Engine = BrowserEngine.Chromium);

internal enum BrowserEngine
{
    Chromium,
    Gecko,
}

/// <summary>Locations the catalog is built from (injectable for tests).</summary>
public sealed record LinuxJunkLocations(XdgDirectories Xdg, string TempDirectory, PackageManagerKind PackageManager, bool HasSnap, bool HasFlatpak)
{
    public static LinuxJunkLocations FromEnvironment()
    {
        var distribution = LinuxDistribution.Current;
        return new LinuxJunkLocations(XdgDirectories.Current, Path.GetTempPath(), distribution.PackageManager, LinuxDistribution.HasSnap, LinuxDistribution.HasFlatpak);
    }
}

/// <summary>
/// The catalog of cleanable locations on Linux: XDG caches, the trash, browser caches (native, Flatpak and Snap
/// installs), developer caches, and — through the root helper — the package manager's cache, unneeded dependency
/// packages, the systemd journal, crash dumps, old snap revisions and unused Flatpak runtimes. Passwords and
/// bookmarks have their own categories, offered only when the user turns off the matching "never touch" setting.
/// </summary>
internal static class LinuxJunkCatalog
{
    private static readonly TimeSpan LogMinimumAge = TimeSpan.FromDays(7);

    private static readonly string[] ChromiumCache = ["Cache", "Media Cache"];
    private static readonly string[] ChromiumCodeCache = ["Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "Service Worker/CacheStorage", "Service Worker/ScriptCache"];
    private static readonly string[] ChromiumUserDataCaches = ["ShaderCache", "GrShaderCache", "GraphiteDawnCache"];
    private static readonly string[] ChromiumCookies = ["Network/Cookies", "Network/Cookies-journal", "Cookies", "Cookies-journal"];
    private static readonly string[] ChromiumHistoryFiles = ["History", "History-journal", "Visited Links", "Top Sites", "Top Sites-journal", "Shortcuts", "Shortcuts-journal", "Network Action Predictor", "Network Action Predictor-journal", "Current Session", "Current Tabs", "Last Session", "Last Tabs"];
    private static readonly string[] ChromiumPasswords = ["Login Data", "Login Data-journal", "Login Data For Account", "Login Data For Account-journal"];
    private static readonly string[] ChromiumBookmarks = ["Bookmarks", "Bookmarks.bak"];
    private static readonly string[] FirefoxCache = ["cache2", "startupCache", "thumbnails", "jumpListCache"];

    public static IReadOnlyList<JunkDefinition> Build(LinuxJunkLocations at)
    {
        var xdg = at.Xdg;
        var home = xdg.Home;
        var list = new List<JunkDefinition>
        {
            System("system.user-temp", "LinuxUserTemp", JunkRisk.Safe, true, false,
                [new(at.TempDirectory, OwnedOnly: true), new("/var/tmp", OwnedOnly: true)], temporary: true),
            Native("system.recycle-bin", "LinuxTrash", JunkRisk.Moderate, false, false, NativeCleanup.Trash),
            System("system.thumbnail-cache", "LinuxThumbnails", JunkRisk.Safe, true, false, [new(Path.Combine(xdg.Cache, "thumbnails"))]),
            System("system.font-cache", "LinuxFontCache", JunkRisk.Safe, false, false, [new(Path.Combine(xdg.Cache, "fontconfig"))]),
            System("system.shader-cache", "ShaderCache", JunkRisk.Safe, true, false,
            [
                new(Path.Combine(xdg.Cache, "mesa_shader_cache")),
                new(Path.Combine(xdg.Cache, "mesa_shader_cache_db")),
                new(Path.Combine(xdg.Cache, "radv_builtin_shaders")),
                new(Path.Combine(xdg.Cache, "nvidia", "GLCache")),
                new(Path.Combine(home, ".nv", "GLCache")),
                new(Path.Combine(home, ".nv", "ComputeCache")),
            ]),
            Native("system.journal", "Journal", JunkRisk.Moderate, false, true, NativeCleanup.Journal),
            Native("system.memory-dumps", "CoreDumps", JunkRisk.Safe, true, true, NativeCleanup.CrashDumps),

            App("app.logs", JunkGroup.Application, "LinuxAppLogs", JunkRisk.Moderate, false,
            [
                new(home, ".xsession-errors.old", Recursive: false),
                new(Path.Combine(xdg.Data, "xorg"), "*.log.old", Recursive: false),
                .. LogFolders(xdg.State),
                .. LogFolders(xdg.Config),
            ]),
            App("app.crash-dumps", JunkGroup.Application, "LinuxCrashReports", JunkRisk.Safe, true,
            [
                new(Path.Combine(xdg.Cache, "abrt")),
                new(Path.Combine(xdg.Data, "apport")),
                new(Path.Combine(xdg.Cache, "sentry")),
            ]),

            App("dev.npm", JunkGroup.Developer, "NpmCache", JunkRisk.Safe, true, [new(Path.Combine(home, ".npm", "_cacache"))]),
            App("dev.yarn", JunkGroup.Developer, "YarnCache", JunkRisk.Safe, true, [new(Path.Combine(xdg.Cache, "yarn")), new(Path.Combine(home, ".yarn", "berry", "cache"))]),
            App("dev.pip", JunkGroup.Developer, "PipCache", JunkRisk.Safe, true, [new(Path.Combine(xdg.Cache, "pip")), new(Path.Combine(xdg.Cache, "uv"))]),
            App("dev.nuget", JunkGroup.Developer, "LinuxNuGetCache", JunkRisk.Safe, true,
            [
                new(Path.Combine(xdg.Data, "NuGet", "http-cache")),
                new(Path.Combine(xdg.Data, "NuGet", "v3-cache")),
                new(Path.Combine(xdg.Data, "NuGet", "plugins-cache")),
            ]),
            App("dev.go", JunkGroup.Developer, "GoCache", JunkRisk.Safe, true, [new(Path.Combine(xdg.Cache, "go-build"))]),
            App("dev.cargo", JunkGroup.Developer, "CargoCache", JunkRisk.Safe, true,
            [
                new(Path.Combine(home, ".cargo", "registry", "cache")),
                new(Path.Combine(home, ".cargo", "git", "checkouts")),
            ]),
        };

        // Package-manager categories only exist where that manager does.
        if (at.PackageManager != PackageManagerKind.None)
        {
            list.Insert(6, Native("system.package-cache", "PackageCache", JunkRisk.Safe, true, true, NativeCleanup.PackageCache));
            list.Insert(7, Native("system.orphan-packages", "OrphanPackages", JunkRisk.High, false, true, NativeCleanup.OrphanPackages));
        }

        if (at.HasSnap)
            list.Add(Native("system.snap-revisions", "SnapRevisions", JunkRisk.Safe, true, true, NativeCleanup.SnapRevisions));
        if (at.HasFlatpak)
            list.Add(Native("system.flatpak-unused", "FlatpakUnused", JunkRisk.Safe, true, false, NativeCleanup.FlatpakUnused));

        foreach (var browser in DetectBrowsers(at))
            list.AddRange(BrowserCategories(browser));
        return list;
    }

    // ---------- browsers ----------

    /// <summary>Chromium family: id, name, process, config folder below ~/.config (cache: same name below ~/.cache).</summary>
    private static readonly (string Id, string Name, string Process, string Folder)[] ChromiumBrowsers =
    [
        ("chrome", "Google Chrome", "chrome", "google-chrome"),
        ("chrome-beta", "Google Chrome Beta", "chrome", "google-chrome-beta"),
        ("chrome-dev", "Google Chrome Dev", "chrome", "google-chrome-unstable"),
        ("chromium", "Chromium", "chromium", "chromium"),
        ("edge", "Microsoft Edge", "msedge", "microsoft-edge"),
        ("edge-beta", "Microsoft Edge Beta", "msedge", "microsoft-edge-beta"),
        ("edge-dev", "Microsoft Edge Dev", "msedge", "microsoft-edge-dev"),
        ("brave", "Brave", "brave", "BraveSoftware/Brave-Browser"),
        ("brave-beta", "Brave Beta", "brave", "BraveSoftware/Brave-Browser-Beta"),
        ("brave-nightly", "Brave Nightly", "brave", "BraveSoftware/Brave-Browser-Nightly"),
        ("vivaldi", "Vivaldi", "vivaldi-bin", "vivaldi"),
        ("vivaldi-snapshot", "Vivaldi Snapshot", "vivaldi-bin", "vivaldi-snapshot"),
        ("opera", "Opera", "opera", "opera"),
        ("opera-beta", "Opera Beta", "opera", "opera-beta"),
        ("opera-dev", "Opera Developer", "opera", "opera-developer"),
        ("yandex", "Yandex Browser", "yandex_browser", "yandex-browser"),
        ("thorium", "Thorium", "thorium", "thorium"),
    ];

    /// <summary>Flatpak builds: id suffix, name, process, Flatpak app id, folder below the sandbox's config/cache.</summary>
    private static readonly (string Id, string Name, string Process, string AppId, string Folder)[] FlatpakChromium =
    [
        ("chrome-flatpak", "Google Chrome (Flatpak)", "chrome", "com.google.Chrome", "google-chrome"),
        ("chromium-flatpak", "Chromium (Flatpak)", "chromium", "org.chromium.Chromium", "chromium"),
        ("ungoogled-flatpak", "Ungoogled Chromium (Flatpak)", "chromium", "io.github.ungoogled_software.ungoogled_chromium", "chromium"),
        ("edge-flatpak", "Microsoft Edge (Flatpak)", "msedge", "com.microsoft.Edge", "microsoft-edge"),
        ("brave-flatpak", "Brave (Flatpak)", "brave", "com.brave.Browser", "BraveSoftware/Brave-Browser"),
        ("vivaldi-flatpak", "Vivaldi (Flatpak)", "vivaldi-bin", "com.vivaldi.Vivaldi", "vivaldi"),
        ("opera-flatpak", "Opera (Flatpak)", "opera", "com.opera.Opera", "opera"),
    ];

    /// <summary>Gecko family: id, name, process, profile roots (settings), cache root.</summary>
    private static IEnumerable<(string Id, string Name, string Process, string[] ProfileRoots, string CacheRoot)> GeckoBrowsers(XdgDirectories xdg)
    {
        var home = xdg.Home;
        var flatpak = Path.Combine(home, ".var", "app", "org.mozilla.firefox");
        var snap = Path.Combine(home, "snap", "firefox", "common");
        yield return ("firefox", "Mozilla Firefox", "firefox",
            [Path.Combine(home, ".mozilla", "firefox"), Path.Combine(xdg.Config, "mozilla", "firefox")], Path.Combine(xdg.Cache, "mozilla", "firefox"));
        yield return ("firefox-snap", "Mozilla Firefox (Snap)", "firefox",
            [Path.Combine(snap, ".mozilla", "firefox")], Path.Combine(snap, ".cache", "mozilla", "firefox"));
        yield return ("firefox-flatpak", "Mozilla Firefox (Flatpak)", "firefox",
            [Path.Combine(flatpak, ".mozilla", "firefox"), Path.Combine(flatpak, "config", "mozilla", "firefox")], Path.Combine(flatpak, "cache", "mozilla", "firefox"));
        yield return ("librewolf", "LibreWolf", "librewolf", [Path.Combine(home, ".librewolf")], Path.Combine(xdg.Cache, "librewolf"));
        yield return ("librewolf-flatpak", "LibreWolf (Flatpak)", "librewolf",
            [Path.Combine(home, ".var", "app", "io.gitlab.librewolf-community", ".librewolf")], Path.Combine(home, ".var", "app", "io.gitlab.librewolf-community", "cache", "librewolf"));
        yield return ("floorp", "Floorp", "floorp", [Path.Combine(home, ".floorp")], Path.Combine(xdg.Cache, "floorp"));
        yield return ("waterfox", "Waterfox", "waterfox", [Path.Combine(home, ".waterfox")], Path.Combine(xdg.Cache, "waterfox"));
        yield return ("zen", "Zen Browser", "zen", [Path.Combine(home, ".zen")], Path.Combine(xdg.Cache, "zen"));
        yield return ("zen-flatpak", "Zen Browser (Flatpak)", "zen",
            [Path.Combine(home, ".var", "app", "app.zen_browser.zen", ".zen")], Path.Combine(home, ".var", "app", "app.zen_browser.zen", "cache", "zen"));
    }

    public static IReadOnlyList<BrowserInstall> DetectBrowsers(LinuxJunkLocations at)
    {
        var xdg = at.Xdg;
        var browsers = new List<BrowserInstall>();
        foreach (var (id, name, process, folder) in ChromiumBrowsers)
            AddChromium(browsers, id, name, process, Path.Combine(xdg.Config, folder), Path.Combine(xdg.Cache, folder));
        foreach (var (id, name, process, appId, folder) in FlatpakChromium)
        {
            var sandbox = Path.Combine(xdg.Home, ".var", "app", appId);
            AddChromium(browsers, id, name, process, Path.Combine(sandbox, "config", folder), Path.Combine(sandbox, "cache", folder));
        }

        // Ubuntu's Chromium snap.
        var chromiumSnap = Path.Combine(xdg.Home, "snap", "chromium", "common");
        AddChromium(browsers, "chromium-snap", "Chromium (Snap)", "chrome", Path.Combine(chromiumSnap, "chromium"), Path.Combine(chromiumSnap, ".cache", "chromium"));

        foreach (var (id, name, process, roots, cacheRoot) in GeckoBrowsers(xdg))
            AddGecko(browsers, id, name, process, roots, cacheRoot);
        return browsers;
    }

    private static void AddChromium(List<BrowserInstall> browsers, string id, string name, string process, string config, string cache)
    {
        if (!Directory.Exists(config))
            return;
        var profiles = SafeDirectories(config)
            .Where(d => File.Exists(Path.Combine(d, "Preferences")))
            .Select(d => (Path.GetFileName(d), d, Path.Combine(cache, Path.GetFileName(d))))
            .ToList();
        if (profiles.Count > 0)
            browsers.Add(new BrowserInstall(id, name, process, profiles, config));
    }

    private static void AddGecko(List<BrowserInstall> browsers, string id, string name, string process, string[] profileRoots, string cacheRoot)
    {
        var profiles = new List<(string Name, string Config, string Cache)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in profileRoots.Where(Directory.Exists))
        {
            foreach (var dir in SafeDirectories(root).Where(d => File.Exists(Path.Combine(d, "prefs.js")) || File.Exists(Path.Combine(d, "times.json"))))
            {
                var profile = Path.GetFileName(dir);
                if (seen.Add(profile))
                    profiles.Add((profile, dir, Path.Combine(cacheRoot, profile)));
            }
        }

        if (profiles.Count > 0)
            browsers.Add(new BrowserInstall(id, name, process, profiles, UserDataRoot: null, Engine: BrowserEngine.Gecko));
    }

    private static IEnumerable<JunkDefinition> BrowserCategories(BrowserInstall browser)
    {
        var name = browser.Name;

        JunkDefinition Category(string suffix, string key, JunkRisk risk, bool byDefault, IEnumerable<JunkSource> sources) =>
            new(new JunkCategory(
                    $"browser.{browser.Id}.{suffix}",
                    JunkGroup.Browser,
                    new LocalizedMessage($"Junk.Category.{key}.Name", name),
                    new LocalizedMessage($"Junk.Category.{key}.Description", name),
                    risk,
                    byDefault,
                    RequiresElevation: false),
                sources.ToArray(),
                BrowserProcess: browser.Process,
                BrowserName: name);

        if (browser.Engine == BrowserEngine.Gecko)
        {
            // Firefox keeps its cache below ~/.cache and a few caches inside the profile itself.
            yield return Category("cache", "BrowserCache", JunkRisk.Safe, true,
                browser.Profiles.SelectMany(p => FirefoxCache.SelectMany(f => new[] { new JunkSource(Path.Combine(p.Cache, f)), new JunkSource(Path.Combine(p.Config, f)) })));
            yield return Category("cookies", "BrowserCookies", JunkRisk.High, true,
                browser.Profiles.SelectMany(p => Files(p.Config, "cookies.sqlite", "cookies.sqlite-wal", "cookies.sqlite-shm")));
            yield return Category("history", "BrowserSessions", JunkRisk.Moderate, true,
                browser.Profiles.SelectMany(p => Files(p.Config, "sessionstore.jsonlz4").Append(new JunkSource(Path.Combine(p.Config, "sessionstore-backups")))));
            yield return Category("passwords", "BrowserPasswords", JunkRisk.High, false,
                browser.Profiles.SelectMany(p => Files(p.Config, "logins.json", "logins-backup.json")));
            yield break;
        }

        IEnumerable<JunkSource> InProfiles(string[] folders) =>
            browser.Profiles.SelectMany(p => new[] { p.Cache, p.Config }.Distinct(StringComparer.Ordinal))
                .SelectMany(profile => folders.Select(f => new JunkSource(Path.Combine(profile, f))));

        yield return Category("cache", "BrowserCache", JunkRisk.Safe, true, InProfiles(ChromiumCache));
        yield return Category("code-cache", "BrowserCodeCache", JunkRisk.Safe, true,
            InProfiles(ChromiumCodeCache)
                .Concat(browser.UserDataRoot is { } root ? ChromiumUserDataCaches.Select(f => new JunkSource(Path.Combine(root, f))) : []));
        yield return Category("cookies", "BrowserCookies", JunkRisk.High, true, browser.Profiles.SelectMany(p => Files(p.Config, ChromiumCookies)));
        yield return Category("history", "BrowserSessions", JunkRisk.Moderate, true,
            browser.Profiles.SelectMany(p => Files(p.Config, ChromiumHistoryFiles).Append(new JunkSource(Path.Combine(p.Config, "Sessions")))));
        yield return Category("passwords", "BrowserPasswords", JunkRisk.High, false, browser.Profiles.SelectMany(p => Files(p.Config, ChromiumPasswords)));
        yield return Category("bookmarks", "BrowserBookmarks", JunkRisk.High, false, browser.Profiles.SelectMany(p => Files(p.Config, ChromiumBookmarks)));
    }

    /// <summary>Exact files inside a folder (relative names may include one sub-folder).</summary>
    private static IEnumerable<JunkSource> Files(string folder, params string[] relativeFiles) =>
        relativeFiles.Select(f =>
        {
            var full = Path.Combine(folder, f);
            return new JunkSource(Path.GetDirectoryName(full)!, Path.GetFileName(full), Recursive: false);
        });

    // ---------- helpers ----------

    private static JunkDefinition System(string id, string key, JunkRisk risk, bool byDefault, bool elevation, JunkSource[] sources, bool temporary = false) =>
        new(new JunkCategory(id, JunkGroup.System, new LocalizedMessage($"Junk.Category.{key}.Name"), new LocalizedMessage($"Junk.Category.{key}.Description"), risk, byDefault, elevation),
            sources, temporary);

    /// <summary>
    /// Cleaned by a tool (or the trash spec), never file by file: "system managed", so the protected folders behind it
    /// stay untouchable for every other deletion path.
    /// </summary>
    private static JunkDefinition Native(string id, string key, JunkRisk risk, bool byDefault, bool elevation, NativeCleanup native) =>
        new(new JunkCategory(id, JunkGroup.System, new LocalizedMessage($"Junk.Category.{key}.Name"), new LocalizedMessage($"Junk.Category.{key}.Description"), risk, byDefault, elevation, SystemManaged: true),
            [], Native: native);

    private static JunkDefinition App(string id, JunkGroup group, string key, JunkRisk risk, bool byDefault, JunkSource[] sources) =>
        new(new JunkCategory(id, group, new LocalizedMessage($"Junk.Category.{key}.Name"), new LocalizedMessage($"Junk.Category.{key}.Description"), risk, byDefault, RequiresElevation: false),
            sources);

    /// <summary>"log"/"logs" folders of applications (one level below the root), *.log files older than a week.</summary>
    private static IEnumerable<JunkSource> LogFolders(string root)
    {
        static bool OldLog(FileInfo f) =>
            DateTime.UtcNow - f.LastWriteTimeUtc > LogMinimumAge
            && (f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) || f.Name.Contains(".log.", StringComparison.OrdinalIgnoreCase));

        foreach (var app in SafeDirectories(root))
        {
            foreach (var logs in SafeDirectories(app).Where(d => Path.GetFileName(d) is "log" or "logs" or "Logs"))
                yield return new JunkSource(logs, "*", Recursive: true, Filter: OldLog);
        }
    }

    internal static List<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? Directory.EnumerateDirectories(path, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
