// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Win32;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Platform.Windows.Debloat;

/// <summary>One setting a tweak changes. Every part knows both its applied value and the Windows default.</summary>
internal abstract record TweakPart;

/// <summary>A registry value. <see cref="Default"/> <c>null</c>: Windows' default is "value absent" (policies).</summary>
internal sealed record RegistryValuePart(RegistryHive Hive, string Key, string Name, object Applied, object? Default, RegistryValueKind Kind = RegistryValueKind.DWord) : TweakPart
{
    public RegistryValuePart(RegistryHive hive, string key, string name, int applied, int? @default)
        : this(hive, key, name, (object)applied, @default.HasValue ? (object)@default.Value : null, RegistryValueKind.DWord)
    {
    }
}

/// <summary>A key whose presence is the tweak: <see cref="SubKey"/> with an empty default value; reverting deletes <see cref="Key"/>.</summary>
internal sealed record RegistryKeyPart(RegistryHive Hive, string Key, string SubKey) : TweakPart;

internal enum ServiceStart
{
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled,
}

/// <summary>A service's start type; missing services are skipped (not every edition has every service).</summary>
internal sealed record ServicePart(string Name, ServiceStart Applied, ServiceStart Default) : TweakPart;

/// <summary>A scheduled task that the tweak disables; missing tasks are skipped.</summary>
internal sealed record TaskPart(string Path) : TweakPart;

/// <summary>The Ultimate Performance power plan as the active plan.</summary>
internal sealed record PowerPlanPart : TweakPart;

/// <summary>Hibernation (and with it Fast Startup and <c>hiberfil.sys</c>) switched off.</summary>
internal sealed record HibernationPart : TweakPart;

/// <param name="Info">Public description.</param>
/// <param name="MinBuild">First Windows build the tweak means anything on.</param>
/// <param name="Parts">What it changes.</param>
/// <param name="RefreshesMouse">Pointer settings are pushed to the running session after a change.</param>
internal sealed record TweakRule(DebloatRuleInfo Info, int MinBuild, IReadOnlyList<TweakPart> Parts, bool RefreshesMouse = false);

/// <summary>Every tweak the module offers, with the Windows default of every setting it touches.</summary>
internal static class DebloatCatalog
{
    public const int Windows11 = 22000;

    /// <summary>Windows 11 24H2, the first version with Recall.</summary>
    public const int Windows11_24H2 = 26100;

    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryHive Hkcu = RegistryHive.CurrentUser;

    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows";
    private const string UserPolicies = @"Software\Policies\Microsoft\Windows";
    private const string ContentDelivery = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string ExplorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    /// <summary>The power scheme Windows ships hidden; it is duplicated under <see cref="UltimatePlan"/>.</summary>
    public static readonly Guid UltimateTemplate = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    /// <summary>The app's own copy of the Ultimate Performance plan (a fixed GUID, so it is found again and never duplicated twice).</summary>
    public static readonly Guid UltimatePlan = new("5a3d1f6e-7c42-4b8e-9d15-2e0f6c8b7a91");

    /// <summary>Windows' default "Balanced" plan, active again after the tweak is reverted.</summary>
    public static readonly Guid BalancedPlan = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    public const string ClassicMenuKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

    private static readonly DebloatPreset[] All = [DebloatPreset.Recommended, DebloatPreset.Gaming, DebloatPreset.Strict];
    private static readonly DebloatPreset[] Gaming = [DebloatPreset.Gaming];
    private static readonly DebloatPreset[] Strict = [DebloatPreset.Strict];
    private static readonly DebloatPreset[] None = [];

