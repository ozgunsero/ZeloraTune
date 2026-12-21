// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Tests;

public class ShellTests
{
    /// <summary>
    /// RTL is an engine capability, not a shipped language: this dictionary exists only in tests.
    /// Keys it lacks fall back to Turkish, the primary language.
    /// </summary>
    private static readonly Dictionary<string, string> RtlTestLocale = new()
    {
        ["ar-SA"] = """
            {
              "_meta": { "culture": "ar-SA", "nativeName": "RTL test", "rtl": true },
              "Dashboard": { "Title": "صحة النظام" },
              "Settings": { "Title": "الإعدادات" }
            }
            """,
    };

    [AvaloniaFact]
    public async Task Dashboard_renders_live_metrics()
    {
        await using var app = await ShellFixture.StartAsync();
        app.FeedDashboard();

        var texts = app.VisibleTexts().ToList();
        Assert.Contains("System Health", texts);
        var loc = app.Localization;
        Assert.Contains(texts, t => t.EndsWith($"of {loc.FormatBytes(32L << 30)} in use", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains($"free of {loc.FormatBytes(1000L << 30)}", StringComparison.Ordinal));

        app.Capture("dashboard-dark-en");
    }

    [AvaloniaFact]
    public async Task Changing_language_in_settings_relocalizes_the_open_window_without_restart()
    {
        await using var app = await ShellFixture.StartAsync();
        Assert.Contains("Settings", app.VisibleTexts());

        await app.Settings.UpdateAsync(s => s.General.Language = "tr-TR");
        await WaitUntilAsync(app, () => app.Localization.CurrentLanguage.CultureName == "tr-TR");

        var texts = app.VisibleTexts().ToList();
        Assert.Contains("Ayarlar", texts);              // sidebar (view-model text)
        Assert.Contains("Sistem Sağlığı", texts);       // dashboard header ({l:Loc} markup)
        Assert.DoesNotContain("System Health", texts);
    }

    [AvaloniaFact]
    public async Task Rtl_language_flips_the_layout_to_right_to_left()
    {
        await using var app = await ShellFixture.StartAsync("ar-SA", extraLocales: RtlTestLocale);
        app.FeedDashboard();

        Assert.Equal(FlowDirection.RightToLeft, app.Window.FlowDirection);
        Assert.Contains("صحة النظام", app.VisibleTexts());

        await app.Settings.UpdateAsync(s => s.General.Language = "en-US");
        await WaitUntilAsync(app, () => app.Window.FlowDirection == FlowDirection.LeftToRight);

        app.Capture("dashboard-after-rtl-switch-en");
    }

    [AvaloniaFact]
    public async Task Theme_setting_applies_immediately()
    {
        await using var app = await ShellFixture.StartAsync(theme: AppTheme.Dark);
        Assert.Equal(ThemeVariant.Dark, Avalonia.Application.Current!.RequestedThemeVariant);

        await app.Settings.UpdateAsync(s => s.General.Theme = AppTheme.Light);
        ShellFixture.Pump();

        Assert.Equal(ThemeVariant.Light, Avalonia.Application.Current!.RequestedThemeVariant);
        app.FeedDashboard();
        app.Capture("dashboard-light-en");
    }

    [AvaloniaFact]
    public async Task Settings_page_renders_every_section_and_auto_saves_changes()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        app.Shell.Navigate("Settings");
        ShellFixture.Pump();

        var texts = app.VisibleTexts().ToList();
        foreach (var key in new[] { "General", "JunkCleaner", "DuplicateFinder", "Storage", "Booster", "Exclusions", "Safety", "Automation" })
            Assert.Contains(app.Localization[$"Settings.Sections.{key}"], texts);

        app.Capture("settings-tr");

        var settingsVm = (ViewModels.Settings.SettingsViewModel)app.Shell.CurrentPage!;
        settingsVm.Safety.RetentionDays = 45;
        await WaitUntilAsync(app, () => app.Settings.Current.Safety.QuarantineRetentionDays == 45, TimeSpan.FromSeconds(3));
    }

