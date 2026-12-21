// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Booster;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Files;
using ZeloraTune.Platform.Linux.Junk;
using ZeloraTune.Platform.Linux.Monitoring;
using ZeloraTune.Platform.Linux.RegistryCare;
using ZeloraTune.Platform.Linux.Safety;
using ZeloraTune.Platform.Linux.Setup;
using ZeloraTune.Platform.Linux.Startup;
using ZeloraTune.Platform.Linux.Storage;
using ZeloraTune.Platform.Linux.Uninstall;

namespace ZeloraTune.Platform.Linux.DependencyInjection;

public static class LinuxPlatformServiceCollectionExtensions
{
    /// <summary>Registers the Linux implementations of the platform contracts.</summary>
    public static IServiceCollection AddLinuxPlatform(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PrivilegedHelper>();
        services.TryAddSingleton<LinuxPlatformInfo>();
        services.TryAddSingleton<IPlatformInfo>(sp => sp.GetRequiredService<LinuxPlatformInfo>());
        services.TryAddSingleton<IPlatformSystemMonitor, LinuxSystemMonitor>();
        services.TryAddSingleton<IPlatformHealthProbe, LinuxHealthProbe>();
        services.TryAddSingleton<IPlatformAutoLaunch, LinuxAutoLaunch>();
        services.TryAddSingleton<IPlatformTaskScheduler, SystemdTimerScheduler>();
        services.TryAddSingleton<IPlatformInstallation, LinuxInstallation>();
        services.TryAddSingleton<IPlatformUpdateHost, LinuxUpdateHost>();

        // Safety foundation
        services.TryAddSingleton<IPlatformProtectionPolicy, LinuxProtectionPolicy>();
        services.TryAddSingleton<LinuxSnapshotService>();
        services.TryAddSingleton<IPlatformRestorePointService>(sp => sp.GetRequiredService<LinuxSnapshotService>());
        services.TryAddSingleton<IPlatformFileOperations, LinuxFileOperations>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlatformArtifactHandler, SystemdUnitArtifactHandler>());

        // Modules
        services.TryAddSingleton<IPlatformDiskService, LinuxDiskService>();
        services.TryAddSingleton(_ => LinuxJunkLocations.FromEnvironment());
        services.TryAddSingleton<IPlatformJunkScanner, LinuxJunkScanner>();
        services.TryAddSingleton<IPlatformStartupManager, LinuxStartupManager>();
        services.TryAddSingleton<IPlatformPerformanceBooster, LinuxPerformanceBooster>();
        services.TryAddSingleton<IPlatformUninstaller, LinuxUninstaller>();
        services.TryAddSingleton<IPlatformLeftoverScanner, LinuxLeftoverScanner>();
        services.TryAddSingleton<IPlatformForceUninstaller, LinuxForceUninstaller>();
        services.TryAddSingleton<IPlatformRegistryCleaner, NoRegistryCleaner>();
        services.TryAddSingleton<IPlatformRegistryBrowser, NoRegistryBrowser>();
        return services;
    }
}
