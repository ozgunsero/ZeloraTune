// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.History;

/// <summary>Bounded cleanup log in <c>history.json</c> (newest first, at most <see cref="Capacity"/> records).</summary>
public sealed partial class JsonCleanupHistory : ICleanupHistory, IDisposable
{
    public const int Capacity = 50;

    private readonly string _path;
    private readonly ILogger<JsonCleanupHistory> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonCleanupHistory(IAppPaths paths, ILogger<JsonCleanupHistory> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _path = Path.Combine(paths.DataDirectory, "history.json");
        _logger = logger;
    }

    public event EventHandler<CleanupRecord>? Recorded;

    public async Task RecordAsync(CleanupRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadAsync(cancellationToken).ConfigureAwait(false);
            records.Insert(0, record);
            if (records.Count > Capacity)
                records.RemoveRange(Capacity, records.Count - Capacity);

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(records, HistoryJsonContext.Default.ListCleanupRecord), cancellationToken).ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }

        Recorded?.Invoke(this, record);
    }

    public async Task<IReadOnlyList<CleanupRecord>> GetRecentAsync(int count, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return records.Take(count).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<CleanupRecord>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return [];
        try
        {
            var bytes = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(bytes, HistoryJsonContext.Default.ListCleanupRecord) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            LogUnreadable(ex);
            return [];
        }
    }

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cleanup history is unreadable; starting a new one.")]
    private partial void LogUnreadable(Exception exception);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<CleanupRecord>))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
