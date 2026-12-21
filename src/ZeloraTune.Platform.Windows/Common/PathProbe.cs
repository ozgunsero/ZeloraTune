// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Common;

internal enum PathState
{
    /// <summary>The file or folder exists.</summary>
    Exists,

    /// <summary>Certainly gone: the file system answered "not found" on a local, fixed drive.</summary>
    Missing,

    /// <summary>Cannot be decided safely (relative path, network or removable drive, access denied…): never reported.</summary>
    Unknown,
}

/// <summary>
/// Decides whether a path stored in the registry still exists — conservatively, because a wrong "missing" would remove
/// a valid entry. Only a definite "file/path not found" from a local fixed drive counts as missing. Paths from the
/// 32-bit registry view (<c>WOW6432Node</c>) are resolved as a 32-bit program would see them: <c>%ProgramFiles%</c>
/// is <c>Program Files (x86)</c> and <c>System32</c> is <c>SysWOW64</c>.
/// </summary>
internal static partial class PathProbe
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string System32 = Path.Combine(Windows, "System32");
    private static readonly string SysWow64 = Path.Combine(Windows, "SysWOW64");
    private static readonly string SysNative = Path.Combine(Windows, "Sysnative");
    private static readonly string WindowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

    /// <summary>Environment variables as a 32-bit program sees them, applied before the normal expansion.</summary>
    public static string Expand(string text, bool wow64)
    {
        if (wow64 && Environment.Is64BitOperatingSystem)
        {
            text = ReplaceVariable(text, "%ProgramFiles%", "%ProgramFiles(x86)%");
            text = ReplaceVariable(text, "%CommonProgramFiles%", "%CommonProgramFiles(x86)%");
        }

        return Environment.ExpandEnvironmentVariables(text);
    }

    /// <summary>The executable of a command line ("C:\a b\x.exe" /arg, rundll32 x.dll,Entry…) and its state.</summary>
    public static (string? Path, PathState State) CheckCommand(string? commandLine, bool wow64)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return (null, PathState.Unknown);
        var (exe, _) = CommandLines.Split(Expand(commandLine, wow64));
        return (exe, exe is null ? PathState.Unknown : Check(exe, wow64));
    }

    public static PathState Check(string? rawPath, bool wow64)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return PathState.Unknown;
        var path = Expand(rawPath.Trim().Trim('"').Trim(), wow64);
        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            path = path[4..];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Windows, path[@"\SystemRoot\".Length..]);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return PathState.Unknown;

        if (IsUnder(path, SysNative))
            path = System32 + path[SysNative.Length..];
        else if (wow64 && Environment.Is64BitOperatingSystem && IsUnder(path, System32))
            path = SysWow64 + path[System32.Length..];
        if (IsUnder(path, WindowsApps))
            return PathState.Unknown; // Store app folder: not readable even by administrators

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                return PathState.Unknown; // USB stick unplugged, network share offline, DVD…
        }
        catch (ArgumentException)
        {
            return PathState.Unknown;
        }

        // Long paths would fail with "path not found" without the \\?\ prefix (and look missing when they are not).
        var query = Path.GetFullPath(path);
        if (query.Length >= 248)
            query = @"\\?\" + query;
        if (GetFileAttributes(query) != uint.MaxValue)
            return PathState.Exists;
        return Marshal.GetLastPInvokeError() is ErrorFileNotFound or ErrorPathNotFound ? PathState.Missing : PathState.Unknown;
    }

    /// <summary>Whether <paramref name="path"/> lies inside the Windows folder (system components are never judged).</summary>
    public static bool IsInWindowsFolder(string path) => IsUnder(path, Windows);

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || path[folder.Length] == '\\');

    private static string ReplaceVariable(string text, string variable, string replacement) =>
        text.Replace(variable, replacement, StringComparison.OrdinalIgnoreCase);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributes(string path);
}
