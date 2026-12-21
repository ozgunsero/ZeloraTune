// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Setup;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Read-only files the app ships with (translations, license texts). During development they sit next to the build
/// output; the published single executable carries them as embedded resources (<c>Content/…</c>) and writes them once
/// per version into the admin-only data folder — not via the runtime's own extraction, which would also unpack
/// assemblies into <c>%TEMP%</c>.
/// </summary>
internal static class AppContent
{
    private const string Prefix = "Content/";

    /// <summary>Folder holding <c>Locales/</c>, <c>LICENSE</c>, <c>NOTICE</c> and <c>THIRD-PARTY-NOTICES.txt</c>.</summary>
    public static string Directory { get; private set; } = AppContext.BaseDirectory;

    public static string LocalesDirectory => Path.Combine(Directory, "Locales");

    public static void Prepare()
    {
        if (!SecureStartup.IsSingleFileBundle)
            return;

        var target = Path.Combine(SecureStartup.ProtectedRoot, "runtime", "content", WindowsInstallation.CurrentVersion);
        var assembly = typeof(AppContent).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            var path = Path.Combine(target, name[Prefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            using var resource = assembly.GetManifestResourceStream(name)!;
            if (File.Exists(path) && new FileInfo(path).Length == resource.Length)
                continue;

            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var staging = path + "." + Guid.NewGuid().ToString("N");
            using (var file = File.Create(staging))
                resource.CopyTo(file);
            try
            {
                File.Move(staging, path, overwrite: true);
            }
            catch (IOException)
            {
                File.Delete(staging); // another instance wrote the same file a moment ago
            }
        }

        Directory = target;
    }

    /// <summary>
    /// One localized string straight from the embedded dictionaries — for messages shown before (or instead of) the
    /// services, e.g. when the data folder cannot be used. UI language → Turkish (the primary language) → the key.
    /// </summary>
    public static string Text(string key, params object[] args)
    {
        var ui = CultureInfo.CurrentUICulture;
        var assembly = typeof(AppContent).Assembly;
        var available = assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix + "Locales/", StringComparison.Ordinal)).ToArray();
        foreach (var candidate in new[] { ui.Name, ui.TwoLetterISOLanguageName, "tr-TR" })
        {
            var name = available.FirstOrDefault(n =>
                Path.GetFileNameWithoutExtension(n).Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileNameWithoutExtension(n).StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase));
            if (name is null)
                continue;

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var document = JsonDocument.Parse(stream);
            var element = document.RootElement;
            var found = true;
            foreach (var part in key.Split('.'))
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
                {
                    found = false;
                    break;
                }
            }

            if (found && element.ValueKind == JsonValueKind.String)
                return string.Format(ui, element.GetString()!, args);
        }

        return key;
    }
}
