// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ZeloraTune.Core.Common;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Booster;

/// <summary>An app closed by game mode, with what is needed to start it again exactly as it was started.</summary>
/// <param name="Name">Process name.</param>
/// <param name="Path">Executable.</param>
/// <param name="Arguments">Original command-line arguments.</param>
/// <param name="AppUserModelId">Package app id of a Store (MSIX) app, which can only be started through the shell.</param>
public sealed record ClosedApp(string Name, string Path, string Arguments, string? AppUserModelId = null);

/// <summary>
/// Closes background apps of the signed-in user for game mode and starts them again afterwards. Apps are asked to
/// close first (WM_CLOSE to each of their windows, as when the user closes them) and only ended if they ignore that.
/// Restarts use the user's own, non-elevated rights — the apps never ran as administrator.
/// </summary>
internal static unsafe partial class BackgroundApps
{
    private const uint WmClose = 0x0010;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int AppUserModelIdMaxLength = 130;
    private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Background apps that are safe to close and restart and never needed by a game: cloud sync, messengers, phone
    /// link, widgets, remote access and updater/helper tray apps. Voice chat (Discord), browsers, music and peripheral
    /// software (mouse/keyboard/RGB, GPU overlays) are deliberately not on the list.
    /// </summary>
    public static IReadOnlyList<string> DefaultGameModeApps { get; } =
    [
        // Cloud sync
        "OneDrive", "Dropbox", "GoogleDriveFS", "iCloudDrive", "iCloudServices", "MEGAsync", "pCloud",
        // Messengers and meetings
        "ms-teams", "Teams", "Slack", "Skype", "Zoom", "WhatsApp", "WhatsApp.Root", "Telegram", "Signal", "Viber",
        // Phone link, nearby sharing, widgets
        "PhoneExperienceHost", "YourPhone", "CrossDeviceService", "CrossDeviceResume", "nearby_share", "Widgets", "WidgetService",
        // Remote access user interface (the remote-access service itself keeps running)
        "TeamViewer", "AnyDesk",
        // Updaters and helper tray apps
        "AdobeCollabSync", "CCXProcess", "Creative Cloud", "jusched", "AdobeARM", "EpicWebHelper", "DSATray",
    ];

