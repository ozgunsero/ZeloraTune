// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels;
using ZeloraTune.Core.Localization;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.App.Hosting;

/// <summary>One row of the tray menu (or a separator).</summary>
public sealed record TrayMenuEntry(string Label, Geometry? Icon, bool IsIconFilled, ICommand? Command, bool IsBold = false)
{
    public static TrayMenuEntry Separator { get; } = new(string.Empty, null, false, null);

    public bool IsSeparator => Command is null;

    public bool HasIcon => Icon is not null;

    public FontWeight Weight => IsBold ? FontWeight.SemiBold : FontWeight.Normal;
}

/// <summary>Content of the tray menu, built fresh (current language) each time it opens.</summary>
public sealed record TrayMenu(string Title, IReadOnlyList<TrayMenuEntry> Entries);

/// <summary>
/// Notification-area icon on Linux: a StatusNotifierItem over D-Bus (Avalonia's <see cref="TrayIcon"/>), shown by
/// KDE Plasma, Cinnamon, MATE, Xfce, Budgie, Ubuntu's GNOME (AppIndicator extension) and Waybar. Its menu is the
/// desktop's own native menu. Vanilla GNOME (Fedora) has no tray without an extension: then <see cref="CanHide"/> is
/// <c>false</c> and closing the window really closes it, so the app can never become unreachable.
/// </summary>
public sealed class TrayController : IDisposable
{
    /// <summary>Pages offered in the menu, in sidebar order. Linux has no Registry page.</summary>
    public static IReadOnlyList<(string Key, string Icon)> Pages { get; } =
    [
        ("Dashboard", IconData.Dashboard), ("Storage", IconData.Storage), ("Junk", IconData.Junk), ("Duplicates", IconData.Duplicates),
        ("Smart", IconData.Smart), ("Performance", IconData.Performance), ("Uninstaller", IconData.Uninstaller), ("Safety", IconData.Safety),
    ];

    private readonly ILocalizationService _localization;
    private readonly Lazy<bool> _hostAvailable = new(DetectHost);
    private TrayIcon? _icon;
    private Application? _app;
    private Action<string?>? _showPage;
    private Action? _exit;

    public TrayController(ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);
        _localization = localization;
    }

    /// <summary>A tray host is running, so hiding the window to the tray is safe.</summary>
    public bool CanHide => _icon is not null && _hostAvailable.Value;

    public void Start(Application app, Action<string?> showPage, Action exit)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
        _showPage = showPage;
        _exit = exit;
        if (!_hostAvailable.Value)
            return;

        using var stream = AssetLoader.Open(new Uri("avares://ZeloraTune/Assets/logo.png"));
        _icon = new TrayIcon
        {
            Icon = new WindowIcon(stream),
            ToolTipText = _localization["App.Title"],
            Menu = BuildNativeMenu(),
            IsVisible = true,
        };
        _icon.Clicked += (_, _) => showPage(null);
        TrayIcon.SetIcons(app, [_icon]);
        _localization.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The menu as it would open now (current language).</summary>
    public TrayMenu BuildMenu()
    {
        var entries = new List<TrayMenuEntry>
        {
            new(_localization["Tray.Open"], null, false, Run(() => _showPage?.Invoke(null)), IsBold: true),
            TrayMenuEntry.Separator,
        };
        foreach (var (key, icon) in Pages)
            entries.Add(new(_localization[$"Nav.{key}"], StreamGeometry.Parse(icon), IconData.IsFilled(icon), Run(() => _showPage?.Invoke(key))));
        entries.Add(TrayMenuEntry.Separator);
        entries.Add(new(_localization["Nav.Settings"], StreamGeometry.Parse(IconData.Settings), IconData.IsFilled(IconData.Settings), Run(() => _showPage?.Invoke("Settings"))));
        entries.Add(TrayMenuEntry.Separator);
        entries.Add(new(_localization["Tray.Exit"], null, false, Run(() => _exit?.Invoke())));
        return new TrayMenu(_localization["App.Title"], entries);
    }

    private NativeMenu BuildNativeMenu()
    {
        var menu = new NativeMenu();
        foreach (var entry in BuildMenu().Entries)
            menu.Items.Add(entry.IsSeparator ? new NativeMenuItemSeparator() : new NativeMenuItem(entry.Label) { Command = entry.Command });
        return menu;
    }

    private static RelayCommand Run(Action action) => new(action);

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_icon is null)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _icon.ToolTipText = _localization["App.Title"];
            _icon.Menu = BuildNativeMenu();
        });
    }

    /// <summary>A StatusNotifierWatcher on the session bus means some panel shows tray icons.</summary>
    private static bool DetectHost()
    {
        if (Environment.GetEnvironmentVariable("ZELORATUNE_NO_TRAY") == "1")
            return false;
        try
        {
            var result = LinuxTool.Exists("busctl")
                ? LinuxTool.RunAsync("busctl", ["--user", "status", "org.kde.StatusNotifierWatcher"], TimeSpan.FromSeconds(3)).GetAwaiter().GetResult()
                : null;
            return result?.Succeeded == true;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        if (_icon is not null)
        {
            _icon.IsVisible = false;
            _icon.Dispose();
            if (_app is not null)
                TrayIcon.SetIcons(_app, []);
        }

        _icon = null;
    }
}
