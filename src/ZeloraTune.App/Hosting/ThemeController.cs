// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using ZeloraTune.App.Themes;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Applies the theme instantly whenever the setting changes: the Fluent base variant, the Fluent accent color and, for
/// the designed themes, a palette dictionary merged on top of the default tokens (every brush is a DynamicResource,
/// so all open windows recolor in place).
/// </summary>
public sealed class ThemeController : IDisposable
{
    private readonly ISettingsService _settings;
    private ResourceInclude? _palette;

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
    }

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

        if (definition.Palette is { } source)
        {
            // Merged last, so its tokens win over Colors.axaml.
            _palette = new ResourceInclude(new Uri("avares://ZeloraTune/")) { Source = source };
            app.Resources.MergedDictionaries.Add(_palette);
        }

        foreach (var fluent in app.Styles.OfType<FluentTheme>())
        {
            foreach (var palette in fluent.Palettes.Values)
                palette.Accent = definition.Accent;
            if (definition.Palette is null)
                ResetAccent(fluent);
        }

        app.RequestedThemeVariant = definition.Variant;
        Current = theme;
        ThemeApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The base themes keep the brand teal, slightly deeper on light surfaces for contrast.</summary>
    private static void ResetAccent(FluentTheme fluent)
    {
        foreach (var (variant, palette) in fluent.Palettes)
            palette.Accent = variant == Avalonia.Styling.ThemeVariant.Light ? Avalonia.Media.Color.Parse("#0D9488") : Avalonia.Media.Color.Parse("#14B8A6");
    }

    /// <summary>Removes every palette dictionary, including one left by an earlier controller instance.</summary>
    private void RemovePalettes(Application app)
    {
        foreach (var include in app.Resources.MergedDictionaries.OfType<ResourceInclude>()
                     .Where(r => r.Source?.AbsolutePath.Contains("/Themes/Palettes/", StringComparison.Ordinal) == true).ToList())
            app.Resources.MergedDictionaries.Remove(include);
        _palette = null;
    }

    public void Dispose()
    {
        _settings.SettingsChanged -= OnSettingsChanged;
        if (_palette is not null && Application.Current is { } app)
            RemovePalettes(app);
    }
}
