// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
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
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels;

public sealed partial class MainWindowViewModel : LocalizedViewModelBase
{
    private readonly ISettingsService _settings;
    private bool _isWindowVisible;

    public MainWindowViewModel(
        ILocalizationService localization,
        ISettingsService settings,
        IServiceProvider services)
        : base(localization)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(services);

        _settings = settings;
        Restart = services.GetRequiredService<RestartBannerViewModel>();

        // Pages are created on first visit (keeps startup fast) and cached by their nav item.
        PrimaryItems =
        [
            new NavItemViewModel("Dashboard", IconData.Dashboard, localization, () =>
            {
                var dashboard = services.GetRequiredService<DashboardViewModel>();
                dashboard.NavigateRequested = (key, action) => Navigate(key, action);
                return dashboard;
            }),
            Page<StorageViewModel>("Storage", IconData.Storage),
            .. HasDiskDoctor(services) ? [Page<DiskDoctorViewModel>("DiskDoctor", IconData.DiskDoctor)] : Array.Empty<NavItemViewModel>(),
            Page<JunkViewModel>("Junk", IconData.Junk),
            .. HasRegistry(services) ? [Page<RegistryCleanerViewModel>("Registry", IconData.Registry)] : Array.Empty<NavItemViewModel>(),
            Page<DuplicatesViewModel>("Duplicates", IconData.Duplicates),
            Page<SmartCleanupViewModel>("Smart", IconData.Smart),
            Page<PerformanceViewModel>("Performance", IconData.Performance),
            .. HasDebloat(services) ? [Page<DebloatViewModel>("Debloat", IconData.Debloater)] : Array.Empty<NavItemViewModel>(),
            Page<UninstallerViewModel>("Uninstaller", IconData.Uninstaller),
            .. HasServices(services) ? [Page<ServicesViewModel>("Services", IconData.Services)] : Array.Empty<NavItemViewModel>(),
            Page<SafetyViewModel>("Safety", IconData.Safety),
        ];
        FooterItems =
        [
            Page<SettingsViewModel>("Settings", IconData.Settings),
            Page<AboutViewModel>("About", IconData.Info),
        ];

        ApplyGeneral(settings.Current.General);
        _settings.SettingsChanged += OnSettingsChanged;
        SelectedItem = PrimaryItems[0];

        NavItemViewModel Page<T>(string key, string icon)
            where T : ViewModelBase =>
            new(key, icon, localization, () => services.GetRequiredService<T>());
    }

    /// <summary>The Registry page exists only where the platform has a registry (Windows).</summary>
    private static bool HasRegistry(IServiceProvider services) =>
        services.GetService<IPlatformRegistryCleaner>() is not { Categories.Count: 0 };

    /// <summary>Disk Doctor exists only where the platform implements it (Windows).</summary>
    private static bool HasDiskDoctor(IServiceProvider services) =>
        services.GetService<IDiskDoctorService>() is { IsSupported: true };

    /// <summary>The debloat page exists only where the platform implements it (Windows).</summary>
    private static bool HasDebloat(IServiceProvider services) =>
        services.GetService<IDebloatService>() is { IsSupported: true };

    /// <summary>The services page exists only where the platform has Windows services.</summary>
    private static bool HasServices(IServiceProvider services) =>
        services.GetService<IPlatformServiceManager>() is { IsSupported: true };

    /// <summary>The "restart needed" banner shown above every page.</summary>
    public RestartBannerViewModel Restart { get; }

    public IReadOnlyList<NavItemViewModel> PrimaryItems { get; }

    public IReadOnlyList<NavItemViewModel> FooterItems { get; }

    public Geometry MenuIcon { get; } = StreamGeometry.Parse(IconData.Menu);

    [ObservableProperty]
    public partial NavItemViewModel? SelectedItem { get; set; }

    /// <summary>Mirror of <see cref="SelectedItem"/> for the footer list, so exactly one entry is highlighted.</summary>
    [ObservableProperty]
    public partial NavItemViewModel? SelectedFooterItem { get; set; }

    [ObservableProperty]
    public partial ViewModelBase? CurrentPage { get; set; }

    [ObservableProperty]
    public partial bool IsPaneExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool GlassEnabled { get; set; }

    /// <summary>The app's own see-through window background (independent of Windows' transparency effects).</summary>
    [ObservableProperty]
    public partial bool TransparencyEnabled { get; set; }

    /// <summary>Window background opacity in percent while <see cref="TransparencyEnabled"/> (100 = opaque).</summary>
    [ObservableProperty]
    public partial int WindowOpacity { get; set; } = 80;

    [ObservableProperty]
    public partial bool AnimationsEnabled { get; set; }

    public string Title => T("App.Title");

    public FlowDirection FlowDirection => Localization.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    [RelayCommand]
    private void TogglePane() => IsPaneExpanded = !IsPaneExpanded;

    /// <param name="key">Nav item key.</param>
    /// <param name="action">Optional action for the page (e.g. "scan"), delivered via <see cref="INavigationTarget"/>.</param>
    public void Navigate(string key, string? action = null)
    {
        var target = PrimaryItems.Concat(FooterItems).FirstOrDefault(i => i.Key == key);
        if (target is null)
            return;

        if (FooterItems.Contains(target))
            SelectedFooterItem = target;
        else
            SelectedItem = target;

        if (action is not null && target.Page is INavigationTarget page)
            page.OnNavigatedWithAction(action);
    }

    /// <summary>Called by the window when it is shown/hidden (tray) so background pages can pause.</summary>
    public void SetWindowVisible(bool visible)
    {
        _isWindowVisible = visible;
        if (CurrentPage is IActivatable page)
        {
            if (visible)
                page.Activate();
            else
                page.Deactivate();
        }
    }

    partial void OnSelectedItemChanged(NavItemViewModel? value)
    {
        if (value is null)
            return;
        SelectedFooterItem = null;
        CurrentPage = value.Page;
    }

    partial void OnSelectedFooterItemChanged(NavItemViewModel? value)
    {
        if (value is null)
            return;
        SelectedItem = null;
        CurrentPage = value.Page;
    }

    partial void OnCurrentPageChanged(ViewModelBase? oldValue, ViewModelBase? newValue)
    {
        (oldValue as IActivatable)?.Deactivate();
        if (_isWindowVisible)
            (newValue as IActivatable)?.Activate();
    }

    protected override void OnLanguageChanged()
    {
        foreach (var item in PrimaryItems.Concat(FooterItems))
            item.Refresh();
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(FlowDirection));
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Changed(SettingsSection.General))
            ApplyGeneral(e.Current.General);
    }

    private void ApplyGeneral(GeneralSettings general)
    {
        GlassEnabled = general.EnableGlassEffects;
        TransparencyEnabled = general.EnableWindowTransparency;
        WindowOpacity = general.WindowOpacityPercent;
        AnimationsEnabled = general.EnableAnimations;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _settings.SettingsChanged -= OnSettingsChanged;
        base.Dispose(disposing);
    }
}
