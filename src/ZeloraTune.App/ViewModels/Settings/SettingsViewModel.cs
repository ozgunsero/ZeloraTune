// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Settings;

/// <summary>
/// The Settings panel: a Settings tab with one card per <see cref="SettingsSection"/>, and an About tab.
/// Changes auto-save; external changes (reset, import, normalization) flow back into the cards.
/// </summary>
public sealed partial class SettingsViewModel : LocalizedViewModelBase
{
    private readonly SettingsEditor _editor;
    private readonly IDialogService _dialogs;
    private readonly IShellService _shell;
    private readonly IPlatformInstallation _installation;
    private readonly IUpdateService _updates;
    private AvailableUpdate? _update;
    private readonly Dictionary<SettingsSection, SettingsSectionViewModel> _sections;
    private CancellationTokenSource? _statusTimeout;

    public SettingsViewModel(
        SettingsEditor editor,
        ILocalizationService localization,
        IDialogService dialogs,
        IShellService shell,
        IPlatformInstallation installation,
        Hosting.BoostModeController modes,
        IUpdateService updates)
        : base(localization)
    {
        ArgumentNullException.ThrowIfNull(updates);
        _updates = updates;
        ArgumentNullException.ThrowIfNull(modes);
        GameMode = new GameModeViewModel(modes, localization);
        ArgumentNullException.ThrowIfNull(installation);
        _installation = installation;
        TasksAvailable = installation.IsExecutableProtected;
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(shell);
        _editor = editor;
        _dialogs = dialogs;
        _shell = shell;
        Features =
        [
            new AboutFeatureViewModel("Storage", IconData.Storage, localization),
            new AboutFeatureViewModel("DiskDoctor", IconData.DiskDoctor, localization),
            new AboutFeatureViewModel("Junk", IconData.Junk, localization),
            new AboutFeatureViewModel("Registry", IconData.Registry, localization),
            new AboutFeatureViewModel("Duplicates", IconData.Duplicates, localization),
            new AboutFeatureViewModel("Smart", IconData.Smart, localization),
            new AboutFeatureViewModel("Performance", IconData.Performance, localization),
            new AboutFeatureViewModel("Debloat", IconData.Debloater, localization),
            new AboutFeatureViewModel("Uninstaller", IconData.Uninstaller, localization),
            new AboutFeatureViewModel("Safety", IconData.Safety, localization),
        ];

        General = new GeneralSettingsViewModel(editor, localization, TasksAvailable);
        JunkCleaner = new JunkCleanerSettingsViewModel(editor, localization);
        DuplicateFinder = new DuplicateFinderSettingsViewModel(editor, localization, dialogs);
        Storage = new StorageSettingsViewModel(editor, localization);
        Booster = new BoosterSettingsViewModel(editor, localization);
        Exclusions = new ExclusionsSettingsViewModel(editor, localization, dialogs);
        Safety = new SafetySettingsViewModel(editor, localization);
        Automation = new AutomationSettingsViewModel(editor, localization, TasksAvailable);
        SmartCleanup = new SmartCleanupSettingsViewModel(editor, localization);

        _sections = new SettingsSectionViewModel[] { General, JunkCleaner, DuplicateFinder, SmartCleanup, Storage, Booster, Exclusions, Safety, Automation }
            .ToDictionary(s => s.Section);
        foreach (var section in _sections.Values)
            section.Load(editor.Settings.Current);

        editor.Settings.SettingsChanged += OnSettingsChanged;
        editor.Saved += OnSaved;
    }

    /// <summary>One-click game mode, the first card of the Settings tab.</summary>
    public GameModeViewModel GameMode { get; }

    public GeneralSettingsViewModel General { get; }

    public JunkCleanerSettingsViewModel JunkCleaner { get; }

    public DuplicateFinderSettingsViewModel DuplicateFinder { get; }

    public SmartCleanupSettingsViewModel SmartCleanup { get; }

    public StorageSettingsViewModel Storage { get; }

    public BoosterSettingsViewModel Booster { get; }

    public ExclusionsSettingsViewModel Exclusions { get; }

    public SafetySettingsViewModel Safety { get; }

