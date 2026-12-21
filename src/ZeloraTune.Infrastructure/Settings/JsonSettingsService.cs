// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Settings;
using ZeloraTune.Core.Threading;

namespace ZeloraTune.Infrastructure.Settings;

/// <summary>
/// JSON-file implementation of <see cref="ISettingsService"/>.
/// <list type="bullet">
/// <item>Copy-on-write: <see cref="Current"/> is an immutable snapshot; updates mutate a deep clone, then swap.</item>
/// <item>Atomic persistence: write <c>settings.json.tmp</c> → <see cref="File.Replace(string,string,string?)"/> keeping <c>settings.json.bak</c>.</item>
/// <item>Fault tolerance: each section is deserialized independently, so one bad value resets only its section;
/// an unreadable file is preserved as <c>settings.corrupt-*.json</c> and recovered from the backup.</item>
/// <item>Forward compatibility: a file written by a newer schema is copied aside before being rewritten.</item>
/// </list>
/// </summary>
public sealed partial class JsonSettingsService : ISettingsService, IDisposable
{
    private static readonly SectionDescriptor[] Sections =
    [
        new SectionDescriptor<GeneralSettings>(SettingsSection.General, s => s.General, (s, v) => s.General = v, SettingsJsonContext.Default.GeneralSettings),
        new SectionDescriptor<JunkCleanerSettings>(SettingsSection.JunkCleaner, s => s.JunkCleaner, (s, v) => s.JunkCleaner = v, SettingsJsonContext.Default.JunkCleanerSettings),
        new SectionDescriptor<DuplicateFinderSettings>(SettingsSection.DuplicateFinder, s => s.DuplicateFinder, (s, v) => s.DuplicateFinder = v, SettingsJsonContext.Default.DuplicateFinderSettings),
        new SectionDescriptor<StorageSettings>(SettingsSection.Storage, s => s.Storage, (s, v) => s.Storage = v, SettingsJsonContext.Default.StorageSettings),
        new SectionDescriptor<BoosterSettings>(SettingsSection.Booster, s => s.Booster, (s, v) => s.Booster = v, SettingsJsonContext.Default.BoosterSettings),
        new SectionDescriptor<ExclusionSettings>(SettingsSection.Exclusions, s => s.Exclusions, (s, v) => s.Exclusions = v, SettingsJsonContext.Default.ExclusionSettings),
        new SectionDescriptor<SafetySettings>(SettingsSection.Safety, s => s.Safety, (s, v) => s.Safety = v, SettingsJsonContext.Default.SafetySettings),
        new SectionDescriptor<AutomationSettings>(SettingsSection.Automation, s => s.Automation, (s, v) => s.Automation = v, SettingsJsonContext.Default.AutomationSettings),
        new SectionDescriptor<SmartCleanupSettings>(SettingsSection.SmartCleanup, s => s.SmartCleanup, (s, v) => s.SmartCleanup = v, SettingsJsonContext.Default.SmartCleanupSettings),
    ];

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JsonSettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AppSettings _current;
    private bool _loaded;

    public JsonSettingsService(IAppPaths paths, IUiDispatcher dispatcher, TimeProvider timeProvider, ILogger<JsonSettingsService> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        FilePath = paths.SettingsFile;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider;
        _logger = logger;
        _current = CreateDefaults();
    }

    public event EventHandler<SettingsChangedEventArgs>? SettingsChanged;

    public AppSettings Current => _current;

    public string FilePath { get; }

    private string BackupPath => FilePath + ".bak";

    private string TempPath => FilePath + ".tmp";

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (settings, needsSave) = await ReadOrRecoverAsync(cancellationToken).ConfigureAwait(false);
            SettingsNormalizer.Normalize(settings);
            if (needsSave)
                await WriteAtomicAsync(settings, cancellationToken).ConfigureAwait(false);

            _current = settings;
            _loaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<AppSettings> UpdateAsync(Action<AppSettings> mutate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return CommitAsync(current =>
        {
            var copy = Clone(current);
            mutate(copy);
            return copy;
        }, cancellationToken);
    }

    public Task<AppSettings> ResetAsync(SettingsSection? section = null, CancellationToken cancellationToken = default) =>
        CommitAsync(current =>
        {
            if (section is null)
                return CreateDefaults();

            var copy = Clone(current);
            Array.Find(Sections, d => d.Section == section)!.Reset(copy);
            return copy;
        }, cancellationToken);

    public async Task ExportAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(_current, SettingsJsonContext.Default.AppSettings);
        await File.WriteAllBytesAsync(destinationPath, bytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AppSettings> ImportAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var bytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);

