// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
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
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Safety;
using ZeloraTune.Platform.Windows.Services;
using ZeloraTune.Platform.Windows.Setup;

namespace ZeloraTune.App;

/// <summary>
/// One executable, several roles: the app itself, its installer (first run, <c>--install</c>), its uninstaller
/// (<c>--uninstall</c>, used by "Apps &amp; features"), a portable app (<c>ZeloraTune.Data</c> next to it or
/// <c>--portable</c>) and the headless scheduled cleaner (<c>--scheduled-clean</c>, <c>--low-disk-check</c>).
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

    [STAThread]
    public static int Main(string[] args)
    {
        // 1. Requirements. Everything else the app needs (.NET runtime, graphics libraries) is inside the executable.
        if (!SecureStartup.MeetsRequirements(out var windowsVersion))
        {
            ShowStartupMessage("Startup.RequirementsTitle", "Startup.WindowsTooOld", error: true, windowsVersion);
            return 1;
        }

        // 2. The admin-only data folder, then native code only from there (see SecureStartup).
        try
        {
            SecureStartup.EnsureProtectedRoot();
        }
        catch (Exception ex) when (ex is UntrustedDirectoryException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            ShowStartupMessage("Startup.ErrorTitle", "Startup.UntrustedDataFolder", error: true, SecureStartup.ProtectedRoot);
            return 1;
        }

        // A program registered as a Windows service runs through this host (no window, no relaunch: the service's
        // environment already points the runtime at the protected folder).
        if (Value(args, ApplicationServiceHost.ArgumentPrefix) is { } hostedService)
            return ApplicationServiceHost.Run(hostedService);

        var scheduled = Has(args, ScheduledCleanArgument);
        var lowDisk = Has(args, LowDiskCheckArgument);
        var uninstall = Has(args, WindowsInstallation.UninstallArgument);
        var install = Has(args, InstallArgument);
        var headless = scheduled || lowDisk || uninstall || install;
        if (SecureStartup.RelaunchWithProtectedExtraction(args, waitForExit: headless) is { } exitCode)
            return exitCode;

        AppContent.Prepare();

        // 3. Headless roles.
        if (scheduled || lowDisk)
            return RunScheduled(lowDiskCheckOnly: !scheduled);
        if (uninstall)
            return RunUninstall(quiet: Has(args, WindowsInstallation.QuietArgument));
        if (install)
        {
            // Started by the in-app updater: the running old version must exit before its files are replaced.
            WaitForUpdaterParent(Value(args, WindowsUpdateHost.WaitForPidPrefix));
            return RunInstall(desktopShortcut: Has(args, DesktopShortcutArgument), Value(args, InstallDirectoryPrefix), Has(args, WindowsUpdateHost.LaunchArgument));
        }

        // 4. Interactive: installed, portable, or first run of a downloaded copy (→ setup screen).
        var executable = WindowsInstallation.CurrentExecutable;
        if (Has(args, PortableArgument))
            Directory.CreateDirectory(WindowsInstallation.PortableDataDirectoryFor(executable));
        var mode = SecureStartup.IsSingleFileBundle ? WindowsInstallation.Detect(executable) : InstallationMode.Installed;
        if (mode is null)
            return RunSetup(args);

        using var instance = SingleInstanceGuard.TryAcquire();
        if (instance is null)
        {
            // Another instance owns the UI; it has been asked to come to the foreground.
            return 0;
        }

        using var services = BuildServices(mode.Value);

        // Settings and the UI language are ready before the first window is created, so no
        // control ever renders raw keys. There is no synchronization context yet, so blocking is safe.
        var settings = services.GetRequiredService<ISettingsService>();
        settings.LoadAsync().GetAwaiter().GetResult();
        // Theme chosen on the setup screen (first start after installing / going portable).
        if (Value(args, ViewModels.Setup.SetupViewModel.ThemeArgumentPrefix) is { } themeName && Enum.TryParse<AppTheme>(themeName, ignoreCase: true, out var theme))
            settings.UpdateAsync(s => s.General.Theme = theme).GetAwaiter().GetResult();
        // …and the language chosen there ("system" = follow Windows).
        if (Value(args, ViewModels.Setup.SetupViewModel.LanguageArgumentPrefix) is { } language)
        {
            var culture = string.Equals(language, ViewModels.Setup.SetupViewModel.SystemLanguageValue, StringComparison.OrdinalIgnoreCase) ? null : language;
            settings.UpdateAsync(s => s.General.Language = culture).GetAwaiter().GetResult();
        }
        services.GetRequiredService<LanguageSettingsSynchronizer>().StartAsync().GetAwaiter().GetResult();
        ApplyCulture(services);

        App.Configure(
            services,
            instance,
            startHidden: Has(args, MinimizedArgument) || settings.Current.General.StartMinimizedToTray);

        return BuildAvaloniaApp(settings.Current.General.HardwareAcceleration)
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Data folders for the mode: the user profile when installed, next to the executable when portable.</summary>
    internal static IAppPaths PathsFor(InstallationMode mode)
    {
        if (mode == InstallationMode.Portable)
        {
            var data = WindowsInstallation.PortableDataDirectoryFor(WindowsInstallation.CurrentExecutable);
            return new DefaultAppPaths(data, Path.Combine(data, "Local"), AppContent.LocalesDirectory, SecureStartup.ProtectedRoot);
        }

        // Installed: settings, history and user locale overrides live in a per-user folder inside the admin-only data
        // root. The elevated process must never write to (or trust) %APPDATA%, which non-elevated processes control.
        var userData = LegacyUserData.UserDataDirectory(SecureStartup.ProtectedRoot);
        return new DefaultAppPaths(userData, Path.Combine(userData, "Local"), AppContent.LocalesDirectory, SecureStartup.ProtectedRoot);
    }

    /// <summary>Pre-1.7.0.3 per-user data folder (<c>%APPDATA%\ZeloraTune</c>): read once for migration, never written.</summary>
    private static string LegacyDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), DefaultAppPaths.AppFolderName);

    private static ServiceProvider BuildServices(InstallationMode mode)
    {
        var paths = PathsFor(mode);
        if (mode == InstallationMode.Installed)
            LegacyUserData.Migrate(LegacyDataDirectory, paths.DataDirectory);
        return AppServices.Build(s => s.AddSingleton(paths));
    }

    private static int RunScheduled(bool lowDiskCheckOnly)
    {
        // Scheduled tasks are only registered for an installed (admin-protected) copy.
        using var services = BuildServices(InstallationMode.Installed);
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

    /// <summary>Started by "Apps &amp; features" (or <c>--uninstall --quiet</c> for scripted removal).</summary>
    private static int RunUninstall(bool quiet)
    {
        using var services = BuildServices(InstallationMode.Installed);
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

        services.GetRequiredService<IPlatformInstallation>().UninstallAsync(removeData).GetAwaiter().GetResult();
        if (!quiet)
            NativeDialogs.ShowInfo(title, loc["Setup.Uninstalled"]);
        return 0;
    }

    /// <summary>
    /// Silent install for scripted deployment: <c>ZeloraTune.exe --install [--install-dir=…] [--desktop-shortcut]</c>.
    /// A running installed copy is closed first and, when it was open in this session (or with <c>--launch</c>), the
    /// new version is started afterwards.
    /// </summary>
    private static int RunInstall(bool desktopShortcut, string? directory, bool launch = false)
    {
        using var services = BuildServices(InstallationMode.Installed);
        try
        {
            var installation = services.GetRequiredService<IPlatformInstallation>();
            // A copy open in this session is closed by the install (see RunningCopies) and opened again afterwards.
            launch |= installation.FindInstalled() is { } existing && RunningCopies.AnyRunningInThisSession(existing.ExecutablePath);
            var installed = installation.InstallAsync(new InstallOptions(directory ?? installation.DefaultInstallDirectory, desktopShortcut)).GetAwaiter().GetResult();
            if (launch)
                Process.Start(new ProcessStartInfo(installed) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(installed) })?.Dispose();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LogInstallFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Program)), ex);
            return 1;
        }
    }

    /// <summary>Waits (up to two minutes) for the process that started the update to exit.</summary>
    private static void WaitForUpdaterParent(string? pid)
    {
        if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return;
        try
        {
            using var parent = Process.GetProcessById(id);
            parent.WaitForExit(TimeSpan.FromMinutes(2));
        }
        catch (ArgumentException)
        {
            // already gone
        }
    }

    /// <summary>First run of a downloaded copy: let the user choose between installing and running portable.</summary>
    private static int RunSetup(string[] args)
    {
        using var services = BuildServices(InstallationMode.Installed);
        // No settings are loaded or created here: the choice decides where they will live.
        services.GetRequiredService<ILocalizationService>().InitializeAsync(null).GetAwaiter().GetResult();
        ApplyCulture(services);
        App.ConfigureSetup(services);
        return BuildAvaloniaApp(hardwareAcceleration: true)
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>A localized message box from the embedded dictionaries, before (or without) any services.</summary>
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

    /// <summary>Value of a <c>--name=value</c> argument, or <c>null</c>.</summary>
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

    private static AppBuilder BuildAvaloniaApp(bool hardwareAcceleration) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new Win32PlatformOptions
            {
                RenderingMode = hardwareAcceleration
                    ? [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
                    : [Win32RenderingMode.Software],
            })
            .LogToTrace();
}
