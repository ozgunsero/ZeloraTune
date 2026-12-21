// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Platform.Linux.Common;

/// <summary>
/// The user's base directories per the XDG Base Directory specification, plus the user directories
/// (Downloads, Pictures…) from <c>~/.config/user-dirs.dirs</c>, which follow the desktop language
/// ("İndirilenler", "Téléchargements"…).
/// </summary>
public sealed record XdgDirectories(string Home, string Config, string Data, string Cache, string State, string? Runtime)
{
    public static XdgDirectories Current { get; } = FromEnvironment(Environment.GetEnvironmentVariable);

    public string Autostart => Path.Combine(Config, "autostart");

    public string SystemdUser => Path.Combine(Config, "systemd", "user");

    public string Applications => Path.Combine(Data, "applications");

    public string Trash => Path.Combine(Data, "Trash");

    internal static XdgDirectories FromEnvironment(Func<string, string?> env)
    {
        var home = env("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Dir(string variable, params string[] fallback) =>
            env(variable) is { Length: > 0 } value && Path.IsPathRooted(value) ? value : Path.Combine([home, .. fallback]);

        return new XdgDirectories(
            home,
            Dir("XDG_CONFIG_HOME", ".config"),
            Dir("XDG_DATA_HOME", ".local", "share"),
            Dir("XDG_CACHE_HOME", ".cache"),
            Dir("XDG_STATE_HOME", ".local", "state"),
            env("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? runtime : null);
    }

    /// <summary>A user directory (<c>DOWNLOAD</c>, <c>PICTURES</c>, <c>DOCUMENTS</c>…), or <c>null</c> when not configured.</summary>
    public string? UserDirectory(string name)
    {
        try
        {
            var file = Path.Combine(Config, "user-dirs.dirs");
            return File.Exists(file) ? ParseUserDirectory(File.ReadAllText(file), name, Home) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads <c>XDG_{name}_DIR="$HOME/…"</c> from user-dirs.dirs content.</summary>
    internal static string? ParseUserDirectory(string content, string name, string home)
    {
        var values = LinuxDistribution.ParseKeyValues(content);
        if (!values.TryGetValue($"XDG_{name}_DIR", out var value) || value.Length == 0)
            return null;
        if (value.StartsWith("$HOME", StringComparison.Ordinal))
            value = home + value[5..];
        if (!Path.IsPathRooted(value))
            return null;
        // A user dir equal to $HOME means "disabled".
        return Path.TrimEndingDirectorySeparator(value) == Path.TrimEndingDirectorySeparator(home) ? null : value;
    }
}
