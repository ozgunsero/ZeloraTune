// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>
/// A <c>.desktop</c> file (freedesktop Desktop Entry Specification): launchers in <c>applications/</c> and
/// autostart entries. Only the <c>[Desktop Entry]</c> group is read; localized keys (<c>Name[tr]</c>) follow the UI
/// language.
/// </summary>
public sealed class DesktopEntry
{
    private readonly Dictionary<string, string> _values;

    private DesktopEntry(string path, Dictionary<string, string> values)
    {
        Path = path;
        _values = values;
    }

    public string Path { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>Desktop file id: "org.gnome.Nautilus" for "org.gnome.Nautilus.desktop".</summary>
    public string Id => System.IO.Path.GetFileNameWithoutExtension(Path);

    public string? Type => Get("Type");

    public string Name => Localized("Name") ?? Id;

    public string? Comment => Localized("Comment");

    public string? Exec => Get("Exec");

    public string? TryExec => Get("TryExec");

    public string? Icon => Get("Icon");

    public bool Hidden => IsTrue("Hidden");

    public bool NoDisplay => IsTrue("NoDisplay");

    /// <summary>GNOME/Cinnamon/MATE's own switch for autostart entries.</summary>
    public bool AutostartEnabled => !string.Equals(Get("X-GNOME-Autostart-enabled"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Flatpak app id when the launcher was exported by Flatpak.</summary>
    public string? FlatpakId => Get("X-Flatpak");

    public string? SnapInstanceName => Get("X-SnapInstanceName");

    public IReadOnlyList<string> OnlyShowIn => List("OnlyShowIn");

    public IReadOnlyList<string> NotShowIn => List("NotShowIn");

    public string? Get(string key) => _values.GetValueOrDefault(key);

    /// <summary>Whether the entry applies to the running desktop (<c>XDG_CURRENT_DESKTOP</c>, colon-separated).</summary>
    public bool AppliesTo(string? currentDesktop)
    {
        var desktops = (currentDesktop ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (OnlyShowIn.Count > 0 && !desktops.Any(d => OnlyShowIn.Contains(d, StringComparer.OrdinalIgnoreCase)))
            return false;
        return !desktops.Any(d => NotShowIn.Contains(d, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The program of the Exec line (first argument, after <c>env VAR=…</c>), without field codes.</summary>
    public string? Program
    {
        get
        {
            var args = SplitExec(Exec);
            var i = 0;
            if (args.Count > 0 && System.IO.Path.GetFileName(args[0]) == "env")
            {
                i = 1;
                while (i < args.Count && (args[i].Contains('=', StringComparison.Ordinal) || args[i].StartsWith('-')))
                    i++;
            }

            return i < args.Count ? args[i] : null;
        }
    }

    public static DesktopEntry? TryLoad(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(path, File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static DesktopEntry Parse(string path, string content)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inEntry = false;
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line[0] == '[')
            {
                inEntry = line.Trim() == "[Desktop Entry]";
                continue;
            }

            if (!inEntry)
                continue;
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
                continue;
            values.TryAdd(line[..eq].Trim(), Unescape(line[(eq + 1)..].Trim()));
        }

        return new DesktopEntry(path, values);
    }

    /// <summary>Returns the file content with <paramref name="key"/> set in the [Desktop Entry] group.</summary>
    internal static string WithKey(string content, string key, string value)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var inEntry = false;
        var entryEnd = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith('['))
            {
                if (inEntry)
                {
                    entryEnd = i;
                    break;
                }

                inEntry = line.Trim() == "[Desktop Entry]";
                continue;
            }

            if (inEntry && line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                lines[i] = $"{key}={value}";
                return string.Join('\n', lines);
            }
        }

        if (!lines.Any(l => l.Trim() == "[Desktop Entry]"))
        {
            lines.Insert(0, "[Desktop Entry]");
            entryEnd = 1;
        }

        if (entryEnd < 0)
        {
            // Insert before trailing empty lines of the group.
            entryEnd = lines.Count;
            while (entryEnd > 0 && lines[entryEnd - 1].Length == 0)
                entryEnd--;
        }

        lines.Insert(entryEnd, $"{key}={value}");
        return string.Join('\n', lines);
    }

    /// <summary>Exec splitting per the spec: double quotes group, backslash escapes, field codes (%f, %U…) dropped.</summary>
    internal static List<string> SplitExec(string? exec)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(exec))
            return result;
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        for (var i = 0; i < exec.Length; i++)
        {
            var c = exec[i];
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (c == '\\' && i + 1 < exec.Length)
            {
                current.Append(exec[++i]);
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                Flush();
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }

        Flush();
        return result;

        void Flush()
        {
            if (!any)
                return;
            var arg = current.ToString();
            if (!(arg.Length == 2 && arg[0] == '%'))
                result.Add(arg.Replace("%%", "%", StringComparison.Ordinal));
            current.Clear();
            any = false;
        }
    }

    private string? Localized(string key)
    {
        var culture = CultureInfo.CurrentUICulture;
        foreach (var candidate in new[] { culture.Name.Replace('-', '_'), culture.TwoLetterISOLanguageName })
        {
            if (candidate.Length > 0 && _values.TryGetValue($"{key}[{candidate}]", out var value) && value.Length > 0)
                return value;
        }

        return Get(key);
    }

    private bool IsTrue(string key) => string.Equals(Get(key), "true", StringComparison.OrdinalIgnoreCase);

    private List<string> List(string key) => (Get(key) ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Unescape(string value) =>
        value.Contains('\\', StringComparison.Ordinal)
            ? value.Replace("\\s", " ", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal)
            : value;
}
