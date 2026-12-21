// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Keeps the OS scheduler tasks (scheduled cleanup, low-disk check) in sync with <see cref="AutomationSettings"/>.
/// Re-registers once at startup so a moved executable or edited settings file is picked up.
/// </summary>
public sealed partial class AutomationCoordinator : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IPlatformTaskScheduler _scheduler;
    private readonly IPlatformInstallation _installation;
    private readonly ILogger<AutomationCoordinator> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AutomationCoordinator(ISettingsService settings, IPlatformTaskScheduler scheduler, IPlatformInstallation installation, ILogger<AutomationCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _scheduler = scheduler;
        _installation = installation;
        _logger = logger;
    }

    public void Start()
    {
        _settings.SettingsChanged += OnSettingsChanged;
        _ = ApplyAsync(_settings.Current.Automation, reconcile: true);
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Changed(SettingsSection.Automation))
            _ = ApplyAsync(e.Current.Automation, reconcile: false);
    }

    private async Task ApplyAsync(AutomationSettings automation, bool reconcile)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var wanted = automation.ScheduledCleanupEnabled || automation.LowDiskSpaceTriggerEnabled;
            if (wanted && !_installation.IsExecutableProtected)
            {
                // The task would start this file with admin rights and no prompt; anyone able to replace it
                // (a portable copy in Downloads, a build folder) would get those rights. Installed copies only.
                LogUnprotectedExecutable(_installation.ExecutablePath);
                return;
            }

            if (wanted)
                await _scheduler.RegisterAsync(automation, executable, string.Empty).ConfigureAwait(false);
            else if (!reconcile || await _scheduler.IsRegisteredAsync().ConfigureAwait(false))
                await _scheduler.UnregisterAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogSchedulingFailed(ex);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not registering scheduled cleanup: {Path} can be modified without admin rights.")]
    private partial void LogUnprotectedExecutable(string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Updating the scheduled cleanup tasks failed.")]
    private partial void LogSchedulingFailed(Exception exception);
}
