// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Settings;

public sealed partial class GeneralSettingsViewModel : SettingsSectionViewModel
{
    public GeneralSettingsViewModel(SettingsEditor editor, ILocalizationService localization, bool tasksAvailable = true)
        : base(SettingsSection.General, editor, localization)
    {
        TasksAvailable = tasksAvailable;
        ThemeOptions = Themes.ThemeCatalog.All.Select(t => new ThemeOptionViewModel(t, localization)).ToArray();
        Languages = BuildLanguages();
    }

    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }

    /// <summary>Launch at sign-in starts the app elevated without a prompt: only for an installed (admin-protected) copy.</summary>
    public bool TasksAvailable { get; }

    [ObservableProperty]
    public partial IReadOnlyList<Choice> Languages { get; private set; }

    [ObservableProperty] public partial Choice? SelectedLanguage { get; set; }
    [ObservableProperty] public partial ThemeOptionViewModel? SelectedTheme { get; set; }
    [ObservableProperty] public partial bool GlassEffects { get; set; }
    [ObservableProperty] public partial bool Animations { get; set; }
    [ObservableProperty] public partial bool WindowTransparency { get; set; }
    [ObservableProperty] public partial double WindowOpacity { get; set; } = 80;
    [ObservableProperty] public partial bool StartMinimized { get; set; }
    [ObservableProperty] public partial bool MinimizeToTrayOnClose { get; set; }
    [ObservableProperty] public partial bool LaunchAtStartup { get; set; }
    [ObservableProperty] public partial bool HardwareAcceleration { get; set; }
    [ObservableProperty] public partial bool Notifications { get; set; }
    [ObservableProperty] public partial bool CheckForUpdates { get; set; }
    [ObservableProperty] public partial decimal? MonitorInterval { get; set; }

    /// <summary>Hardware acceleration is applied by the renderer at startup only.</summary>
    [ObservableProperty]
    public partial bool RestartRequired { get; private set; }

    private bool _startupHardwareAcceleration;
    private bool _initialized;

    protected override void OnLoad(AppSettings settings)
    {
        var g = settings.General;
        SelectedLanguage = Languages.FirstOrDefault(o => string.Equals(o.Value as string, g.Language, StringComparison.OrdinalIgnoreCase)) ?? Languages[0];
        SelectedTheme = ThemeOptions.FirstOrDefault(t => t.Theme == g.Theme) ?? ThemeOptions[0];
        GlassEffects = g.EnableGlassEffects;
        Animations = g.EnableAnimations;
        WindowTransparency = g.EnableWindowTransparency;
        WindowOpacity = g.WindowOpacityPercent;
        StartMinimized = g.StartMinimizedToTray;
        MinimizeToTrayOnClose = g.MinimizeToTrayOnClose;
        LaunchAtStartup = g.LaunchAtStartup;
        HardwareAcceleration = g.HardwareAcceleration;
        Notifications = g.ShowNotifications;
        CheckForUpdates = g.CheckForUpdates;
        MonitorInterval = g.MonitorRefreshIntervalMs;

        if (!_initialized)
        {
            _startupHardwareAcceleration = g.HardwareAcceleration;
            _initialized = true;
        }

        RestartRequired = g.HardwareAcceleration != _startupHardwareAcceleration;
    }

    partial void OnSelectedLanguageChanged(Choice? value)
    {
        if (value is not null)
            Commit(s => s.General.Language = value.Value as string);
    }

    partial void OnSelectedThemeChanged(ThemeOptionViewModel? value)
    {
        if (value is not null)
            Commit(s => s.General.Theme = value.Theme);
    }

    partial void OnGlassEffectsChanged(bool value) => Commit(s => s.General.EnableGlassEffects = value);
    partial void OnAnimationsChanged(bool value) => Commit(s => s.General.EnableAnimations = value);

    partial void OnWindowTransparencyChanged(bool value) => Commit(s => s.General.EnableWindowTransparency = value);

    public string WindowOpacityText => (WindowOpacity / 100).ToString("P0", Localization.CurrentCulture);

    partial void OnWindowOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(WindowOpacityText));
        Commit(s => s.General.WindowOpacityPercent = (int)Math.Round(value));
    }
    partial void OnStartMinimizedChanged(bool value) => Commit(s => s.General.StartMinimizedToTray = value);
    partial void OnMinimizeToTrayOnCloseChanged(bool value) => Commit(s => s.General.MinimizeToTrayOnClose = value);
    partial void OnLaunchAtStartupChanged(bool value) => Commit(s => s.General.LaunchAtStartup = value);
    partial void OnNotificationsChanged(bool value) => Commit(s => s.General.ShowNotifications = value);
    partial void OnCheckForUpdatesChanged(bool value) => Commit(s => s.General.CheckForUpdates = value);
    partial void OnMonitorIntervalChanged(decimal? value) => Commit(s => s.General.MonitorRefreshIntervalMs = (int)(value ?? 1000));

    partial void OnHardwareAccelerationChanged(bool value)
    {
        RestartRequired = _initialized && value != _startupHardwareAcceleration;
        Commit(s => s.General.HardwareAcceleration = value);
    }

    /// <summary>"System language" first, then each language by its native name.</summary>
    private Choice[] BuildLanguages() =>
    [
        new Choice(null, () => T("Settings.General.LanguageSystem")),
        .. Localization.AvailableLanguages
            .OrderBy(l => l.NativeName, StringComparer.Create(CultureInfo.InvariantCulture, ignoreCase: true))
            .Select(l => new Choice(l.CultureName, () => l.NativeName)),
    ];

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        foreach (var theme in ThemeOptions)
            theme.Refresh();
        Choice.RefreshAll(Languages);
    }
}

