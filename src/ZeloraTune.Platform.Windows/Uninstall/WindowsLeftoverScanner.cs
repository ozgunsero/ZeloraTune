// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Platform.Windows.Uninstall;

/// <summary>Where leftovers are searched. Injectable so tests use a sandbox and a throwaway registry key.</summary>
public sealed record LeftoverLocations(
    IReadOnlyList<string> FolderRoots,
    IReadOnlyList<string> ShortcutRoots,
    IReadOnlyList<string> SoftwareKeys,
    bool ScanSystemRegistrations)
{
    public static LeftoverLocations FromEnvironment()
    {
        static string F(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var local = F(Environment.SpecialFolder.LocalApplicationData);
        return new LeftoverLocations(
            new[]
            {
                F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(local, "Programs"),
                F(Environment.SpecialFolder.ApplicationData), local, Path.Combine(Path.GetDirectoryName(local)!, "LocalLow"),
                F(Environment.SpecialFolder.CommonApplicationData),
            }.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            new[] { F(Environment.SpecialFolder.Programs), F(Environment.SpecialFolder.CommonPrograms), F(Environment.SpecialFolder.DesktopDirectory), F(Environment.SpecialFolder.CommonDesktopDirectory) }
                .Where(p => !string.IsNullOrEmpty(p)).ToArray(),
            [@"HKCU\Software", @"HKLM\Software", @"HKLM\Software\WOW6432Node"],
            ScanSystemRegistrations: true);
    }
}

/// <summary>
/// Heuristic "zero leftovers" scan after an uninstall. Matches by install folder, normalized app name, publisher and
/// MSI product code; references into the old install folder (services, tasks, firewall rules, COM classes, Run entries)
/// are high-confidence. Shared folders (publisher folders still used by other installed apps, and well-known shared
/// names) are never claimed. Only <see cref="LeftoverConfidence.High"/> items are pre-selected by the UI.
/// </summary>
public sealed partial class WindowsLeftoverScanner(IPlatformUninstaller uninstaller, LeftoverLocations locations) : IPlatformLeftoverScanner
{
    private const int MinimumTokenLength = 4;

    private static readonly HashSet<string> SharedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Common Files", "Temp", "Packages", "Programs", "Package Cache", "Installer", "Intel", "NVIDIA",
        "NVIDIA Corporation", "AMD", "ATI", "Realtek", "Google", "Mozilla", "Adobe", "Apple", "Apple Computer", "Oracle", "Java",
        "Microsoft.NET", "dotnet", "Downloaded Installations", "Uninstall Information", "Windows Defender", "WindowsApps",
        "Software", "Classes", "Policies", "Wow6432Node", "Clients", "RegisteredApplications", "ODBC", "Setup", "Steam",
        "Epic Games", "Valve", "Logitech", "Corsair", "ASUS", "Dell", "HP", "Lenovo", "Unity", "JetBrains", "ZeloraTune", "Zelora Tune", "Zelora Tune with AI", "Sero Yazılım",
    };

    private static readonly string[] PublisherSuffixes =
        ["incorporated", "inc", "llc", "ltd", "limited", "gmbh", "corporation", "corp", "co", "sa", "s.a", "ag", "ab", "bv", "srl", "pty", "plc", "software", "technologies", "group"];

    public async Task<IReadOnlyList<Leftover>> ScanAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(exclusions);

        var others = (await uninstaller.GetInstalledAppsAsync(includeSystemComponents: true, cancellationToken).ConfigureAwait(false))
            .Where(a => a.Id != app.Id && !string.Equals(a.DisplayName, app.DisplayName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return await Task.Run<IReadOnlyList<Leftover>>(() =>
        {
            var profile = MatchProfile.For(app, others);
            var found = new Dictionary<string, Leftover>(StringComparer.OrdinalIgnoreCase);
            void Add(Leftover leftover)
            {
                var key = leftover.Artifact.ToString();
                if (!found.TryGetValue(key, out var existing) || existing.Confidence < leftover.Confidence)
                    found[key] = leftover;
            }

            progress?.Report(new OperationProgress("Progress.Stage.SearchingLeftovers", 0, 4));
            foreach (var leftover in ScanFolders(profile, exclusions, cancellationToken))
                Add(leftover);
            progress?.Report(new OperationProgress("Progress.Stage.SearchingLeftovers", 1, 4));
            foreach (var leftover in ScanShortcuts(profile, exclusions))
                Add(leftover);
            progress?.Report(new OperationProgress("Progress.Stage.SearchingLeftovers", 2, 4));
            foreach (var leftover in ScanSoftwareKeys(profile, exclusions, cancellationToken))
                Add(leftover);
            progress?.Report(new OperationProgress("Progress.Stage.SearchingLeftovers", 3, 4));
            if (locations.ScanSystemRegistrations && profile.InstallFolder is not null)
            {
                foreach (var leftover in ScanSystemRegistrations(profile, exclusions, cancellationToken))
                    Add(leftover);
            }

            foreach (var registration in uninstaller.GetRegistrationArtifacts(app))
            {
                using var key = RegistryPath.Open(registration.Location);
                if (key is not null)
                    Add(new Leftover(registration, 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.Registration")));
            }

            progress?.Report(new OperationProgress("Progress.Stage.SearchingLeftovers", 4, 4));
            return found.Values.OrderByDescending(l => l.Confidence).ThenBy(l => l.Artifact.Kind).ThenBy(l => l.Artifact.Location, StringComparer.OrdinalIgnoreCase).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    // ---------- folders ----------

    private IEnumerable<Leftover> ScanFolders(MatchProfile profile, IExclusionPolicy exclusions, CancellationToken cancellationToken)
    {
        if (profile.InstallFolder is { } install && Directory.Exists(install) && IsDeletable(install, exclusions))
            yield return Folder(install, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.InstallFolder"));

        foreach (var root in locations.FolderRoots.Where(Directory.Exists))
        {
            foreach (var dir in SafeDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (SharedNames.Contains(name))
                    continue;

                if (profile.MatchesName(name))
                {
                    if (IsDeletable(dir, exclusions))
                        yield return Folder(dir, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", name));
                }
                else if (profile.MatchesPublisher(name))
                {
                    // Look inside the publisher folder for the app; claim the folder itself only if nobody else uses it.
                    foreach (var sub in SafeDirectories(dir).Where(d => profile.MatchesName(Path.GetFileName(d)) && IsDeletable(d, exclusions)))
                        yield return Folder(sub, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", Path.GetFileName(sub)));
                    if (profile.PublisherExclusive && IsDeletable(dir, exclusions))
                        yield return Folder(dir, LeftoverConfidence.Medium, new LocalizedMessage("Leftover.Reason.PublisherFolder", name));
                }
                else if (profile.LooselyMatchesName(name) && IsDeletable(dir, exclusions))
                {
                    yield return Folder(dir, LeftoverConfidence.Low, new LocalizedMessage("Leftover.Reason.SimilarName", name));
                }
            }
        }
    }

    private IEnumerable<Leftover> ScanShortcuts(MatchProfile profile, IExclusionPolicy exclusions)
    {
        foreach (var root in locations.ShortcutRoots.Where(Directory.Exists))
        {
            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 3 }).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var link in links)
            {
                var (target, _) = ShellLink.Read(link);
                var pointsInside = target is not null && profile.IsInsideInstallFolder(target);
                var brokenNamed = target is not null && !File.Exists(target) && profile.MatchesName(Path.GetFileNameWithoutExtension(link));
                if ((pointsInside || brokenNamed) && !exclusions.IsPathExcluded(link))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.File, link), new FileInfo(link).Length, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.Shortcut"));
            }

            // Start-menu folders named after the app.
            foreach (var dir in SafeDirectories(root).Where(d => profile.MatchesName(Path.GetFileName(d)) && IsDeletable(d, exclusions)))
                yield return Folder(dir, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", Path.GetFileName(dir)));
        }
    }

    // ---------- registry ----------

    private IEnumerable<Leftover> ScanSoftwareKeys(MatchProfile profile, IExclusionPolicy exclusions, CancellationToken cancellationToken)
    {
        foreach (var root in locations.SoftwareKeys)
        {
            foreach (var name in SubKeyNames(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SharedNames.Contains(name))
                    continue;
                var path = $@"{root}\{name}";
                if (exclusions.IsRegistryKeyExcluded(path))
                    continue;

                if (profile.MatchesName(name))
                {
                    yield return Key(path, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", name));
                }
                else if (profile.MatchesPublisher(name))
                {
                    foreach (var sub in SubKeyNames(path).Where(profile.MatchesName))
                    {
                        if (!exclusions.IsRegistryKeyExcluded($@"{path}\{sub}"))
                            yield return Key($@"{path}\{sub}", LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", sub));
                    }

                    if (profile.PublisherExclusive)
                        yield return Key(path, LeftoverConfidence.Medium, new LocalizedMessage("Leftover.Reason.PublisherFolder", name));
                }
            }
        }
    }

    /// <summary>Services, scheduled tasks, firewall rules, COM classes and Run entries that point into the old install folder.</summary>
    private static IEnumerable<Leftover> ScanSystemRegistrations(MatchProfile profile, IExclusionPolicy exclusions, CancellationToken cancellationToken)
    {
        // Services
        foreach (var name in SubKeyNames(@"HKLM\SYSTEM\CurrentControlSet\Services"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = ReadValue($@"HKLM\SYSTEM\CurrentControlSet\Services\{name}", "ImagePath");
            if (image is not null && CommandLines.Split(image).Executable is { } exe && profile.IsInsideInstallFolder(exe))
                yield return new Leftover(new ArtifactReference(ArtifactKind.Service, name), 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.PointsToInstallFolder"));
        }

        // Scheduled tasks
        var tasksRoot = ScheduledTaskArtifactHandler.TasksRoot;
        if (Directory.Exists(tasksRoot))
        {
            foreach (var file in Directory.EnumerateFiles(tasksRoot, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var command = TaskCommand(file);
                if (command is not null && CommandLines.Split(command).Executable is { } exe && profile.IsInsideInstallFolder(exe))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.ScheduledTask, "\\" + Path.GetRelativePath(tasksRoot, file)), 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.PointsToInstallFolder"));
            }
        }

        // Firewall rules ("...|App=C:\path\app.exe|...")
        using (var rules = RegistryPath.Open(RegistryArtifactHandler.FirewallRulesKey))
        {
            if (rules is not null)
            {
                foreach (var name in rules.GetValueNames())
                {
                    var app = AppFieldRegex().Match(rules.GetValue(name)?.ToString() ?? string.Empty);
                    if (app.Success && profile.IsInsideInstallFolder(Environment.ExpandEnvironmentVariables(app.Groups[1].Value)))
                        yield return new Leftover(new ArtifactReference(ArtifactKind.FirewallRule, RegistryArtifactHandler.FirewallRulesKey, name), 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.FirewallRule"));
                }
            }
        }

        // COM classes
        foreach (var classes in new[] { @"HKLM\Software\Classes\CLSID", @"HKLM\Software\WOW6432Node\Classes\CLSID" })
        {
            foreach (var clsid in SubKeyNames(classes))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var server in new[] { "InprocServer32", "LocalServer32" })
                {
                    var target = ReadValue($@"{classes}\{clsid}\{server}", string.Empty);
                    if (target is not null && CommandLines.Split(target).Executable is { } exe && profile.IsInsideInstallFolder(exe)
                        && !exclusions.IsRegistryKeyExcluded($@"{classes}\{clsid}"))
                    {
                        yield return Key($@"{classes}\{clsid}", LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.ComClass"));
                        break;
                    }
                }
            }
        }

        // Run / RunOnce entries
        foreach (var run in CurrentVersionKeys("Run").Concat(CurrentVersionKeys("RunOnce")))
        {
            foreach (var (name, data) in Values(run))
            {
                if (CommandLines.Split(data).Executable is { } exe && profile.IsInsideInstallFolder(exe) && !exclusions.IsRegistryValueExcluded(run, name))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryValue, run, name), 0, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.StartupEntry"));
            }
        }

        // App Paths ("Win+R tool.exe")
        foreach (var root in CurrentVersionKeys("App Paths"))
        {
            foreach (var name in SubKeyNames(root))
            {
                var target = ReadValue($@"{root}\{name}", string.Empty);
                if (target is not null && profile.IsInsideInstallFolder(Environment.ExpandEnvironmentVariables(target.Trim('"'))) && !exclusions.IsRegistryKeyExcluded($@"{root}\{name}"))
                    yield return Key($@"{root}\{name}", LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.AppPath"));
            }
        }

        // Reference counts and folder records that name files in the install folder (the value name is the path).
        foreach (var (root, reason) in CurrentVersionKeys("SharedDLLs").Select(k => (k, "Leftover.Reason.SharedDll"))
                     .Append((@"HKLM\Software\Microsoft\Windows\CurrentVersion\Installer\Folders", "Leftover.Reason.InstallerRegistration"))
                     .Append((@"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", "Leftover.Reason.MuiCache")))
        {
            foreach (var (name, _) in Values(root))
            {
                var path = name.EndsWith(".FriendlyAppName", StringComparison.OrdinalIgnoreCase) ? name[..^".FriendlyAppName".Length]
                    : name.EndsWith(".ApplicationCompany", StringComparison.OrdinalIgnoreCase) ? name[..^".ApplicationCompany".Length]
                    : name.TrimEnd('\\');
                if ((profile.IsInsideInstallFolder(path) || string.Equals(path, profile.InstallFolder, StringComparison.OrdinalIgnoreCase))
                    && !exclusions.IsRegistryValueExcluded(root, name))
                    yield return new Leftover(new ArtifactReference(ArtifactKind.RegistryValue, root, name), 0, LeftoverConfidence.High, new LocalizedMessage(reason));
            }
        }

        // File types, "Open with" applications and context-menu commands that start a program in the install folder.
        foreach (var classes in new[] { @"HKCU\Software\Classes", @"HKLM\Software\Classes" })
        {
            foreach (var name in SubKeyNames(classes))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name.StartsWith('.') || name.Equals("CLSID", StringComparison.OrdinalIgnoreCase) || name.Equals("Interface", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("TypeLib", StringComparison.OrdinalIgnoreCase) || name.Equals("Installer", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (name.Equals("Applications", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var application in SubKeyNames($@"{classes}\{name}"))
                    {
                        if (ShellVerbsInto(profile, $@"{classes}\{name}\{application}").Any() && !exclusions.IsRegistryKeyExcluded($@"{classes}\{name}\{application}"))
                            yield return Key($@"{classes}\{name}\{application}", LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.FileType"));
                    }
                }
                else if (ContextMenuHosts.Contains(name))
                {
                    // Shared system types: only the program's own verbs go, never the type.
                    foreach (var host in new[] { name, $@"{name}\Background" })
                    {
                        foreach (var verb in ShellVerbsInto(profile, $@"{classes}\{host}"))
                        {
                            if (!exclusions.IsRegistryKeyExcluded(verb))
                                yield return Key(verb, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.ContextMenu"));
                        }
                    }
                }
                else if (ShellVerbsInto(profile, $@"{classes}\{name}").Any() && !exclusions.IsRegistryKeyExcluded($@"{classes}\{name}"))
                {
                    yield return Key($@"{classes}\{name}", LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.FileType"));
                }
            }
        }
    }

    /// <summary>Classes keys shared by every program: their verbs are claimed one by one.</summary>
    private static readonly HashSet<string> ContextMenuHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "Directory", "Folder", "Drive", "AllFilesystemObjects", "DesktopBackground", "LibraryFolder",
    };

    private static readonly string[] CurrentVersionRoots =
        [@"HKCU\Software\Microsoft\Windows\CurrentVersion", @"HKLM\Software\Microsoft\Windows\CurrentVersion", @"HKLM\Software\WOW6432Node\Microsoft\Windows\CurrentVersion"];

    private static IEnumerable<string> CurrentVersionKeys(string name) => CurrentVersionRoots.Select(root => $@"{root}\{name}");

    /// <summary>Verb keys (<c>…\shell\&lt;verb&gt;</c>) whose command starts a program in the install folder.</summary>
    private static IEnumerable<string> ShellVerbsInto(MatchProfile profile, string classKey)
    {
        foreach (var verb in SubKeyNames($@"{classKey}\shell"))
        {
            var command = ReadValue($@"{classKey}\shell\{verb}\command", string.Empty);
            if (CommandLines.Split(command).Executable is { } exe && profile.IsInsideInstallFolder(exe))
                yield return $@"{classKey}\shell\{verb}";
        }
    }

    private static List<(string Name, string? Data)> Values(string path)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key?.GetValueNames().Select(n => (n, key.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString())).ToList() ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    // ---------- helpers ----------

    private static Leftover Folder(string path, LeftoverConfidence confidence, LocalizedMessage reason) =>
        new(new ArtifactReference(ArtifactKind.Directory, path), FileSystemUtilities.GetDirectorySize(path), confidence, reason);

    private static Leftover Key(string path, LeftoverConfidence confidence, LocalizedMessage reason) =>
        new(new ArtifactReference(ArtifactKind.RegistryKey, path), 0, confidence, reason);

    private static bool IsDeletable(string directory, IExclusionPolicy exclusions) =>
        !exclusions.IsPathExcluded(directory) && !exclusions.ContainsExcludedPaths(directory);

    private static List<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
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

    private static string? ReadValue(string path, string name)
    {
        try
        {
            using var key = RegistryPath.Open(path);
            return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string? TaskCommand(string file)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            return XDocument.Load(file).Root?.Element(ns + "Actions")?.Element(ns + "Exec")?.Element(ns + "Command")?.Value;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\|App=([^|]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AppFieldRegex();

    /// <summary>Normalized identity of the app being cleaned up.</summary>
    internal sealed partial class MatchProfile
    {
        private readonly HashSet<string> _names;
        private readonly string? _publisher;
        private readonly string? _looseToken;

        private MatchProfile(HashSet<string> names, string? publisher, bool publisherExclusive, string? installFolder, string? looseToken)
        {
            _names = names;
            _publisher = publisher;
            PublisherExclusive = publisherExclusive;
            InstallFolder = installFolder;
            _looseToken = looseToken;
        }

        public string? InstallFolder { get; }

        /// <summary>No other installed app shares this publisher, so its publisher folder/key can be claimed.</summary>
        public bool PublisherExclusive { get; }

        public static MatchProfile For(InstalledApp app, IReadOnlyList<InstalledApp> others)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var cleanName = CleanName(app.DisplayName);
            AddVariant(names, cleanName);
            if (app.InstallLocation is { } location && !IsGenericFolder(Path.GetFileName(location)))
                AddVariant(names, Path.GetFileName(location));
            if (app.PlatformData.TryGetValue("ProductCode", out var code))
                names.Add(Key(code));

            var publisher = app.Publisher is null ? null : Key(CleanPublisher(app.Publisher));
            if (publisher is { Length: < MinimumTokenLength })
                publisher = null;
            var exclusive = publisher is not null && !others.Any(o => o.Publisher is not null && Key(CleanPublisher(o.Publisher)) == publisher);

            var install = app.InstallLocation is { } folder && Path.GetPathRoot(folder) != folder && !IsGenericFolder(Path.GetFileName(folder)) ? folder : null;
            var firstWord = cleanName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var loose = firstWord is { Length: >= 5 } && !IsGenericFolder(firstWord) ? Key(firstWord) : null;

            return new MatchProfile(names, publisher, exclusive, install, loose);
        }

        public bool MatchesName(string candidate) => _names.Contains(Key(candidate));

        public bool MatchesPublisher(string candidate) => _publisher is not null && Key(CleanPublisher(candidate)) == _publisher;

        public bool LooselyMatchesName(string candidate) =>
            _looseToken is not null && Key(candidate).StartsWith(_looseToken, StringComparison.Ordinal) && !MatchesName(candidate);

        public bool IsInsideInstallFolder(string path) =>
            InstallFolder is not null && path.StartsWith(InstallFolder + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>"7-Zip 23.01 (x64 edition)" → "7-Zip"; "Foo App v2.3 64-bit" → "Foo App".</summary>
        internal static string CleanName(string name)
        {
            var text = ParenthesesRegex().Replace(name, " ");
            text = VersionRegex().Replace(text, " ");
            text = ArchitectureRegex().Replace(text, " ");
            return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '-', '_', '.');
        }

        internal static string CleanPublisher(string publisher)
        {
            var words = Regex.Split(publisher.ToLowerInvariant(), @"[\s,]+").Where(w => w.Length > 0).ToList();
            while (words.Count > 1 && PublisherSuffixes.Contains(words[^1].TrimEnd('.')))
                words.RemoveAt(words.Count - 1);
            return string.Join(' ', words);
        }

        /// <summary>Comparison key: lower-case letters and digits only ("Foo-App" == "foo app" == "FooApp").</summary>
        internal static string Key(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        private static void AddVariant(HashSet<string> names, string? value)
        {
            if (value is null)
                return;
            var key = Key(value);
            if (key.Length >= MinimumTokenLength && !SharedNames.Contains(value))
                names.Add(key);
        }

        private static bool IsGenericFolder(string? name) => name is null || SharedNames.Contains(name) || name.Length < MinimumTokenLength;

        [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
        private static partial Regex ParenthesesRegex();

        [GeneratedRegex(@"\bv?\d+(\.\d+)+[a-z]?\b|\b(19|20)\d{2}\b", RegexOptions.IgnoreCase)]
        private static partial Regex VersionRegex();

        [GeneratedRegex(@"\b(x64|x86|amd64|arm64|64-bit|32-bit|64bit|32bit)\b", RegexOptions.IgnoreCase)]
        private static partial Regex ArchitectureRegex();
    }
}
