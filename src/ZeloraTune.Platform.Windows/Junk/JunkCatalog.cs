// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.Junk;

/// <summary>Where a category's files are found.</summary>
/// <param name="Root">Folder to scan.</param>
/// <param name="Pattern">File name pattern (Win32 wildcard).</param>
/// <param name="Recursive">Include sub-folders.</param>
/// <param name="WholeDirectory">The root itself is one item (e.g. Windows.old) instead of its files.</param>
/// <param name="Filter">Extra file filter (e.g. minimum age for logs).</param>
internal sealed record JunkSource(string Root, string Pattern = "*", bool Recursive = true, bool WholeDirectory = false, Func<FileInfo, bool>? Filter = null);

/// <summary>How a category is removed when it is not deleted file by file.</summary>
internal enum NativeCleanup
{
    None,

    /// <summary>Disk Cleanup's unattended mode (previous Windows installations).</summary>
    DiskCleanup,

    /// <summary>The shell's "Empty Recycle Bin" (all drives of the current user).</summary>
    RecycleBin,
}

/// <summary>A category plus everything the scanner needs to find and safely clean it.</summary>
internal sealed record JunkDefinition(
    JunkCategory Category,
    IReadOnlyList<JunkSource> Sources,
    bool IsTemporary = false,
    IReadOnlyList<string>? ServicesToStop = null,
    string? BrowserProcess = null,
    string? BrowserName = null,
    NativeCleanup Native = NativeCleanup.None);

/// <summary>Detected browser with its profiles' roaming (settings) and local (cache) folders.</summary>
/// <param name="Id">Category id part ("chrome", "opera-gx"…).</param>
/// <param name="Name">Display name.</param>
/// <param name="Process">Process name (to warn that its files are locked while it runs).</param>
/// <param name="Profiles">Profiles: name, settings folder, cache folder (the same folder for most Chromium browsers).</param>
/// <param name="UserDataRoot">Chromium "User Data" folder with browser-wide shader caches.</param>
/// <param name="ExtraCacheFolders">Browser-wide cache folders outside the profiles (Opera's "System Cache").</param>
/// <param name="Engine">Chromium or Gecko: which files are cache, cookies, history…</param>
internal sealed record BrowserInstall(
    string Id,
    string Name,
    string Process,
    IReadOnlyList<(string Name, string Roaming, string Local)> Profiles,
    string? UserDataRoot,
    IReadOnlyList<string>? ExtraCacheFolders = null,
    BrowserEngine Engine = BrowserEngine.Chromium);

internal enum BrowserEngine
{
    Chromium,
    Gecko,
}

/// <summary>
/// The catalog of cleanable locations on Windows. Paths only ever point at caches, temp data, logs and dumps that the
/// OS or the owning application regenerates. Passwords and bookmarks have their own categories, which are offered only
/// when the user turns off the matching "never touch" setting.
/// </summary>
internal static class JunkCatalog
{
    private static readonly TimeSpan LogMinimumAge = TimeSpan.FromDays(7);

    private static readonly string[] ChromiumCache = ["Cache", "Media Cache", "System Cache"];
    private static readonly string[] ChromiumCodeCache = ["Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache"];
    private static readonly string[] ChromiumUserDataCaches = ["ShaderCache", "GrShaderCache", "GraphiteDawnCache"];
    private static readonly string[] ChromiumCookies = [@"Network\Cookies", @"Network\Cookies-journal", "Cookies", "Cookies-journal"];
    private static readonly string[] ChromiumHistoryFiles = ["History", "History-journal", "Visited Links", "Top Sites", "Top Sites-journal", "Shortcuts", "Shortcuts-journal", "Network Action Predictor", "Network Action Predictor-journal", "Current Session", "Current Tabs", "Last Session", "Last Tabs"];
    private static readonly string[] ChromiumPasswords = ["Login Data", "Login Data-journal", "Login Data For Account", "Login Data For Account-journal"];
    private static readonly string[] ChromiumBookmarks = ["Bookmarks", "Bookmarks.bak"];
    private static readonly string[] FirefoxCache = ["cache2", "startupCache", "thumbnails"];

