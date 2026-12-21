// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// The registry half of the protection policy. Paths are compared in a canonical form — short hive names,
/// <c>HKCR</c> as <c>HKLM\SOFTWARE\Classes</c>, <c>HKU\&lt;SID&gt;</c> as <c>HKCU</c>, and the <c>WOW6432Node</c>
/// segment dropped — so no spelling or registry view slips past a rule.
/// <list type="bullet">
/// <item><b>Sealed trees</b>: nothing inside may be deleted, keys or values (SYSTEM, SAM, Windows NT, Policies…).</item>
/// <item><b>Structural keys</b>: the key itself may never be deleted, its entries may (Run, Uninstall, App Paths,
/// Classes\CLSID…), plus every key directly under a hive, every key directly under <c>Software\Microsoft</c> and
/// <c>…\Windows\CurrentVersion</c>, and every file-extension key under Classes.</item>
/// </list>
/// Values of the Windows Firewall rule store (inside SYSTEM) are the one deliberate exception: removing the rule of an
/// uninstalled program is a supported cleanup.
/// </summary>
internal static class RegistryProtection
{
    private static readonly string[] SealedTrees =
    [
        @"HKLM\SYSTEM", @"HKLM\SAM", @"HKLM\SECURITY", @"HKLM\HARDWARE", @"HKLM\BCD00000000", @"HKLM\COMPONENTS",
        @"HKLM\DRIVERS", @"HKLM\SCHEMA", @"HKLM\ELAM",
        @"HKLM\SOFTWARE\Microsoft\Windows NT", @"HKCU\Software\Microsoft\Windows NT",
        @"HKLM\SOFTWARE\Policies", @"HKCU\Software\Policies",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Policies",
        @"HKLM\SOFTWARE\Microsoft\Windows Defender", @"HKLM\SOFTWARE\Microsoft\Cryptography",
        @"HKLM\SOFTWARE\Microsoft\SystemCertificates", @"HKCU\Software\Microsoft\SystemCertificates",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\SideBySide", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Group Policy",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FolderDescriptions",
        @"HKLM\SOFTWARE\Microsoft\.NETFramework", @"HKLM\SOFTWARE\Microsoft\Active Setup", @"HKLM\SOFTWARE\Microsoft\Ole",
        @"HKLM\SOFTWARE\Microsoft\Rpc", @"HKLM\SOFTWARE\Microsoft\WindowsRuntime",
        @"HKLM\SOFTWARE\Classes\Interface",
        @"HKLM\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel",
        @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel",
    ];

    /// <summary>Exact keys (segment patterns, <c>*</c> = any one segment) that must stay even when emptied.</summary>
    private static readonly string[][] StructuralKeys =
    [
        .. new[]
        {
            @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes",
            @"*\*\Classes\CLSID", @"*\*\Classes\AppID", @"*\*\Classes\TypeLib", @"*\*\Classes\Installer",
            @"*\*\Classes\Installer\Products", @"*\*\Classes\Installer\Features", @"*\*\Classes\Installer\UpgradeCodes",
            @"*\*\Classes\Installer\Components", @"*\*\Classes\Installer\Patches", @"*\*\Classes\Applications",
            @"*\*\Classes\SystemFileAssociations", @"*\*\Classes\*\shell", @"*\*\Classes\*\shellex",
            @"*\*\Classes\*\shellex\ContextMenuHandlers", @"*\*\Classes\Directory\Background",
            @"*\*\Classes\Directory\Background\shell", @"*\*\Classes\Directory\Background\shellex",
            @"*\*\Classes\Directory\Background\shellex\ContextMenuHandlers", @"*\*\Classes\Local Settings",
            @"*\*\Classes\Local Settings\Software", @"*\*\Classes\Local Settings\Software\Microsoft",
            @"*\*\Classes\Local Settings\Software\Microsoft\Windows", @"*\*\Classes\Local Settings\Software\Microsoft\Windows\Shell",
            @"*\*\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", @"*\*\Classes\MIME", @"*\*\Classes\MIME\Database",
            @"*\*\Classes\MIME\Database\Content Type",
            @"*\Software\Microsoft\Windows\CurrentVersion\Installer\UserData\*",
            @"*\Software\Microsoft\Windows\CurrentVersion\Installer\UserData\*\Products",
            @"*\Software\Microsoft\Windows\CurrentVersion\Installer\UserData\*\Components",
            @"*\Software\Microsoft\Installer\Products", @"*\Software\Microsoft\Installer\Features", @"*\Software\Microsoft\Installer\UpgradeCodes",
            @"*\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\*",
            @"*\Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
            @"*\Software\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects",
            @"*\Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved",
        }.Select(Segments),
    ];