public sealed partial class JunkCleanerSettingsViewModel : SettingsSectionViewModel
{
    public JunkCleanerSettingsViewModel(SettingsEditor editor, ILocalizationService localization)
        : base(SettingsSection.JunkCleaner, editor, localization)
    {
        LockedFileOptions = Choice.ForEnum<LockedFilePolicy>(localization);
        DeletionOptions = Choice.ForEnum(localization, DeletionMethod.RecycleBin, DeletionMethod.Permanent);
    }

    public IReadOnlyList<Choice> LockedFileOptions { get; }

    public IReadOnlyList<Choice> DeletionOptions { get; }

    [ObservableProperty] public partial decimal? TempMinAgeHours { get; set; }
    [ObservableProperty] public partial decimal? TempMinSizeKb { get; set; }
    [ObservableProperty] public partial bool DeveloperCaches { get; set; }
    [ObservableProperty] public partial bool BrowserCookies { get; set; }
    [ObservableProperty] public partial bool BrowserHistory { get; set; }
    [ObservableProperty] public partial bool PreservePasswords { get; set; }
    [ObservableProperty] public partial bool PreserveBookmarks { get; set; }
    [ObservableProperty] public partial Choice? SelectedLockedFilePolicy { get; set; }
    [ObservableProperty] public partial Choice? SelectedDeletionMethod { get; set; }
    [ObservableProperty] public partial bool ConfirmBeforeCleaning { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var j = settings.JunkCleaner;
        TempMinAgeHours = j.TempFileMinimumAgeHours;
        TempMinSizeKb = ToUnit(j.TempFileMinimumSizeBytes, Kb);
        DeveloperCaches = j.IncludeDeveloperCaches;
        BrowserCookies = j.CleanBrowserCookies;
        BrowserHistory = j.CleanBrowserHistory;
        PreservePasswords = j.PreserveBrowserPasswords;
        PreserveBookmarks = j.PreserveBrowserBookmarks;
        SelectedLockedFilePolicy = Choice.Find(LockedFileOptions, j.LockedFilePolicy);
        SelectedDeletionMethod = Choice.Find(DeletionOptions, j.DeletionMethod);
        ConfirmBeforeCleaning = j.ConfirmBeforeCleaning;
    }