    [AvaloniaFact]
    public async Task Rtl_settings_page_renders()
    {
        await using var app = await ShellFixture.StartAsync("ar-SA", extraLocales: RtlTestLocale);
        app.Shell.Navigate("Settings");
        ShellFixture.Pump();
        app.Capture("settings-rtl");
        Assert.Equal(FlowDirection.RightToLeft, app.Window.FlowDirection);
        // Untranslated keys of the test locale fall back to Turkish, the primary language.
        Assert.Contains("Genel ve Görünüm", app.VisibleTexts());
    }

    [AvaloniaFact]
    public async Task Module_pages_and_collapsed_sidebar_render()
    {
        await using var app = await ShellFixture.StartAsync();
        app.Shell.Navigate("Junk");
        app.Shell.TogglePaneCommand.Execute(null);
        ShellFixture.Pump();

        Assert.Contains(app.Localization["Module.Junk.Description"], app.VisibleTexts());
        app.Capture("module-junk-collapsed");
    }

    internal static async Task WaitUntilAsync(ShellFixture app, Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(2));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20);
            ShellFixture.Pump();
        }

        ShellFixture.Pump();
    }
}

public class LanguageTests
{
    [AvaloniaTheory]
    [InlineData("tr-TR", "Sistem Sağlığı", "Ayarlar")]
    [InlineData("en-US", "System Health", "Settings")]
    [InlineData("de-DE", "Systemzustand", "Einstellungen")]
    [InlineData("fr-FR", "État du système", "Paramètres")]
    [InlineData("it-IT", "Stato del sistema", "Impostazioni")]
    public async Task Every_product_language_renders_the_shell(string culture, string dashboardTitle, string settingsLabel)
    {
        await using var app = await ShellFixture.StartAsync(culture);
        app.FeedDashboard();

        var texts = app.VisibleTexts().ToList();
        Assert.Contains(dashboardTitle, texts);
        Assert.Contains(settingsLabel, texts);
        app.Capture($"dashboard-{culture}");
    }

    [AvaloniaTheory]
    [InlineData("tr-TR", "Hakkında", "Neler yapabilir?", "Geliştirici")]
    [InlineData("en-US", "About", "What it can do", "Developer")]
    [InlineData("de-DE", "Info", "Was die App kann", "Entwickler")]
    [InlineData("fr-FR", "À propos", "Ce que l'application peut faire", "Développeur")]
    [InlineData("it-IT", "Informazioni", "Cosa può fare", "Sviluppatore")]
    public async Task About_page_is_fully_localized(string culture, string tab, string features, string developer)
    {
        await using var app = await ShellFixture.StartAsync(culture);
        app.Window.Height = 1300;
        app.Shell.Navigate("Settings");
        var settings = Assert.IsType<ViewModels.Settings.SettingsViewModel>(app.Shell.CurrentPage);
        settings.SelectedTab = 1;
        ShellFixture.Pump();

        var texts = app.VisibleTexts().ToList();
        Assert.Contains(tab, texts);
        Assert.Contains(features, texts);
        Assert.Contains(developer, texts);
        Assert.Contains("Zelora Tune with AI", texts);
        Assert.Contains("Sero Yazılım", texts);
        Assert.Contains(app.Localization["Nav.Uninstaller"], texts);
        Assert.Contains(texts, t => t.Contains("Apache", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.StartsWith("About.", StringComparison.Ordinal) || t.StartsWith("Settings.", StringComparison.Ordinal));
        Assert.False(settings.IsSettingsTab); // import/export/reset are hidden on the About tab
        app.Capture($"about-{culture}");
    }

    [AvaloniaFact]
    public async Task Language_picker_offers_exactly_the_product_languages()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var settings = app.Services.GetRequiredService<ViewModels.Settings.SettingsViewModel>();

        // First entry is "use system language"; the rest are the shipped languages by native name.
        Assert.Equal(
            ["Deutsch", "English", "Français", "Italiano", "Türkçe"],
            settings.General.Languages.Skip(1).Select(l => l.Label));
    }
}
