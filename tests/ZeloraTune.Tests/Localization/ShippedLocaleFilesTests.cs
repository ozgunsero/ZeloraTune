// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Infrastructure.Localization;

namespace ZeloraTune.Tests.Localization;

/// <summary>Guards the real /Locales dictionaries shipped with the app.</summary>
public partial class ShippedLocaleFilesTests
{
    private const string MasterCulture = "tr-TR";

    private static readonly string LocalesDirectory = Path.Combine(AppContext.BaseDirectory, "Locales");

    public static TheoryData<string> Cultures()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(LocalesDirectory, "*.json"))
        {
            var culture = Path.GetFileNameWithoutExtension(file);
            if (culture != MasterCulture)
                data.Add(culture);
        }

        return data;
    }

    [Fact]
    public async Task Exactly_the_product_languages_ship()
    {
        using var source = new JsonDirectoryLocaleSource([LocalesDirectory], watchForChanges: false, NullLogger<JsonDirectoryLocaleSource>.Instance);
        var languages = await source.GetLanguagesAsync();

        Assert.Equal(
            ["de-DE", "en-US", "fr-FR", "it-IT", "tr-TR"],
            languages.Select(l => l.CultureName).Order(StringComparer.Ordinal));
        Assert.All(languages, l => Assert.False(l.IsRightToLeft));
    }

    [Fact]
    public void Turkish_is_the_default_fallback_language()
    {
        Assert.Equal(MasterCulture, new LocalizationOptions().DefaultCulture);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task Translation_has_exactly_the_master_keys_and_matching_placeholders(string culture)
    {
        using var source = new JsonDirectoryLocaleSource([LocalesDirectory], watchForChanges: false, NullLogger<JsonDirectoryLocaleSource>.Instance);
        var master = (await source.LoadAsync(MasterCulture))!.Entries;
        var translation = (await source.LoadAsync(culture))!.Entries;

        var missing = master.Keys.Except(translation.Keys).Order(StringComparer.Ordinal).ToList();
        var extra = translation.Keys.Except(master.Keys).Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, $"{culture} is missing: {string.Join(", ", missing)}");
        Assert.True(extra.Count == 0, $"{culture} has unknown keys: {string.Join(", ", extra)}");

        foreach (var (key, turkish) in master)
        {
            // Plural "one"/"zero" forms may legitimately spell out the number instead of using {0}.
            if (key.EndsWith(".one", StringComparison.Ordinal) || key.EndsWith(".zero", StringComparison.Ordinal))
                continue;

            Assert.True(
                Placeholders(turkish).SetEquals(Placeholders(translation[key])),
                $"{culture}: placeholders differ for '{key}'");
        }
    }

    private static HashSet<int> Placeholders(string template) =>
        PlaceholderRegex().Matches(template).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderRegex();
}