    partial void OnTempMinAgeHoursChanged(decimal? value) => Commit(s => s.JunkCleaner.TempFileMinimumAgeHours = (int)(value ?? 0));
    partial void OnTempMinSizeKbChanged(decimal? value) => Commit(s => s.JunkCleaner.TempFileMinimumSizeBytes = FromUnit(value, Kb));
    partial void OnDeveloperCachesChanged(bool value) => Commit(s => s.JunkCleaner.IncludeDeveloperCaches = value);
    partial void OnBrowserCookiesChanged(bool value) => Commit(s => s.JunkCleaner.CleanBrowserCookies = value);
    partial void OnBrowserHistoryChanged(bool value) => Commit(s => s.JunkCleaner.CleanBrowserHistory = value);
    partial void OnPreservePasswordsChanged(bool value) => Commit(s => s.JunkCleaner.PreserveBrowserPasswords = value);
    partial void OnPreserveBookmarksChanged(bool value) => Commit(s => s.JunkCleaner.PreserveBrowserBookmarks = value);
    partial void OnConfirmBeforeCleaningChanged(bool value) => Commit(s => s.JunkCleaner.ConfirmBeforeCleaning = value);

    partial void OnSelectedLockedFilePolicyChanged(Choice? value)
    {
        if (value?.Value is LockedFilePolicy policy)
            Commit(s => s.JunkCleaner.LockedFilePolicy = policy);
    }

    partial void OnSelectedDeletionMethodChanged(Choice? value)
    {
        if (value?.Value is DeletionMethod method)
            Commit(s => s.JunkCleaner.DeletionMethod = method);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Choice.RefreshAll(LockedFileOptions);
        Choice.RefreshAll(DeletionOptions);
    }
}

public sealed partial class DuplicateFinderSettingsViewModel : SettingsSectionViewModel
{
    private readonly IDialogService _dialogs;

    public DuplicateFinderSettingsViewModel(SettingsEditor editor, ILocalizationService localization, IDialogService dialogs)
        : base(SettingsSection.DuplicateFinder, editor, localization)
    {
        _dialogs = dialogs;
        HashOptions = Choice.ForEnum<HashAlgorithmKind>(localization);
        SmartSelectOptions = Choice.ForEnum<SmartSelectRule>(localization);
        DeletionOptions = Choice.ForEnum<DeletionMethod>(localization);
        IgnoredExtensions = new EditableListViewModel(items => Commit(s => s.DuplicateFinder.IgnoredExtensions = [.. items]));
    }

    public IReadOnlyList<Choice> HashOptions { get; }

    public IReadOnlyList<Choice> SmartSelectOptions { get; }

    public IReadOnlyList<Choice> DeletionOptions { get; }

    public EditableListViewModel IgnoredExtensions { get; }

    [ObservableProperty] public partial Choice? SelectedHash { get; set; }
    [ObservableProperty] public partial decimal? MinSizeBytes { get; set; }
    [ObservableProperty] public partial decimal? MaxSizeMb { get; set; }
    [ObservableProperty] public partial decimal? PartialBlockSize { get; set; }
    [ObservableProperty] public partial bool IncludeHidden { get; set; }
    [ObservableProperty] public partial bool FollowLinks { get; set; }
    [ObservableProperty] public partial Choice? SelectedSmartSelect { get; set; }
    [ObservableProperty] public partial Choice? SelectedDeletionMethod { get; set; }
    [ObservableProperty] public partial string? BackupFolder { get; set; }
    [ObservableProperty] public partial decimal? Parallelism { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var d = settings.DuplicateFinder;
        SelectedHash = Choice.Find(HashOptions, d.FullHashAlgorithm);
        MinSizeBytes = d.MinimumFileSizeBytes;
        MaxSizeMb = d.MaximumFileSizeBytes is { } max ? ToUnit(max, Mb) : null;
        PartialBlockSize = d.PartialHashBlockSize;
        IgnoredExtensions.Load(d.IgnoredExtensions);
        IncludeHidden = d.IncludeHiddenFiles;
        FollowLinks = d.FollowReparsePoints;
        SelectedSmartSelect = Choice.Find(SmartSelectOptions, d.DefaultSmartSelectRule);
        SelectedDeletionMethod = Choice.Find(DeletionOptions, d.DeletionMethod);
        BackupFolder = d.BackupFolder;
        Parallelism = d.MaxDegreeOfParallelism;
    }

