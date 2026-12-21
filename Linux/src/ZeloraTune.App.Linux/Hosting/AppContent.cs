// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using ZeloraTune.Platform.Linux.Setup;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Read-only files the app ships with: translations (plus the Linux wording overlay in <c>Locales.Linux</c>) and
/// license texts. A build output or package has them next to the executable; the single executable carries them as
/// embedded resources and writes them once per version into the private data folder.
/// </summary>
internal static class AppContent
{
    private const string Prefix = "Content/";

    /// <summary>Folder holding <c>Locales/</c>, <c>Locales.Linux/</c>, <c>LICENSE</c>, <c>NOTICE</c> and <c>THIRD-PARTY-NOTICES.txt</c>.</summary>
    public static string Directory { get; private set; } = AppContext.BaseDirectory;

    public static string LocalesDirectory => Path.Combine(Directory, "Locales");

    /// <summary>Linux wording (Trash instead of Recycle Bin, file manager instead of Explorer) and the Linux-only texts.</summary>
    public static string LinuxLocalesDirectory => Path.Combine(Directory, "Locales.Linux");

    public static void Prepare()
    {
        if (!SecureStartup.IsSingleFileBundle)
            return;

        var target = Path.Combine(SecureStartup.ProtectedRoot, "runtime", "content", LinuxInstallation.CurrentVersion);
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
                File.Delete(staging);
            }
        }

        Directory = target;
    }

    /// <summary>One localized string from the embedded dictionaries (Linux overlay first), before any services exist.</summary>
    public static string Text(string key, params object[] args)
    {
        var ui = CultureInfo.CurrentUICulture;
        var assembly = typeof(AppContent).Assembly;
        var names = assembly.GetManifestResourceNames();
        foreach (var candidate in new[] { ui.Name, ui.TwoLetterISOLanguageName, "tr-TR" })
        {
            foreach (var folder in new[] { "Locales.Linux/", "Locales/" })
            {
                var name = names.FirstOrDefault(n => n.StartsWith(Prefix + folder, StringComparison.Ordinal) &&
                    (Path.GetFileNameWithoutExtension(n).Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileNameWithoutExtension(n).StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase)));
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
        }

        return key;
    }
}