    /// <summary>Classes keys whose direct children are system verbs/handlers rather than one app's registration.</summary>
    private static readonly HashSet<string> SystemClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "Directory", "Folder", "Drive", "AllFilesystemObjects", "Unknown", "exefile", "lnkfile", "batfile", "cmdfile",
        "comfile", "dllfile", "Msi.Package", "regfile", "inffile", "scrfile", "txtfile", "http", "https", "mailto", "ms-settings",
    };

    /// <summary>Verbs Windows itself defines on the system classes.</summary>
    private static readonly HashSet<string> StandardVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "opennewwindow", "opennewtab", "openas", "runas", "runasuser", "edit", "print", "printto", "explore",
        "find", "properties", "pintohome", "cmd", "powershell", "ContextMenuHandlers", "PropertySheetHandlers",
        "DragDropHandlers", "CopyHookHandlers", "FolderExtensions",
    };

    private static readonly string FirewallRules =Canonical(RegistryArtifactHandler.FirewallRulesKey)!;

    public static bool IsProtectedKey(string keyPath)
    {
        var key = Canonical(keyPath);
        if (key is null)
            return true; // unparsable: refuse
        var segments = key.Split('\\');
        if (segments.Length <= 2)
            return true; // hive root, or a key directly under it (SOFTWARE, Software, Control Panel…)
        if (IsSealed(key))
            return true;

        var below = segments[1..];
        if (Starts(below, "SOFTWARE", "Microsoft") && below.Length <= 3)
            return true; // Software\Microsoft\<product>
        if (Starts(below, "SOFTWARE", "Microsoft", "Windows") && below.Length <= 5)
            return true; // …\Windows, …\CurrentVersion, …\CurrentVersion\Run / Uninstall / App Paths / Explorer…
        var classes = ClassesIndex(segments);
        if (classes > 0)
        {
            var rest = segments.Length - classes - 1;
            if (rest == 1 && segments[^1].StartsWith('.'))
                return true; // file extension key
            if (rest >= 1 && SystemClasses.Contains(segments[classes + 1])
                && (rest <= 2 || StandardVerbs.Contains(segments[classes + 3])))
                return true; // Directory\shell, exefile\shell\open\command — but an app's own verb (Directory\shell\MyApp) may go

        }

        return StructuralKeys.Any(pattern => Matches(segments, pattern));
    }

    public static bool IsProtectedValue(string keyPath, string? valueName)
    {
        var key = Canonical(keyPath);
        if (key is null)
            return true;
        if (string.Equals(key, FirewallRules, StringComparison.OrdinalIgnoreCase))
            return false;
        return IsSealed(key);
    }

    /// <summary>Canonical comparison form, or <c>null</c> for an unknown hive.</summary>
    internal static string? Canonical(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var text = path.Trim().Replace('/', '\\').Trim('\\');
        if (text.StartsWith(@"Computer\", StringComparison.OrdinalIgnoreCase))
            text = text[@"Computer\".Length..];
        var parts = text.Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0)
            return null;

        switch (parts[0].ToUpperInvariant())
        {
            case "HKLM" or "HKEY_LOCAL_MACHINE":
                parts[0] = "HKLM";
                break;
            case "HKCU" or "HKEY_CURRENT_USER":
                parts[0] = "HKCU";
                break;
            case "HKCR" or "HKEY_CLASSES_ROOT":
                parts.RemoveAt(0);
                parts.InsertRange(0, ["HKLM", "SOFTWARE", "Classes"]);
                break;
            case "HKCC" or "HKEY_CURRENT_CONFIG":
                parts[0] = "HKCC";
                break;
            case "HKU" or "HKEY_USERS":
                if (parts.Count == 1)
                    return "HKU";
                var user = parts[1];
                parts.RemoveRange(0, 2);
                if (user.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                    parts.InsertRange(0, ["HKCU", "Software", "Classes"]);
                else
                    parts.Insert(0, "HKCU");
                break;
            default:
                return null;
        }

        parts.RemoveAll(p => p.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase));
        return string.Join('\\', parts);
    }

    private static bool IsSealed(string canonical)
    {
        foreach (var tree in SealedTrees)
        {
            if (canonical.StartsWith(tree, StringComparison.OrdinalIgnoreCase)
                && (canonical.Length == tree.Length || canonical[tree.Length] == '\\'))
                return true;
        }

        return false;
    }

    /// <summary>Index of the "Classes" segment of a classes root (HKLM\SOFTWARE\Classes, HKCU\Software\Classes), or -1.</summary>
    private static int ClassesIndex(string[] segments) =>
        segments.Length > 2 && segments[1].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("Classes", StringComparison.OrdinalIgnoreCase) ? 2 : -1;

    private static bool Starts(string[] segments, params string[] prefix) =>
        segments.Length >= prefix.Length && prefix.Select((p, i) => segments[i].Equals(p, StringComparison.OrdinalIgnoreCase)).All(b => b);

    private static bool Matches(string[] segments, string[] pattern) =>
        segments.Length == pattern.Length
        && pattern.Select((p, i) => p == "*" || segments[i].Equals(p, StringComparison.OrdinalIgnoreCase)).All(b => b);

    private static string[] Segments(string pattern) => pattern.Split('\\');
}