    partial void OnSelectedHashChanged(Choice? value)
    {
        if (value?.Value is HashAlgorithmKind kind)
            Commit(s => s.DuplicateFinder.FullHashAlgorithm = kind);
    }

    partial void OnMinSizeBytesChanged(decimal? value) => Commit(s => s.DuplicateFinder.MinimumFileSizeBytes = (long)(value ?? 1));
    partial void OnMaxSizeMbChanged(decimal? value) => Commit(s => s.DuplicateFinder.MaximumFileSizeBytes = value is > 0 ? FromUnit(value, Mb) : null);
    partial void OnPartialBlockSizeChanged(decimal? value) => Commit(s => s.DuplicateFinder.PartialHashBlockSize = (int)(value ?? 4096));
    partial void OnIncludeHiddenChanged(bool value) => Commit(s => s.DuplicateFinder.IncludeHiddenFiles = value);
    partial void OnFollowLinksChanged(bool value) => Commit(s => s.DuplicateFinder.FollowReparsePoints = value);
    partial void OnBackupFolderChanged(string? value) => Commit(s => s.DuplicateFinder.BackupFolder = value);
    partial void OnParallelismChanged(decimal? value) => Commit(s => s.DuplicateFinder.MaxDegreeOfParallelism = (int)(value ?? 0));

    partial void OnSelectedSmartSelectChanged(Choice? value)
    {
        if (value?.Value is SmartSelectRule rule)
            Commit(s => s.DuplicateFinder.DefaultSmartSelectRule = rule);
    }