    /// <summary>
    /// Windows components that Windows starts again itself when they are needed (opening Phone Link or the widget
    /// board). Starting them explicitly would pop up their window, so game mode only closes them.
    /// </summary>
    private static readonly HashSet<string> StartedOnDemandByWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "PhoneExperienceHost", "YourPhone", "CrossDeviceService", "CrossDeviceResume", "Widgets", "WidgetService",
    };

    /// <param name="names">Process names (without <c>.exe</c>) to close.</param>
    /// <param name="excluded">User's protected processes (never closed).</param>
    /// <param name="isCritical">Platform protection policy.</param>
    /// <param name="beforeClose">Called before each app is closed (journal), so a crash can still restart it.</param>
    /// <param name="failures">Collects apps that could not be closed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static List<ClosedApp> Close(
        IReadOnlyList<string> names,
        IReadOnlySet<string> excluded,
        Func<string, bool> isCritical,
        Action<ClosedApp> beforeClose,
        List<ItemResult> failures,
        CancellationToken cancellationToken)
    {
        var wanted = names.Where(n => !excluded.Contains(n) && !isCritical(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var session = Process.GetCurrentProcess().SessionId;
        var closed = new List<ClosedApp>();

        var candidates = Process.GetProcesses()
            .Where(p => SafeName(p) is { } name && wanted.Contains(name) && SafeSession(p) == session && p.Id != Environment.ProcessId)
            .ToList();
        try
        {
            // One entry per executable: multi-process apps (Teams, Creative Cloud) are restarted once, with the
            // arguments of their oldest process — the one the user or Windows started.
            foreach (var group in candidates.GroupBy(p => ProcessPath(p) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (group.Key.Length == 0)
                    continue; // unknown path: could not be restarted, so leave it running

                var processes = group.ToList();
                var root = processes.OrderBy(SafeStartTime).First();
                var app = new ClosedApp(
                    root.ProcessName, group.Key, CommandLines.Split(CommandLineOf(root.Id) ?? string.Empty).Arguments, AppUserModelIdOf(root.Id));
                beforeClose(app);

                if (CloseGracefully(processes))
                    closed.Add(app);
                else
                    failures.Add(new ItemResult(app.Name, ItemOutcome.Failed));
            }
        }
        finally
        {
            foreach (var process in candidates)
                process.Dispose();
        }

        return closed;
    }

    /// <summary>Starts an app closed by game mode again, with the user's normal rights.</summary>
    public static bool Relaunch(ClosedApp app)
    {
        if (StartedOnDemandByWindows.Contains(app.Name))
            return true;

        // Store (MSIX) apps cannot be started from their executable; the shell activates them by app id.
        var (exe, arguments) = app.AppUserModelId is { } id && IsValidAppUserModelId(id)
            ? (System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), @"shell:AppsFolder\" + id)
            : (app.Path, app.Arguments);
        if (!File.Exists(exe))
            return false;
        var directory = System.IO.Path.GetDirectoryName(exe);
        try
        {
            if (IsElevated())
                UnelevatedProcess.Start(exe, arguments, directory).Dispose();
            else
                Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, WorkingDirectory = directory })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool CloseGracefully(List<Process> processes)
    {
        var windows = TopLevelWindows();
        foreach (var process in processes)
        {
            foreach (var window in windows)
            {
                if (GetWindowThreadProcessId(window, out var pid) != 0 && pid == process.Id)
                    PostMessage(window, WmClose, 0, 0);
            }
        }

        var deadline = DateTime.UtcNow + GracePeriod;
        foreach (var process in processes)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (!process.WaitForExit(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
            {
                try
                {
                    process.Kill(entireProcessTree: true); // tray apps without windows ignore WM_CLOSE
                    process.WaitForExit(TimeSpan.FromSeconds(10)); // generous: the system may be busy
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                }
            }
        }

        return processes.All(HasExited);
    }

    private static List<nint> TopLevelWindows()
    {
        var windows = new List<nint>();
        var handle = GCHandle.Alloc(windows);
        try
        {
            EnumWindows(&Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return windows;
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint window, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(window);
        return 1;
    }

    private static string? CommandLineOf(int processId)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {processId}");
            using var results = searcher.Get();
            foreach (var item in results.Cast<ManagementObject>())
            {
                using (item)
                    return item["CommandLine"] as string;
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
        }

        return null;
    }

    /// <summary>Package app id ("Family_publisherId!App") of a packaged process, or <c>null</c> for a classic desktop app.</summary>
    internal static string? AppUserModelIdOf(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == 0)
            return null;
        try
        {
            var buffer = stackalloc char[AppUserModelIdMaxLength + 1];
            var length = (uint)(AppUserModelIdMaxLength + 1);
            return GetApplicationUserModelId(handle, ref length, buffer) == 0 && length > 1
                ? new string(buffer, 0, (int)length - 1)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>The id ends up on a command line: allow only the characters package names and app ids consist of.</summary>
    internal static bool IsValidAppUserModelId(string id) =>
        id.Length is > 3 and <= AppUserModelIdMaxLength &&
        id.Count(c => c == '!') == 1 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '!');

    private static string? ProcessPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? SafeName(Process process)
    {
        try
        {
            return process.ProcessName;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static int SafeSession(Process process)
    {
        try
        {
            return process.SessionId;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }

    private static DateTime SafeStartTime(Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return DateTime.MaxValue;
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint state);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    // LibraryImport, unlike DllImport, does not probe for the A/W suffix: the export is PostMessageW.
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial int GetApplicationUserModelId(nint process, ref uint length, char* applicationUserModelId);
}
