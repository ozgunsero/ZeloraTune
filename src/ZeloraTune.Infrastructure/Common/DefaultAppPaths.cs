// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Infrastructure.Common;

/// <summary>
/// Resolves application directories using .NET special folders, which map to the conventional location on each OS
/// (Windows <c>%APPDATA%</c>/<c>%LOCALAPPDATA%</c>, Linux <c>~/.config</c>/<c>~/.local/share</c>, macOS equivalents).
/// Logs go to the local, non-roaming folder; data the elevated process must be able to trust goes to the
/// admin-only <see cref="ProtectedDataDirectory"/>.
/// </summary>
public sealed class DefaultAppPaths : IAppPaths
{
    public const string AppFolderName = "ZeloraTune";

    public DefaultAppPaths()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), AppFolderName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), AppFolderName),
            Path.Combine(AppContext.BaseDirectory, "Locales"),
            DefaultProtectedRoot)
    {
    }

    /// <summary>Explicit roots for tests: the protected root is a plain sub-folder of <paramref name="localRoot"/>.</summary>
    public DefaultAppPaths(string roamingRoot, string localRoot, string bundledLocalesDirectory)
        : this(roamingRoot, localRoot, bundledLocalesDirectory, Path.Combine(localRoot, "Protected"))
    {
    }

    /// <summary>Explicit roots — used for portable mode (user data next to the executable) and tests.</summary>
    public DefaultAppPaths(string roamingRoot, string localRoot, string bundledLocalesDirectory, string protectedRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roamingRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(localRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundledLocalesDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedRoot);

        DataDirectory = roamingRoot;
        SettingsFile = Path.Combine(roamingRoot, "settings.json");
        UserLocalesDirectory = Path.Combine(roamingRoot, "Locales");
        BundledLocalesDirectory = bundledLocalesDirectory;
        ProtectedDataDirectory = protectedRoot;
        QuarantineDirectory = Path.Combine(protectedRoot, "Quarantine", SafeSegment(Environment.UserName));
        LogsDirectory = Path.Combine(localRoot, "Logs");
    }

    /// <summary>Machine-wide, admin-only data root (<c>%ProgramData%\ZeloraTune</c> on Windows).</summary>
    public static string DefaultProtectedRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppFolderName);

    public string DataDirectory { get; }

    public string SettingsFile { get; }

    public string BundledLocalesDirectory { get; }

    public string UserLocalesDirectory { get; }

    public string ProtectedDataDirectory { get; }

    public string QuarantineDirectory { get; }

    public string LogsDirectory { get; }

    private static string SafeSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
        return cleaned.Length == 0 ? "user" : cleaned;
    }
}