    partial void OnSelectedDeletionMethodChanged(Choice? value)
    {
        if (value?.Value is DeletionMethod method)
            Commit(s => s.DuplicateFinder.DeletionMethod = method);
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task BrowseBackupFolderAsync()
    {
        var folder = await _dialogs.PickFolderAsync(T("Settings.DuplicateFinder.BackupFolder"));
        if (folder is not null)
            BackupFolder = folder;
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Choice.RefreshAll(HashOptions);
        Choice.RefreshAll(SmartSelectOptions);
        Choice.RefreshAll(DeletionOptions);
    }
}

/// <summary>When Smart cleanup calls a file "forgotten" and how strict its picture analysis is.</summary>
public sealed partial class SmartCleanupSettingsViewModel(SettingsEditor editor, ILocalizationService localization)
    : SettingsSectionViewModel(SettingsSection.SmartCleanup, editor, localization)
{
    [ObservableProperty] public partial decimal? InstallerAgeDays { get; set; }
    [ObservableProperty] public partial decimal? ArchiveAgeDays { get; set; }
    [ObservableProperty] public partial decimal? PartialDownloadAgeDays { get; set; }
    [ObservableProperty] public partial decimal? UnusedAgeDays { get; set; }
    [ObservableProperty] public partial decimal? LargeFileMinimumMb { get; set; }
    [ObservableProperty] public partial decimal? BuildOutputAgeDays { get; set; }
    [ObservableProperty] public partial decimal? BuildOutputMinimumMb { get; set; }
    [ObservableProperty] public partial decimal? SimilarityThreshold { get; set; }
    [ObservableProperty] public partial decimal? BlurThreshold { get; set; }
    [ObservableProperty] public partial decimal? ScreenshotConfidencePercent { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var s = settings.SmartCleanup;
        InstallerAgeDays = s.InstallerAgeDays;
        ArchiveAgeDays = s.ArchiveAgeDays;
        PartialDownloadAgeDays = s.PartialDownloadAgeDays;
        UnusedAgeDays = s.UnusedAgeDays;
        LargeFileMinimumMb = s.LargeFileMinimumMb;
        BuildOutputAgeDays = s.BuildOutputAgeDays;
        BuildOutputMinimumMb = s.BuildOutputMinimumMb;
        SimilarityThreshold = s.SimilarityThreshold;
        BlurThreshold = s.BlurThreshold;
        ScreenshotConfidencePercent = s.ScreenshotConfidencePercent;
    }

    private static int Int(decimal? value) => (int)Math.Round(value ?? 0);

    partial void OnInstallerAgeDaysChanged(decimal? value) => Commit(s => s.SmartCleanup.InstallerAgeDays = Int(value));
    partial void OnArchiveAgeDaysChanged(decimal? value) => Commit(s => s.SmartCleanup.ArchiveAgeDays = Int(value));
    partial void OnPartialDownloadAgeDaysChanged(decimal? value) => Commit(s => s.SmartCleanup.PartialDownloadAgeDays = Int(value));
    partial void OnUnusedAgeDaysChanged(decimal? value) => Commit(s => s.SmartCleanup.UnusedAgeDays = Int(value));
    partial void OnLargeFileMinimumMbChanged(decimal? value) => Commit(s => s.SmartCleanup.LargeFileMinimumMb = Int(value));
    partial void OnBuildOutputAgeDaysChanged(decimal? value) => Commit(s => s.SmartCleanup.BuildOutputAgeDays = Int(value));
    partial void OnBuildOutputMinimumMbChanged(decimal? value) => Commit(s => s.SmartCleanup.BuildOutputMinimumMb = Int(value));
    partial void OnSimilarityThresholdChanged(decimal? value) => Commit(s => s.SmartCleanup.SimilarityThreshold = Int(value));
    partial void OnBlurThresholdChanged(decimal? value) => Commit(s => s.SmartCleanup.BlurThreshold = Int(value));
    partial void OnScreenshotConfidencePercentChanged(decimal? value) => Commit(s => s.SmartCleanup.ScreenshotConfidencePercent = Int(value));
}

public sealed partial class StorageSettingsViewModel(SettingsEditor editor, ILocalizationService localization)
    : SettingsSectionViewModel(SettingsSection.Storage, editor, localization)
{
    [ObservableProperty] public partial decimal? LargeFileMb { get; set; }
    [ObservableProperty] public partial decimal? MicroFileKb { get; set; }
    [ObservableProperty] public partial decimal? HotspotCount { get; set; }
    [ObservableProperty] public partial bool IncludeHidden { get; set; }
    [ObservableProperty] public partial bool AutoOptimize { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var s = settings.Storage;
        LargeFileMb = ToUnit(s.LargeFileThresholdBytes, Mb);
        MicroFileKb = ToUnit(s.MicroFileMaxBytes, Kb);
        HotspotCount = s.MicroFileHotspotMinCount;
        IncludeHidden = s.IncludeHiddenFiles;
        AutoOptimize = s.AutoOptimizeDrives;
    }

    partial void OnLargeFileMbChanged(decimal? value) => Commit(s => s.Storage.LargeFileThresholdBytes = FromUnit(value, Mb));
    partial void OnMicroFileKbChanged(decimal? value) => Commit(s => s.Storage.MicroFileMaxBytes = FromUnit(value, Kb));
    partial void OnHotspotCountChanged(decimal? value) => Commit(s => s.Storage.MicroFileHotspotMinCount = (int)(value ?? 0));
    partial void OnIncludeHiddenChanged(bool value) => Commit(s => s.Storage.IncludeHiddenFiles = value);
    partial void OnAutoOptimizeChanged(bool value) => Commit(s => s.Storage.AutoOptimizeDrives = value);
}

public sealed partial class BoosterSettingsViewModel : SettingsSectionViewModel
{
    public BoosterSettingsViewModel(SettingsEditor editor, ILocalizationService localization)
        : base(SettingsSection.Booster, editor, localization)
    {
        GameModeServices = new EditableListViewModel(items => Commit(s => s.Booster.GameModeServices = [.. items]));
        WorkModeServices = new EditableListViewModel(items => Commit(s => s.Booster.WorkModeServices = [.. items]));
        GameModeApps = new EditableListViewModel(items => Commit(s => s.Booster.GameModeApps = [.. items]));
    }