    public AutomationSettingsViewModel Automation { get; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    /// <summary>0 = settings, 1 = about.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsTab))]
    public partial int SelectedTab { get; set; }

    /// <summary>Import/export/reset only make sense on the settings tab.</summary>
    public bool IsSettingsTab => SelectedTab == 0;

    /// <summary>Module overview on the About tab.</summary>
    public IReadOnlyList<AboutFeatureViewModel> Features { get; }

    public string DataFolder => Path.GetDirectoryName(SettingsFilePath) ?? SettingsFilePath;

    public bool TasksAvailable { get; }

    public bool IsPortable => _installation.Mode == InstallationMode.Portable;

    public string InstallationText => T(IsPortable ? "About.ModePortable" : "About.ModeInstalled");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    public partial bool IsInstalling { get; private set; }

    public string SettingsFilePath => _editor.Settings.FilePath;

    public string VersionNumber { get; } =
        typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public string VersionText => Localization.Format("About.Version", VersionNumber);

    public string RuntimeText { get; } = $"{RuntimeInformation.FrameworkDescription} · {RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()}";

    [RelayCommand]
    private async Task ExportAsync()
    {
        var path = await _dialogs.PickSaveFileAsync(T("Dialog.ExportSettingsTitle"), "zeloratune-settings.json", T("Dialog.JsonFiles"), "*.json");
        if (path is null)
            return;
        await _editor.FlushAsync();
        await _editor.Settings.ExportAsync(path);
        ShowStatus("Messages.SettingsExported");
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var path = await _dialogs.PickOpenFileAsync(T("Dialog.ImportSettingsTitle"), T("Dialog.JsonFiles"), "*.json");
        if (path is null)
            return;
        try
        {
            await _editor.FlushAsync();
            await _editor.Settings.ImportAsync(path);
            ShowStatus("Messages.SettingsImported");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowMessageAsync(T("Settings.Title"), T("Messages.SettingsImportFailed"));
        }
    }

    [RelayCommand]
    private async Task ResetAllAsync()
    {
        if (await _dialogs.ConfirmAsync(T("Settings.ResetAll"), T("Settings.ResetAllConfirm")))
            await _editor.ResetAsync(null);
    }

    [RelayCommand]
    private Task ViewLicenseAsync() => ShowBundledTextAsync("About.ViewLicense", "LICENSE");

    [RelayCommand]
    private Task ViewNoticesAsync() => ShowBundledTextAsync("About.ViewNotices", "THIRD-PARTY-NOTICES.txt");

    [RelayCommand]
    private void OpenDataFolder() => _shell.Reveal(DataFolder);

    private bool CanInstall() => IsPortable && !IsInstalling;

    /// <summary>Portable copy → installed copy: install, start the installed app, close this one.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (!await _dialogs.ConfirmAsync(T("Setup.InstallTitle"), T("About.InstallConfirm")))
            return;
        IsInstalling = true;
        try
        {
            var installed = await _installation.InstallAsync(new InstallOptions(_installation.DefaultInstallDirectory, DesktopShortcut: true));
            await _editor.FlushAsync();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installed) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(installed) })?.Dispose();
            InstallCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (InvalidOperationException)
        {
            await _dialogs.ShowMessageAsync(T("Setup.InstallTitle"), T("Setup.CloseRunningApp"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            await _dialogs.ShowMessageAsync(T("Setup.InstallTitle"), T("Setup.InstallFailed"));
        }
        finally
        {
            IsInstalling = false;
        }
    }

    // ---------- updates (GitHub releases) ----------

    [ObservableProperty]
    public partial string? UpdateStatus { get; private set; }

    [ObservableProperty]
    public partial bool IsUpdateAvailable { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand), nameof(UpdateCommand))]
    public partial bool IsUpdating { get; private set; }

    private bool CanCheckForUpdates() => !IsUpdating;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => CheckCoreAsync();

    /// <summary>Called once after start: a quiet check, and a question only when a newer version exists.</summary>
    public async Task CheckForUpdatesInBackgroundAsync(TimeSpan delay)
    {
        await Task.Delay(delay);
        if (!_editor.Settings.Current.General.CheckForUpdates || IsUpdating)
            return;
        await CheckCoreAsync();
        if (_update is not null)
            await UpdateAsync();
    }

    private async Task CheckCoreAsync()
    {
        IsUpdating = true;
        UpdateStatus = T("About.UpdateChecking");
        try
        {
            _update = await _updates.CheckAsync();
            IsUpdateAvailable = _update is not null;
            UpdateStatus = _update is null ? T("About.UpToDate") : Localization.Format("About.UpdateAvailable", _update.Version.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or IOException)
        {
            UpdateStatus = T("About.UpdateCheckFailed");
        }
        finally
        {
            IsUpdating = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task UpdateAsync()
    {
        if (_update is not { } update)
            return;
        var version = update.Version.ToString();

        // A portable copy (or a release without a checksummed executable) is updated by hand from the release page.
        if (IsPortable || !update.CanInstall)
        {
            if (await _dialogs.ConfirmAsync(T("About.UpdateTitle"), Localization.Format("About.UpdateOpenPage", version)))
                _updates.OpenReleasePage(update);
            return;
        }

        if (!await _dialogs.ConfirmAsync(T("About.UpdateTitle"), Localization.Format("About.UpdateConfirm", version, VersionNumber)))
            return;

        IsUpdating = true;
        try
        {
            var progress = new Progress<double>(p => UpdateStatus = Localization.Format("About.UpdateDownloading", (int)Math.Round(p * 100)));
            var file = await _updates.DownloadAsync(update, progress);
            await _editor.FlushAsync();
            _updates.StartInstall(file);
            InstallCompleted?.Invoke(this, EventArgs.Empty); // the installer waits for this process to exit
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            UpdateStatus = T("About.UpdateFailed");
            await _dialogs.ShowMessageAsync(T("About.UpdateTitle"), T(ex is InvalidDataException ? "About.UpdateChecksumFailed" : "About.UpdateFailed"));
        }
        finally
        {
            IsUpdating = false;
        }
    }

    /// <summary>Raised after a portable copy installed itself; the host exits so only the installed copy runs.</summary>
    public event EventHandler? InstallCompleted;

    private async Task ShowBundledTextAsync(string titleKey, string fileName)
    {
        var path = Path.Combine(Hosting.AppContent.Directory, fileName);
        var text = File.Exists(path) ? await File.ReadAllTextAsync(path) : T("About.FileMissing");
        await _dialogs.ShowTextAsync(T(titleKey), text);
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        foreach (var changed in e.ChangedSections)
        {
            // Don't overwrite a card the user is still editing; its pending edits will win anyway.
            if (_sections.TryGetValue(changed, out var section) && !_editor.HasPending(changed))
                section.Load(e.Current);
        }
    }

    private void OnSaved(object? sender, bool ok) => ShowStatus(ok ? "Messages.SettingsSaved" : "Messages.SettingsSaveFailed");

    private async void ShowStatus(string key)
    {
        _statusTimeout?.Cancel();
        _statusTimeout?.Dispose();
        var cts = _statusTimeout = new CancellationTokenSource();
        StatusText = T(key);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5), cts.Token);
            StatusText = null;
        }
        catch (OperationCanceledException)
        {
        }
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(InstallationText));
        foreach (var feature in Features)
            feature.Refresh();
        GameMode.Refresh();
        StatusText = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _editor.Settings.SettingsChanged -= OnSettingsChanged;
            _editor.Saved -= OnSaved;
            _statusTimeout?.Dispose();
            GameMode.Dispose();
            foreach (var section in _sections.Values)
                section.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>One module on the About tab: icon, name and a one-line description.</summary>
public sealed class AboutFeatureViewModel(string key, string iconData, ILocalizationService localization) : ObservableObject
{
    public Geometry Icon { get; } = StreamGeometry.Parse(iconData);

    public bool IsIconFilled { get; } = IconData.IsFilled(iconData);

    public string Title => localization[$"Nav.{key}"];

    public string Description => localization[$"Module.{key}.Description"];

    public void Refresh() => OnPropertyChanged(string.Empty);
}
