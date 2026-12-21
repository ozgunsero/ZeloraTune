// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Themes;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Tests;

public class ThemeTests
{
    private static Color Token(string key) =>
        Application.Current!.TryGetResource(key, Application.Current.ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush.Color
            : throw new InvalidOperationException($"{key} not found");

    [AvaloniaTheory]
    [InlineData(AppTheme.SunsetOcean, "#1B1E23", "#F97316")]
    [InlineData(AppTheme.Forest, "#0E1712", "#10B981")]
    [InlineData(AppTheme.NeonNight, "#120B1F", "#EC4899")]
    [InlineData(AppTheme.Sakura, "#FDF2F5", "#E11D48")]
    [InlineData(AppTheme.Nordic, "#ECEFF4", "#5E81AC")]
    public async Task Each_designed_theme_recolors_the_whole_app(AppTheme theme, string window, string accent)
    {
        await using var app = await ShellFixture.StartAsync("tr-TR", AppTheme.Dark);
        app.FeedDashboard();

        await app.Settings.UpdateAsync(s => s.General.Theme = theme);
        await ShellTests.WaitUntilAsync(app, () => app.Services.GetRequiredService<ThemeController>().Current == theme);
        ShellFixture.Pump();

        var definition = ThemeCatalog.Get(theme);
        Assert.Equal(Color.Parse(window), Token("WindowSolidBrush"));
        Assert.Equal(Color.Parse(accent), Application.Current!.Styles.OfType<FluentTheme>().Single().Palettes[definition.Variant].Accent);
        Assert.Equal(definition.Variant, Application.Current.ActualThemeVariant);
        app.Capture($"theme-{theme}");

        // Back to a base theme: the palette is removed again.
        await app.Settings.UpdateAsync(s => s.General.Theme = AppTheme.Dark);
        await ShellTests.WaitUntilAsync(app, () => app.Services.GetRequiredService<ThemeController>().Current == AppTheme.Dark);
        Assert.Equal(Color.Parse("#0A0D1E"), Token("WindowSolidBrush"));
    }

    [AvaloniaFact]
    public async Task Theme_picker_lists_all_eight_themes_with_names()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var settings = app.Services.GetRequiredService<ViewModels.Settings.SettingsViewModel>();

        Assert.Equal(
            ["Sistem", "Açık", "Koyu", "Gün Batımı Okyanusu", "Orman", "Neon Gece", "Sakura", "Kuzey"],
            settings.General.ThemeOptions.Select(t => t.Label));

        settings.General.SelectedTheme = settings.General.ThemeOptions.Single(t => t.Theme == AppTheme.SunsetOcean);
        await ShellTests.WaitUntilAsync(app, () => app.Settings.Current.General.Theme == AppTheme.SunsetOcean, TimeSpan.FromSeconds(3));
        app.Shell.Navigate("Settings");
        app.Capture("settings-themes-tr");
    }

    [AvaloniaFact]
    public async Task Tray_menu_offers_every_page_and_settings_and_follows_the_theme()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR", AppTheme.Dark);
        await app.Settings.UpdateAsync(s => s.General.Theme = AppTheme.SunsetOcean);
        await ShellTests.WaitUntilAsync(app, () => app.Services.GetRequiredService<ThemeController>().Current == AppTheme.SunsetOcean);

        var menu = app.Services.GetRequiredService<TrayController>().BuildMenu();
        Assert.Equal(
            ["Gösterge Paneli", "Depolama Optimizasyonu", "Disk Doktoru", "Gereksiz Dosya Temizleyici", "Kayıt Defteri Temizleyici", "Kopya Dosya Bulucu",
             "Akıllı Ayıklama", "Hız ve Başlangıç", "Sadeleştirme ve Gizlilik", "Program Kaldırıcı", "Yedekler ve Geri Yükleme", "Ayarlar", "Çıkış"],
            menu.Entries.Where(e => !e.IsSeparator).Select(e => e.Label));
        Assert.NotNull(menu.OpenCommand); // the logo header opens the app
        Assert.Equal("Zelora Tune uygulamasını aç", menu.OpenHint);
        Assert.False(menu.Entries[0].IsSeparator);

