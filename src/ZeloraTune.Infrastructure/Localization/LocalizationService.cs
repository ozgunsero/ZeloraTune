// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Threading;

namespace ZeloraTune.Infrastructure.Localization;

public sealed class LocalizationOptions
{
    /// <summary>
    /// Ultimate fallback language and master dictionary (must contain every key). Turkish is Zelora Tune's primary
    /// language; any key missing from another translation is shown in Turkish.
    /// </summary>
    public string DefaultCulture { get; set; } = "tr-TR";

    /// <summary>Re-load dictionaries automatically when locale files change on disk.</summary>
    public bool WatchForChanges { get; set; }

    /// <summary>Also switch <see cref="CultureInfo.CurrentCulture"/>/<see cref="CultureInfo.CurrentUICulture"/> (number/date formatting).</summary>
    public bool ApplyToThreadCulture { get; set; } = true;

    /// <summary>
    /// The operating system's UI language, used when the user chooses "system language". <c>null</c>: captured from
    /// <see cref="CultureInfo.CurrentUICulture"/> when the service is created — before it ever switches that culture
    /// itself, which would otherwise make "system language" mean "the language picked last".
    /// </summary>
    public string? SystemCultureName { get; set; }
}

/// <summary>
/// Thread-safe, hot-swappable localization service.
/// <para>
/// Lookups are lock-free: the active language is one immutable <see cref="State"/> (a <see cref="FrozenDictionary{TKey,TValue}"/>
/// pre-merged as <c>default ← declared fallback ← target</c>) swapped atomically. A switch loads off the UI thread, swaps
/// the state, then raises <c>PropertyChanged("Item[]")</c> on the UI thread so every indexer binding refreshes at once.
/// </para>
/// </summary>
public sealed partial class LocalizationService : ILocalizationService, IDisposable
{
    /// <summary>WPF and Avalonia both refresh all indexer bindings on this property name.</summary>
    public const string IndexerPropertyName = "Item[]";

    private static readonly string[] ByteUnitKeys = ["Units.Byte", "Units.KB", "Units.MB", "Units.GB", "Units.TB", "Units.PB", "Units.EB"];
    private static readonly string[] ByteUnitDefaults = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    private readonly ILocaleSource _source;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<LocalizationService> _logger;
    private readonly LocalizationOptions _options;
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _reportedMissingKeys = new(StringComparer.Ordinal);

    private volatile State _state;
    private int _revision;
    private IReadOnlyList<LanguageInfo> _availableLanguages = [];
    private bool _disposed;

    public LocalizationService(ILocaleSource source, IUiDispatcher dispatcher, ILogger<LocalizationService> logger, LocalizationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(logger);

        _source = source;
        _dispatcher = dispatcher;
        _logger = logger;
        _options = options ?? new LocalizationOptions();
        // LANG=C/POSIX (Linux minimal installs, containers) yields the invariant culture, whose name is empty.
        SystemCultureName = string.IsNullOrWhiteSpace(_options.SystemCultureName ?? CultureInfo.CurrentUICulture.Name)
            ? _options.DefaultCulture
            : _options.SystemCultureName ?? CultureInfo.CurrentUICulture.Name;

        var defaultCulture = CultureInfo.GetCultureInfo(_options.DefaultCulture);
        _state = State.Empty(new LanguageInfo(defaultCulture.Name, defaultCulture.EnglishName, defaultCulture.NativeName, defaultCulture.TextInfo.IsRightToLeft), defaultCulture);

        if (_options.WatchForChanges)
            _source.Changed += OnSourceChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<LanguageChangedEventArgs>? LanguageChanged;

    public LanguageInfo CurrentLanguage => _state.Language;

    public CultureInfo CurrentCulture => _state.Culture;

    /// <summary>The OS UI language ("system language"), fixed for the lifetime of the service.</summary>
    public string SystemCultureName { get; }

    public int Revision => Volatile.Read(ref _revision);

    public bool IsRightToLeft => _state.Language.IsRightToLeft;

    public IReadOnlyList<LanguageInfo> AvailableLanguages => _availableLanguages;

    public string this[string key] => TryGet(key, out var value) ? value : key;

    public bool TryGet(string key, out string value)
    {
        if (key is not null && _state.Strings.TryGetValue(key, out var found))
        {
            value = found;
            return true;
        }

        if (key is not null && _reportedMissingKeys.TryAdd($"{_state.Culture.Name}|{key}", 0))
            LogMissingKey(key, _state.Culture.Name);

        value = key ?? string.Empty;
        return false;
    }

    public string Format(string key, params object?[] args)
    {
        var template = this[key];
        if (args is null || args.Length == 0)
            return template;

        try
        {
            return string.Format(_state.Culture, template, args);
        }
        catch (FormatException ex)
        {
            // A broken translation must never crash the UI; show the raw template instead.
            LogBadFormat(key, _state.Culture.Name, ex);
            return template;
        }
    }

    public string Render(LocalizedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Args.Count == 0)
            return this[message.Key];

        var args = new object?[message.Args.Count];
        for (var i = 0; i < args.Length; i++)
            args[i] = message.Args[i] switch
            {
                LocalizedMessage nested => Render(nested),
                ByteSize size => FormatBytes(size.Bytes),
                var other => other,
            };

        return Format(message.Key, args);
    }

