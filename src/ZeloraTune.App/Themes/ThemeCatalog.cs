// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Media;
using Avalonia.Styling;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Themes;

/// <summary>
/// One theme: a Fluent base variant plus, for the designed themes, a palette dictionary that overrides every
/// surface/brand token of <c>Colors.axaml</c>. The preview colors draw the swatches in the theme picker.
/// </summary>
/// <param name="Theme">Setting value.</param>
/// <param name="Variant">Base variant (controls, default tokens).</param>
/// <param name="Palette">Palette resource (<c>Themes/Palettes/*.axaml</c>), or <c>null</c> for the base themes.</param>
/// <param name="Accent">Fluent accent color (switches, selection, accent buttons).</param>
/// <param name="Background">Window background (preview).</param>
/// <param name="Surface">Card/surface color (preview).</param>
/// <param name="Secondary">Second brand color (preview).</param>
public sealed record ThemeDefinition(AppTheme Theme, ThemeVariant Variant, Uri? Palette, Color Accent, Color Background, Color Surface, Color Secondary);

public static class ThemeCatalog
{
    /// <summary>Brand violet from the logo for the base themes; deeper on light surfaces for contrast.</summary>
    public static readonly Color BrandAccentDark = Color.Parse("#8553EF");

    /// <inheritdoc cref="BrandAccentDark"/>
    public static readonly Color BrandAccentLight = Color.Parse("#6D3FE0");

    private static readonly Color BrandBlue = Color.Parse("#0A66F0");

    private static ThemeDefinition Designed(AppTheme theme, ThemeVariant variant, string accent, string background, string surface, string secondary) =>
        new(theme, variant, new Uri($"avares://ZeloraTune/Themes/Palettes/{theme}.axaml"),
            Color.Parse(accent), Color.Parse(background), Color.Parse(surface), Color.Parse(secondary));

    /// <summary>
    /// Every theme. System follows Windows: light or dark with Windows' mode, and its accent is the current
    /// Windows accent color (see <see cref="SystemPalette"/>).
    /// </summary>
    public static IReadOnlyList<ThemeDefinition> All =>
    [
        ForSystem(Hosting.ThemeController.SystemAccent),
        .. Fixed,
    ];

    /// <summary>The System theme for a given Windows accent color.</summary>
    public static ThemeDefinition ForSystem(Color accent) =>
        new(AppTheme.System, ThemeVariant.Default, null, accent, Color.Parse("#0A0D1E"), Color.Parse("#F4F4FB"),
            SystemPalette.AccentShades.From(accent).Light);

    private static readonly ThemeDefinition[] Fixed =
    [
        new(AppTheme.Light, ThemeVariant.Light, null, BrandBlue, Color.Parse("#F4F4FB"), Color.Parse("#FFFFFF"), BrandAccentLight),
        new(AppTheme.Dark, ThemeVariant.Dark, null, BrandBlue, Color.Parse("#0A0D1E"), Color.Parse("#12162B"), BrandAccentDark),
        Designed(AppTheme.SunsetOcean, ThemeVariant.Dark, "#F97316", "#1B1E23", "#24282F", "#0B84C6"),
        Designed(AppTheme.Forest, ThemeVariant.Dark, "#10B981", "#0E1712", "#15221A", "#F59E0B"),
        Designed(AppTheme.NeonNight, ThemeVariant.Dark, "#EC4899", "#120B1F", "#1B1230", "#8B5CF6"),
        Designed(AppTheme.Sakura, ThemeVariant.Light, "#E11D48", "#FDF2F5", "#FFFFFF", "#A855F7"),
        Designed(AppTheme.Nordic, ThemeVariant.Light, "#5E81AC", "#ECEFF4", "#FFFFFF", "#88C0D0"),
    ];

    public static ThemeDefinition Get(AppTheme theme) => All.FirstOrDefault(t => t.Theme == theme) ?? All[0];
}
