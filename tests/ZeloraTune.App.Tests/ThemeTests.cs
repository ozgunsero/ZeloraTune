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
            ["Zelora Tune with AI uygulamasını aç", "Gösterge Paneli", "Depolama Optimizasyonu", "Disk Doktoru", "Gereksiz Dosya Temizleyici", "Kayıt Defteri Temizleyici", "Kopya Dosya Bulucu",
             "Akıllı Ayıklama", "Hız ve Başlangıç", "Sadeleştirme ve Gizlilik", "Program Kaldırıcı", "Yedekler ve Geri Yükleme", "Ayarlar", "Çıkış"],
            menu.Entries.Where(e => !e.IsSeparator).Select(e => e.Label));

        var window = new TrayMenuWindow { DataContext = menu };
        window.Show();
        ShellFixture.Pump();
        var surface = window.GetVisualDescendants().OfType<Border>().First(b => b.CornerRadius.TopLeft == 10);
        Assert.Equal(Color.Parse("#24282F"), ((ISolidColorBrush)surface.Background!).Color); // Sunset Ocean surface

        var frame = window.CaptureRenderedFrame()!;
        var directory = Path.Combine(AppContext.BaseDirectory, "TestResults", "screenshots");
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, "tray-menu-sunset-ocean.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        window.Close();
    }
}
