// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ZeloraTune.App.Themes;

/// <summary>
/// The "System" theme: the app's own light/dark surfaces (following Windows' mode), with every accent token taken from
/// the Windows accent color (Settings → Personalization → Colors → Accent color). Picking blue or orange there
/// recolors the app to match. Its surfaces are Windows' own neutral grays (the dark #202020 and light #F3F3F3 window
/// background). The designed themes and the Light/Dark themes are not affected.
/// </summary>
public static class SystemPalette
{
    /// <summary>Windows' default accent (blue), used when the platform reports none.</summary>
    public static readonly Color DefaultAccent = Color.Parse("#0078D4");

    /// <summary>Windows 11's dark window background and its raised (flyout) surface.</summary>
    private static readonly Color WindowsDarkSurface = Color.Parse("#2C2C2C");

    /// <summary>Windows 11's light window background.</summary>
    private static readonly Color WindowsLightSurface = Color.Parse("#F3F3F3");

    /// <summary>Builds the resource dictionary for <paramref name="accent"/> (light and dark variants).</summary>
    public static ResourceDictionary Build(Color accent)
    {
        var shades = AccentShades.From(accent);
        var palette = new ResourceDictionary();
        palette.ThemeDictionaries[ThemeVariant.Dark] = Variant(dark: true, shades);
        palette.ThemeDictionaries[ThemeVariant.Light] = Variant(dark: false, shades);
        return palette;
    }

    private static ResourceDictionary Variant(bool dark, AccentShades a)
    {
        var d = new ResourceDictionary();
        void Brush(string key, Color color) => d[key] = new SolidColorBrush(color);

        // Windows 11's neutral surfaces instead of the app's blue-tinted ones.
        if (dark)
        {
            Brush("WindowSolidBrush", Color.Parse("#202020"));
            Brush("WindowGlassBrush", Color.Parse("#B3202020"));
            Brush("SidebarBrush", Color.Parse("#08FFFFFF"));
            Brush("CardBrush", Color.Parse("#12FFFFFF"));
            Brush("CardBorderBrush", Color.Parse("#17FFFFFF"));
            Brush("SurfaceSolidBrush", WindowsDarkSurface);
            Brush("SurfaceInsetBrush", Color.Parse("#1C1C1C"));
            Brush("TextPrimaryBrush", Color.Parse("#F3F3F3"));
            Brush("TextSecondaryBrush", Color.Parse("#ABABAB"));
            Brush("NavHoverBrush", Color.Parse("#0FFFFFFF"));
        }
        else
        {
            Brush("WindowSolidBrush", WindowsLightSurface);
            Brush("WindowGlassBrush", Color.Parse("#B3F3F3F3"));
            Brush("SidebarBrush", Color.Parse("#66FFFFFF"));
            Brush("CardBrush", Colors.White);
            Brush("CardBorderBrush", Color.Parse("#12000000"));
            Brush("SurfaceSolidBrush", Colors.White);
            Brush("SurfaceInsetBrush", Color.Parse("#F5F5F5"));
            Brush("TextPrimaryBrush", Color.Parse("#1A1A1A"));
            Brush("TextSecondaryBrush", Color.Parse("#5D5D5D"));
            Brush("NavHoverBrush", Color.Parse("#0A000000"));
        }

        if (dark)
        {
            Brush("NavSelectedBrush", WithAlpha(a.Base, 0x3D));
            Brush("BadgeBrush", WithAlpha(a.Base, 0x33));
            Brush("BadgeForegroundBrush", a.OnDark);
            d["GlowColorA"] = WithAlpha(a.Base, 0x40);
            d["GlowColorB"] = WithAlpha(a.Light, 0x2A);
        }
        else
        {
            Brush("NavSelectedBrush", WithAlpha(a.Base, 0x29));
            Brush("BadgeBrush", WithAlpha(a.Base, 0x1F));
            Brush("BadgeForegroundBrush", a.OnLight);
            d["GlowColorA"] = WithAlpha(a.Base, 0x2E);
            d["GlowColorB"] = WithAlpha(a.Light, 0x24);
        }

        // Accent surfaces carry white text: both stops keep at least 4.5:1 against white.
        d["AccentGradientBrush"] = Gradient(new RelativePoint(0, 0, RelativeUnit.Relative), new RelativePoint(1, 1, RelativeUnit.Relative), a.OnWhite, a.OnWhiteDeep);
        Brush("CpuLineBrush", dark ? a.Light : a.Base);
        d["CpuFillBrush"] = Gradient(new RelativePoint(0.5, 0, RelativeUnit.Relative), new RelativePoint(0.5, 1, RelativeUnit.Relative),
            WithAlpha(dark ? a.Light : a.Base, 0x55), WithAlpha(dark ? a.Light : a.Base, 0x00));
        return d;
    }

    private static LinearGradientBrush Gradient(RelativePoint start, RelativePoint end, Color from, Color to) => new()
    {
        StartPoint = start,
        EndPoint = end,
        GradientStops = { new GradientStop(from, 0), new GradientStop(to, 1) },
    };

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>Shades of one accent, each tuned for where it is drawn.</summary>
    /// <param name="Base">The accent as Windows reports it.</param>
    /// <param name="Light">Lighter shade (charts on dark surfaces, gauge highlight).</param>
    /// <param name="Dark">Darker shade (gauge start).</param>
    /// <param name="OnDark">Text on the dark surfaces: at least 4.5:1 against the dark window color.</param>
    /// <param name="OnLight">Text on the light surfaces: at least 4.5:1 against the light window color.</param>
    /// <param name="OnWhite">Fill under white text: at least 4.5:1 against white.</param>
    /// <param name="OnWhiteDeep">A deeper fill under white text (second gradient stop).</param>
    public sealed record AccentShades(Color Base, Color Light, Color Dark, Color OnDark, Color OnLight, Color OnWhite, Color OnWhiteDeep)
    {
        private static readonly Color DarkSurface = WindowsDarkSurface;
        private static readonly Color LightSurface = WindowsLightSurface;

        public static AccentShades From(Color accent)
        {
            accent = Color.FromRgb(accent.R, accent.G, accent.B);
            var hsl = accent.ToHsl();
            var onWhite = Until(hsl, -0.03, c => Contrast(c, Colors.White) >= 4.6);
            return new AccentShades(
                accent,
                Shift(hsl, +0.14),
                Shift(hsl, -0.14),
                Until(hsl, +0.03, c => Contrast(c, DarkSurface) >= 4.6),
                Until(hsl, -0.03, c => Contrast(c, LightSurface) >= 4.6),
                onWhite,
                Shift(onWhite.ToHsl(), -0.08));
        }

        /// <summary>WCAG contrast ratio between two opaque colors.</summary>
        public static double Contrast(Color a, Color b)
        {
            var (la, lb) = (Luminance(a), Luminance(b));
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static double Luminance(Color c)
        {
            static double Channel(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        private static Color Shift(HslColor hsl, double lightness) =>
            HslColor.ToRgb(hsl.H, hsl.S, Math.Clamp(hsl.L + lightness, 0, 1));

        /// <summary>Moves the lightness by <paramref name="step"/> until <paramref name="ok"/> holds (or the end of the range).</summary>
        private static Color Until(HslColor hsl, double step, Func<Color, bool> ok)
        {
            for (var l = hsl.L; l is >= 0 and <= 1; l += step)
            {
                var color = HslColor.ToRgb(hsl.H, hsl.S, l);
                if (ok(color))
                    return color;
            }
            return step > 0 ? Colors.White : Colors.Black;
        }
    }
}
