// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.App.Hosting;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;

namespace ZeloraTune.App.ViewModels.Settings;

/// <summary>
/// The one-click game mode switch at the top of Settings. On: background apps are closed and non-essential services
/// stopped (both journaled, so even a crash cannot leave them off). Off: everything is started again.
/// </summary>
public sealed partial class GameModeViewModel : ObservableObject, IDisposable
{
    private readonly BoostModeController _modes;
    private readonly ILocalizationService _localization;
    private string? _error;

    /// <summary>Where the switch is heading while the change runs (it takes seconds), so it does not jump back.</summary>
    private bool? _pending;

    public GameModeViewModel(BoostModeController modes, ILocalizationService localization)
    {
        _modes = modes;
        _localization = localization;
        _modes.PropertyChanged += OnModesChanged;
    }

    /// <summary>Two-way bound to the switch; flipping it starts or stops game mode.</summary>
    public bool IsOn
    {
        get => _pending ?? _modes.ActiveMode == BoostProfile.Game;
        set
        {
            if (value == IsOn)
                return;
            if (!CanToggle)
            {
                // Refused (busy, or work mode runs): put the switch back where the state is.
                OnPropertyChanged();
                return;
            }

            _pending = value;
            _ = RunAsync(value ? () => _modes.StartAsync(BoostProfile.Game) : _modes.StopAsync);
        }
    }

    public bool IsBusy => _pending is not null || _modes.IsBusy;

    /// <summary>Work mode (Speed &amp; startup page) must be stopped first.</summary>
    public bool CanToggle => !IsBusy && _modes.ActiveMode is null or BoostProfile.Game;

    public string StatusText
    {
        get
        {
            if (_error is not null)
                return _error;
            if (IsBusy)
                return _localization[_pending == false ? "Settings.GameMode.Stopping" : "Settings.GameMode.Starting"];
            return _modes.ActiveMode switch
            {
                BoostProfile.Game when _modes.LastResult is { } r => _localization.Format(
                    "Settings.GameMode.Active", r.SuspendedServices.Count, r.ClosedApps.Count, _localization.FormatBytes(r.BytesReleased)),
                BoostProfile.Work => _localization["Settings.GameMode.WorkModeActive"],
                _ => _localization["Settings.GameMode.Off"],
            };
        }
    }

    /// <summary>Names of the apps closed by the active session (they are reopened when game mode ends).</summary>
    public string? ClosedAppsText => IsOn && _modes.LastResult is { ClosedApps.Count: > 0 } r
        ? _localization.Format("Settings.GameMode.ClosedApps", string.Join(", ", r.ClosedApps.Distinct(StringComparer.OrdinalIgnoreCase)))
        : null;

    private async Task RunAsync(Func<Task> operation)
    {
        _error = null;
        Refresh();
        try
        {
            await operation();
        }
#pragma warning disable CA1031 // The switch must never be left half-way: any failure is shown on the card.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _error = _localization.Format("Settings.GameMode.FailedDetail", ex.Message);
        }
        finally
        {
            _pending = null;
        }

        Refresh();
    }

    private void OnModesChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    public void Refresh() => OnPropertyChanged(string.Empty);

    public void Dispose() => _modes.PropertyChanged -= OnModesChanged;
}
