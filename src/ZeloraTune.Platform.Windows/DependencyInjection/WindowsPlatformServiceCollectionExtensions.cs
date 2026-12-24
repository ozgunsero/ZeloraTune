// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Debloat;
using ZeloraTune.Platform.Windows.DiskDoctor;
using ZeloraTune.Platform.Windows.Files;
using ZeloraTune.Platform.Windows.Junk;
using ZeloraTune.Platform.Windows.Monitoring;
using ZeloraTune.Platform.Windows.RegistryCare;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Setup;
using ZeloraTune.Platform.Windows.Startup;
using ZeloraTune.Platform.Windows.Storage;
using ZeloraTune.Platform.Windows.Uninstall;

namespace ZeloraTune.Platform.Windows.DependencyInjection;

public static class WindowsPlatformServiceCollectionExtensions
{
    /// <summary>Registers the Windows implementations of the platform contracts.</summary>
    public static IServiceCollection AddWindowsPlatform(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPlatformInfo, WindowsPlatformInfo>();
        services.TryAddSingleton<IPlatformSystemMonitor, WindowsSystemMonitor>();
        services.TryAddSingleton<IPlatformHealthProbe, WindowsHealthProbe>();
        services.TryAddSingleton<IPlatformAutoLaunch, WindowsAutoLaunch>();
        services.TryAddSingleton<IPlatformTaskScheduler, WindowsTaskScheduler>();
        services.TryAddSingleton<IPlatformInstallation, WindowsInstallation>();
        services.TryAddSingleton<IPlatformUpdateHost, WindowsUpdateHost>();

        // Safety foundation
        services.TryAddSingleton<IPlatformProtectionPolicy, WindowsProtectionPolicy>();
        services.TryAddSingleton<IPlatformRestorePointService, WindowsRestorePointService>();
        services.TryAddSingleton<IPlatformFileOperations, WindowsFileOperations>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlatformArtifactHandler, RegistryArtifactHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlatformArtifactHandler, ServiceArtifactHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlatformArtifactHandler, ScheduledTaskArtifactHandler>());

        // Modules
        services.TryAddSingleton<IPlatformDiskService, WindowsDiskService>();
        services.TryAddSingleton(_ => JunkLocations.FromEnvironment());
        services.TryAddSingleton<IPlatformJunkScanner, WindowsJunkScanner>();
        services.TryAddSingleton<IPlatformStartupManager, WindowsStartupManager>();
        services.TryAddSingleton<IPlatformPerformanceBooster, WindowsPerformanceBooster>();
        services.TryAddSingleton<IPlatformUninstaller, WindowsUninstaller>();
        services.TryAddSingleton(_ => LeftoverLocations.FromEnvironment());
        services.TryAddSingleton<IPlatformLeftoverScanner, WindowsLeftoverScanner>();
        services.TryAddSingleton(_ => ForceUninstallLocations.FromEnvironment());
        services.TryAddSingleton<IPlatformForceUninstaller, WindowsForceUninstaller>();
        services.TryAddSingleton(_ => RegistryCleanerLocations.FromEnvironment());
        services.TryAddSingleton<IPlatformRegistryCleaner, WindowsRegistryCleaner>();
        services.TryAddSingleton<IPlatformRegistryBrowser, WindowsRegistryBrowser>();
        services.TryAddSingleton<IDebloatService, WindowsDebloatService>();
        services.TryAddSingleton<IPlatformServiceManager, Services.WindowsServiceManager>();
        services.TryAddSingleton<IPlatformRestart, WindowsRestart>();
        services.TryAddSingleton<IDiskDoctorService, WindowsDiskDoctorService>();
        return services;
    }
}