        var window = new TrayMenuWindow { DataContext = menu };
        window.Show();
        ShellFixture.Pump();
        var surface = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
        Assert.Equal(Color.Parse("#24282F"), ((ISolidColorBrush)surface.Background!).Color); // Sunset Ocean surface
        var stripe = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "AccentStripe");
        Assert.Same(Application.Current!.FindResource(Application.Current!.ActualThemeVariant, "AccentGradientBrush"), stripe.Background); // theme accent gradient

        var frame = window.CaptureRenderedFrame()!;
        var directory = Path.Combine(AppContext.BaseDirectory, "TestResults", "screenshots");
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, "tray-menu-sunset-ocean.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        window.Close();
    }

    [Theory]
    [InlineData("#0078D4")] // Windows default blue
    [InlineData("#0063B1")] // navy (selected in the screenshot)
    [InlineData("#FFB900")] // yellow
    [InlineData("#F7630C")] // orange
    [InlineData("#E81123")] // red
    [InlineData("#00CC6A")] // green
    [InlineData("#00B7C3")] // teal
    [InlineData("#E3008C")] // pink
    [InlineData("#7A7574")] // grey
    public void System_palette_keeps_text_readable_for_any_windows_accent(string accent)
    {
        var shades = SystemPalette.AccentShades.From(Color.Parse(accent));

        Assert.True(SystemPalette.AccentShades.Contrast(shades.OnWhite, Colors.White) >= 4.5, "accent button text");
        Assert.True(SystemPalette.AccentShades.Contrast(shades.OnWhiteDeep, Colors.White) >= 4.5, "accent button text (end)");
        Assert.True(SystemPalette.AccentShades.Contrast(shades.OnDark, Color.Parse("#12162B")) >= 4.5, "badge text, dark");
        Assert.True(SystemPalette.AccentShades.Contrast(shades.OnLight, Color.Parse("#F4F4FB")) >= 4.5, "badge text, light");
    }

    [AvaloniaFact]
    public async Task System_theme_takes_its_accent_from_windows_and_keeps_the_app_surfaces()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR", AppTheme.Dark);
        var darkWindow = Token("WindowSolidBrush");

        await app.Settings.UpdateAsync(s => s.General.Theme = AppTheme.System);
        await ShellTests.WaitUntilAsync(app, () => app.Services.GetRequiredService<ThemeController>().Current == AppTheme.System);
        ShellFixture.Pump();

        var accent = ThemeController.SystemAccent;
        var selected = Token("NavSelectedBrush");
        Assert.Equal((accent.R, accent.G, accent.B), (selected.R, selected.G, selected.B));
        foreach (var fluent in Application.Current!.Styles.OfType<FluentTheme>())
            Assert.All(fluent.Palettes.Values, p => Assert.Equal(accent, p.Accent));
        // Surfaces are Windows' neutral grays, not the app's blue-tinted ones.
        Assert.NotEqual(darkWindow, Token("WindowSolidBrush"));
        Assert.Equal(
            Application.Current.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? Color.Parse("#202020") : Color.Parse("#F3F3F3"),
            Token("WindowSolidBrush"));

        // A different Windows accent gives a different palette; going back to Dark drops it.
        var orange = SystemPalette.Build(Color.Parse("#F7630C"));
        Assert.True(orange.ThemeDictionaries[Avalonia.Styling.ThemeVariant.Dark] is ResourceDictionary d
                    && d["NavSelectedBrush"] is ISolidColorBrush b && b.Color.R == 0xF7 && b.Color.G == 0x63);

        await app.Settings.UpdateAsync(s => s.General.Theme = AppTheme.Dark);
        await ShellTests.WaitUntilAsync(app, () => app.Services.GetRequiredService<ThemeController>().Current == AppTheme.Dark);
        Assert.Equal(Color.Parse("#338553EF"), Token("NavSelectedBrush"));
    }
}
