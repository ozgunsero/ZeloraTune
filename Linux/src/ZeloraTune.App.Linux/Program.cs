// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ZeloraTune.App.Composition;
using ZeloraTune.App.Hosting;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.Junk;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Setup;

namespace ZeloraTune.App;

/// <summary>
/// One executable, several roles — as on Windows: the app, its per-user installer (first run of the download,
/// <c>--install</c>), its uninstaller (<c>--uninstall</c>), a portable app (<c>ZeloraTune.Data</c> next to it or
/// <c>--portable</c>), the headless cleaner of the systemd timers (<c>--scheduled-clean</c>, <c>--low-disk-check</c>)
/// and <c>--diagnose</c>, which prints what every platform service sees (used by the distribution test containers).
/// </summary>
internal static partial class Program
{
    public const string MinimizedArgument = "--minimized";
    public const string ScheduledCleanArgument = "--scheduled-clean";
    public const string LowDiskCheckArgument = "--low-disk-check";
    public const string InstallArgument = "--install";
    public const string PortableArgument = "--portable";
    public const string DesktopShortcutArgument = "--desktop-shortcut";
    public const string InstallDirectoryPrefix = "--install-dir=";
    public const string DiagnoseArgument = "--diagnose";

    [STAThread]
    public static int Main(string[] args)
    {
        var scheduled = Has(args, ScheduledCleanArgument);
        var lowDisk = Has(args, LowDiskCheckArgument);
        var uninstall = Has(args, LinuxInstallation.UninstallArgument);
        var install = Has(args, InstallArgument);
        var diagnose = Has(args, DiagnoseArgument);
        var headless = scheduled || lowDisk || uninstall || install || diagnose;

        // 1. Requirements: the window needs an X11 or Wayland session.
        if (!headless && !SecureStartup.HasDisplay)
        {
            Console.Error.WriteLine(AppContent.Text("Linux.NoDisplay"));
            return 1;
        }

        // 2. The private data folder.
        try
        {
            SecureStartup.EnsureProtectedRoot();
        }
        catch (Exception ex) when (ex is UntrustedDirectoryException or UnauthorizedAccessException or IOException)
        {
            ShowStartupMessage("Startup.ErrorTitle", "Startup.UntrustedDataFolder", error: true, SecureStartup.ProtectedRoot);
            return 1;
        }

        AppContent.Prepare();

        // 3. Headless roles.
        if (diagnose)
            return Diagnostics.Run(BuildServices(InstallationMode.Installed, console: false));
        if (scheduled || lowDisk)
            return RunScheduled(lowDiskCheckOnly: !scheduled);
        if (uninstall)
            return RunUninstall(quiet: Has(args, LinuxInstallation.QuietArgument));
        if (install)
            return RunInstall(desktopShortcut: Has(args, DesktopShortcutArgument), Value(args, InstallDirectoryPrefix));

        // 4. Interactive: installed, portable, or first run of a downloaded copy (→ setup screen).
        var executable = LinuxInstallation.CurrentExecutable;
        if (Has(args, PortableArgument))
            Directory.CreateDirectory(LinuxInstallation.PortableDataDirectoryFor(executable));
        var mode = SecureStartup.IsSingleFileBundle ? LinuxInstallation.Detect(executable) : InstallationMode.Installed;
        if (mode is null)
            return RunSetup(args);

        using var instance = SingleInstanceGuard.TryAcquire();
        if (instance is null)
            return 0; // the running instance has been asked to come to the front

        using var services = BuildServices(mode.Value);
        var settings = services.GetRequiredService<ISettingsService>();
        settings.LoadAsync().GetAwaiter().GetResult();
        if (Value(args, ViewModels.Setup.SetupViewModel.ThemeArgumentPrefix) is { } themeName && Enum.TryParse<AppTheme>(themeName, ignoreCase: true, out var theme))
            settings.UpdateAsync(s => s.General.Theme = theme).GetAwaiter().GetResult();
        if (Value(args, ViewModels.Setup.SetupViewModel.LanguageArgumentPrefix) is { } language)
        {
            var culture = string.Equals(language, ViewModels.Setup.SetupViewModel.SystemLanguageValue, StringComparison.OrdinalIgnoreCase) ? null : language;
            settings.UpdateAsync(s => s.General.Language = culture).GetAwaiter().GetResult();
        }

        services.GetRequiredService<LanguageSettingsSynchronizer>().StartAsync().GetAwaiter().GetResult();
        ApplyCulture(services);

        App.Configure(services, instance, startHidden: Has(args, MinimizedArgument) || settings.Current.General.StartMinimizedToTray);
        return BuildAvaloniaApp(settings.Current.General.HardwareAcceleration)
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>
    /// Installed: <c>~/.config/ZeloraTune</c> (settings, translations) and <c>~/.local/share/ZeloraTune</c> (logs),
    /// the XDG locations every Linux app uses. Portable: next to the executable.
    /// </summary>
    internal static IAppPaths PathsFor(InstallationMode mode)
    {
        if (mode == InstallationMode.Portable)
        {
            var data = LinuxInstallation.PortableDataDirectoryFor(LinuxInstallation.CurrentExecutable);
            return new DefaultAppPaths(data, Path.Combine(data, "Local"), AppContent.LocalesDirectory, SecureStartup.ProtectedRoot);
        }

        var xdg = XdgDirectories.Current;
        return new DefaultAppPaths(
            Path.Combine(xdg.Config, DefaultAppPaths.AppFolderName),
            Path.Combine(xdg.Data, DefaultAppPaths.AppFolderName),
            AppContent.LocalesDirectory,
            SecureStartup.ProtectedRoot);
    }

    private static ServiceProvider BuildServices(InstallationMode mode, bool console = false)
    {
        var paths = PathsFor(mode);
        return AppServices.Build(s => s.AddSingleton(paths), console);
    }

    private static int RunScheduled(bool lowDiskCheckOnly)
    {
        using var services = BuildServices(InstallationMode.Installed, console: true);
        services.GetRequiredService<ISettingsService>().LoadAsync().GetAwaiter().GetResult();
        services.GetRequiredService<LanguageSettingsSynchronizer>().StartAsync().GetAwaiter().GetResult();
        try
        {
            services.GetRequiredService<ScheduledCleanupRunner>().RunAsync(lowDiskCheckOnly).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogScheduledFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Program)), ex);
            return 1;
        }
    }

    private static int RunUninstall(bool quiet)
    {
        using var services = BuildServices(InstallationMode.Installed, console: true);
        services.GetRequiredService<ISettingsService>().LoadAsync().GetAwaiter().GetResult();
        services.GetRequiredService<LanguageSettingsSynchronizer>().StartAsync().GetAwaiter().GetResult();
        var loc = services.GetRequiredService<ILocalizationService>();
        var title = loc["App.Title"];

        using var instance = SingleInstanceGuard.TryAcquire();
        if (instance is null)
        {
            if (!quiet)
                NativeDialogs.ShowWarning(title, loc["Setup.CloseRunningApp"]);
            return 1;
        }

        if (!quiet && !NativeDialogs.AskYesNo(title, loc["Setup.UninstallConfirm"]))
            return 0;
        var removeData = !quiet && NativeDialogs.AskYesNo(title, loc["Setup.UninstallRemoveData"]);
        try
        {
            services.GetRequiredService<IPlatformInstallation>().UninstallAsync(removeData).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogInstallFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Program)), ex);
            return 1;
        }

        if (!quiet)
            NativeDialogs.ShowInfo(title, loc["Setup.Uninstalled"]);
        return 0;
    }

    /// <summary>Scripted per-user install: <c>ZeloraTune --install [--install-dir=…] [--desktop-shortcut]</c>.</summary>
    private static int RunInstall(bool desktopShortcut, string? directory)
    {
        using var services = BuildServices(InstallationMode.Installed, console: true);
        try
        {
            var installation = services.GetRequiredService<IPlatformInstallation>();
            var exe = installation.InstallAsync(new InstallOptions(directory ?? installation.DefaultInstallDirectory, desktopShortcut)).GetAwaiter().GetResult();
            Console.WriteLine(exe);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LogInstallFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Program)), ex);
            return 1;
        }
    }

    private static int RunSetup(string[] args)
    {
        using var services = BuildServices(InstallationMode.Installed);
        services.GetRequiredService<ILocalizationService>().InitializeAsync(null).GetAwaiter().GetResult();
        ApplyCulture(services);
        App.ConfigureSetup(services);
        return BuildAvaloniaApp(hardwareAcceleration: true)
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    private static void ShowStartupMessage(string titleKey, string messageKey, bool error, params object[] args)
    {
        var title = AppContent.Text(titleKey);
        var text = AppContent.Text(messageKey, args);
        if (error)
            NativeDialogs.ShowError(title, text);
        else
            NativeDialogs.ShowInfo(title, text);
    }

    private static void ApplyCulture(IServiceProvider services)
    {
        var culture = services.GetRequiredService<ILocalizationService>().CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    private static bool Has(string[] args, string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    private static string? Value(string[] args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) is { } arg && arg.Length > prefix.Length
            ? arg[prefix.Length..].Trim('"')
            : null;

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled cleanup failed.")]
    private static partial void LogScheduledFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Installation failed.")]
    private static partial void LogInstallFailed(ILogger logger, Exception exception);

    /// <summary>Used by the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(hardwareAcceleration: true);

    private static AppBuilder BuildAvaloniaApp(bool hardwareAcceleration)
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        // Software rendering when the user turned GPU rendering off (or for broken drivers / VMs without 3D).
        return hardwareAcceleration
            ? builder
            : builder.With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] });
    }
}
