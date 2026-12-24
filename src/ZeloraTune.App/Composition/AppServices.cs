// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Debloat;
using ZeloraTune.App.ViewModels.DiskDoctor;
using ZeloraTune.App.ViewModels.Duplicates;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.App.ViewModels.Setup;
using ZeloraTune.App.ViewModels.Smart;
using ZeloraTune.App.ViewModels.Storage;
using ZeloraTune.App.ViewModels.SystemServices;
using ZeloraTune.App.ViewModels.Uninstaller;
using ZeloraTune.Core.Threading;
using ZeloraTune.Infrastructure.DependencyInjection;
using ZeloraTune.Platform.Windows.DependencyInjection;

namespace ZeloraTune.App.Composition;

/// <summary>The single composition root of the application.</summary>
internal static class AppServices
{
    /// <param name="overrides">Registrations applied first, so they win over the TryAdd defaults (tests, portable mode).</param>
    public static ServiceProvider Build(Action<IServiceCollection>? overrides = null)
    {
        var services = new ServiceCollection();
        overrides?.Invoke(services);

        services.AddLogging(logging =>
        {
#if DEBUG
            logging.SetMinimumLevel(LogLevel.Debug);
#else
            logging.SetMinimumLevel(LogLevel.Information);
#endif
            logging.AddDebug();
        });

        // Host-specific overrides must be registered before the infrastructure defaults (TryAdd).
        services.TryAddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddZeloraTuneInfrastructure(options =>
        {
#if DEBUG
            // Translators/developers see edits to Locales/*.json instantly.
            options.WatchForChanges = true;
#endif
        });

        if (OperatingSystem.IsWindows())
            services.AddWindowsPlatform();
        else
            throw new PlatformNotSupportedException("This build of Zelora Tune supports Windows only.");

        services.TryAddSingleton<IDialogService, DialogService>();
        services.TryAddSingleton<IShellService, ShellService>();
        services.TryAddSingleton<ThemeController>();
        services.TryAddSingleton<AutoLaunchCoordinator>();
        services.TryAddSingleton<AutomationCoordinator>();
        services.TryAddSingleton<StartupMaintenance>();
        services.TryAddSingleton<BoostModeController>();
        services.TryAddSingleton<RemoteControlServer>();
        services.TryAddSingleton<TrayController>();

        services.TryAddSingleton<SettingsEditor>();
        services.TryAddSingleton<SettingsViewModel>();
        services.TryAddSingleton<AboutViewModel>();
        services.TryAddSingleton<DashboardViewModel>();
        services.TryAddSingleton<StorageViewModel>();
        services.TryAddSingleton<JunkViewModel>();
        services.TryAddSingleton<RegistryCleanerViewModel>();
        services.TryAddSingleton<DuplicatesViewModel>();
        services.TryAddSingleton<SmartCleanupViewModel>();
        services.TryAddSingleton<PerformanceViewModel>();
        services.TryAddSingleton<DebloatViewModel>();
        services.TryAddSingleton<DiskDoctorViewModel>();
        services.TryAddSingleton<UninstallerViewModel>();
        services.TryAddSingleton<ServicesViewModel>();
        services.TryAddSingleton<SafetyViewModel>();
        services.TryAddSingleton<RestartBannerViewModel>();
        services.TryAddSingleton<MainWindowViewModel>();
        services.TryAddTransient<SetupViewModel>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
