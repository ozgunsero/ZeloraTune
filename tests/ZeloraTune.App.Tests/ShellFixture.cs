// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.Composition;
using ZeloraTune.App.Hosting;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Settings;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Platform.Windows.Junk;

namespace ZeloraTune.App.Tests;

/// <summary>
/// Boots the real composition root against a temp data folder and opens the main window headlessly.
/// Must be created and used on the Avalonia UI thread (inside [AvaloniaFact]).
/// </summary>
internal sealed class ShellFixture : IAsyncDisposable
{
    private readonly string _root;

    private ShellFixture(Action<IServiceCollection>? configure, string? root)
    {
        // Every data folder and every cleanable location points into the sandbox: UI tests never touch the real system.
        _root = root ?? Path.Combine(Path.GetTempPath(), "ZeloraTune.App.Tests", Guid.NewGuid().ToString("N"));
        Sandbox = JunkLocations.Sandbox(Path.Combine(_root, "system"));
        Services = AppServices.Build(services =>
        {
            var (roaming, local) = root is null
                ? (Path.Combine(_root, "roaming"), Path.Combine(_root, "local"))
                : (Path.Combine(_root, "AppData", "Roaming"), Path.Combine(_root, "AppData", "Local"));
            services.AddSingleton<IAppPaths>(new DefaultAppPaths(roaming, local, Path.Combine(AppContext.BaseDirectory, "Locales")));
            services.AddSingleton(Sandbox);
            services.AddSingleton<IDialogService>(Dialogs);
            services.AddSingleton<ZeloraTune.Core.Platform.IPlatformRestart>(Restart); // never restart the test machine
            services.AddSingleton<ZeloraTune.Core.Services.IUpdateService>(Updates); // never reach GitHub or run an installer
            configure?.Invoke(services);
        });
    }

    public ServiceProvider Services { get; }

    public JunkLocations Sandbox { get; }

    /// <summary>A scratch folder inside the sandbox, deleted with the fixture.</summary>
    public string Scratch => Path.Combine(_root, "scratch");

    /// <summary>The sandbox root.</summary>
    public string Root => _root;

    /// <summary>Answers every confirmation with "yes" and records the prompts.</summary>
    public TestDialogs Dialogs { get; } = new();

    /// <summary>Records restart requests instead of restarting the machine.</summary>
    public TestRestart Restart { get; } = new();

    public TestUpdates Updates { get; } = new();

    public MainWindow Window { get; private set; } = null!;

    public MainWindowViewModel Shell { get; private set; } = null!;

    public ISettingsService Settings => Services.GetRequiredService<ISettingsService>();

    public ILocalizationService Localization => Services.GetRequiredService<ILocalizationService>();

    /// <param name="language">UI language to start in.</param>
    /// <param name="theme">Theme to start in.</param>
    /// <param name="extraLocales">Test-only dictionaries (culture → JSON) dropped into the user locale folder.</param>
    /// <param name="configure">Extra service overrides (e.g. fake platform services).</param>
    /// <param name="root">Sandbox folder (default: a new folder under %TEMP%); deleted with the fixture.</param>
    public static async Task<ShellFixture> StartAsync(
        string language = "en-US",
        AppTheme theme = AppTheme.Dark,
        IReadOnlyDictionary<string, string>? extraLocales = null,
        Action<IServiceCollection>? configure = null,
        string? root = null)
    {
        var fixture = new ShellFixture(configure, root);
        if (extraLocales is not null)
        {
            var userLocales = fixture.Services.GetRequiredService<IAppPaths>().UserLocalesDirectory;
            Directory.CreateDirectory(userLocales);
            foreach (var (culture, json) in extraLocales)
                await File.WriteAllTextAsync(Path.Combine(userLocales, culture + ".json"), json);
        }

        var settings = fixture.Settings;
        await settings.LoadAsync();
        await settings.UpdateAsync(s =>
        {
            s.General.Language = language;
            s.General.Theme = theme;
        });
        await fixture.Services.GetRequiredService<LanguageSettingsSynchronizer>().StartAsync();

        App.Configure(fixture.Services, instance: null, startHidden: false);
        fixture.Services.GetRequiredService<ThemeController>().Start();

        fixture.Shell = fixture.Services.GetRequiredService<MainWindowViewModel>();
        fixture.Window = new MainWindow { DataContext = fixture.Shell, Width = 1280, Height = 820 };
        fixture.Window.Show();
        fixture.Shell.SetWindowVisible(true);
        Pump();
        return fixture;
    }

