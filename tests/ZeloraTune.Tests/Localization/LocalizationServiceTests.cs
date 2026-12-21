// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Localization;

public class LocalizationServiceTests
{
    private const string English = """
        {
          "_meta": { "culture": "en-US", "nativeName": "English" },
          "Nav": { "Dashboard": "Dashboard", "Settings": "Settings" },
          "Only": { "InEnglish": "English only" },
          "Msg": { "Freed": "{0} freed", "Nested": "Result: {0}", "Bad": "{0 broken" },
          "Plural": { "Files": { "zero": "No files", "one": "{0} file", "other": "{0:N0} files" } },
          "Units": { "Byte": "B", "KB": "KB", "MB": "MB", "GB": "GB" }
        }
        """;

    private const string Turkish = """
        {
          "_meta": { "culture": "tr-TR", "nativeName": "Türkçe" },
          "Nav": { "Dashboard": "Gösterge Paneli", "Settings": "Ayarlar" },
          "Msg": { "Freed": "{0} boşaltıldı" },
          "Plural": { "Files": { "one": "{0} dosya", "other": "{0:N0} dosya" } }
        }
        """;

    private const string Arabic = """
        {
          "_meta": { "culture": "ar-SA", "nativeName": "العربية", "rtl": true },
          "Nav": { "Dashboard": "لوحة المعلومات" }
        }
        """;

    private static InMemoryLocaleSource Source() =>
        new InMemoryLocaleSource().Add("en-US", English).Add("tr-TR", Turkish).Add("ar-SA", Arabic);

    [Fact]
    public async Task Switching_language_updates_strings_and_raises_indexer_change()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("en-US");
        Assert.Equal("Dashboard", sut["Nav.Dashboard"]);

        var changed = new List<string?>();
        LanguageChangedEventArgs? languageChanged = null;
        ((INotifyPropertyChanged)sut).PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        sut.LanguageChanged += (_, e) => languageChanged = e;

        await sut.SetLanguageAsync("tr-TR");

