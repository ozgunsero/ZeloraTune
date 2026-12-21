// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using ZeloraTune.App.Themes;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Applies the theme instantly whenever the setting changes: the Fluent base variant, the Fluent accent color and, for
/// the designed themes, a palette dictionary merged on top of the default tokens (every brush is a DynamicResource,
/// so all open windows recolor in place). The System theme instead builds its palette from the Windows accent color
/// (<see cref="SystemPalette"/>) and rebuilds it whenever that color changes in Windows' settings.
/// </summary>
public sealed class ThemeController : IDisposable
{
    private readonly ISettingsService _settings;
    private ResourceInclude? _palette;
    private ResourceDictionary? _systemPalette;
    private IPlatformSettings? _platform;

    public ThemeController(ISettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <summary>The theme currently applied.</summary>
    public AppTheme Current { get; private set; }

    /// <summary>Raised after a theme has been applied (e.g. for the tray menu).</summary>
    public event EventHandler? ThemeApplied;

    public void Start()
    {
        Apply(_settings.Current.General.Theme);
        _settings.SettingsChanged += OnSettingsChanged;
        _platform = Application.Current?.PlatformSettings;
        if (_platform is not null)
            _platform.ColorValuesChanged += OnSystemColorsChanged;
    }

    /// <summary>The Windows accent color (the System theme is built from it).</summary>
    public static Color SystemAccent =>
        Application.Current?.PlatformSettings?.GetColorValues() is { AccentColor1: var accent } && accent.A != 0
            ? Color.FromRgb(accent.R, accent.G, accent.B)
            : SystemPalette.DefaultAccent;

    /// <summary>Windows' accent (or light/dark mode) changed: rebuild the System theme if it is shown.</summary>
    private void OnSystemColorsChanged(object? sender, PlatformColorValues e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Current == AppTheme.System)
                Apply(AppTheme.System);
        });

    /// <summary>Shows a theme without saving it (setup screen preview).</summary>
    public void Preview(AppTheme theme) => Apply(theme);

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Previous.General.Theme != e.Current.General.Theme)
            Apply(e.Current.General.Theme);
    }

    private void Apply(AppTheme theme)
    {
        if (Application.Current is not { } app)
            return;
        var definition = ThemeCatalog.Get(theme);

        RemovePalettes(app);

        if (theme == AppTheme.System)
        {
            // Merged last, so its tokens win over Colors.axaml; its theme dictionaries follow Windows' light/dark mode.
            _systemPalette = SystemPalette.Build(definition.Accent);
            app.Resources.MergedDictionaries.Add(_systemPalette);
        }
        else if (definition.Palette is { } source)
        {
            // Merged last, so its tokens win over Colors.axaml.
            _palette = new ResourceInclude(new Uri("avares://ZeloraTune/")) { Source = source };
            app.Resources.MergedDictionaries.Add(_palette);
        }

        foreach (var fluent in app.Styles.OfType<FluentTheme>())
        {
            foreach (var palette in fluent.Palettes.Values)
                palette.Accent = definition.Accent;
            if (definition.Palette is null && theme != AppTheme.System)
                ResetAccent(fluent);
        }

        app.RequestedThemeVariant = definition.Variant;
        Current = theme;
        ThemeApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The base themes use the brand violet, slightly deeper on light surfaces for contrast.</summary>
    private static void ResetAccent(FluentTheme fluent)
    {
        foreach (var (variant, palette) in fluent.Palettes)
            palette.Accent = variant == Avalonia.Styling.ThemeVariant.Light ? Themes.ThemeCatalog.BrandAccentLight : Themes.ThemeCatalog.BrandAccentDark;
    }

    /// <summary>Removes every palette dictionary, including one left by an earlier controller instance.</summary>
    private void RemovePalettes(Application app)
    {
        foreach (var include in app.Resources.MergedDictionaries.OfType<ResourceInclude>()
                     .Where(r => r.Source?.AbsolutePath.Contains("/Themes/Palettes/", StringComparison.Ordinal) == true).ToList())
            app.Resources.MergedDictionaries.Remove(include);
        _palette = null;
        if (_systemPalette is not null)
            app.Resources.MergedDictionaries.Remove(_systemPalette);
        _systemPalette = null;
    }

    public void Dispose()
    {
        _settings.SettingsChanged -= OnSettingsChanged;
        if (_platform is not null)
            _platform.ColorValuesChanged -= OnSystemColorsChanged;
        if (_palette is not null && Application.Current is { } app)
            RemovePalettes(app);
    }
}