        // Unlike startup loading, a broken import file is rejected instead of silently replaced with defaults.
        var root = ParseRoot(bytes) ?? throw new InvalidDataException($"'{sourcePath}' is not a valid settings file.");
        var imported = DeserializeTolerant(root, sourcePath);
        return await CommitAsync(_ => imported, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AppSettings> CommitAsync(Func<AppSettings, AppSettings> produce, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        AppSettings previous, next;
        try
        {
            if (!_loaded)
                throw new InvalidOperationException($"{nameof(LoadAsync)} must complete before settings can be changed.");

            previous = _current;
            next = produce(previous);
            SettingsNormalizer.Normalize(next);

            var changed = DiffSections(previous, next);
            if (changed.Count == 0)
                return previous;

            await WriteAtomicAsync(next, cancellationToken).ConfigureAwait(false);
            _current = next;

            var args = new SettingsChangedEventArgs(previous, next, changed);
            await _dispatcher.InvokeAsync(() => SettingsChanged?.Invoke(this, args)).ConfigureAwait(false);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(AppSettings Settings, bool NeedsSave)> ReadOrRecoverAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(FilePath))
        {
            var bytes = await TryReadAsync(FilePath, cancellationToken).ConfigureAwait(false);
            var root = bytes is null ? null : ParseRoot(bytes);
            if (root is not null)
            {
                var schema = ReadSchemaVersion(root);
                if (schema > AppSettings.CurrentSchemaVersion)
                    PreserveNewerSchemaCopy(schema);

                var settings = DeserializeTolerant(root, FilePath);
                return (settings, schema != AppSettings.CurrentSchemaVersion);
            }

            QuarantineCorruptFile();
        }

        if (File.Exists(BackupPath))
        {
            var bytes = await TryReadAsync(BackupPath, cancellationToken).ConfigureAwait(false);
            var root = bytes is null ? null : ParseRoot(bytes);
            if (root is not null)
            {
                LogRecoveredFromBackup(BackupPath);
                return (DeserializeTolerant(root, BackupPath), true);
            }
        }

        return (CreateDefaults(), true);
    }

    /// <summary>Deserializes section by section so a single invalid value only resets its own section.</summary>
    private AppSettings DeserializeTolerant(JsonObject root, string sourceDescription)
    {
        var settings = CreateDefaults();
        foreach (var descriptor in Sections)
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(descriptor.Section.ToString());
            if (!root.TryGetPropertyValue(name, out var node) || node is null)
                continue;

            try
            {
                descriptor.Deserialize(node, settings);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException)
            {
                LogSectionReset(descriptor.Section, sourceDescription, ex);
            }
        }

        return settings;
    }

    private static JsonObject? ParseRoot(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes, NodeOptions, DocumentOptions) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int ReadSchemaVersion(JsonObject root) =>
        root.TryGetPropertyValue("schemaVersion", out var node) && node is JsonValue value && value.TryGetValue<int>(out var version)
            ? version
            : 0;

    private async Task<byte[]?> TryReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogReadFailed(path, ex);
            return null;
        }
    }

    private async Task WriteAtomicAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.AppSettings);

        var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!File.Exists(FilePath))
        {
            File.Move(TempPath, FilePath);
            return;
        }

        try
        {
            File.Replace(TempPath, FilePath, BackupPath, ignoreMetadataErrors: true);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // Some file systems / sync clients refuse ReplaceFile; fall back to copy-backup + overwrite-move.
            LogReplaceFallback(ex);
            File.Copy(FilePath, BackupPath, overwrite: true);
            File.Move(TempPath, FilePath, overwrite: true);
        }
    }

    private void QuarantineCorruptFile()
    {
        var target = Path.Combine(
            Path.GetDirectoryName(FilePath)!,
            $"settings.corrupt-{_timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json");
        try
        {
            File.Move(FilePath, target, overwrite: true);
            LogCorruptFile(FilePath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogReadFailed(FilePath, ex);
        }
    }

    private void PreserveNewerSchemaCopy(int schema)
    {
        var target = Path.Combine(Path.GetDirectoryName(FilePath)!, $"settings.schema{schema}.json");
        try
        {
            if (!File.Exists(target))
                File.Copy(FilePath, target);
            LogNewerSchema(schema, AppSettings.CurrentSchemaVersion, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogReadFailed(FilePath, ex);
        }
    }

    private static HashSet<SettingsSection> DiffSections(AppSettings previous, AppSettings next)
    {
        var changed = new HashSet<SettingsSection>();
        foreach (var descriptor in Sections)
        {
            if (!descriptor.ContentEquals(previous, next))
                changed.Add(descriptor.Section);
        }

        return changed;
    }

    internal static AppSettings Clone(AppSettings settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.AppSettings);
        return JsonSerializer.Deserialize(bytes, SettingsJsonContext.Default.AppSettings)!;
    }

    private static AppSettings CreateDefaults()
    {
        var settings = new AppSettings();
        SettingsNormalizer.Normalize(settings);
        return settings;
    }

    public void Dispose() => _gate.Dispose();

    private abstract class SectionDescriptor(SettingsSection section)
    {
        public SettingsSection Section { get; } = section;

        public abstract void Deserialize(JsonNode node, AppSettings target);

        public abstract void Reset(AppSettings target);

        public abstract bool ContentEquals(AppSettings a, AppSettings b);
    }

    private sealed class SectionDescriptor<T>(
        SettingsSection section,
        Func<AppSettings, T> get,
        Action<AppSettings, T> set,
        JsonTypeInfo<T> typeInfo) : SectionDescriptor(section)
        where T : class, new()
    {
        public override void Deserialize(JsonNode node, AppSettings target) =>
            set(target, node.Deserialize(typeInfo) ?? new T());

        public override void Reset(AppSettings target) => set(target, new T());

        public override bool ContentEquals(AppSettings a, AppSettings b) =>
            JsonSerializer.SerializeToUtf8Bytes(get(a), typeInfo).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(get(b), typeInfo));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings section {Section} in '{Source}' is invalid and was reset to defaults.")]
    private partial void LogSectionReset(SettingsSection section, string source, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Settings file '{Path}' is corrupt; preserved as '{Target}'.")]
    private partial void LogCorruptFile(string path, string target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings restored from backup '{Path}'.")]
    private partial void LogRecoveredFromBackup(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not access '{Path}'.")]
    private partial void LogReadFailed(string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Atomic File.Replace unavailable; used copy+move fallback.")]
    private partial void LogReplaceFallback(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings schema {FileVersion} is newer than supported {SupportedVersion}; original copied to '{Copy}'.")]
    private partial void LogNewerSchema(int fileVersion, int supportedVersion, string copy);
}
