// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Globalization;
using ZeloraTune.Core.Common;

namespace ZeloraTune.Core.Localization;

/// <summary>Metadata of an available language (from the locale file's <c>_meta</c> block).</summary>
/// <param name="CultureName">IETF tag, e.g. <c>tr-TR</c>.</param>
/// <param name="DisplayName">English name, e.g. "Turkish".</param>
/// <param name="NativeName">Name in its own language, e.g. "Türkçe" — what the language picker shows.</param>
/// <param name="IsRightToLeft">Whether the UI should flip to RTL layout.</param>
public sealed record LanguageInfo(string CultureName, string DisplayName, string NativeName, bool IsRightToLeft);

public sealed class LanguageChangedEventArgs(LanguageInfo previous, LanguageInfo current) : EventArgs
{
    public LanguageInfo Previous { get; } = previous;

    public LanguageInfo Current { get; } = current;
}

/// <summary>
/// Hot-swappable string table. The UI binds to the indexer (<c>{Binding [Nav.Dashboard], Source=...}</c>);
/// on a language switch the service raises <c>PropertyChanged("Item[]")</c> so every bound label, tooltip and
/// message re-evaluates instantly without restarting the application.
/// </summary>
public interface ILocalizationService : INotifyPropertyChanged
{
    LanguageInfo CurrentLanguage { get; }

    /// <summary>
    /// Incremented on every publish (language switch or dictionary reload). UI bindings observe this so that
    /// a reload of the <em>same</em> language still refreshes every string.
    /// </summary>
    int Revision { get; }

    CultureInfo CurrentCulture { get; }

    bool IsRightToLeft { get; }

    IReadOnlyList<LanguageInfo> AvailableLanguages { get; }

    /// <summary>Localized string for <paramref name="key"/>; falls back to the default language, then to the key itself.</summary>
    string this[string key] { get; }

    bool TryGet(string key, out string value);

    /// <summary>Composite-formats the localized template with culture-aware argument formatting.</summary>
    string Format(string key, params object?[] args);

    /// <summary>Renders a service-produced <see cref="LocalizedMessage"/> in the current language.</summary>
    string Render(LocalizedMessage message);

    /// <summary>
    /// Count-aware lookup: tries <c>{key}.zero</c> (count 0), <c>{key}.one</c> (count 1), then <c>{key}.other</c>,
    /// and formats with the count as <c>{0}</c>.
    /// </summary>
    string Plural(string key, long count);

    /// <summary>Culture-formatted binary byte size with localized unit names ("1,5 GB", "1.5 GB", "1,5 Go").</summary>
    string FormatBytes(long bytes);

    /// <summary>
    /// Discovers available languages and activates <paramref name="preferredCulture"/>
    /// (<c>null</c> = the OS display language). Call once at startup.
    /// </summary>
    Task InitializeAsync(string? preferredCulture, CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches language. Dictionaries are loaded off the UI thread; notifications are raised on the UI thread.
    /// Unknown cultures resolve to the closest available language (same neutral language, then the default).
    /// </summary>
    Task SetLanguageAsync(string cultureName, CancellationToken cancellationToken = default);

    /// <summary>Re-reads all locale files (e.g. after a translator edits one) and refreshes bindings.</summary>
    Task ReloadAsync(CancellationToken cancellationToken = default);

    event EventHandler<LanguageChangedEventArgs>? LanguageChanged;
}
