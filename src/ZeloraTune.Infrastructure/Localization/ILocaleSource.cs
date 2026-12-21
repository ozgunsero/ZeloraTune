// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Localization;

namespace ZeloraTune.Infrastructure.Localization;

/// <summary>A parsed locale dictionary: metadata plus flattened <c>Section.Key</c> → text entries.</summary>
/// <param name="Language">Language metadata.</param>
/// <param name="FallbackCulture">Optional intermediate fallback declared by the file (e.g. <c>pt-BR</c> → <c>pt-PT</c>).</param>
/// <param name="Entries">Flattened string table.</param>
public sealed record LocaleDocument(LanguageInfo Language, string? FallbackCulture, IReadOnlyDictionary<string, string> Entries);

/// <summary>Where locale dictionaries come from. Abstracted so tests and future packaging (embedded, remote) can plug in.</summary>
public interface ILocaleSource
{
    Task<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken = default);

    /// <summary>Loads one culture, or <c>null</c> if the source has no dictionary for it.</summary>
    Task<LocaleDocument?> LoadAsync(string cultureName, CancellationToken cancellationToken = default);

    /// <summary>Raised (debounced) when the underlying dictionaries change on disk.</summary>
    event EventHandler? Changed;
}
