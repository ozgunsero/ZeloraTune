// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.Infrastructure.Localization;

/// <summary>
/// Parses locale JSON. Nested objects are flattened with dots:
/// <code>
/// {
///   "_meta": { "culture": "tr-TR", "displayName": "Turkish", "nativeName": "Türkçe", "rtl": false, "fallback": null },
///   "Nav": { "Dashboard": "Gösterge Paneli" }   →   "Nav.Dashboard"
/// }
/// </code>
/// Members starting with <c>_</c> (other than the root <c>_meta</c>) are translator notes and are ignored.
/// Comments and trailing commas are permitted so translators can edit files by hand.
/// </summary>
public static class LocaleJsonParser
{
    private const string MetaProperty = "_meta";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <param name="json">UTF-8 JSON content.</param>
    /// <param name="cultureHint">Culture inferred from the file name; used when <c>_meta.culture</c> is absent.</param>
    /// <param name="warnings">Receives non-fatal issues (non-string values, duplicate keys).</param>
    /// <exception cref="JsonException">Malformed JSON.</exception>
    /// <exception cref="CultureNotFoundException">The culture name is not a valid culture.</exception>
    public static LocaleDocument Parse(ReadOnlyMemory<byte> json, string cultureHint, ICollection<string>? warnings = null)
    {
        using var document = JsonDocument.Parse(json, DocumentOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Locale root must be a JSON object.");

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        string? culture = null, displayName = null, nativeName = null, fallback = null;
        bool? rtl = null;

        foreach (var property in root.EnumerateObject())
        {
            if (property.NameEquals(MetaProperty))
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                    ReadMeta(property.Value, ref culture, ref displayName, ref nativeName, ref rtl, ref fallback);
                continue;
            }

            Flatten(property.Name, property.Value, entries, warnings);
        }

        var cultureInfo = CultureInfo.GetCultureInfo(string.IsNullOrWhiteSpace(culture) ? cultureHint : culture, predefinedOnly: true);
        var language = new LanguageInfo(
            cultureInfo.Name,
            string.IsNullOrWhiteSpace(displayName) ? cultureInfo.EnglishName : displayName,
            string.IsNullOrWhiteSpace(nativeName) ? cultureInfo.NativeName : nativeName,
            rtl ?? cultureInfo.TextInfo.IsRightToLeft);

        return new LocaleDocument(language, string.IsNullOrWhiteSpace(fallback) ? null : fallback, entries);
    }

    private static void ReadMeta(
        JsonElement meta,
        ref string? culture,
        ref string? displayName,
        ref string? nativeName,
        ref bool? rtl,
        ref string? fallback)
    {
        foreach (var p in meta.EnumerateObject())
        {
            switch (p.Name)
            {
                case "culture" when p.Value.ValueKind == JsonValueKind.String:
                    culture = p.Value.GetString();
                    break;
                case "displayName" when p.Value.ValueKind == JsonValueKind.String:
                    displayName = p.Value.GetString();
                    break;
                case "nativeName" when p.Value.ValueKind == JsonValueKind.String:
                    nativeName = p.Value.GetString();
                    break;
                case "rtl" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    rtl = p.Value.GetBoolean();
                    break;
                case "fallback" when p.Value.ValueKind == JsonValueKind.String:
                    fallback = p.Value.GetString();
                    break;
            }
        }
    }

    private static void Flatten(string path, JsonElement element, Dictionary<string, string> entries, ICollection<string>? warnings)
    {
        var leafName = path[(path.LastIndexOf('.') + 1)..];
        if (leafName.StartsWith('_'))
            return;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var child in element.EnumerateObject())
                    Flatten($"{path}.{child.Name}", child.Value, entries, warnings);
                break;

            case JsonValueKind.String:
                if (!entries.TryAdd(path, element.GetString()!))
                {
                    warnings?.Add($"Duplicate key '{path}'; last value wins.");
                    entries[path] = element.GetString()!;
                }
                break;

            default:
                warnings?.Add($"Key '{path}' has a non-string value ({element.ValueKind}) and was ignored.");
                break;
        }
    }
}
