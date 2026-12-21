// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Models;

/// <summary>The page tab a tweak belongs to (pre-installed apps have their own tab and model).</summary>
public enum DebloatCategory
{
    /// <summary>Telemetry, tracking and ads.</summary>
    Privacy,

    /// <summary>Copilot, Recall, widgets and other modern annoyances.</summary>
    ModernFeatures,

    /// <summary>Explorer, power and performance tweaks.</summary>
    SystemTweaks,
}

public enum DebloatRisk
{
    Safe,
    Moderate,
    Advanced,
}

/// <summary>A one-click selection of tweaks (and, for <see cref="Strict"/>, of removable apps).</summary>
public enum DebloatPreset
{
    Recommended,
    Gaming,
    Strict,
}

/// <summary>The live state of a tweak on this PC.</summary>
public enum DebloatState
{
    /// <summary>Windows' default behaviour is in effect.</summary>
    NotApplied,

    /// <summary>The tweak is fully in effect.</summary>
    Applied,

    /// <summary>Some of the tweak's settings are in effect (changed by hand or by another tool).</summary>
    Partial,

    /// <summary>The tweak does not apply to this Windows version or edition.</summary>
    NotAvailable,
}

/// <summary>What a tweak is, independent of the PC it runs on.</summary>
/// <param name="Id">Stable identifier; also the localization key (<c>Debloat.Rule.{Id}.Name</c>).</param>
/// <param name="Category">Page tab.</param>
/// <param name="Risk">How much it changes Windows' behaviour.</param>
/// <param name="Presets">The presets that include it.</param>
/// <param name="RestartsExplorer">Takes full effect only after Explorer restarts.</param>
/// <param name="RequiresRestart">Takes full effect only after the computer restarts (policies read at sign-in, services).</param>
public sealed record DebloatRuleInfo(
    string Id,
    DebloatCategory Category,
    DebloatRisk Risk,
    IReadOnlySet<DebloatPreset> Presets,
    bool RestartsExplorer = false,
    bool RequiresRestart = false);

/// <summary>A tweak together with its live state, read from the registry, services, tasks and power settings.</summary>
public sealed record DebloatRuleItem(DebloatRuleInfo Rule, DebloatState State);

/// <summary>Apply (<c>true</c>) or revert to the Windows default (<c>false</c>).</summary>
public sealed record DebloatChange(string RuleId, bool Apply);

/// <summary>The outcome of one <see cref="DebloatChange"/>; <see cref="State"/> is the state read back afterwards.</summary>
public sealed record DebloatChangeResult(string RuleId, bool Apply, ItemOutcome Outcome, DebloatState State, LocalizedMessage? Message = null);

public enum AppxBloatCategory
{
    /// <summary>Removing it loses nothing Windows needs.</summary>
    SafeToRemove,

    /// <summary>Part of the Windows ecosystem; some people use it.</summary>
    Caution,
}

/// <summary>A pre-installed Store app the module offers to remove.</summary>
/// <param name="Name">Package name (<c>Microsoft.BingNews</c>).</param>
/// <param name="FamilyName">Package family name, also used to open its Microsoft Store page.</param>
/// <param name="FullName">Full name of the package installed for this user; <c>null</c> when only provisioned.</param>
/// <param name="DisplayName">The app's own (localized) name.</param>
/// <param name="Publisher">Publisher display name.</param>
/// <param name="Version">Package version.</param>
/// <param name="Category">Safe to remove or ecosystem app.</param>
/// <param name="IsProvisioned">Windows installs it for every new user account.</param>
public sealed record AppxBloatPackage(
    string Name,
    string FamilyName,
    string? FullName,
    string DisplayName,
    string? Publisher,
    string? Version,
    AppxBloatCategory Category,
    bool IsProvisioned)
{
    public bool IsInstalled => FullName is not null;
}
