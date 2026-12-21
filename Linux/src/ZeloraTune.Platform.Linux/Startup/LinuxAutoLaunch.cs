// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Startup;

/// <summary>
/// "Launch at sign-in" through an XDG autostart entry (<c>~/.config/autostart/zeloratune.desktop</c>), which GNOME,
/// KDE Plasma, Cinnamon, MATE, Xfce and the tiling compositors with an autostart runner all honour. The app runs with
/// the user's rights, so no elevated logon task is needed (unlike Windows).
/// </summary>
public sealed class LinuxAutoLaunch : IPlatformAutoLaunch
{
    internal const string FileName = "zeloratune.desktop";

    private readonly string _folder;

    public LinuxAutoLaunch()
        : this(XdgDirectories.Current.Autostart)
    {
    }

    internal LinuxAutoLaunch(string autostartFolder) => _folder = autostartFolder;

    private string FilePath => Path.Combine(_folder, FileName);

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var entry = DesktopEntry.TryLoad(FilePath);
        return Task.FromResult(entry is not null && !entry.Hidden && entry.AutostartEnabled);
    }

    public async Task SetEnabledAsync(bool enabled, string executablePath, string arguments, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("Executable path must be absolute.", nameof(executablePath));

        Directory.CreateDirectory(_folder);
        var staging = FilePath + ".tmp";
        await File.WriteAllTextAsync(staging, BuildEntry(executablePath, arguments), cancellationToken).ConfigureAwait(false);
        File.Move(staging, FilePath, overwrite: true);
    }

    internal static string BuildEntry(string executablePath, string arguments) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=Zelora Tune with AI
        Comment=Starts Zelora Tune with AI when you sign in.
        Exec={QuoteExec(executablePath)}{(string.IsNullOrWhiteSpace(arguments) ? string.Empty : " " + arguments)}
        Icon=zeloratune
        Terminal=false
        X-GNOME-Autostart-enabled=true
        X-GNOME-Autostart-Delay=10
        X-KDE-autostart-after=panel
        NoDisplay=true

        """;

    /// <summary>Exec quoting per the Desktop Entry spec: double quotes, with " ` $ \ escaped.</summary>
    internal static string QuoteExec(string path)
    {
        if (path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
            return path;
        var escaped = path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
