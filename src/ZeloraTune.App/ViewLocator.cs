// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Controls.Templates;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.ViewModels.Debloat;
using ZeloraTune.App.ViewModels.DiskDoctor;
using ZeloraTune.App.ViewModels.Duplicates;
using ZeloraTune.App.ViewModels.Junk;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.App.ViewModels.Safety;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.App.ViewModels.Smart;
using ZeloraTune.App.ViewModels.Storage;
using ZeloraTune.App.ViewModels.SystemServices;
using ZeloraTune.App.ViewModels.Uninstaller;
using ZeloraTune.App.Views;

namespace ZeloraTune.App;

/// <summary>Explicit view-model → view map (reflection-free, so it survives trimming/AOT).</summary>
public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        DashboardViewModel => new DashboardView(),
        SettingsViewModel => new SettingsView(),
        AboutViewModel => new AboutView(),
        StorageViewModel => new StorageView(),
        JunkViewModel => new JunkView(),
        RegistryCleanerViewModel => new RegistryCleanerView(),
        DuplicatesViewModel => new DuplicatesView(),
        SmartCleanupViewModel => new SmartCleanupView(),
        PerformanceViewModel => new PerformanceView(),
        DebloatViewModel => new DebloatView(),
        DiskDoctorViewModel => new DiskDoctorView(),
        UninstallerViewModel => new UninstallerView(),
        ServicesViewModel => new ServicesView(),
        SafetyViewModel => new SafetyView(),
        _ => new TextBlock { Text = param?.GetType().Name },
    };

    public bool Match(object? data) => data is ViewModelBase;
}
