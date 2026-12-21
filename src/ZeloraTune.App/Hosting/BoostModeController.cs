// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Owns the one active Game/Work mode session for the whole app, so the Settings switch (game mode) and the
/// Speed &amp; startup page (work mode) never run two sessions at once. Disposing restores everything.
/// </summary>
public sealed partial class BoostModeController(IPlatformPerformanceBooster booster, ISettingsService settings) : ObservableObject, IAsyncDisposable
{
    private IBoostSession? _session;

    [ObservableProperty]
    public partial BoostProfile? ActiveMode { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>Result of the active (or last) session.</summary>
    [ObservableProperty]
    public partial BoostResult? LastResult { get; private set; }

    public async Task StartAsync(BoostProfile profile)
    {
        if (IsBusy || profile == BoostProfile.Quick)
            return;
        IsBusy = true;
        try
        {
            if (_session is not null)
                await StopCoreAsync();
            _session = await booster.BoostAsync(Options(profile));
            LastResult = _session.Result;
            ActiveMode = profile;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task StopAsync()
    {
        if (IsBusy || _session is null)
            return;
        IsBusy = true;
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Options for a profile from the current settings (user lists or platform defaults, minus exclusions).</summary>
    public BoostOptions Options(BoostProfile profile)
    {
        var current = settings.Current;
        var services = profile switch
        {
            BoostProfile.Game => current.Booster.GameModeServices ?? booster.GetDefaultSuspendableServices(profile),
            BoostProfile.Work => current.Booster.WorkModeServices ?? booster.GetDefaultSuspendableServices(profile),
            _ => [],
        };
        var apps = profile == BoostProfile.Game ? current.Booster.GameModeApps ?? booster.GetDefaultClosableApps() : [];
        var excluded = current.Exclusions.Processes
            .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new BoostOptions(profile, current.Booster.MinimumWorkingSetBytes, excluded, services.ToArray(), apps.ToArray());
    }

    private async Task StopCoreAsync()
    {
        var session = _session!;
        _session = null;
        await session.DisposeAsync();
        ActiveMode = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
            await StopCoreAsync();
    }
}