    /// <summary>Feeds the dashboard a deterministic snapshot instead of live telemetry.</summary>
    public void FeedDashboard()
    {
        var dashboard = Services.GetRequiredService<DashboardViewModel>();
        dashboard.Deactivate();
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        for (var i = 0; i < DashboardViewModel.HistoryLength; i++)
        {
            dashboard.Apply(new SystemSnapshot(
                DateTimeOffset.UtcNow,
                CpuPercent: 30 + 20 * Math.Sin(i / 6.0),
                MemoryTotalBytes: 32L << 30,
                MemoryUsedBytes: (long)((14.5 + Math.Cos(i / 9.0)) * (1L << 30)),
                Volumes:
                [
                    new VolumeUsage(system, 1000L << 30, 412L << 30, 7),
                    new VolumeUsage(@"D:\", 2000L << 30, 1550L << 30, 1),
                ])
            { GpuPercent = 76 + 8 * Math.Sin(i / 5.0) });
        }

        Pump();
    }

    public static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Writes the current frame to <c>TestResults/screenshots/{name}.png</c> and returns the path.</summary>
    public string Capture(string name)
    {
        Pump();
        var frame = Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        var directory = Path.Combine(AppContext.BaseDirectory, "TestResults", "screenshots");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".png");
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return path;
    }

    public IEnumerable<string> VisibleTexts() =>
        Window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? string.Empty);

    public async ValueTask DisposeAsync()
    {
        Window.Close();
        await Services.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class TestDialogs : IDialogService
{
    public List<string> Confirmations { get; } = [];

    /// <summary>The folder "picked" in folder dialogs (none by default).</summary>
    public string? FolderToPick { get; set; }

    public Task<string?> PickFolderAsync(string title) => Task.FromResult(FolderToPick);

    public Task<string?> PickOpenFileAsync(string title, string filterName, string pattern) => Task.FromResult<string?>(null);

    public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string filterName, string pattern) => Task.FromResult<string?>(null);

    public Task<bool> ConfirmAsync(string title, string message)
    {
        Confirmations.Add(message);
        return Task.FromResult(true);
    }

    public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;

    public Task ShowTextAsync(string title, string text) => Task.CompletedTask;
}

internal sealed class TestUpdates : ZeloraTune.Core.Services.IUpdateService
{
    public ZeloraTune.Core.Services.AvailableUpdate? Next { get; set; }

    public int Checks { get; private set; }

    public string? Started { get; private set; }

    public Task<ZeloraTune.Core.Services.AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        Checks++;
        return Task.FromResult(Next);
    }

    public Task<string> DownloadAsync(ZeloraTune.Core.Services.AvailableUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(@"C:\update.exe");

    public void StartInstall(string downloadedExecutable) => Started = downloadedExecutable;

    public void OpenReleasePage(ZeloraTune.Core.Services.AvailableUpdate update)
    {
    }
}

internal sealed class TestRestart : ZeloraTune.Core.Platform.IPlatformRestart
{
    public DateTimeOffset BootTimeUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(-1);

    public List<TimeSpan> Scheduled { get; } = [];

    public int Cancelled { get; private set; }

    public Task<bool> ScheduleAsync(TimeSpan delay, string message, CancellationToken cancellationToken = default)
    {
        Scheduled.Add(delay);
        return Task.FromResult(true);
    }

    public Task<bool> CancelAsync(CancellationToken cancellationToken = default)
    {
        Cancelled++;
        return Task.FromResult(true);
    }
}
