// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Text.Json;
using ZeloraTune.Infrastructure.Localization;

namespace ZeloraTune.Tests.Localization;

public class LocaleJsonParserTests
{
    private static LocaleDocument Parse(string json, string hint = "en-US", List<string>? warnings = null) =>
        LocaleJsonParser.Parse(Encoding.UTF8.GetBytes(json), hint, warnings);

    [Fact]
    public void Flattens_nested_objects_with_dots()
    {
        var doc = Parse("""{ "Nav": { "Dashboard": "Dash", "Deep": { "Leaf": "X" } }, "Top": "T" }""");

        Assert.Equal("Dash", doc.Entries["Nav.Dashboard"]);
        Assert.Equal("X", doc.Entries["Nav.Deep.Leaf"]);
        Assert.Equal("T", doc.Entries["Top"]);
    }

    [Fact]
    public void Reads_meta_and_ignores_translator_notes()
    {
        var doc = Parse("""
            {
              // comments are allowed
              "_meta": { "culture": "ar-SA", "nativeName": "العربية", "rtl": true, "fallback": "ar-EG" },
              "A": { "_note": "ignored", "B": "b", },
            }
            """, hint: "xx");

        Assert.Equal("ar-SA", doc.Language.CultureName);
        Assert.Equal("العربية", doc.Language.NativeName);
        Assert.True(doc.Language.IsRightToLeft);
        Assert.Equal("ar-EG", doc.FallbackCulture);
        Assert.Single(doc.Entries);
        Assert.Equal("b", doc.Entries["A.B"]);
    }

    [Fact]
    public void Missing_meta_falls_back_to_file_name_culture_and_culture_data()
    {
        var doc = Parse("""{ "K": "v" }""", hint: "de-DE");

        Assert.Equal("de-DE", doc.Language.CultureName);
        Assert.False(doc.Language.IsRightToLeft);
        Assert.Equal(CultureInfo.GetCultureInfo("de-DE").NativeName, doc.Language.NativeName);
    }

    [Fact]
    public void Non_string_values_produce_warnings_not_entries()
    {
        var warnings = new List<string>();
        var doc = Parse("""{ "Num": 5, "Arr": ["a"], "Ok": "y" }""", warnings: warnings);

        Assert.Single(doc.Entries);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void Invalid_json_throws()
    {
        Assert.ThrowsAny<JsonException>(() => Parse("{ not json"));
    }

    [Fact]
    public void Unknown_culture_throws()
    {
        Assert.Throws<CultureNotFoundException>(() => Parse("""{ "_meta": { "culture": "zz-NOPE-123" } }"""));
    }
}