    public EditableListViewModel GameModeApps { get; }

    [ObservableProperty] public partial bool UseDefaultGameApps { get; set; }

    public EditableListViewModel GameModeServices { get; }

    public EditableListViewModel WorkModeServices { get; }

    [ObservableProperty] public partial decimal? MinWorkingSetMb { get; set; }
    [ObservableProperty] public partial bool UseDefaultGameServices { get; set; }
    [ObservableProperty] public partial bool UseDefaultWorkServices { get; set; }
    [ObservableProperty] public partial bool ShowStartupImpact { get; set; }
    [ObservableProperty] public partial bool AllowRemoteControl { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var b = settings.Booster;
        MinWorkingSetMb = ToUnit(b.MinimumWorkingSetBytes, Mb);
        UseDefaultGameServices = b.GameModeServices is null;
        UseDefaultWorkServices = b.WorkModeServices is null;
        GameModeServices.Load(b.GameModeServices ?? []);
        WorkModeServices.Load(b.WorkModeServices ?? []);
        UseDefaultGameApps = b.GameModeApps is null;
        GameModeApps.Load(b.GameModeApps ?? []);
        ShowStartupImpact = b.ShowStartupImpact;
        AllowRemoteControl = b.AllowRemoteControl;
    }

    partial void OnMinWorkingSetMbChanged(decimal? value) => Commit(s => s.Booster.MinimumWorkingSetBytes = FromUnit(value, Mb));
    partial void OnShowStartupImpactChanged(bool value) => Commit(s => s.Booster.ShowStartupImpact = value);
    partial void OnAllowRemoteControlChanged(bool value) => Commit(s => s.Booster.AllowRemoteControl = value);
    partial void OnUseDefaultGameServicesChanged(bool value) => Commit(s => s.Booster.GameModeServices = value ? null : [.. GameModeServices.Items]);
    partial void OnUseDefaultGameAppsChanged(bool value) => Commit(s => s.Booster.GameModeApps = value ? null : [.. GameModeApps.Items]);
    partial void OnUseDefaultWorkServicesChanged(bool value) => Commit(s => s.Booster.WorkModeServices = value ? null : [.. WorkModeServices.Items]);
}

public sealed class ExclusionsSettingsViewModel : SettingsSectionViewModel
{
    public ExclusionsSettingsViewModel(SettingsEditor editor, ILocalizationService localization, IDialogService dialogs)
        : base(SettingsSection.Exclusions, editor, localization)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        Folders = new EditableListViewModel(
            items => Commit(s => s.Exclusions.Folders = [.. items]),
            () => dialogs.PickFolderAsync(T("Settings.Exclusions.Folders")));
        Extensions = new EditableListViewModel(items => Commit(s => s.Exclusions.FileExtensions = [.. items]));
        RegistryKeys = new EditableListViewModel(items => Commit(s => s.Exclusions.RegistryKeys = [.. items]));
        Processes = new EditableListViewModel(items => Commit(s => s.Exclusions.Processes = [.. items]));
    }

    public EditableListViewModel Folders { get; }

    public EditableListViewModel Extensions { get; }

