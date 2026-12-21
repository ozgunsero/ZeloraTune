// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace ZeloraTune.Platform.Windows.Setup;

/// <summary>
/// Closes the running processes of an installed copy before its files are replaced (setup screen, <c>--install</c>,
/// in-app update). Every running window is first asked to exit through a named event, the same way the tray
/// "Exit" does, so game/work mode restores the services it stopped and unsaved settings are written. A process that is
/// still running after <see cref="GracefulTimeout"/> is ended. The request is per executable path
/// (<see cref="ExitEventNameFor"/>), so a portable copy elsewhere is never asked to exit.
/// </summary>
/// <remarks>
/// The events live in the <c>Global\</c> namespace so copies in other users' sessions get the request too. Creating a
/// global object needs the create-global privilege, which only elevated (or service) processes have, and their
/// default security admits only Administrators and SYSTEM: a standard user's process can neither create it first
/// nor signal it.
/// </remarks>
public static class RunningCopies
{
    private const string ExitEventPrefix = @"Global\ZeloraTune.Exit.";
    public const string WindowMutexName = @"Local\ZeloraTune.SingleInstance";

    public static readonly TimeSpan GracefulTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Name of the exit request event of the copy at <paramref name="executable"/>.</summary>
    public static string ExitEventNameFor(string executable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        var path = Path.GetFullPath(executable).ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path));
        return ExitEventPrefix + Convert.ToHexString(hash, 0, 16);
    }

    /// <summary><c>true</c> when a process of <paramref name="executable"/> runs in this user session.</summary>
    public static bool AnyRunningInThisSession(string executable)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var running = Find(executable);
        try
        {
            return running.Exists(p => p.SessionId == session);
        }
        finally
        {
            running.ForEach(p => p.Dispose());
        }
    }

    /// <summary>
    /// Asks every running copy of <paramref name="executable"/> to exit, waits, then ends what is left.
    /// </summary>
    /// <returns><c>true</c> when none is running any more.</returns>
    public static bool Close(string executable) => Close(executable, GracefulTimeout);

    internal static bool Close(string executable, TimeSpan gracefulTimeout)
    {
        var running = Find(executable);
        if (running.Count == 0)
            return true;
        try
        {
            AskToExit(executable, running, gracefulTimeout);

            foreach (var process in running.Where(p => !HasExited(p)))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                }
            }

            return running.TrueForAll(HasExited);
        }
        finally
        {
            running.ForEach(p => p.Dispose());
        }
    }

    private static void AskToExit(string executable, List<Process> running, TimeSpan gracefulTimeout)
    {
        EventWaitHandle exit;
        try
        {
            exit = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventNameFor(executable));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return; // not elevated (no global objects): the processes are ended instead
        }

        using (exit)
        {
            try
            {
                // Auto-reset wakes one waiting window per signal; keep signalling until all are gone.
                var deadline = Stopwatch.StartNew();
                while (running.Exists(p => !HasExited(p)) && deadline.Elapsed < gracefulTimeout)
                {
                    exit.Set();
                    Thread.Sleep(250);
                }
            }
            finally
            {
                // A copy started later must not find the request still pending.
                exit.Reset();
            }
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return true;
        }
    }

    private static List<Process> Find(string executable)
    {
        var full = Path.GetFullPath(executable);
        var found = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(full)))
        {
            var keep = false;
            try
            {
                keep = process.Id != Environment.ProcessId &&
                       string.Equals(process.MainModule?.FileName, full, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }

            if (keep)
                found.Add(process);
            else
                process.Dispose();
        }

        return found;
    }
}
