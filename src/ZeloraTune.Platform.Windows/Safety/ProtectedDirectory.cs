// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security.AccessControl;
using System.Security.Principal;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>The protected data folder exists but belongs to someone else, so its contents cannot be trusted.</summary>
public sealed class UntrustedDirectoryException(string path, string? owner)
    : Exception($"The folder '{path}' is owned by '{owner ?? "?"}', not by Administrators or SYSTEM; refusing to use it.")
{
    public string Path { get; } = path;

    public string? Owner { get; } = owner;
}

/// <summary>
/// Creates and verifies folders that only Administrators and SYSTEM can modify. The app always runs elevated, so any
/// file it later trusts (backups it restores, journals that start services, task definitions, extracted runtime files)
/// must not be writable by the user's non-elevated processes — otherwise those processes could get code or data run
/// with admin rights without a UAC prompt.
/// <para>
/// <c>%ProgramData%</c> lets standard users create sub-folders, so an existing folder is only trusted when it is owned by
/// Administrators or SYSTEM (a squatter would own it). Its access list is then reset to the expected one.
/// </para>
/// </summary>
public static class ProtectedDirectory
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>Creates (or verifies and re-secures) <paramref name="path"/>. Must run elevated.</summary>
    /// <exception cref="UntrustedDirectoryException">The folder exists and is owned by someone else.</exception>
    public static void Ensure(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            directory.Create(CreateSecurity());
            directory.Refresh();
        }

        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UntrustedDirectoryException(path, "reparse point");

        var current = directory.GetAccessControl(AccessControlSections.Owner);
        var owner = current.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrustedOwner(owner))
            throw new UntrustedDirectoryException(path, TryTranslate(owner));

        // Owned by us: (re)apply the expected protected ACL, dropping anything added since.
        directory.SetAccessControl(CreateSecurity());
    }

    /// <summary>Administrators-or-SYSTEM ownership is what a standard user cannot fake.</summary>
    public static bool IsTrustedOwner(SecurityIdentifier? owner) => owner is not null && (owner == Administrators || owner == LocalSystem);

    /// <summary>
    /// Protected DACL (no inheritance from <c>%ProgramData%</c>): full control for SYSTEM and Administrators only,
    /// inherited by everything below. Standard users get no access — the vault holds their deleted files.
    /// </summary>
    public static DirectorySecurity CreateSecurity()
    {
        var security = new DirectorySecurity();
        // Explicit owner: an elevated token may otherwise stamp the user's own SID (policy-dependent).
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static string? TryTranslate(SecurityIdentifier? sid)
    {
        try
        {
            return sid?.Translate(typeof(NTAccount)).Value ?? sid?.Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid?.Value;
        }
    }
}
