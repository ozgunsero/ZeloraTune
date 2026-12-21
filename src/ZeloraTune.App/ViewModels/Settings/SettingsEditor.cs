// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Settings;
using ZeloraTune.Core.Threading;

namespace ZeloraTune.App.ViewModels.Settings;

/// <summary>
/// Auto-save for the Settings panel. Edits are queued and flushed as one atomic <see cref="ISettingsService.UpdateAsync"/>
/// after a short quiet period, so dragging a slider or typing a number doesn't rewrite the file on every keystroke.
/// </summary>
public sealed partial class SettingsEditor : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(400);

    private readonly ISettingsService _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<SettingsEditor> _logger;
    private readonly Lock _gate = new();
    private readonly List<Action<AppSettings>> _pending = [];
    private readonly HashSet<SettingsSection> _pendingSections = [];
    private readonly Timer _timer;

    public SettingsEditor(ISettingsService settings, IUiDispatcher dispatcher, ILogger<SettingsEditor> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _dispatcher = dispatcher;
        _logger = logger;
        _timer = new Timer(_ => _ = FlushAsync());
    }

    /// <summary>Raised on the UI thread after a flush; <c>true</c> = saved, <c>false</c> = failed.</summary>
    public event EventHandler<bool>? Saved;

    public ISettingsService Settings => _settings;

    public void Enqueue(SettingsSection section, Action<AppSettings> mutation)
    {
        lock (_gate)
        {
            _pending.Add(mutation);
            _pendingSections.Add(section);
        }

        _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    public bool HasPending(SettingsSection section)
    {
        lock (_gate)
            return _pendingSections.Contains(section);
    }

    public async Task FlushAsync()
    {
        Action<AppSettings>[] batch;
        lock (_gate)
        {
            if (_pending.Count == 0)
                return;
            batch = [.. _pending];
            _pending.Clear();
            _pendingSections.Clear();
        }

        var ok = true;
        try
        {
            await _settings.UpdateAsync(s =>
            {
                foreach (var mutation in batch)
                    mutation(s);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ok = false;
            LogSaveFailed(ex);
        }

        await _dispatcher.InvokeAsync(() => Saved?.Invoke(this, ok)).ConfigureAwait(false);
    }

    public async Task ResetAsync(SettingsSection? section)
    {
        await FlushAsync().ConfigureAwait(false);
        await _settings.ResetAsync(section).ConfigureAwait(false);
    }

    /// <summary>
    /// Last-chance flush. The app already flushes on shutdown; this bounded wait covers abnormal exits without
    /// risking a hang if the UI dispatcher is already gone.
    /// </summary>
    public void Dispose()
    {
        _timer.Dispose();
        _ = FlushAsync().Wait(TimeSpan.FromSeconds(3));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Saving settings failed.")]
    private partial void LogSaveFailed(Exception exception);
}
