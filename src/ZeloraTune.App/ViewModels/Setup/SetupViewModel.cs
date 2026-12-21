// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.Themes;
using ZeloraTune.App.ViewModels.Settings;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Setup;

/// <summary>
/// First run of a downloaded executable: install it (into a folder of the user's choice, or update the existing
/// installation in place), or run it portable — in the theme picked here, previewed live. Either way the chosen copy
/// is started fresh with <c>--theme=…</c> and this process exits, so the app always starts in a known mode.
/// </summary>
public sealed partial class SetupViewModel : LocalizedViewModelBase
{
    public const string ThemeArgumentPrefix = "--theme=";
    public const string LanguageArgumentPrefix = "--language=";
    public const string SystemLanguageValue = "system";

    private readonly IPlatformInstallation _installation;
    private readonly IDialogService? _dialogs;
    private readonly Func<string, string> _portableDataDirectory;
    private readonly Action<string, string> _launch;
    private readonly Action<AppTheme>? _preview;
    private string? _errorKey;
    private bool _ready;

    public SetupViewModel(IPlatformInstallation installation, ILocalizationService localization, IDialogService dialogs, ThemeController themes)
#if ZELORA_LINUX
        : this(installation, localization, Platform.Linux.Setup.LinuxInstallation.PortableDataDirectoryFor, Launch, dialogs, themes.Preview)
#else
        : this(installation, localization, Platform.Windows.Setup.WindowsInstallation.PortableDataDirectoryFor, Launch, dialogs, themes.Preview)
#endif
    {
    }

    /// <summary>Testable seam: where portable data goes, how the chosen copy is started, folder picker and theme preview.</summary>
    internal SetupViewModel(
        IPlatformInstallation installation,
        ILocalizationService localization,
        Func<string, string> portableDataDirectory,
        Action<string, string> launch,
        IDialogService? dialogs = null,
        Action<AppTheme>? preview = null)
        : base(localization)
    {
        _installation = installation;
        _portableDataDirectory = portableDataDirectory;
        _launch = launch;
        _dialogs = dialogs;
        _preview = preview;
        Existing = installation.FindInstalled();
        InstallPath = Existing?.Directory ?? installation.DefaultInstallDirectory;
        ThemeOptions = ThemeCatalog.All.Select(t => new ThemeOptionViewModel(t, localization)).ToArray();
        SelectedTheme = ThemeOptions[0];
        Languages =
        [
            new Choice(null, () => T("Settings.General.LanguageSystem")),
            .. localization.AvailableLanguages
                .OrderBy(l => l.NativeName, StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture, ignoreCase: true))
                .Select(l => new Choice(l.CultureName, () => l.NativeName)),
        ];
        SelectedLanguage = Languages[0]; // the setup screen already runs in the system language
        _ready = true;
    }

    /// <summary>Raised when the setup is done and this process should exit.</summary>
    public event EventHandler? Completed;

    public InstalledCopy? Existing { get; }

    public bool HasExisting => Existing is not null;

    /// <summary>An installation exists with another version: the primary action updates it.</summary>
    public bool IsUpdate => Existing is { } existing && !string.Equals(existing.Version, _installation.Version, StringComparison.OrdinalIgnoreCase);

    /// <summary>An existing installation is updated where it is; its folder cannot be changed.</summary>
    public bool CanChangePath => Existing is null;

    public string VersionText => Localization.Format("About.Version", _installation.Version);

    public string InstallTitle => IsUpdate ? T("Setup.UpdateTitle") : T("Setup.InstallTitle");

    public string InstallButtonText => IsUpdate
        ? Localization.Format("Setup.UpdateButton", Existing!.Version, _installation.Version)
        : T("Setup.InstallButton");

    public string? ExistingText => Existing is { } existing ? Localization.Format("Setup.ExistingInstall", existing.Version) : null;

    public string? ErrorText => _errorKey is null ? null : T(_errorKey);

    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }

    /// <summary>"System language" first, then each shipped language by its native name.</summary>
    public IReadOnlyList<Choice> Languages { get; }

    [ObservableProperty]
    public partial Choice SelectedLanguage { get; set; }

    [ObservableProperty]
    public partial ThemeOptionViewModel SelectedTheme { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    [NotifyPropertyChangedFor(nameof(PathError))]
    public partial string InstallPath { get; set; }

    /// <summary>Why the typed folder cannot be used, or <c>null</c>.</summary>
    public string? PathError => CanChangePath && _installation.ValidateInstallDirectory(InstallPath) is { } key ? T(key) : null;

    [ObservableProperty]
    public partial bool DesktopShortcut { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(RunPortableCommand), nameof(OpenInstalledCommand), nameof(BrowseCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Arguments for the copy started after setup: the chosen theme and language become its settings.</summary>
    private string StartArguments =>
        $"{ThemeArgumentPrefix}{SelectedTheme.Theme} {LanguageArgumentPrefix}{SelectedLanguage.Value as string ?? SystemLanguageValue}";

    partial void OnSelectedThemeChanged(ThemeOptionViewModel value) => _preview?.Invoke(value.Theme);

    /// <summary>The setup screen itself switches language at once.</summary>
    partial void OnSelectedLanguageChanged(Choice value)
    {
        if (_ready)
            _ = value.Value is string culture ? Localization.SetLanguageAsync(culture) : Localization.InitializeAsync(null);
    }

    private bool CanBrowse() => !IsBusy && CanChangePath && _dialogs is not null;

    /// <summary>Picks the parent folder; the app gets its own "Zelora Tune" sub-folder inside it.</summary>
    [RelayCommand(CanExecute = nameof(CanBrowse))]
    private async Task BrowseAsync()
    {
        var folder = await _dialogs!.PickFolderAsync(T("Setup.InstallPath"));
        if (folder is null)
            return;
        var name = Path.GetFileName(_installation.DefaultInstallDirectory);
        InstallPath = string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), name, StringComparison.OrdinalIgnoreCase)
            ? folder
            : Path.Combine(folder, name);
    }

    private bool CanInstall() => !IsBusy && (!CanChangePath || _installation.ValidateInstallDirectory(InstallPath) is null);

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        IsBusy = true;
        SetError(null);
        try
        {
            var installed = await _installation.InstallAsync(new InstallOptions(InstallPath, DesktopShortcut));
            _launch(installed, StartArguments);
            Completed?.Invoke(this, EventArgs.Empty);
        }
        catch (InvalidOperationException)
        {
            SetError("Setup.CloseRunningApp");
        }
        catch (ArgumentException)
        {
            SetError("Setup.InvalidPath");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            SetError("Setup.InstallFailed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private void RunPortable()
    {
        try
        {
            Directory.CreateDirectory(_portableDataDirectory(_installation.ExecutablePath));
            _launch(_installation.ExecutablePath, StartArguments);
            Completed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetError("Setup.PortableFolderFailed");
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private void OpenInstalled()
    {
        if (Existing is null)
            return;
        _launch(Existing.ExecutablePath, string.Empty);
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private bool CanAct() => !IsBusy;

    /// <summary>Starts the chosen copy with this process's (elevated) rights and environment.</summary>
    private static void Launch(string executable, string arguments) =>
        Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable) })?.Dispose();

    private void SetError(string? key)
    {
        _errorKey = key;
        OnPropertyChanged(nameof(ErrorText));
    }

    protected override void OnLanguageChanged()
    {
        foreach (var theme in ThemeOptions)
            theme.Refresh();
        Choice.RefreshAll(Languages);
        OnPropertyChanged(string.Empty);
    }
}