    public static IReadOnlyList<TweakRule> Rules { get; } =
    [
        // ---------- Privacy: telemetry, tracking and ads ----------
        Rule("Telemetry", DebloatCategory.Privacy, DebloatRisk.Safe, All, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hklm, $@"{Policies}\DataCollection", "AllowTelemetry", 0, null),
            new ServicePart("DiagTrack", ServiceStart.Disabled, ServiceStart.Automatic),
            new ServicePart("dmwappushservice", ServiceStart.Disabled, ServiceStart.Manual),
        ]),
        Rule("TelemetryTasks", DebloatCategory.Privacy, DebloatRisk.Safe, All, parts:
        [
            new TaskPart(@"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser"),
            new TaskPart(@"\Microsoft\Windows\Application Experience\ProgramDataUpdater"),
            new TaskPart(@"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator"),
            new TaskPart(@"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip"),
        ]),
        Rule("AdvertisingId", DebloatCategory.Privacy, DebloatRisk.Safe, All, parts:
        [
            new RegistryValuePart(Hkcu, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, 1),
            new RegistryValuePart(Hklm, $@"{Policies}\AdvertisingInfo", "DisabledByGroupPolicy", 1, null),
        ]),
        Rule("TailoredExperiences", DebloatCategory.Privacy, DebloatRisk.Safe, All, parts:
        [
            new RegistryValuePart(Hkcu, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1),
            new RegistryValuePart(Hkcu, $@"{UserPolicies}\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1, null),
        ]),
        Rule("BingSearch", DebloatCategory.Privacy, DebloatRisk.Safe, All, restartsExplorer: true, parts:
        [
            new RegistryValuePart(Hkcu, $@"{UserPolicies}\Explorer", "DisableSearchBoxSuggestions", 1, null),
            new RegistryValuePart(Hkcu, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, null),
        ]),
        Rule("LockScreenTips", DebloatCategory.Privacy, DebloatRisk.Safe, All, parts:
        [
            new RegistryValuePart(Hkcu, ContentDelivery, "RotatingLockScreenOverlayEnabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-338387Enabled", 0, 1),
        ]),
        Rule("Suggestions", DebloatCategory.Privacy, DebloatRisk.Safe, All, parts:
        [
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-338388Enabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-338389Enabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-310093Enabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-353694Enabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SubscribedContent-353696Enabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SoftLandingEnabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "SystemPaneSuggestionsEnabled", 0, 1),
        ]),
        Rule("ErrorReporting", DebloatCategory.Privacy, DebloatRisk.Moderate, Strict, parts:
        [
            new RegistryValuePart(Hklm, $@"{Policies}\Windows Error Reporting", "Disabled", 1, null),
        ]),

        // ---------- Modern features: AI, widgets and annoyances ----------
        Rule("ConsumerFeatures", DebloatCategory.ModernFeatures, DebloatRisk.Safe, All, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hklm, $@"{Policies}\CloudContent", "DisableWindowsConsumerFeatures", 1, null),
            new RegistryValuePart(Hkcu, ContentDelivery, "SilentInstalledAppsEnabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "PreInstalledAppsEnabled", 0, 1),
            new RegistryValuePart(Hkcu, ContentDelivery, "OemPreInstalledAppsEnabled", 0, 1),
        ]),
        Rule("Copilot", DebloatCategory.ModernFeatures, DebloatRisk.Safe, Strict, restartsExplorer: true, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hkcu, $@"{UserPolicies}\WindowsCopilot", "TurnOffWindowsCopilot", 1, null),
            new RegistryValuePart(Hklm, $@"{Policies}\WindowsCopilot", "TurnOffWindowsCopilot", 1, null),
        ]),
        Rule("Recall", DebloatCategory.ModernFeatures, DebloatRisk.Safe, Strict, minBuild: Windows11_24H2, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hkcu, $@"{UserPolicies}\WindowsAI", "DisableAIDataAnalysis", 1, null),
            new RegistryValuePart(Hklm, $@"{Policies}\WindowsAI", "DisableAIDataAnalysis", 1, null),
        ]),
        Rule("Widgets", DebloatCategory.ModernFeatures, DebloatRisk.Safe, Strict, restartsExplorer: true, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hklm, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, null),
            new RegistryValuePart(Hklm, $@"{Policies}\Windows Feeds", "EnableFeeds", 0, null),
        ]),
        Rule("Cortana", DebloatCategory.ModernFeatures, DebloatRisk.Safe, Strict, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hklm, $@"{Policies}\Windows Search", "AllowCortana", 0, null),
        ]),
        Rule("OneDrive", DebloatCategory.ModernFeatures, DebloatRisk.Advanced, Strict, restartsExplorer: true, requiresRestart: true, parts:
        [
            new RegistryValuePart(Hklm, $@"{Policies}\OneDrive", "DisableFileSyncNGSC", 1, null),
        ]),

        // ---------- System tweaks ----------
        Rule("ClassicContextMenu", DebloatCategory.SystemTweaks, DebloatRisk.Safe, None, minBuild: Windows11, restartsExplorer: true, parts:
        [
            new RegistryKeyPart(Hkcu, ClassicMenuKey, "InprocServer32"),
        ]),
        Rule("ShowFileExtensions", DebloatCategory.SystemTweaks, DebloatRisk.Safe, None, restartsExplorer: true, parts:
        [
            new RegistryValuePart(Hkcu, ExplorerAdvanced, "HideFileExt", 0, 1),
        ]),
        Rule("ShowHiddenFiles", DebloatCategory.SystemTweaks, DebloatRisk.Moderate, None, restartsExplorer: true, parts:
        [
            new RegistryValuePart(Hkcu, ExplorerAdvanced, "Hidden", 1, 2),
        ]),
        Rule("OpenToThisPc", DebloatCategory.SystemTweaks, DebloatRisk.Safe, None, restartsExplorer: true, parts:
        [
            new RegistryValuePart(Hkcu, ExplorerAdvanced, "LaunchTo", 1, null),
        ]),
        Rule("GameDvr", DebloatCategory.SystemTweaks, DebloatRisk.Safe, Gaming, parts:
        [
            new RegistryValuePart(Hkcu, @"System\GameConfigStore", "GameDVR_Enabled", 0, 1),
            new RegistryValuePart(Hkcu, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, null),
            new RegistryValuePart(Hklm, $@"{Policies}\GameDVR", "AllowGameDVR", 0, null),
        ]),
        new(Info("MouseAcceleration", DebloatCategory.SystemTweaks, DebloatRisk.Safe, Gaming), 0,
        [
            new RegistryValuePart(Hkcu, @"Control Panel\Mouse", "MouseSpeed", "0", "1", RegistryValueKind.String),
            new RegistryValuePart(Hkcu, @"Control Panel\Mouse", "MouseThreshold1", "0", "6", RegistryValueKind.String),
            new RegistryValuePart(Hkcu, @"Control Panel\Mouse", "MouseThreshold2", "0", "10", RegistryValueKind.String),
        ], RefreshesMouse: true),
        Rule("UltimatePerformance", DebloatCategory.SystemTweaks, DebloatRisk.Moderate, Gaming, parts: [new PowerPlanPart()]),
        Rule("Hibernation", DebloatCategory.SystemTweaks, DebloatRisk.Moderate, None, parts: [new HibernationPart()]),
        Rule("SysMain", DebloatCategory.SystemTweaks, DebloatRisk.Advanced, None, parts:
        [
            new ServicePart("SysMain", ServiceStart.Disabled, ServiceStart.Automatic),
        ]),
        Rule("SearchIndexing", DebloatCategory.SystemTweaks, DebloatRisk.Advanced, Gaming, parts:
        [
            new ServicePart("WSearch", ServiceStart.Disabled, ServiceStart.AutomaticDelayed),
        ]),
    ];

    public static TweakRule? Find(string id) => Rules.FirstOrDefault(r => string.Equals(r.Info.Id, id, StringComparison.Ordinal));

    private static TweakRule Rule(
        string id,
        DebloatCategory category,
        DebloatRisk risk,
        DebloatPreset[] presets,
        IReadOnlyList<TweakPart> parts,
        int minBuild = 0,
        bool restartsExplorer = false,
        bool requiresRestart = false) =>
        new(Info(id, category, risk, presets, restartsExplorer, requiresRestart), minBuild, parts);

    private static DebloatRuleInfo Info(string id, DebloatCategory category, DebloatRisk risk, DebloatPreset[] presets, bool restartsExplorer = false, bool requiresRestart = false) =>
        new(id, category, risk, presets.ToHashSet(), restartsExplorer, requiresRestart);
}
