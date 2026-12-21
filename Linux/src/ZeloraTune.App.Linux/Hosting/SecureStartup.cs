// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.App.Hosting;

/// <summary>The private data folder exists but belongs to someone else or is open to others.</summary>
public sealed class UntrustedDirectoryException(string path)
    : IOException($"'{path}' is not owned by the current user or is accessible to other users.")
{
    public string Path { get; } = path;
}

/// <summary>
/// Steps that run before anything else on Linux. The app runs with the user's rights; the root operations go through
/// the packaged, root-owned helper. What the app later trusts (quarantine, boost journal, extracted content) lives in a
/// private folder (mode 0700) that must belong to the user — or, when started as root, in <c>/var/lib/zeloratune</c>.
/// </summary>
internal static class SecureStartup
{
#pragma warning disable IL3000 // The empty Location of a bundled assembly is exactly what is being tested here.
    public static bool IsSingleFileBundle { get; } = string.IsNullOrEmpty(typeof(SecureStartup).Assembly.Location);
#pragma warning restore IL3000

    public static bool IsElevated { get; } = LibC.IsRoot;

    public static string ProtectedRoot { get; } = IsElevated
        ? "/var/lib/zeloratune"
        : Path.Combine(XdgDirectories.Current.Data, DefaultAppPaths.AppFolderName, "Protected");

    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates (or verifies) the private folder. Fails closed when someone else owns it or can write into it.</summary>
    public static void EnsureProtectedRoot()
    {
        if (!Directory.Exists(ProtectedRoot))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ProtectedRoot)!);
            Directory.CreateDirectory(ProtectedRoot, PrivateMode);
        }

        var mode = File.GetUnixFileMode(ProtectedRoot);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new UntrustedDirectoryException(ProtectedRoot);
        var owner = LinuxTool.TryReadAsync("stat", ["-c", "%u", ProtectedRoot], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()?.Trim();
        if (owner is not null && LibC.UserId is { } uid && owner != uid.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new UntrustedDirectoryException(ProtectedRoot);
        if ((mode & ~PrivateMode) != 0)
            File.SetUnixFileMode(ProtectedRoot, PrivateMode); // tighten a folder an older version created 0755
    }

    /// <summary>A graphical session is needed for the window (headless roles do not need one).</summary>
    public static bool HasDisplay =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
}