    public EditableListViewModel RegistryKeys { get; }

    public EditableListViewModel Processes { get; }

    protected override void OnLoad(AppSettings settings)
    {
        var e = settings.Exclusions;
        Folders.Load(e.Folders);
        Extensions.Load(e.FileExtensions);
        RegistryKeys.Load(e.RegistryKeys);
        Processes.Load(e.Processes);
    }
}

public sealed partial class SafetySettingsViewModel : SettingsSectionViewModel
{
    public SafetySettingsViewModel(SettingsEditor editor, ILocalizationService localization)
        : base(SettingsSection.Safety, editor, localization)
    {
        ShredOptions = Choice.ForEnum<ShredAlgorithm>(localization);
    }

    public IReadOnlyList<Choice> ShredOptions { get; }

    [ObservableProperty] public partial bool RestorePointRegistry { get; set; }
    [ObservableProperty] public partial bool RestorePointForceUninstall { get; set; }
    [ObservableProperty] public partial bool Quarantine { get; set; }
    [ObservableProperty] public partial decimal? RetentionDays { get; set; }
    [ObservableProperty] public partial Choice? SelectedShred { get; set; }

    protected override void OnLoad(AppSettings settings)
    {
        var s = settings.Safety;
        RestorePointRegistry = s.CreateRestorePointBeforeRegistryChanges;
        RestorePointForceUninstall = s.CreateRestorePointBeforeForceUninstall;
        Quarantine = s.QuarantineEnabled;
        RetentionDays = s.QuarantineRetentionDays;
        SelectedShred = Choice.Find(ShredOptions, s.ShredAlgorithm);
    }

    partial void OnRestorePointRegistryChanged(bool value) => Commit(s => s.Safety.CreateRestorePointBeforeRegistryChanges = value);
    partial void OnRestorePointForceUninstallChanged(bool value) => Commit(s => s.Safety.CreateRestorePointBeforeForceUninstall = value);
    partial void OnQuarantineChanged(bool value) => Commit(s => s.Safety.QuarantineEnabled = value);
    partial void OnRetentionDaysChanged(decimal? value) => Commit(s => s.Safety.QuarantineRetentionDays = (int)(value ?? 30));

    partial void OnSelectedShredChanged(Choice? value)
    {
        if (value?.Value is ShredAlgorithm algorithm)
            Commit(s => s.Safety.ShredAlgorithm = algorithm);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Choice.RefreshAll(ShredOptions);
    }
}

public sealed partial class AutomationSettingsViewModel : SettingsSectionViewModel
{
    public AutomationSettingsViewModel(SettingsEditor editor, ILocalizationService localization, bool tasksAvailable = true)
        : base(SettingsSection.Automation, editor, localization)
    {
        TasksAvailable = tasksAvailable;
        FrequencyOptions = Choice.ForEnum<ScheduleFrequency>(localization);
        // Day names come from the active culture, so they localize without dictionary entries.
        DayOptions = Enum.GetValues<DayOfWeek>()
            .Select(d => new Choice(d, () => Localization.CurrentCulture.DateTimeFormat.GetDayName(d)))
            .ToArray();
    }

    public IReadOnlyList<Choice> FrequencyOptions { get; }

    /// <summary>Scheduled tasks run the app elevated without a prompt: only for an installed (admin-protected) copy.</summary>
    public bool TasksAvailable { get; }

    public IReadOnlyList<Choice> DayOptions { get; }

    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial Choice? SelectedFrequency { get; set; }
    [ObservableProperty] public partial TimeSpan? Time { get; set; }
    [ObservableProperty] public partial Choice? SelectedDay { get; set; }
    [ObservableProperty] public partial decimal? DayOfMonth { get; set; }
    [ObservableProperty] public partial bool LowDiskTrigger { get; set; }
    [ObservableProperty] public partial decimal? LowDiskThresholdGb { get; set; }
    [ObservableProperty] public partial bool OnlyWhenIdle { get; set; }
    [ObservableProperty] public partial bool OnlyOnAcPower { get; set; }
    [ObservableProperty] public partial bool Notify { get; set; }