    public string Plural(string key, long count)
    {
        var state = _state;
        var form = count switch
        {
            0 when state.Strings.ContainsKey(key + ".zero") => key + ".zero",
            1 or -1 when state.Strings.ContainsKey(key + ".one") => key + ".one",
            _ when state.Strings.ContainsKey(key + ".other") => key + ".other",
            _ => key,
        };
        return Format(form, count);
    }

    public string FormatBytes(long bytes)
    {
        var state = _state;
        var magnitude = Math.Abs((double)bytes);
        var unit = 0;
        while (magnitude >= 1024 && unit < state.ByteUnits.Length - 1)
        {
            magnitude /= 1024;
            unit++;
        }

        var value = Math.Sign(bytes) * magnitude;
        // ~3 significant digits, like file managers: 1.23 GB, 12.3 GB, 123 GB.
        var format = unit == 0 || magnitude >= 100 ? "N0" : magnitude >= 10 ? "N1" : "N2";
        return string.Concat(value.ToString(format, state.Culture), " ", state.ByteUnits[unit]);
    }

    public async Task InitializeAsync(string? preferredCulture, CancellationToken cancellationToken = default)
    {
        _availableLanguages = await _source.GetLanguagesAsync(cancellationToken).ConfigureAwait(false);
        await SetLanguageAsync(preferredCulture ?? SystemCultureName, cancellationToken).ConfigureAwait(false);
    }

