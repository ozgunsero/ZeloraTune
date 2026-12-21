// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Duplicates;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.App.ViewModels.Setup;
using ZeloraTune.App.ViewModels.Smart;
using ZeloraTune.App.ViewModels.Storage;
using ZeloraTune.App.ViewModels.Uninstaller;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Threading;
using ZeloraTune.Infrastructure.DependencyInjection;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Platform.Linux.DependencyInjection;

namespace ZeloraTune.App.Composition;

/// <summary>The single composition root of the Linux application.</summary>
internal static class AppServices
{
    /// <param name="overrides">Registrations applied first, so they win over the TryAdd defaults.</param>
    /// <param name="console">Also log to the terminal (headless roles).</param>
    public static ServiceProvider Build(Action<IServiceCollection>? overrides = null, bool console = false)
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
            if (console)
                logging.AddSimpleConsole(o => o.SingleLine = true);
        });

        services.TryAddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();

        // Bundled translations, then the Linux wording overlay, then the user's own overrides.
        services.TryAddSingleton<ILocaleSource>(sp =>
        {
            var paths = sp.GetRequiredService<IAppPaths>();
            return new JsonDirectoryLocaleSource(
                [paths.BundledLocalesDirectory, AppContent.LinuxLocalesDirectory, paths.UserLocalesDirectory],
#if DEBUG
                true,
#else
                false,
#endif
                sp.GetRequiredService<ILogger<JsonDirectoryLocaleSource>>());
        });
        services.AddZeloraTuneInfrastructure(options =>
        {
#if DEBUG
            options.WatchForChanges = true;
#endif
        });

        if (OperatingSystem.IsLinux())
            services.AddLinuxPlatform();
        else
            throw new PlatformNotSupportedException("This build of Zelora Tune with AI is for Linux.");

        services.TryAddSingleton<IDialogService, DialogService>();
        services.TryAddSingleton<IShellService, ShellService>();
        services.TryAddSingleton<ThemeController>();
        services.TryAddSingleton<AutoLaunchCoordinator>();
        services.TryAddSingleton<AutomationCoordinator>();
        services.TryAddSingleton<StartupMaintenance>();
        services.TryAddSingleton<BoostModeController>();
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
        services.TryAddSingleton<UninstallerViewModel>();
        services.TryAddSingleton<SafetyViewModel>();
        services.TryAddSingleton<MainWindowViewModel>();
        services.TryAddTransient<SetupViewModel>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
