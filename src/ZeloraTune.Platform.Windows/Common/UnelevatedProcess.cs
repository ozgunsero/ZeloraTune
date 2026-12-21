// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Starts programs <b>without</b> this process's administrator rights, using the token of the signed-in user's desktop
/// shell (Explorer). Used for commands whose content a non-elevated process could have chosen — per-user uninstall
/// entries in HKCU, uninstallers stored in user-writable folders — so running them can never grant admin rights to
/// whoever planted them.
/// </summary>
internal static class UnelevatedProcess
{
    /// <exception cref="Win32Exception">The shell is not running or the process could not be created
    /// (<see cref="NativeMethods.ErrorElevationRequired"/> when the program itself demands elevation).</exception>
    public static Process Start(string exe, string arguments, string? workingDirectory)
    {
        using var token = DuplicateShellToken();
        return Start(token, exe, arguments, workingDirectory);
    }

    /// <summary>
    /// A primary token copied from the desktop shell. Kept by a caller that ends the shell itself (Explorer restart),
    /// so it can still start the new shell with the user's normal rights.
    /// </summary>
    /// <exception cref="Win32Exception">The shell is not running or its token could not be copied.</exception>
    public static SafeAccessTokenHandle DuplicateShellToken()
    {
        var shell = NativeMethods.GetShellWindow();
        if (shell == 0 || NativeMethods.GetWindowThreadProcessId(shell, out var shellPid) == 0)
            throw new Win32Exception(1008, "The desktop shell is not running."); // ERROR_NO_TOKEN

        using var shellProcess = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, shellPid);
        if (shellProcess.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!NativeMethods.OpenProcessToken(shellProcess, NativeMethods.TokenDuplicate, out var shellToken))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        using (shellToken)
        {
            const uint access = NativeMethods.TokenQuery | NativeMethods.TokenDuplicate | NativeMethods.TokenAssignPrimary |
                                NativeMethods.TokenAdjustDefault | NativeMethods.TokenAdjustSessionId;
            if (!NativeMethods.DuplicateTokenEx(shellToken, access, 0, NativeMethods.SecurityImpersonation, NativeMethods.TokenPrimary, out var primary))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return primary;
        }
    }

    /// <summary>Starts <paramref name="exe"/> with a token from <see cref="DuplicateShellToken"/>.</summary>
    /// <exception cref="Win32Exception">The process could not be created.</exception>
    public static unsafe Process Start(SafeAccessTokenHandle primary, string exe, string arguments, string? workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(primary);
        if (!NativeMethods.CreateEnvironmentBlock(out var environment, primary, false))
            environment = 0;
        try
        {
            var commandLine = $"\"{exe}\" {arguments}".TrimEnd() + '\0';
            var startup = new NativeMethods.StartupInfo { Cb = sizeof(NativeMethods.StartupInfo) };
            NativeMethods.ProcessInformation info;
            fixed (char* line = commandLine)
            {
                if (!NativeMethods.CreateProcessWithToken(primary, 0, exe, line, environment == 0 ? 0 : NativeMethods.CreateUnicodeEnvironment,
                        environment, string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory, ref startup, out info))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                return Process.GetProcessById(info.ProcessId);
            }
            finally
            {
                NativeMethods.CloseHandle(info.Thread);
                NativeMethods.CloseHandle(info.Process);
            }
        }
        finally
        {
            if (environment != 0)
                NativeMethods.DestroyEnvironmentBlock(environment);
        }
    }

    private static readonly SecurityIdentifier[] StandardPrincipals =
    [
        new(WellKnownSidType.BuiltinUsersSid, null),
        new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.WorldSid, null),
        new(WellKnownSidType.InteractiveSid, null),
    ];

    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;

    /// <summary>
    /// Whether a standard (non-elevated) process of this user could replace <paramref name="exePath"/>: the file or its
    /// folder grants write/delete to Users, Authenticated Users, Everyone, Interactive or the user's own account, or the
    /// user owns either of them. Unknown or unreadable → <c>true</c> (treat as untrusted).
    /// </summary>
    public static bool IsWritableByStandardUser(string exePath)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principals = StandardPrincipals.Append(identity.User!).ToArray();
            var file = new FileInfo(exePath);
            if (!file.Exists)
                return true;

            var folder = file.Directory!;
            return Grants(file.GetAccessControl(), principals) || Grants(folder.GetAccessControl(), principals, isFolder: true) ||
                   (folder.Parent is { } parent && GrantsDeleteChild(parent.GetAccessControl(), principals));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or IdentityNotMappedException)
        {
            return true;
        }
    }

    /// <summary>Delete-child on the parent lets a user rename the program folder away and put their own in its place.</summary>
    private static bool GrantsDeleteChild(FileSystemSecurity security, SecurityIdentifier[] principals) =>
        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            (rule.FileSystemRights & FileSystemRights.DeleteSubdirectoriesAndFiles) != 0 &&
            rule.IdentityReference is SecurityIdentifier sid && principals.Contains(sid) &&
            !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly));

    private static bool Grants(FileSystemSecurity security, SecurityIdentifier[] principals, bool isFolder = false)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && principals.Contains(owner))
            return true;

        // Adding/replacing files in a folder needs WriteData (= create files); the file rights cover the exe itself.
        var rights = isFolder ? WriteRights | FileSystemRights.CreateFiles : WriteRights;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) != 0 &&
                rule.IdentityReference is SecurityIdentifier sid && principals.Contains(sid) &&
                !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
                return true;
        }

        return false;
    }
}
