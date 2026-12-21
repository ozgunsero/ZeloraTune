// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.Debloat;

/// <summary>
/// The pre-installed Store apps the module offers to remove, and the ones it never removes. Only apps named here are
/// ever listed; everything else stays with the regular uninstaller. A name ending in <c>*</c> is a prefix.
/// </summary>
internal static class AppxBloatCatalog
{
    /// <summary>Removing them loses nothing Windows or other apps depend on.</summary>
    private static readonly string[] SafeToRemove =
    [
        "Clipchamp.Clipchamp",
        "Microsoft.BingNews",
        "Microsoft.BingWeather",
        "Microsoft.BingFinance",
        "Microsoft.BingSports",
        "Microsoft.BingSearch",
        "Microsoft.MicrosoftSolitaireCollection",
        "Microsoft.GetHelp",
        "Microsoft.Getstarted",
        "Microsoft.MixedReality.Portal",
        "Microsoft.People",
        "Microsoft.WindowsMaps",
        "Microsoft.MicrosoftStickyNotes",
        "Microsoft.ZuneMusic",
        "Microsoft.ZuneVideo",
        "Microsoft.YourPhone",
        "Microsoft.WindowsFeedbackHub",
        "Microsoft.MicrosoftOfficeHub",
        "Microsoft.SkypeApp",
        "Microsoft.Todos",
        "Microsoft.PowerAutomateDesktop",
        "Microsoft.549981C3F5F10", // Cortana
        "Microsoft.3DBuilder",
        "Microsoft.Microsoft3DViewer",
        "Microsoft.MSPaint", // Paint 3D (the classic Paint is Microsoft.Paint)
        "Microsoft.Print3D",
        "Microsoft.Windows.DevHome",
        "Microsoft.Wallet",
        "Microsoft.Messaging",
        "Microsoft.OneConnect",
        "king.com.*",
        "BytedancePte.Ltd.TikTok",
    ];

    /// <summary>Part of the Windows ecosystem: listed, but never pre-selected by a preset.</summary>
    private static readonly string[] Caution =
    [
        "Microsoft.OneDriveSync",
        "Microsoft.GamingApp",
        "Microsoft.XboxApp",
        "Microsoft.XboxGamingOverlay",
        "Microsoft.XboxGameOverlay",
        "Microsoft.XboxSpeechToTextOverlay",
        "Microsoft.Xbox.TCUI",
        "Microsoft.Paint",
        "Microsoft.WindowsNotepad",
        "Microsoft.ScreenSketch",
        "Microsoft.Windows.Photos",
        "Microsoft.WindowsCamera",
        "Microsoft.WindowsSoundRecorder",
        "Microsoft.WindowsAlarms",
        "Microsoft.Copilot",
        "Microsoft.OutlookForWindows",
        "microsoft.windowscommunicationsapps",
        "MSTeams",
        "MicrosoftTeams",
        "MicrosoftCorporationII.QuickAssist",
        "SpotifyAB.SpotifyMusic",
        "Disney.*",
        "Facebook.*",
        "AmazonVideo.PrimeVideo",
    ];

    /// <summary>Never removable: without them Windows can no longer install or update apps, or apps stop starting.</summary>
    private static readonly string[] Protected =
    [
        "Microsoft.WindowsStore",
        "Microsoft.StorePurchaseApp",
        "Microsoft.DesktopAppInstaller",
        "Microsoft.VCLibs*",
        "Microsoft.UI.Xaml*",
        "Microsoft.NET.*",
        "Microsoft.WindowsAppRuntime*",
        "Microsoft.Services.Store.Engagement",
        "Microsoft.SecHealthUI",
        "Microsoft.XboxIdentityProvider",
        "Microsoft.Windows.*",
        "Windows.*",
    ];

    /// <summary>The category for a removable app; <c>null</c> for apps that are protected or not in the catalog.</summary>
    public static AppxBloatCategory? Classify(string packageName)
    {
        if (IsProtected(packageName))
            return null;
        if (Matches(SafeToRemove, packageName))
            return AppxBloatCategory.SafeToRemove;
        if (Matches(Caution, packageName))
            return AppxBloatCategory.Caution;
        return null;
    }

    /// <summary>On the protected list. Explicitly listed apps (e.g. Photos) win over a protected prefix.</summary>
    public static bool IsProtected(string packageName) =>
        Matches(Protected, packageName) && !Exact(SafeToRemove, packageName) && !Exact(Caution, packageName);

    /// <summary>Package family names are <c>Name_PublisherId</c>: letters, digits, dot, dash and one underscore.</summary>
    public static bool IsValidFamilyName(string familyName) =>
        familyName.Length is > 3 and < 256
        && familyName.Count(c => c == '_') == 1
        && familyName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static bool Matches(string[] patterns, string name) => patterns.Any(p => p.EndsWith('*')
        ? name.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)
        : string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

    private static bool Exact(string[] patterns, string name) =>
        patterns.Any(p => !p.EndsWith('*') && string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
}
