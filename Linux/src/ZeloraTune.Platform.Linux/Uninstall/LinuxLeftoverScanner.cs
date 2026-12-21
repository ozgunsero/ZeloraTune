// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Uninstall;

/// <summary>
/// What an app leaves in the home folder after removal: its XDG config/data/cache/state folders, a dot-folder in
/// the home folder, the Flatpak sandbox data (<c>~/.var/app/&lt;id&gt;</c>), the snap's data (<c>~/snap/&lt;name&gt;</c>),
/// autostart entries and menu launchers that start it. Package managers never touch these (they only remove what
/// they installed), so this is where the space is.
/// </summary>
public sealed class LinuxLeftoverScanner(IPlatformUninstaller uninstaller) : IPlatformLeftoverScanner
{
    public async Task<IReadOnlyList<Leftover>> ScanAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(exclusions);
        progress?.Report(new OperationProgress("Progress.Stage.Scanning", 0, CurrentItem: app.DisplayName));

        // Names still used by other installed apps must not match (e.g. "code" vs "code-insiders").
        var others = (await uninstaller.GetInstalledAppsAsync(includeSystemComponents: true, cancellationToken).ConfigureAwait(false))
            .Where(a => a.Id != app.Id)
            .SelectMany(Names)
            .Select(Key)
            .ToHashSet(StringComparer.Ordinal);
        return await Task.Run(() => Scan(app, others, exclusions, XdgDirectories.Current, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<Leftover> Scan(InstalledApp app, IReadOnlySet<string> otherNames, IExclusionPolicy exclusions, XdgDirectories xdg, CancellationToken cancellationToken)
    {
        var exact = Names(app).Select(Key).Where(k => k.Length >= 3 && !otherNames.Contains(k)).ToHashSet(StringComparer.Ordinal);
        var display = Key(app.DisplayName);
        var results = new Dictionary<string, Leftover>(StringComparer.Ordinal);

        void Add(ArtifactKind kind, string path, LeftoverConfidence confidence, LocalizedMessage reason)
        {
            if (exclusions.IsPathExcluded(path) || (kind == ArtifactKind.Directory && exclusions.ContainsExcludedPaths(path)))
                return;
            var size = kind == ArtifactKind.Directory ? FileSystemUtilities.GetDirectorySize(path, cancellationToken) : new FileInfo(path).Length;
            if (!results.TryGetValue(path, out var existing) || existing.Confidence < confidence)
                results[path] = new Leftover(new ArtifactReference(kind, path), size, confidence, reason);
        }

        var manager = app.PlatformData.GetValueOrDefault(LinuxUninstaller.ManagerKey);
        var package = app.PlatformData.GetValueOrDefault(LinuxUninstaller.PackageKey);

        // Sandbox data: certain.
        if (manager == "flatpak" && package is not null)
        {
            var sandbox = Path.Combine(xdg.Home, ".var", "app", package);
            if (Directory.Exists(sandbox))
                Add(ArtifactKind.Directory, sandbox, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.AppData"));
        }

        if (manager == "snap" && package is not null)
        {
            var data = Path.Combine(xdg.Home, "snap", package);
            if (Directory.Exists(data))
                Add(ArtifactKind.Directory, data, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.AppData"));
        }

        if (manager == "appimage" && app.PlatformData.GetValueOrDefault(LinuxUninstaller.AppImageKey) is { } image && File.Exists(image))
            Add(ArtifactKind.File, image, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.InstallFolder"));

        // XDG folders and dot-folders named after the app.
        foreach (var root in new[] { xdg.Config, xdg.Data, xdg.Cache, xdg.State })
        {
            foreach (var dir in Junk.LinuxJunkCatalog.SafeDirectories(root))
                Match(dir, ArtifactKind.Directory);
        }

        foreach (var dir in Junk.LinuxJunkCatalog.SafeDirectories(xdg.Home).Where(d => Path.GetFileName(d).StartsWith('.')))
            Match(dir, ArtifactKind.Directory);

        // Autostart entries and menu launchers that start the app.
        foreach (var (folder, reason) in new[] { (xdg.Autostart, "Leftover.Reason.StartupEntry"), (xdg.Applications, "Leftover.Reason.Shortcut") })
        {
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.desktop"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = DesktopEntry.TryLoad(file);
                if (entry is null)
                    continue;
                var program = entry.Program is { } p ? Path.GetFileName(p) : null;
                var matches = exact.Contains(Key(entry.Id)) || (program is not null && exact.Contains(Key(program)))
                              || (package is not null && entry.FlatpakId == package) || (package is not null && entry.SnapInstanceName == package);
                if (matches)
                    Add(ArtifactKind.File, file, LeftoverConfidence.High, new LocalizedMessage(reason));
            }
        }

        return results.Values.OrderByDescending(l => l.Confidence).ThenByDescending(l => l.SizeBytes).ToArray();

        void Match(string dir, ArtifactKind kind)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            var key = Key(name.TrimStart('.'));
            if (key.Length < 3 || otherNames.Contains(key))
                return;
            if (exact.Contains(key))
                Add(kind, dir, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.NameMatch", name));
            else if (display.Length >= 4 && key == display)
                Add(kind, dir, LeftoverConfidence.Medium, new LocalizedMessage("Leftover.Reason.NameMatch", name));
            else if (display.Length >= 5 && (key.StartsWith(display, StringComparison.Ordinal) || display.StartsWith(key, StringComparison.Ordinal)) && key.Length >= 5)
                Add(kind, dir, LeftoverConfidence.Low, new LocalizedMessage("Leftover.Reason.SimilarName", name));
        }
    }

    /// <summary>Package name, desktop id, Flatpak id (and its last segment: "org.gimp.GIMP" → "GIMP"), display name.</summary>
    internal static IEnumerable<string> Names(InstalledApp app)
    {
        yield return app.DisplayName;
        if (app.PlatformData.GetValueOrDefault(LinuxUninstaller.PackageKey) is { } package)
        {
            yield return package;
            if (package.Contains('.', StringComparison.Ordinal))
                yield return package[(package.LastIndexOf('.') + 1)..];
        }

        if (app.PlatformData.GetValueOrDefault(LinuxUninstaller.DesktopFileKey) is { } desktop)
        {
            var id = Path.GetFileNameWithoutExtension(desktop);
            yield return id;
            if (id.Contains('.', StringComparison.Ordinal))
                yield return id[(id.LastIndexOf('.') + 1)..];
        }
    }

    internal static string Key(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
