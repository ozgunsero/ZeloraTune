// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Keeps the OS "launch at sign-in" registration in sync with <see cref="GeneralSettings.LaunchAtStartup"/> and
/// <see cref="GeneralSettings.StartMinimizedToTray"/>. Reconciles once at startup so a moved executable is re-registered.
/// </summary>
public sealed partial class AutoLaunchCoordinator : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IPlatformAutoLaunch _autoLaunch;
    private readonly IPlatformInstallation _installation;
    private readonly ILogger<AutoLaunchCoordinator> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AutoLaunchCoordinator(ISettingsService settings, IPlatformAutoLaunch autoLaunch, IPlatformInstallation installation, ILogger<AutoLaunchCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(autoLaunch);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _autoLaunch = autoLaunch;
        _installation = installation;
        _logger = logger;
    }

    public void Start()
    {
        _settings.SettingsChanged += OnSettingsChanged;
        _ = ApplyAsync(_settings.Current.General, reconcile: true);
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        var before = e.Previous.General;
        var after = e.Current.General;
        if (before.LaunchAtStartup != after.LaunchAtStartup ||
            (after.LaunchAtStartup && before.StartMinimizedToTray != after.StartMinimizedToTray))
        {
            _ = ApplyAsync(after, reconcile: false);
        }
    }

    private async Task ApplyAsync(GeneralSettings general, bool reconcile)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Always start hidden from sign-in unless the user explicitly wants the window.
            var arguments = general.StartMinimizedToTray ? Program.MinimizedArgument : string.Empty;
            if (reconcile && !general.LaunchAtStartup && !await _autoLaunch.IsEnabledAsync().ConfigureAwait(false))
                return;
            if (general.LaunchAtStartup && !_installation.IsExecutableProtected)
            {
                // The logon task starts the app elevated without a prompt: installed copies only.
                LogUnprotectedExecutable(executable);
                return;
            }

            await _autoLaunch.SetEnabledAsync(general.LaunchAtStartup, executable, arguments).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogAutoLaunchFailed(general.LaunchAtStartup, ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _settings.SettingsChanged -= OnSettingsChanged;
        _gate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not registering launch at sign-in: {Path} can be modified without admin rights.")]
    private partial void LogUnprotectedExecutable(string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Updating launch-at-sign-in (enabled={Enabled}) failed.")]
    private partial void LogAutoLaunchFailed(bool enabled, Exception exception);
}
