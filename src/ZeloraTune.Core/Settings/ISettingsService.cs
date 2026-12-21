// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Settings;

public sealed class SettingsChangedEventArgs(AppSettings previous, AppSettings current, IReadOnlySet<SettingsSection> changedSections) : EventArgs
{
    public AppSettings Previous { get; } = previous;

    public AppSettings Current { get; } = current;

    public IReadOnlySet<SettingsSection> ChangedSections { get; } = changedSections;

    public bool Changed(SettingsSection section) => ChangedSections.Contains(section);
}

/// <summary>
/// Durable, thread-safe JSON configuration store. Writes are atomic (temp file + replace with backup), corrupted
/// files are quarantined and recovered from the backup, and every successful change raises
/// <see cref="SettingsChanged"/> with the set of sections that actually differ.
/// </summary>
public interface ISettingsService
{
    /// <summary>Current immutable snapshot. Never mutate it; use <see cref="UpdateAsync"/>.</summary>
    AppSettings Current { get; }

    string FilePath { get; }

    /// <summary>Loads (or creates) the settings file. Must be called once at startup before <see cref="Current"/> is used.</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies <paramref name="mutate"/> to a private copy, normalizes/validates it, persists it, then publishes it.
    /// Concurrent calls are serialized. Returns the published snapshot.
    /// </summary>
    Task<AppSettings> UpdateAsync(Action<AppSettings> mutate, CancellationToken cancellationToken = default);

    /// <summary>Restores defaults for one section, or for everything when <paramref name="section"/> is <c>null</c>.</summary>
    Task<AppSettings> ResetAsync(SettingsSection? section = null, CancellationToken cancellationToken = default);

    Task ExportAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>Imports a previously exported file (validated and normalized) and makes it current.</summary>
    Task<AppSettings> ImportAsync(string sourcePath, CancellationToken cancellationToken = default);

    event EventHandler<SettingsChangedEventArgs>? SettingsChanged;
}