    public bool IsWeekly => SelectedFrequency?.Value is ScheduleFrequency.Weekly;

    public bool IsMonthly => SelectedFrequency?.Value is ScheduleFrequency.Monthly;

    protected override void OnLoad(AppSettings settings)
    {
        var a = settings.Automation;
        Enabled = a.ScheduledCleanupEnabled;
        SelectedFrequency = Choice.Find(FrequencyOptions, a.Frequency);
        Time = a.TimeOfDay.ToTimeSpan();
        SelectedDay = Choice.Find(DayOptions, a.DayOfWeek);
        DayOfMonth = a.DayOfMonth;
        LowDiskTrigger = a.LowDiskSpaceTriggerEnabled;
        LowDiskThresholdGb = a.LowDiskSpaceThresholdGb;
        OnlyWhenIdle = a.OnlyWhenIdle;
        OnlyOnAcPower = a.OnlyOnAcPower;
        Notify = a.NotifyAfterCleanup;
    }

    partial void OnEnabledChanged(bool value) => Commit(s => s.Automation.ScheduledCleanupEnabled = value);
    partial void OnTimeChanged(TimeSpan? value) => Commit(s => s.Automation.TimeOfDay = TimeOnly.FromTimeSpan(value ?? TimeSpan.FromHours(3)));
    partial void OnDayOfMonthChanged(decimal? value) => Commit(s => s.Automation.DayOfMonth = (int)(value ?? 1));
    partial void OnLowDiskTriggerChanged(bool value) => Commit(s => s.Automation.LowDiskSpaceTriggerEnabled = value);
    partial void OnLowDiskThresholdGbChanged(decimal? value) => Commit(s => s.Automation.LowDiskSpaceThresholdGb = (int)(value ?? 10));
    partial void OnOnlyWhenIdleChanged(bool value) => Commit(s => s.Automation.OnlyWhenIdle = value);
    partial void OnOnlyOnAcPowerChanged(bool value) => Commit(s => s.Automation.OnlyOnAcPower = value);
    partial void OnNotifyChanged(bool value) => Commit(s => s.Automation.NotifyAfterCleanup = value);

    partial void OnSelectedFrequencyChanged(Choice? value)
    {
        OnPropertyChanged(nameof(IsWeekly));
        OnPropertyChanged(nameof(IsMonthly));
        if (value?.Value is ScheduleFrequency frequency)
            Commit(s => s.Automation.Frequency = frequency);
    }

    partial void OnSelectedDayChanged(Choice? value)
    {
        if (value?.Value is DayOfWeek day)
            Commit(s => s.Automation.DayOfWeek = day);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Choice.RefreshAll(FrequencyOptions);
        Choice.RefreshAll(DayOptions);
    }
}

/// <summary>A tile in the theme picker: localized name plus preview swatches.</summary>
public sealed class ThemeOptionViewModel(Themes.ThemeDefinition definition, ILocalizationService localization) : ObservableObject
{
    public AppTheme Theme => definition.Theme;

    public string Label => localization[$"Enums.AppTheme.{definition.Theme}"];

    public IBrush Background { get; } = new SolidColorBrush(definition.Background);

    public IBrush Surface { get; } = new SolidColorBrush(definition.Surface);

    public IBrush Secondary { get; } = new SolidColorBrush(definition.Secondary);

    public IBrush AccentGradient { get; } = new LinearGradientBrush
    {
        StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
        EndPoint = new Avalonia.RelativePoint(1, 0, Avalonia.RelativeUnit.Relative),
        GradientStops = { new GradientStop(definition.Accent, 0), new GradientStop(definition.Secondary, 1) },
    };

    public void Refresh() => OnPropertyChanged(nameof(Label));
}
