// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.Infrastructure.Localization;

/// <summary>
/// Reads <c>{culture}.json</c> files from one or more directories. Later directories overlay earlier ones key by key,
/// so a user can drop a partial <c>tr-TR.json</c> into their profile folder to fix or extend a bundled translation.
/// Optionally watches the directories and raises a debounced <see cref="Changed"/> event for live translation editing.
/// </summary>
public sealed partial class JsonDirectoryLocaleSource : ILocaleSource, IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(300);
    private const int ReadAttempts = 4;

    private readonly IReadOnlyList<string> _directories;
    private readonly ILogger<JsonDirectoryLocaleSource> _logger;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Timer _debounceTimer;
    private bool _disposed;

    /// <param name="directories">Lowest priority first. Missing directories are skipped.</param>
    /// <param name="watchForChanges">Enable file-system watching (for translators / development).</param>
    /// <param name="logger">Logger.</param>
    public JsonDirectoryLocaleSource(IEnumerable<string> directories, bool watchForChanges, ILogger<JsonDirectoryLocaleSource> logger)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(logger);

        _directories = directories.Where(d => !string.IsNullOrWhiteSpace(d)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _logger = logger;
        _debounceTimer = new Timer(_ => Changed?.Invoke(this, EventArgs.Empty));

        if (watchForChanges)
            StartWatching();
    }

    public event EventHandler? Changed;

    public async Task<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken = default)
    {
        var cultureNames = _directories
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.json"))
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(IsValidCultureName)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var languages = new List<LanguageInfo>();
        foreach (var name in cultureNames)
        {
            var document = await LoadAsync(name, cancellationToken).ConfigureAwait(false);
            if (document is not null)
                languages.Add(document.Language);
        }

        languages.Sort((a, b) => string.CompareOrdinal(a.CultureName, b.CultureName));
        return languages;
    }

    public async Task<LocaleDocument?> LoadAsync(string cultureName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cultureName);

        LocaleDocument? merged = null;
        foreach (var directory in _directories)
        {
            var path = Path.Combine(directory, cultureName + ".json");
            if (!File.Exists(path))
                continue;

            var bytes = await ReadWithRetryAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
                continue;

            LocaleDocument document;
            var warnings = new List<string>();
            try
            {
                document = LocaleJsonParser.Parse(bytes, cultureName, warnings);
            }
            catch (Exception ex) when (ex is JsonException or CultureNotFoundException)
            {
                LogInvalidLocaleFile(path, ex);
                continue;
            }

            foreach (var warning in warnings)
                LogLocaleWarning(path, warning);

            merged = merged is null ? document : Overlay(merged, document);
        }

        return merged;
    }

    private static LocaleDocument Overlay(LocaleDocument baseDocument, LocaleDocument overlay)
    {
        var entries = new Dictionary<string, string>(baseDocument.Entries, StringComparer.Ordinal);
        foreach (var (key, value) in overlay.Entries)
            entries[key] = value;

        return new LocaleDocument(overlay.Language, overlay.FallbackCulture ?? baseDocument.FallbackCulture, entries);
    }

    private async Task<byte[]?> ReadWithRetryAsync(string path, CancellationToken cancellationToken)
    {
        // Editors often hold the file briefly while saving; the watcher fires mid-write.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                await Task.Delay(100 * attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogUnreadableLocaleFile(path, ex);
                return null;
            }
        }
    }

    private static bool IsValidCultureName(string name)
    {
        try
        {
            return !string.IsNullOrEmpty(CultureInfo.GetCultureInfo(name, predefinedOnly: true).Name);
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    private void StartWatching()
    {
        foreach (var directory in _directories.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(directory, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnFileEvent;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (!_disposed)
            _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        _debounceTimer.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Locale file '{Path}' is invalid and was skipped.")]
    private partial void LogInvalidLocaleFile(string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Locale file '{Path}': {Warning}")]
    private partial void LogLocaleWarning(string path, string warning);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Locale file '{Path}' could not be read.")]
    private partial void LogUnreadableLocaleFile(string path, Exception exception);
}
