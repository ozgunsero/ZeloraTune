// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.Setup;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Tests;

/// <summary>First-run setup screen: nothing is really installed — the installation service is a fake.</summary>
public class SetupTests
{
    private const string DefaultDirectory = @"C:\Program Files\Zelora Tune";

    private sealed class FakeInstallation(InstalledCopy? existing = null) : IPlatformInstallation
    {
        public List<InstallOptions> Installs { get; } = [];

        public InstallationMode Mode => InstallationMode.Portable;

        public string ExecutablePath => @"C:\Downloads\ZeloraTune.exe";

        public bool IsExecutableProtected => false;

        public string Version => "1.1.1";

        public string DefaultInstallDirectory => DefaultDirectory;

        public string? ValidateInstallDirectory(string directory) =>
            directory.Length <= 3 ? "Setup.PathIsDriveRoot" : Path.IsPathFullyQualified(directory) ? null : "Setup.InvalidPath";

        public InstalledCopy? FindInstalled() => existing;

        public Task<string> InstallAsync(InstallOptions options, CancellationToken cancellationToken = default)
        {
            Installs.Add(options);
            return Task.FromResult(Path.Combine(options.Directory, "ZeloraTune.exe"));
        }

        public Task UninstallAsync(bool removeUserData, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FolderDialogs(string? folder) : IDialogService
    {
        public Task<string?> PickFolderAsync(string title) => Task.FromResult(folder);

        public Task<string?> PickOpenFileAsync(string title, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(true);

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;

        public Task ShowTextAsync(string title, string text) => Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task Install_uses_the_chosen_folder_and_starts_the_copy_in_the_chosen_theme()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var installation = new FakeInstallation();
        var launched = new List<(string Exe, string Args)>();
        var previewed = new List<AppTheme>();
        var vm = new SetupViewModel(installation, app.Localization, _ => throw new InvalidOperationException(),
            (exe, args) => launched.Add((exe, args)), new FolderDialogs(@"D:\Apps"), previewed.Add);
        var completed = false;
        vm.Completed += (_, _) => completed = true;

        Assert.Equal(DefaultDirectory, vm.InstallPath);
        await vm.BrowseCommand.ExecuteAsync(null);
        Assert.Equal(@"D:\Apps\Zelora Tune", vm.InstallPath); // own sub-folder inside the picked folder

        vm.SelectedTheme = vm.ThemeOptions.Single(t => t.Theme == AppTheme.SunsetOcean);
        Assert.Equal([AppTheme.System, AppTheme.SunsetOcean], previewed); // default shown first, then the live preview

        await vm.InstallCommand.ExecuteAsync(null);

        var options = Assert.Single(installation.Installs);
        Assert.Equal(@"D:\Apps\Zelora Tune", options.Directory);
        Assert.True(options.DesktopShortcut);
        Assert.Equal([(@"D:\Apps\Zelora Tune\ZeloraTune.exe", "--theme=SunsetOcean --language=system")], launched);
        Assert.True(completed);
    }

    [AvaloniaFact]
    public async Task An_invalid_folder_blocks_installing_and_explains_why()
    {
        await using var app = await ShellFixture.StartAsync("en-US");
        var vm = new SetupViewModel(new FakeInstallation(), app.Localization, _ => "x", (_, _) => { });

        vm.InstallPath = @"D:\";

        Assert.False(vm.InstallCommand.CanExecute(null));
        Assert.Equal("Cannot install directly into a drive root; choose a folder.", vm.PathError);
        vm.InstallPath = @"D:\Tools\Zelora Tune";
        Assert.True(vm.InstallCommand.CanExecute(null));
        Assert.Null(vm.PathError);
    }

    [AvaloniaFact]
    public async Task An_existing_installation_is_updated_in_its_own_folder()
    {
        await using var app = await ShellFixture.StartAsync("en-US");
        var existing = new InstalledCopy(@"E:\Programs\Zelora Tune\ZeloraTune.exe", "1.1.0");
        var vm = new SetupViewModel(new FakeInstallation(existing), app.Localization, _ => "x", (_, _) => { }, new FolderDialogs(@"C:\Other"));

        Assert.True(vm.IsUpdate);
        Assert.False(vm.CanChangePath);
        Assert.Equal(@"E:\Programs\Zelora Tune", vm.InstallPath);
        Assert.False(vm.BrowseCommand.CanExecute(null));
        Assert.Equal("Update 1.1.0 → 1.1.1", vm.InstallButtonText);
    }

    [AvaloniaFact]
    public async Task Portable_creates_the_data_folder_and_restarts_this_copy_in_the_chosen_theme()
    {
        await using var app = await ShellFixture.StartAsync("en-US");
        var data = Path.Combine(Path.GetTempPath(), "ZeloraTune.App.Tests", "portable-" + Guid.NewGuid().ToString("N"));
        var launched = new List<(string Exe, string Args)>();
        var vm = new SetupViewModel(new FakeInstallation(), app.Localization, _ => data, (exe, args) => launched.Add((exe, args)));
        try
        {
            vm.SelectedTheme = vm.ThemeOptions.Single(t => t.Theme == AppTheme.Nordic);
            vm.RunPortableCommand.Execute(null);

            Assert.True(Directory.Exists(data));
            Assert.Equal([(@"C:\Downloads\ZeloraTune.exe", "--theme=Nordic --language=system")], launched);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Choosing_a_language_switches_the_setup_screen_and_the_started_copy()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var launched = new List<(string Exe, string Args)>();
        var vm = new SetupViewModel(new FakeInstallation(), app.Localization, _ => throw new InvalidOperationException(), (exe, args) => launched.Add((exe, args)));

        Assert.Equal(["Sistem dilini kullan", "Deutsch", "English", "Français", "Italiano", "Türkçe"], vm.Languages.Select(l => l.Label));
        vm.SelectedLanguage = vm.Languages.Single(l => (string?)l.Value == "de-DE");
        await ShellTests.WaitUntilAsync(app, () => app.Localization.CurrentLanguage.CultureName == "de-DE");

        Assert.Equal("Installieren", vm.InstallButtonText);
        await vm.InstallCommand.ExecuteAsync(null);
        Assert.Equal("--theme=System --language=de-DE", Assert.Single(launched).Args);
    }

    [AvaloniaTheory]
    [InlineData("tr-TR", "Zelora Tune with AI uygulamasına hoş geldiniz", "Kurulum klasörü")]
    [InlineData("en-US", "Welcome to Zelora Tune with AI", "Installation folder")]
    [InlineData("de-DE", "Willkommen bei Zelora Tune with AI", "Installationsordner")]
    [InlineData("fr-FR", "Bienvenue dans Zelora Tune with AI", "Dossier d'installation")]
    [InlineData("it-IT", "Benvenuto in Zelora Tune with AI", "Cartella di installazione")]
    public async Task Setup_window_shows_folder_and_theme_choice(string culture, string welcome, string folderLabel)
    {
        await using var app = await ShellFixture.StartAsync(culture);
        var themes = app.Services.GetRequiredService<ThemeController>();
        var vm = new SetupViewModel(new FakeInstallation(), app.Localization, _ => "x", (_, _) => { }, null, themes.Preview);
        vm.SelectedTheme = vm.ThemeOptions.Single(t => t.Theme == AppTheme.SunsetOcean);
        var window = new SetupWindow { DataContext = vm };
        window.Show();
        ShellFixture.Pump();

        var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? string.Empty).ToList();
        Assert.Contains(welcome, texts);
        Assert.Contains(folderLabel, texts);
        Assert.Contains(app.Localization["Enums.AppTheme.SunsetOcean"], texts);
        Assert.DoesNotContain(texts, t => t.StartsWith("Setup.", StringComparison.Ordinal));
        Assert.Equal(AppTheme.SunsetOcean, themes.Current);

        var frame = window.CaptureRenderedFrame()!;
        var directory = Path.Combine(AppContext.BaseDirectory, "TestResults", "screenshots");
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, $"setup-{culture}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        window.Close();
    }

    [AvaloniaFact]
    public void Startup_messages_come_from_the_embedded_dictionaries()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("Systemvoraussetzungen", AppContent.Text("Startup.RequirementsTitle"));
            Assert.Contains("10.0.17763", AppContent.Text("Startup.WindowsTooOld", "10.0.17763"), StringComparison.Ordinal);

            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("ja-JP"); // unsupported → Turkish
            Assert.Equal("Sistem gereksinimleri", AppContent.Text("Startup.RequirementsTitle"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }
}