    public static IReadOnlyList<JunkDefinition> Build(JunkLocations at)
    {
        var windows = at.WindowsDirectory;
        var list = new List<JunkDefinition>
        {
            System("system.user-temp", "UserTemp", JunkRisk.Safe, true, false, [new(at.UserTemp)], temporary: true),
            System("system.windows-temp", "WindowsTemp", JunkRisk.Safe, true, true, [new(Path.Combine(windows, "Temp"))], temporary: true),
            System("system.prefetch","Prefetch", JunkRisk.Moderate, false, true, [new(Path.Combine(windows, "Prefetch"), "*.pf", Recursive: false)]),
            System("system.update-cache", "UpdateCache", JunkRisk.Moderate, false, true,
                [new(Path.Combine(windows, "SoftwareDistribution", "Download"))], services: ["wuauserv", "bits"]),
            System("system.memory-dumps", "MemoryDumps", JunkRisk.Safe, true, true,
            [
                new(windows, "MEMORY.DMP", Recursive: false),
                new(Path.Combine(windows, "Minidump"), "*.dmp", Recursive: false),
                new(Path.Combine(windows, "LiveKernelReports"), "*.dmp"),
            ]),
            System("system.error-reports", "ErrorReports", JunkRisk.Safe, true, false,
            [
                new(Path.Combine(at.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive")),
                new(Path.Combine(at.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue")),
                new(Path.Combine(at.ProgramData, "Microsoft", "Windows", "WER", "Temp")),
                new(Path.Combine(at.LocalAppData, "Microsoft", "Windows", "WER", "ReportArchive")),
                new(Path.Combine(at.LocalAppData, "Microsoft", "Windows", "WER", "ReportQueue")),
            ]),
            System("system.thumbnail-cache", "ThumbnailCache", JunkRisk.Moderate, false, false,
                [new(Path.Combine(at.LocalAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", Recursive: false)]),
            System("system.font-cache", "FontCache", JunkRisk.Moderate, false, true,
                [new(Path.Combine(windows, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache"), "*.dat", Recursive: false)],
                services: ["FontCache"]),
            System("system.delivery-optimization", "DeliveryOptimization", JunkRisk.Safe, true, true,
                [new(Path.Combine(windows, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"))],
                services: ["DoSvc"]),
            System("system.windows-old", "WindowsOld", JunkRisk.High, false, true,
                [new(Path.Combine(at.SystemDrive, "Windows.old"), WholeDirectory: true)], native: NativeCleanup.DiskCleanup),

            App("app.logs", JunkGroup.Application, "AppLogs", JunkRisk.Moderate, false,
                [.. LogFolders(at.LocalAppData), .. LogFolders(at.ProgramData)]),
            App("app.crash-dumps", JunkGroup.Application, "AppCrashDumps", JunkRisk.Safe, true,
                [new(Path.Combine(at.LocalAppData, "CrashDumps"), "*.dmp", Recursive: false)]),

            App("dev.npm", JunkGroup.Developer, "NpmCache", JunkRisk.Safe, true, [new(Path.Combine(at.LocalAppData, "npm-cache"))]),
            App("dev.nuget", JunkGroup.Developer, "NuGetCache", JunkRisk.Safe, true,
            [
                new(Path.Combine(at.LocalAppData, "NuGet", "v3-cache")),
                new(Path.Combine(at.LocalAppData, "NuGet", "plugins-cache")),
            ]),
            App("dev.pip", JunkGroup.Developer, "PipCache", JunkRisk.Safe, true, [new(Path.Combine(at.LocalAppData, "pip", "Cache"))]),
        };

        list.InsertRange(2, RecycleBinCategory(at)); // after the temp folders

        foreach (var browser in DetectBrowsers(at))
            list.AddRange(BrowserCategories(browser));

        // Internet Explorer and the legacy Edge/WebBrowser control share the WinINet cache.
        var inetCache = Path.Combine(at.LocalAppData, "Microsoft", "Windows", "INetCache");
        if (Directory.Exists(inetCache))
        {
            list.Add(new JunkDefinition(
                new JunkCategory("browser.ie.cache", JunkGroup.Browser,
                    new LocalizedMessage("Junk.Category.BrowserCache.Name", "Internet Explorer"),
                    new LocalizedMessage("Junk.Category.InternetCache.Description"),
                    JunkRisk.Safe, true, RequiresElevation: false),
                [new JunkSource(inetCache)],
                BrowserProcess: "iexplore",
                BrowserName: "Internet Explorer"));
        }

        return list;
    }

    // ---------- browsers ----------

    /// <summary>Chromium-based browsers: id, name, process, "User Data" folder below %LOCALAPPDATA%.</summary>
    private static readonly (string Id, string Name, string Process, string[] UserData)[] ChromiumBrowsers =
    [
        ("chrome", "Google Chrome", "chrome", ["Google", "Chrome", "User Data"]),
        ("chrome-beta", "Google Chrome Beta", "chrome", ["Google", "Chrome Beta", "User Data"]),
        ("chrome-dev", "Google Chrome Dev", "chrome", ["Google", "Chrome Dev", "User Data"]),
        ("chrome-canary", "Google Chrome Canary", "chrome", ["Google", "Chrome SxS", "User Data"]),
        ("chromium", "Chromium", "chrome", ["Chromium", "User Data"]),
        ("edge", "Microsoft Edge", "msedge", ["Microsoft", "Edge", "User Data"]),
        ("edge-beta", "Microsoft Edge Beta", "msedge", ["Microsoft", "Edge Beta", "User Data"]),
        ("edge-dev", "Microsoft Edge Dev", "msedge", ["Microsoft", "Edge Dev", "User Data"]),
        ("edge-canary", "Microsoft Edge Canary", "msedge", ["Microsoft", "Edge SxS", "User Data"]),
        ("brave", "Brave", "brave", ["BraveSoftware", "Brave-Browser", "User Data"]),
        ("brave-beta", "Brave Beta", "brave", ["BraveSoftware", "Brave-Browser-Beta", "User Data"]),
        ("brave-nightly", "Brave Nightly", "brave", ["BraveSoftware", "Brave-Browser-Nightly", "User Data"]),
        ("vivaldi", "Vivaldi", "vivaldi", ["Vivaldi", "User Data"]),
        ("yandex", "Yandex Browser", "browser", ["Yandex", "YandexBrowser", "User Data"]),
        ("whale", "Naver Whale", "whale", ["Naver", "Naver Whale", "User Data"]),
        ("coccoc", "Cốc Cốc", "browser", ["CocCoc", "Browser", "User Data"]),
        ("epic", "Epic Privacy Browser", "epic", ["Epic Privacy Browser", "User Data"]),
        ("comodo-dragon", "Comodo Dragon", "dragon", ["Comodo", "Dragon", "User Data"]),
        ("cent", "Cent Browser", "chrome", ["CentBrowser", "User Data"]),
        ("iridium", "Iridium", "iridium", ["Iridium", "User Data"]),
        ("slimjet", "Slimjet", "slimjet", ["Slimjet", "User Data"]),
        ("360chrome", "360 Chrome", "360chrome", ["360Chrome", "Chrome", "User Data"]),
        ("thorium", "Thorium", "thorium", ["Thorium", "User Data"]),
        ("avast", "Avast Secure Browser", "AvastBrowser", ["AVAST Software", "Browser", "User Data"]),
        ("avg", "AVG Secure Browser", "AVGBrowser", ["AVG", "Browser", "User Data"]),
        ("ccleaner", "CCleaner Browser", "CCleanerBrowser", ["CCleaner Browser", "User Data"]),
        ("torch", "Torch", "torch", ["Torch", "User Data"]),
        ("sidekick", "Sidekick", "sidekick", ["Sidekick", "User Data"]),
    ];

    /// <summary>Opera family: id, name, folder below "Opera Software" (settings in %APPDATA%, cache in %LOCALAPPDATA%).</summary>
    private static readonly (string Id, string Name, string Folder)[] OperaBrowsers =
    [
        ("opera", "Opera", "Opera Stable"),
        ("opera-gx", "Opera GX", "Opera GX Stable"),
        ("opera-air", "Opera Air", "Opera Air Stable"),
        ("opera-beta", "Opera Beta", "Opera Beta"),
        ("opera-dev", "Opera Developer", "Opera Developer"),
    ];

    /// <summary>Gecko browsers: id, name, process, folder holding "Profiles" (below %APPDATA% and %LOCALAPPDATA%).</summary>
    private static readonly (string Id, string Name, string Process, string[] Folder)[] GeckoBrowsers =
    [
        ("firefox", "Mozilla Firefox", "firefox", ["Mozilla", "Firefox"]),
        ("waterfox", "Waterfox", "waterfox", ["Waterfox"]),
        ("librewolf", "LibreWolf", "librewolf", ["librewolf"]),
        ("floorp", "Floorp", "floorp", ["Floorp"]),
        ("zen", "Zen Browser", "zen", ["zen"]),
        ("palemoon", "Pale Moon", "palemoon", ["Moonchild Productions", "Pale Moon"]),
        ("seamonkey", "SeaMonkey", "seamonkey", ["Mozilla", "SeaMonkey"]),
        ("mercury", "Mercury", "mercury", ["mercury"]),
    ];

    public static IReadOnlyList<BrowserInstall> DetectBrowsers(JunkLocations at)
    {
        var browsers = new List<BrowserInstall>();
        foreach (var (id, name, process, userData) in ChromiumBrowsers)
            AddChromium(browsers, id, name, process, Path.Combine([at.LocalAppData, .. userData]));
        foreach (var (id, name, folder) in OperaBrowsers)
            AddOpera(browsers, id, name, at, folder);
        foreach (var (id, name, process, folder) in GeckoBrowsers)
            AddGecko(browsers, id, name, process, Path.Combine([at.RoamingAppData, .. folder, "Profiles"]), Path.Combine([at.LocalAppData, .. folder, "Profiles"]));
        return browsers;
    }

    private static void AddChromium(List<BrowserInstall> browsers, string id, string name, string process, string userData)
    {
        if (!Directory.Exists(userData))
            return;
        var profiles = SafeDirectories(userData)
            .Where(d => File.Exists(Path.Combine(d, "Preferences")))
            .Select(d => (Path.GetFileName(d), d, d))
            .ToList();
        if (profiles.Count > 0)
            browsers.Add(new BrowserInstall(id, name, process, profiles, userData));
    }

    /// <summary>
    /// Opera keeps settings under %APPDATA% and the cache under %LOCALAPPDATA%. Older versions use the product folder
    /// itself as the profile; current ones (Opera GX among them) have "Default" and "Profile N" sub-folders, plus
    /// "_side_profiles" for side-panel profiles.
    /// </summary>
    private static void AddOpera(List<BrowserInstall> browsers, string id, string name, JunkLocations at, string folder)
    {
        var roaming = Path.Combine(at.RoamingAppData, "Opera Software", folder);
        var local = Path.Combine(at.LocalAppData, "Opera Software", folder);
        if (!Directory.Exists(roaming))
            return;

        var profiles = new List<(string Name, string Roaming, string Local)>();
        if (File.Exists(Path.Combine(roaming, "Preferences")))
            profiles.Add((folder, roaming, local)); // classic layout: the product folder is the profile
        foreach (var dir in SafeDirectories(roaming).Where(d => File.Exists(Path.Combine(d, "Preferences"))))
            profiles.Add((Path.GetFileName(dir), dir, Path.Combine(local, Path.GetFileName(dir))));
        foreach (var dir in SafeDirectories(Path.Combine(roaming, "_side_profiles")).Where(d => File.Exists(Path.Combine(d, "Preferences"))))
            profiles.Add((Path.GetFileName(dir), dir, Path.Combine(local, "_side_profiles", Path.GetFileName(dir))));
        if (profiles.Count == 0)
            return;

        var extra = new[] { Path.Combine(local, "Cache"), Path.Combine(local, "System Cache") };
        browsers.Add(new BrowserInstall(id, name, "opera", profiles, roaming, extra));
    }

    private static void AddGecko(List<BrowserInstall> browsers, string id, string name, string process, string roamingProfiles, string localProfiles)
    {
        if (!Directory.Exists(roamingProfiles))
            return;
        var profiles = SafeDirectories(roamingProfiles)
            .Select(d => (Path.GetFileName(d), d, Path.Combine(localProfiles, Path.GetFileName(d))))
            .ToList();
        if (profiles.Count > 0)
            browsers.Add(new BrowserInstall(id, name, process, profiles, UserDataRoot: null, Engine: BrowserEngine.Gecko));
    }

    private static IEnumerable<JunkDefinition> BrowserCategories(BrowserInstall browser)
    {
        var name = browser.Name;
        var isFirefox = browser.Engine == BrowserEngine.Gecko;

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

        if (isFirefox)
        {
            yield return Category("cache", "BrowserCache", JunkRisk.Safe, true,
                browser.Profiles.SelectMany(p => FirefoxCache.Select(f => new JunkSource(Path.Combine(p.Local, f)))));
            yield return Category("cookies", "BrowserCookies", JunkRisk.High, true,
                browser.Profiles.SelectMany(p => Files(p.Roaming, "cookies.sqlite", "cookies.sqlite-wal", "cookies.sqlite-shm")));
            yield return Category("history", "BrowserSessions", JunkRisk.Moderate, true,
                browser.Profiles.SelectMany(p => Files(p.Roaming, "sessionstore.jsonlz4").Append(new JunkSource(Path.Combine(p.Roaming, "sessionstore-backups")))));
            yield return Category("passwords", "BrowserPasswords", JunkRisk.High, false,
                browser.Profiles.SelectMany(p => Files(p.Roaming, "logins.json", "logins-backup.json")));
            yield break;
        }

        // Caches may live next to the settings (Chrome, Edge…) or be split between %APPDATA% and %LOCALAPPDATA% (Opera).
        IEnumerable<JunkSource> InProfiles(string[] folders) =>
            browser.Profiles.SelectMany(p => new[] { p.Local, p.Roaming }.Distinct(StringComparer.OrdinalIgnoreCase))
                .SelectMany(profile => folders.Select(f => new JunkSource(Path.Combine(profile, f))));

        yield return Category("cache", "BrowserCache", JunkRisk.Safe, true,
            InProfiles(ChromiumCache).Concat((browser.ExtraCacheFolders ?? []).Select(f => new JunkSource(f))));
        yield return Category("code-cache", "BrowserCodeCache", JunkRisk.Safe, true,
            InProfiles(ChromiumCodeCache)
                .Concat(browser.UserDataRoot is { } root ? ChromiumUserDataCaches.Select(f => new JunkSource(Path.Combine(root, f))) : []));
        yield return Category("cookies", "BrowserCookies", JunkRisk.High, true,
            browser.Profiles.SelectMany(p => Files(p.Roaming, ChromiumCookies)));
        yield return Category("history", "BrowserSessions", JunkRisk.Moderate, true,
            browser.Profiles.SelectMany(p => Files(p.Roaming, ChromiumHistoryFiles).Append(new JunkSource(Path.Combine(p.Roaming, "Sessions")))));
        yield return Category("passwords", "BrowserPasswords", JunkRisk.High, false,
            browser.Profiles.SelectMany(p => Files(p.Roaming, ChromiumPasswords)));
        yield return Category("bookmarks", "BrowserBookmarks", JunkRisk.High, false,
            browser.Profiles.SelectMany(p => Files(p.Roaming, ChromiumBookmarks)));
    }

    /// <summary>Exact files inside a folder (relative names may include one sub-folder).</summary>
    private static IEnumerable<JunkSource> Files(string folder, params string[] relativeFiles) =>
        relativeFiles.Select(f =>
        {
            var full = Path.Combine(folder, f);
            return new JunkSource(Path.GetDirectoryName(full)!, Path.GetFileName(full), Recursive: false);
        });

    /// <summary>
    /// Emptied through the shell (never file by file), so it is "system managed": the protected <c>$Recycle.Bin</c>
    /// folders stay untouchable for every other deletion path. Not pre-selected — these are the user's own deletions.
    /// </summary>
    private static IEnumerable<JunkDefinition> RecycleBinCategory(JunkLocations at)
    {
        if (at.RecycleBin is null)
            yield break;
        yield return new JunkDefinition(
            new JunkCategory("system.recycle-bin", JunkGroup.System,
                new LocalizedMessage("Junk.Category.RecycleBin.Name"), new LocalizedMessage("Junk.Category.RecycleBin.Description"),
                JunkRisk.Moderate, EnabledByDefault: false, RequiresElevation: false, SystemManaged: true),
            [],
            Native: NativeCleanup.RecycleBin);
    }

    // ---------- helpers ----------

    private static JunkDefinition System(
        string id, string key, JunkRisk risk, bool byDefault, bool elevation, JunkSource[] sources,
        bool temporary = false, string[]? services = null, NativeCleanup native = NativeCleanup.None) =>
        new(new JunkCategory(id, JunkGroup.System, new LocalizedMessage($"Junk.Category.{key}.Name"), new LocalizedMessage($"Junk.Category.{key}.Description"), risk, byDefault, elevation),
            sources, temporary, services, Native: native);

    private static JunkDefinition App(string id, JunkGroup group, string key, JunkRisk risk, bool byDefault, JunkSource[] sources) =>
        new(new JunkCategory(id, group, new LocalizedMessage($"Junk.Category.{key}.Name"), new LocalizedMessage($"Junk.Category.{key}.Description"), risk, byDefault, RequiresElevation: false),
            sources);

    /// <summary>
    /// "Logs" folders of third-party applications (up to two levels below the root), *.log files older than a week.
    /// Microsoft's own trees are skipped: their logs are often still in use or needed for diagnostics.
    /// </summary>
    private static IEnumerable<JunkSource> LogFolders(string root)
    {
        static bool OldLog(FileInfo f) =>
            DateTime.UtcNow - f.LastWriteTimeUtc > LogMinimumAge
            && (f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) || f.Name.Contains(".log.", StringComparison.OrdinalIgnoreCase));

        foreach (var vendor in SafeDirectories(root))
        {
            var vendorName = Path.GetFileName(vendor);
            if (vendorName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) || vendorName.Equals("Packages", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var candidate in SafeDirectories(vendor).Prepend(vendor))
            {
                foreach (var logs in SafeDirectories(candidate).Where(d => Path.GetFileName(d).Equals("logs", StringComparison.OrdinalIgnoreCase)))
                    yield return new JunkSource(logs, "*", Recursive: true, Filter: OldLog);
            }
        }
    }

    private static List<string> SafeDirectories(string path)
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
