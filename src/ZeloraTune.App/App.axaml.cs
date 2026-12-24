// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Localization;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.App.ViewModels.Setup;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App;

public partial class App : Application
{
    private static IServiceProvider? s_services;
    private static SingleInstanceGuard? s_instance;
    private static bool s_startHidden;
    private static bool s_setupMode;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _window;
    private MainWindowViewModel? _shell;
    private bool _exiting;

    /// <summary>Called by <c>Program.Main</c> before Avalonia starts.</summary>
    internal static void Configure(IServiceProvider services, SingleInstanceGuard? instance, bool startHidden)
    {
        s_services = services;
        s_instance = instance;
        s_startHidden = startHidden;
        // Must be set before any XAML using {l:Loc} is loaded.
        Loc.Service = services.GetRequiredService<ILocalizationService>();
    }

    /// <summary>First run of a downloaded copy: only the setup window is shown.</summary>
    internal static void ConfigureSetup(IServiceProvider services)
    {
        s_services = services;
        s_setupMode = true;
        Loc.Service = services.GetRequiredService<ILocalizationService>();
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && s_services is { } services)
        {
            _desktop = desktop;
            services.GetRequiredService<ThemeController>().Start();
            if (s_setupMode)
            {
                var setup = services.GetRequiredService<SetupViewModel>();
                var setupWindow = new SetupWindow { DataContext = setup };
                setup.Completed += (_, _) => desktop.Shutdown();
                setupWindow.Closed += (_, _) => desktop.Shutdown();
                desktop.MainWindow = setupWindow;
                setupWindow.Show();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            services.GetRequiredService<AutoLaunchCoordinator>().Start();
            services.GetRequiredService<AutomationCoordinator>().Start();
            services.GetRequiredService<RemoteControlServer>().Start();
            var maintenance = services.GetRequiredService<StartupMaintenance>();
            _ = Task.Run(() => maintenance.RunAsync());

            var settings = services.GetRequiredService<ISettingsService>();
            _shell = services.GetRequiredService<MainWindowViewModel>();
            _window = new MainWindow { DataContext = _shell };
            _window.Closing += (_, e) =>
            {
                // Only intercept the user's close; never block OS shutdown/sign-out.
                // Without a tray (vanilla GNOME on Linux) a hidden window could never be brought back.
                if (!_exiting && e.CloseReason == WindowCloseReason.WindowClosing && settings.Current.General.MinimizeToTrayOnClose
                    && services.GetRequiredService<TrayController>().CanHide)
                {
                    e.Cancel = true;
                    HideWindow();
                }
            };
            _window.Closed += (_, _) => Exit();

            services.GetRequiredService<TrayController>().Start(this, ShowPage, Exit);
            // A portable copy that installed itself hands over to the installed copy.
            services.GetRequiredService<SettingsViewModel>().InstallCompleted += (_, _) => Exit();
            // A quiet look for a newer GitHub release shortly after start (asks before installing anything).
            _ = services.GetRequiredService<SettingsViewModel>().CheckForUpdatesInBackgroundAsync(TimeSpan.FromSeconds(20));
            if (s_instance is not null)
            {
                s_instance.ActivationRequested += (_, _) => Dispatcher.UIThread.Post(() => ShowPage(null));
#if !ZELORA_LINUX
                // An installer is updating this copy: exit cleanly (services restored, settings saved).
                s_instance.ExitRequested += (_, _) => Dispatcher.UIThread.Post(Exit);
#endif
            }

            if (!s_startHidden || !services.GetRequiredService<TrayController>().CanHide)
                ShowPage(null);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Shows the window. Coming back from the tray (or a second launch) always starts on the dashboard; a tray menu
    /// entry opens its page directly.
    /// </summary>
    private void ShowPage(string? page)
    {
        if (_window is null || _desktop is null || _exiting)
            return;

        if (page is not null)
            _shell?.Navigate(page);
        else if (!_window.IsVisible)
            _shell?.Navigate("Dashboard");

        _desktop.MainWindow ??= _window;
        _window.LeaveFullScreen();
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        _shell?.SetWindowVisible(true);
    }

    private void HideWindow()
    {
        // Coming back from the tray must not land in full screen.
        _window?.LeaveFullScreen();
        _window?.Hide();
        _shell?.SetWindowVisible(false);
    }

    private async void Exit()
    {
        if (_exiting || _desktop is null)
            return;
        _exiting = true;
        _shell?.SetWindowVisible(false);

        if (s_services is { } services)
        {
            // Restore everything game/work mode stopped, then persist edits still inside the auto-save window.
            await services.GetRequiredService<RemoteControlServer>().DisposeAsync();
            await services.GetRequiredService<BoostModeController>().DisposeAsync();
            await services.GetRequiredService<SettingsEditor>().FlushAsync();
            services.GetRequiredService<TrayController>().Dispose();
        }

        _desktop.Shutdown();
    }
}
