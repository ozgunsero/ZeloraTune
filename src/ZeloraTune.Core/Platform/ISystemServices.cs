// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Aggregate facade over every OS-bound service. Each platform assembly
/// (<c>ZeloraTune.Platform.Windows</c>, later <c>.Linux</c>/<c>.MacOS</c>) provides one implementation and
/// registers it with DI; feature view models depend on the individual interfaces, while composition code,
/// diagnostics and the scheduler entry point can use this facade.
/// </summary>
public interface ISystemServices
{
    IPlatformInfo Info { get; }

    IPlatformProtectionPolicy Protection { get; }

    IPlatformDiskService Disks { get; }

    IPlatformJunkScanner JunkScanner { get; }

    IPlatformFileOperations Files { get; }

    IPlatformStartupManager Startup { get; }

    IPlatformPerformanceBooster Booster { get; }

    IPlatformUninstaller Uninstaller { get; }

    IPlatformLeftoverScanner LeftoverScanner { get; }

    IPlatformRestorePointService RestorePoints { get; }

    IReadOnlyList<IPlatformArtifactHandler> ArtifactHandlers { get; }

    IPlatformTaskScheduler TaskScheduler { get; }

    IPlatformAutoLaunch AutoLaunch { get; }

    IPlatformSystemMonitor Monitor { get; }
}
