// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Localization;

/// <summary>
/// Keeps the active UI language in sync with <see cref="GeneralSettings.Language"/>: initializes localization from
/// settings at startup, then hot-switches whenever the user picks another language in the Settings panel.
/// </summary>
public sealed partial class LanguageSettingsSynchronizer : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;
    private readonly ILogger<LanguageSettingsSynchronizer> _logger;
    private bool _started;

    public LanguageSettingsSynchronizer(ISettingsService settings, ILocalizationService localization, ILogger<LanguageSettingsSynchronizer> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _localization = localization;
        _logger = logger;
    }

    /// <summary>Requires <see cref="ISettingsService.LoadAsync"/> to have completed.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
            return;
        _started = true;

        await _localization.InitializeAsync(_settings.Current.General.Language, cancellationToken).ConfigureAwait(false);
        _settings.SettingsChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (!e.Changed(SettingsSection.General) ||
            string.Equals(e.Previous.General.Language, e.Current.General.Language, StringComparison.OrdinalIgnoreCase))
            return;

        _ = ApplyAsync(e.Current.General.Language);
    }

    private async Task ApplyAsync(string? cultureName)
    {
        try
        {
            if (cultureName is null)
                await _localization.InitializeAsync(null).ConfigureAwait(false);
            else
                await _localization.SetLanguageAsync(cultureName).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
        {
            LogSwitchFailed(cultureName ?? "(system)", ex);
        }
    }

    public void Dispose() => _settings.SettingsChanged -= OnSettingsChanged;

    [LoggerMessage(Level = LogLevel.Error, Message = "Switching UI language to {Culture} failed.")]
    private partial void LogSwitchFailed(string culture, Exception exception);
}
