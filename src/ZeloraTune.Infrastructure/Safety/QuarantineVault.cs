// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Safety;

/// <summary>
/// On-disk quarantine. Each entry is a folder <c>{yyyyMMdd-HHmmss}-{id}</c> holding <c>manifest.json</c> plus one
/// sub-folder per artifact with the payload exported by the matching <see cref="IPlatformArtifactHandler"/>.
/// The manifest is written last, so a crash mid-backup never produces an entry that claims data it does not have.
/// </summary>
public sealed partial class QuarantineVault : IQuarantineVault, IDisposable
{
    private const string ManifestFile = "manifest.json";

    private readonly string _root;
    private readonly IReadOnlyList<IPlatformArtifactHandler> _handlers;
    private readonly TimeProvider _time;
    private readonly ILogger<QuarantineVault> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public QuarantineVault(IAppPaths paths, IEnumerable<IPlatformArtifactHandler> handlers, TimeProvider time, ILogger<QuarantineVault> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _root = paths.QuarantineDirectory;
        _handlers = handlers.ToArray();
        _time = time;
        _logger = logger;
    }

    public async Task<IReadOnlyList<QuarantineEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        var entries = new List<QuarantineEntry>();
        if (!Directory.Exists(_root))
            return entries;

        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            var entry = await ReadManifestAsync(dir, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
                entries.Add(entry);
        }

        entries.Sort((a, b) => b.CreatedUtc.CompareTo(a.CreatedUtc));
        return entries;
    }

    public async Task<QuarantineEntry> CreateAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var id = Guid.NewGuid();
            var created = _time.GetUtcNow();
            var entryDir = Path.Combine(_root, $"{created.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{id:N}");
            Directory.CreateDirectory(entryDir);

            var backups = new List<ArtifactBackup>(artifacts.Count);
            for (var i = 0; i < artifacts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var artifact = artifacts[i];
                var handler = _handlers.FirstOrDefault(h => h.CanHandle(artifact.Kind));
                if (handler is null)
                {
                    LogNoHandler(artifact.Kind);
                    continue;
                }

                var slot = i.ToString("D4", CultureInfo.InvariantCulture);
                try
                {
                    var backup = await handler.BackupAsync(artifact, Path.Combine(entryDir, slot), cancellationToken).ConfigureAwait(false);
                    backups.Add(backup with { PayloadFile = Path.Combine(slot, backup.PayloadFile) });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
                {
                    LogBackupFailed(artifact.ToString(), ex);
                    TryDelete(Path.Combine(entryDir, slot));
                }
            }

            var entry = new QuarantineEntry(id, created, operation, description, backups);
            if (backups.Count == 0)
            {
                TryDelete(entryDir);
                return entry;
            }

            var manifest = JsonSerializer.SerializeToUtf8Bytes(entry, QuarantineJsonContext.Default.QuarantineEntry);
            await File.WriteAllBytesAsync(Path.Combine(entryDir, ManifestFile), manifest, cancellationToken).ConfigureAwait(false);
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BatchResult> RestoreAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var (dir, entry) = await FindAsync(entryId, cancellationToken).ConfigureAwait(false);
        var results = new List<ItemResult>(entry.Backups.Count);

        // Restore in reverse order of removal (children before parents is irrelevant here, but registry keys
        // before their values keeps the import semantics predictable).
        foreach (var backup in entry.Backups.Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handler = _handlers.FirstOrDefault(h => h.CanHandle(backup.Artifact.Kind));
            if (handler is null)
            {
                results.Add(new ItemResult(backup.Artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Safety.NoHandler")));
                continue;
            }

            try
            {
                results.Add(await handler.RestoreAsync(backup, dir, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                LogRestoreFailed(backup.Artifact.ToString(), ex);
                results.Add(new ItemResult(backup.Artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
            }
        }

        return new BatchResult(results);
    }

    public async Task DeleteAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var (dir, _) = await FindAsync(entryId, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> PurgeExpiredAsync(TimeSpan retention, CancellationToken cancellationToken = default)
    {
        var cutoff = _time.GetUtcNow() - retention;
        var purged = 0;
        foreach (var entry in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (entry.CreatedUtc >= cutoff)
                continue;
            try
            {
                await DeleteAsync(entry.Id, cancellationToken).ConfigureAwait(false);
                purged++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogPurgeFailed(entry.Id, ex);
            }
        }

        return purged;
    }

    private async Task<(string Directory, QuarantineEntry Entry)> FindAsync(Guid entryId, CancellationToken cancellationToken)
    {
        if (Directory.Exists(_root))
        {
            var suffix = "-" + entryId.ToString("N");
            foreach (var dir in Directory.EnumerateDirectories(_root))
            {
                if (!dir.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var entry = await ReadManifestAsync(dir, cancellationToken).ConfigureAwait(false);
                if (entry is not null)
                    return (dir, entry);
            }
        }

        throw new KeyNotFoundException($"Quarantine entry {entryId} was not found.");
    }

    private async Task<QuarantineEntry?> ReadManifestAsync(string dir, CancellationToken cancellationToken)
    {
        var path = Path.Combine(dir, ManifestFile);
        if (!File.Exists(path))
            return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(bytes, QuarantineJsonContext.Default.QuarantineEntry);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            LogBadManifest(path, ex);
            return null;
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "No artifact handler for {Kind}; artifact not quarantined.")]
    private partial void LogNoHandler(ArtifactKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backing up {Artifact} failed; it will not be deleted.")]
    private partial void LogBackupFailed(string artifact, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restoring {Artifact} failed.")]
    private partial void LogRestoreFailed(string artifact, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Purging quarantine entry {Id} failed.")]
    private partial void LogPurgeFailed(Guid id, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Quarantine manifest '{Path}' is unreadable and was ignored.")]
    private partial void LogBadManifest(string path, Exception exception);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(QuarantineEntry))]
internal sealed partial class QuarantineJsonContext : JsonSerializerContext;
