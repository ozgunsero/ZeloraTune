// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;
using ZeloraTune.Core.Threading;
using ZeloraTune.Core.Platform;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.Duplicates;
using ZeloraTune.Infrastructure.History;
using ZeloraTune.Infrastructure.Junk;
using ZeloraTune.Infrastructure.Safety;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Infrastructure.Settings;
using ZeloraTune.Infrastructure.Storage;
using ZeloraTune.Infrastructure.Threading;

namespace ZeloraTune.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Registers the portable infrastructure (paths, settings, localization, exclusion policy).
    /// The host must also call <c>AddLogging()</c>. Hosts register their own <see cref="IUiDispatcher"/> and
    /// <see cref="IAppPaths"/> before this call to override the defaults.
    /// </summary>
    public static IServiceCollection AddZeloraTuneInfrastructure(this IServiceCollection services, Action<LocalizationOptions>? configureLocalization = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var localizationOptions = new LocalizationOptions();
        configureLocalization?.Invoke(localizationOptions);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAppPaths, DefaultAppPaths>();
        services.TryAddSingleton<IUiDispatcher>(ImmediateUiDispatcher.Instance);

        services.TryAddSingleton<ISettingsService, JsonSettingsService>();
        services.TryAddSingleton<IExclusionPolicy, SettingsExclusionPolicy>();

        services.TryAddSingleton(localizationOptions);
        services.TryAddSingleton<ILocaleSource>(sp =>
        {
            var paths = sp.GetRequiredService<IAppPaths>();
            return new JsonDirectoryLocaleSource(
                [paths.BundledLocalesDirectory, paths.UserLocalesDirectory],
                localizationOptions.WatchForChanges,
                sp.GetRequiredService<ILogger<JsonDirectoryLocaleSource>>());
        });
        services.TryAddSingleton<ILocalizationService, LocalizationService>();
        services.TryAddSingleton<LanguageSettingsSynchronizer>();

        // Safety foundation (portable parts; the platform adds registry/service/task handlers and restore points).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlatformArtifactHandler, FileArtifactHandler>());
        services.TryAddSingleton<IQuarantineVault, QuarantineVault>();
        services.TryAddSingleton<ISafetyEngine, SafetyEngine>();
        services.TryAddSingleton<ICleanupHistory, JsonCleanupHistory>();
        services.TryAddSingleton<IUpdateService, Updates.GitHubUpdateService>();

        // Portable module engines
        services.TryAddSingleton<IStorageAnalyzer, StorageAnalyzer>();
        services.TryAddSingleton<IJunkCleanerService, JunkCleanerService>();
        services.TryAddSingleton<ScheduledCleanupRunner>();
        services.TryAddSingleton<ISystemHealthService, Health.SystemHealthService>();
        services.TryAddSingleton<ISmartCleanupService, Smart.SmartCleanupService>();
        services.TryAddSingleton<IFileHasher, FileHasher>();
        services.TryAddSingleton<IDuplicateFinder, DuplicateFinder>();

        return services;
    }
}