        Assert.Equal("Gösterge Paneli", sut["Nav.Dashboard"]);
        Assert.Contains(LocalizationService.IndexerPropertyName, changed);
        Assert.Contains(nameof(ILocalizationService.CurrentLanguage), changed);
        Assert.NotNull(languageChanged);
        Assert.Equal("en-US", languageChanged.Previous.CultureName);
        Assert.Equal("tr-TR", languageChanged.Current.CultureName);
    }

    [Fact]
    public async Task System_language_is_the_os_language_even_after_switching_away_from_it()
    {
        var source = new InMemoryLocaleSource().Add("en-US", English).Add("tr-TR", Turkish);
        using var service = new LocalizationService(source, ZeloraTune.Infrastructure.Threading.ImmediateUiDispatcher.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalizationService>.Instance,
            new LocalizationOptions { DefaultCulture = "en-US", ApplyToThreadCulture = true, SystemCultureName = "tr-TR" });
        var previous = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            await service.InitializeAsync("en-US");   // user picked English: thread culture is now en-US
            Assert.Equal("Settings", service["Nav.Settings"]);

            await service.InitializeAsync(null);      // back to "system language"
            Assert.Equal("tr-TR", service.CurrentLanguage.CultureName);
            Assert.Equal("Ayarlar", service["Nav.Settings"]);
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = previous;
        }
    }

    [Fact]
    public async Task Invariant_system_culture_falls_back_to_the_default_language()
    {
        // LANG=C / POSIX on Linux: the OS reports the invariant culture, whose name is empty.
        var source = new InMemoryLocaleSource().Add("en-US", English).Add("tr-TR", Turkish);
        using var service = new LocalizationService(source, ZeloraTune.Infrastructure.Threading.ImmediateUiDispatcher.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalizationService>.Instance,
            new LocalizationOptions { DefaultCulture = "tr-TR", SystemCultureName = string.Empty });

        await service.InitializeAsync(null);

        Assert.Equal("tr-TR", service.SystemCultureName);
        Assert.Equal("tr-TR", service.CurrentLanguage.CultureName);
    }

    [Fact]
    public async Task Missing_keys_fall_back_to_default_language_then_to_key()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("tr-TR");

        Assert.Equal("English only", sut["Only.InEnglish"]);
        Assert.Equal("Does.Not.Exist", sut["Does.Not.Exist"]);
        Assert.False(sut.TryGet("Does.Not.Exist", out _));
    }

    [Theory]
    [InlineData("tr-TR", "tr-TR")]
    [InlineData("TR-tr", "tr-TR")]
    [InlineData("tr", "tr-TR")]
    [InlineData("tr-CY", "tr-TR")]
    [InlineData("ja-JP", "en-US")]
    public async Task Resolves_requested_culture_to_closest_available(string requested, string expected)
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync(requested);

        Assert.Equal(expected, sut.CurrentLanguage.CultureName);
    }

    [Fact]
    public async Task Rtl_languages_report_right_to_left()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("ar-SA");

        Assert.True(sut.IsRightToLeft);
        await sut.SetLanguageAsync("en-US");
        Assert.False(sut.IsRightToLeft);
    }

    [Fact]
    public async Task Format_uses_culture_and_survives_broken_templates()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("tr-TR");

        Assert.Equal("1,5 boşaltıldı", sut.Format("Msg.Freed", 1.5));
        Assert.Equal("{0 broken", sut.Format("Msg.Bad", 1));
    }

    [Fact]
    public async Task Render_resolves_nested_localized_messages()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("en-US");

        var message = new LocalizedMessage("Msg.Nested", new LocalizedMessage("Nav.Settings"));

        Assert.Equal("Result: Settings", sut.Render(message));
    }

    [Fact]
    public async Task Plural_selects_form_and_falls_back_across_languages()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("en-US");

        Assert.Equal("No files", sut.Plural("Plural.Files", 0));
        Assert.Equal("1 file", sut.Plural("Plural.Files", 1));
        Assert.Equal("1,234 files", sut.Plural("Plural.Files", 1234));

        await sut.SetLanguageAsync("tr-TR");
        // Turkish has no "zero" form; the merged table still contains the English one.
        Assert.Equal("1.234 dosya", sut.Plural("Plural.Files", 1234));
    }

    [Theory]
    [InlineData("en-US", 0, "0 B")]
    [InlineData("en-US", 1023, "1,023 B")]
    [InlineData("en-US", 1536, "1.50 KB")]
    [InlineData("en-US", 15L * 1024 * 1024 + 300 * 1024, "15.3 MB")]
    [InlineData("en-US", 250L * 1024 * 1024 * 1024, "250 GB")]
    [InlineData("tr-TR", 1536, "1,50 KB")]
    [InlineData("en-US", -2048, "-2.00 KB")]
    public async Task FormatBytes_is_culture_aware(string culture, long bytes, string expected)
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync(culture);

        Assert.Equal(expected, sut.FormatBytes(bytes));
    }

    [Fact]
    public async Task Reload_picks_up_changed_dictionaries_and_new_languages()
    {
        var source = Source();
        using var sut = TestFactory.CreateLocalization(source);
        await sut.InitializeAsync("en-US");
        Assert.Equal(3, sut.AvailableLanguages.Count);

        source.Add("en-US", English.Replace("\"Dashboard\": \"Dashboard\"", "\"Dashboard\": \"Home\"", StringComparison.Ordinal));
        source.Add("de-DE", """{ "Nav": { "Dashboard": "Übersicht" } }""");
        await sut.ReloadAsync();

        Assert.Equal("Home", sut["Nav.Dashboard"]);
        Assert.Equal(4, sut.AvailableLanguages.Count);
    }

    [Fact]
    public async Task Concurrent_switches_end_in_a_consistent_state()
    {
        using var sut = TestFactory.CreateLocalization(Source());
        await sut.InitializeAsync("en-US");

        var cultures = new[] { "tr-TR", "ar-SA", "en-US" };
        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => sut.SetLanguageAsync(cultures[i % 3]))));

        var expectedDashboard = sut.CurrentLanguage.CultureName switch
        {
            "tr-TR" => "Gösterge Paneli",
            "ar-SA" => "لوحة المعلومات",
            _ => "Dashboard",
        };
        Assert.Equal(expectedDashboard, sut["Nav.Dashboard"]);
    }
}
