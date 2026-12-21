// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Linux.Interop;

/// <summary>The few libc calls .NET has no managed equivalent for.</summary>
internal static partial class LibC
{
    private const string Library = "libc";

    /// <summary>Polite termination request (the process may save its state and exit).</summary>
    public const int SigTerm = 15;

    [LibraryImport(Library, EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport(Library, EntryPoint = "getuid")]
    public static partial uint GetUserId();

    [LibraryImport(Library, EntryPoint = "kill", SetLastError = true)]
    public static partial int Kill(int pid, int signal);

    /// <summary><c>true</c> when the process runs as root (euid 0).</summary>
    public static bool IsRoot
    {
        get
        {
            try
            {
                return GetEffectiveUserId() == 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    /// <summary>Real user id, or <c>null</c> where libc cannot be loaded (tests on another OS).</summary>
    public static uint? UserId
    {
        get
        {
            try
            {
                return GetUserId();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }
    }
}