    public Task SetLanguageAsync(string cultureName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cultureName);
        return SwitchAsync(cultureName, refreshLanguageList: false, cancellationToken);
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default) =>
        SwitchAsync(_state.Culture.Name, refreshLanguageList: true, cancellationToken);

    private async Task SwitchAsync(string requestedCulture, bool refreshLanguageList, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var languagesChanged = false;
            if (refreshLanguageList || _availableLanguages.Count == 0)
            {
                var languages = await _source.GetLanguagesAsync(cancellationToken).ConfigureAwait(false);
                languagesChanged = !languages.SequenceEqual(_availableLanguages);
                _availableLanguages = languages;
            }

            var resolved = ResolveCulture(requestedCulture);
            var newState = await BuildStateAsync(resolved, cancellationToken).ConfigureAwait(false);
            var previous = _state;
            _state = newState;
            _reportedMissingKeys.Clear();

            LogLanguageActivated(newState.Culture.Name, requestedCulture, newState.Strings.Count);

            await _dispatcher.InvokeAsync(() => Publish(previous, newState, languagesChanged)).ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private void Publish(State previous, State current, bool languagesChanged)
    {
        if (_options.ApplyToThreadCulture)
        {
            CultureInfo.DefaultThreadCurrentCulture = current.Culture;
            CultureInfo.DefaultThreadCurrentUICulture = current.Culture;
            CultureInfo.CurrentCulture = current.Culture;
            CultureInfo.CurrentUICulture = current.Culture;
        }

        Interlocked.Increment(ref _revision);
        RaisePropertyChanged(IndexerPropertyName);
        RaisePropertyChanged(nameof(Revision));
        RaisePropertyChanged(nameof(CurrentLanguage));
        RaisePropertyChanged(nameof(CurrentCulture));
        RaisePropertyChanged(nameof(IsRightToLeft));
        if (languagesChanged)
            RaisePropertyChanged(nameof(AvailableLanguages));

        LanguageChanged?.Invoke(this, new LanguageChangedEventArgs(previous.Language, current.Language));
    }

    /// <summary>Exact match → same neutral language (e.g. <c>de-AT</c> → <c>de-DE</c>) → default → first available.</summary>
    internal string ResolveCulture(string requested)
    {
        var available = _availableLanguages;
        var exact = available.FirstOrDefault(l => string.Equals(l.CultureName, requested, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact.CultureName;

        var neutral = TryGetNeutralName(requested);
        if (neutral is not null)
        {
            var sameLanguage = available.FirstOrDefault(l => string.Equals(TryGetNeutralName(l.CultureName), neutral, StringComparison.OrdinalIgnoreCase));
            if (sameLanguage is not null)
                return sameLanguage.CultureName;
        }

        if (available.Any(l => string.Equals(l.CultureName, _options.DefaultCulture, StringComparison.OrdinalIgnoreCase)) || available.Count == 0)
            return _options.DefaultCulture;

        return available[0].CultureName;
    }

    private static string? TryGetNeutralName(string cultureName)
    {
        try
        {
            return CultureInfo.GetCultureInfo(cultureName).TwoLetterISOLanguageName;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private async Task<State> BuildStateAsync(string cultureName, CancellationToken cancellationToken)
    {
        var target = await _source.LoadAsync(cultureName, cancellationToken).ConfigureAwait(false);

        // Merge order (lowest priority first): default ← declared fallback ← target.
        var chain = new List<LocaleDocument>(3);
        if (!string.Equals(cultureName, _options.DefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            var defaults = await _source.LoadAsync(_options.DefaultCulture, cancellationToken).ConfigureAwait(false);
            if (defaults is not null)
                chain.Add(defaults);
            else
                LogDefaultMissing(_options.DefaultCulture);
        }

        if (target?.FallbackCulture is { } fallbackName &&
            !string.Equals(fallbackName, cultureName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fallbackName, _options.DefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = await _source.LoadAsync(fallbackName, cancellationToken).ConfigureAwait(false);
            if (fallback is not null)
                chain.Add(fallback);
        }

        if (target is not null)
            chain.Add(target);

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var document in chain)
        {
            foreach (var (key, value) in document.Entries)
                merged[key] = value;
        }

        var culture = CultureInfo.GetCultureInfo(cultureName);
        var language = target?.Language ?? chain.LastOrDefault()?.Language
            ?? new LanguageInfo(culture.Name, culture.EnglishName, culture.NativeName, culture.TextInfo.IsRightToLeft);

        var units = new string[ByteUnitKeys.Length];
        for (var i = 0; i < units.Length; i++)
            units[i] = merged.TryGetValue(ByteUnitKeys[i], out var unit) ? unit : ByteUnitDefaults[i];

        return new State(language, culture, merged.ToFrozenDictionary(StringComparer.Ordinal), units);
    }

    private void OnSourceChanged(object? sender, EventArgs e) => _ = ReloadInBackgroundAsync();

    private async Task ReloadInBackgroundAsync()
    {
        try
        {
            await ReloadAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            LogReloadFailed(ex);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private void RaisePropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _source.Changed -= OnSourceChanged;
        _switchGate.Dispose();
    }

    private sealed record State(LanguageInfo Language, CultureInfo Culture, FrozenDictionary<string, string> Strings, string[] ByteUnits)
    {
        public static State Empty(LanguageInfo language, CultureInfo culture) =>
            new(language, culture, FrozenDictionary<string, string>.Empty, ByteUnitDefaults);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Missing localization key '{Key}' for culture {Culture}.")]
    private partial void LogMissingKey(string key, string culture);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Localized template '{Key}' ({Culture}) has invalid format placeholders.")]
    private partial void LogBadFormat(string key, string culture, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Language {Culture} activated (requested {Requested}, {Count} strings).")]
    private partial void LogLanguageActivated(string culture, string requested, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Default locale '{Culture}' was not found; untranslated keys will show raw.")]
    private partial void LogDefaultMissing(string culture);

    [LoggerMessage(Level = LogLevel.Error, Message = "Live reload of locale files failed.")]
    private partial void LogReloadFailed(Exception exception);
}
