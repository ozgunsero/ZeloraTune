// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Security.Principal;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Steps that must run before anything else in an elevated process.
/// </summary>
internal static class SecureStartup
{
    private const string ExtractBaseVariable = "DOTNET_BUNDLE_EXTRACT_BASE_DIR";

    /// <summary>Minimum Windows build (10 2004): WinRT package management and the APIs the modules use.</summary>
    public const int MinimumWindowsBuild = 19041;

    /// <summary>
    /// <c>true</c> for the published single-file executable (assemblies have no file location), <c>false</c> when run
    /// from a build output folder during development.
    /// </summary>
#pragma warning disable IL3000 // The empty Location of a bundled assembly is exactly what is being tested here.
    public static bool IsSingleFileBundle { get; } = string.IsNullOrEmpty(typeof(SecureStartup).Assembly.Location);
#pragma warning restore IL3000

    /// <summary>
    /// Creates (or verifies) the admin-only data folder. Fails closed: if a standard user pre-created it, nothing in
    /// it can be trusted and the app refuses to start rather than use it.
    /// </summary>
    public static void EnsureProtectedRoot()
    {
        if (IsElevated)
            ProtectedDirectory.Ensure(ProtectedRoot);
        else
            Directory.CreateDirectory(ProtectedRoot);
    }

    /// <summary>The published executable always runs elevated (its manifest requires it).</summary>
    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>
    /// <c>%ProgramData%\ZeloraTune</c> (admin-only) when elevated. A non-elevated developer run (<c>dotnet ZeloraTune.dll</c>)
    /// cannot create admin-owned folders; it uses a per-user folder instead, which nothing elevated ever reads.
    /// </summary>
    public static string ProtectedRoot { get; } = IsElevated
        ? DefaultAppPaths.DefaultProtectedRoot
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DefaultAppPaths.AppFolderName, "Protected");

    /// <summary>
    /// The single-file executable unpacks its native libraries (Skia, HarfBuzz, ANGLE) to disk before <c>Main</c> runs —
    /// by default under <c>%TEMP%</c>, which the user's non-elevated processes can write. An elevated process loading
    /// DLLs from there could be handed planted code. So the first process relaunches itself with the extraction folder
    /// pointed at the admin-only data folder, and only that child loads any native code.
    /// </summary>
    /// <returns>The exit code to return from <c>Main</c>, or <c>null</c> when this process should carry on.</returns>
    public static int? RelaunchWithProtectedExtraction(string[] args, bool waitForExit)
    {
        if (!IsSingleFileBundle)
            return null;

        var target = Path.Combine(ProtectedRoot, "runtime");
        if (string.Equals(Environment.GetEnvironmentVariable(ExtractBaseVariable), target, StringComparison.OrdinalIgnoreCase))
            return null;

        Directory.CreateDirectory(target); // inherits the protected ACL
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment[ExtractBaseVariable] = target;

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not restart the application.");
        if (!waitForExit)
            return 0;
        child.WaitForExit();
        return child.ExitCode;
    }

    /// <summary>Windows version check; everything else the app needs (the .NET runtime, graphics) ships inside it.</summary>
    public static bool MeetsRequirements(out string detectedVersion)
    {
        var version = Environment.OSVersion.Version;
        detectedVersion = $"{version.Major}.{version.Minor}.{version.Build}";
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild);
    }
}
