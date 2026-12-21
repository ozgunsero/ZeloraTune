// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels;
using ZeloraTune.App.Views;
using ZeloraTune.Core.Localization;
using ZeloraTune.Platform.Windows.Common;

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
/// <param name="Title">App name shown in the header.</param>
/// <param name="Entries">The links below the header.</param>
/// <param name="OpenCommand">The header itself is a link: it opens the app window.</param>
/// <param name="OpenHint">Tooltip and accessible name of the header link.</param>
public sealed record TrayMenu(string Title, IReadOnlyList<TrayMenuEntry> Entries, ICommand? OpenCommand = null, string? OpenHint = null);

/// <summary>
/// Notification-area icon. Left click opens the app; right click opens a menu drawn by the app itself — not the
/// unthemeable native menu — so it follows the selected theme: open, every page, Settings, exit.
/// </summary>
public sealed class TrayController : IDisposable
{
    /// <summary>Pages offered in the menu, in sidebar order (keys of the shell's navigation items).</summary>
    public static IReadOnlyList<(string Key, string Icon)> Pages { get; } =
    [
        ("Dashboard", IconData.Dashboard), ("Storage", IconData.Storage), ("DiskDoctor", IconData.DiskDoctor), ("Junk", IconData.Junk), ("Registry", IconData.Registry), ("Duplicates", IconData.Duplicates),
        ("Smart", IconData.Smart), ("Performance", IconData.Performance), ("Debloat", IconData.Debloater), ("Uninstaller", IconData.Uninstaller), ("Safety", IconData.Safety),
    ];

    private readonly ILocalizationService _localization;
    private NotifyIcon? _icon;
    private TrayMenuWindow? _menu;
    private Action<string?>? _showPage;
    private Action? _exit;

    public TrayController(ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);
        _localization = localization;
    }

    /// <param name="app">The application (unused by the Win32 icon; kept for symmetry with other hosts).</param>
    /// <param name="showPage">Shows the window; <c>null</c> = default page, otherwise the page key to open.</param>
    /// <param name="exit">Exits the app.</param>
    public void Start(Application app, Action<string?> showPage, Action exit)
    {
        ArgumentNullException.ThrowIfNull(app);
        _showPage = showPage;
        _exit = exit;

        using var stream = AssetLoader.Open(new Uri("avares://ZeloraTune/Assets/zeloratune.ico"));
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        _icon = new NotifyIcon(buffer.ToArray(), _localization["App.Title"]);
        _icon.Click += (_, _) => showPage(null);
        _icon.RightClick += (_, point) => OpenMenu(new PixelPoint(point.X, point.Y));
        _localization.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The notification area is always there on Windows, so hiding the window to it is always safe.</summary>
    public bool CanHide { get; } = true;

    /// <summary>The menu as it would open now (current language).</summary>
    public TrayMenu BuildMenu()
    {
        var entries = new List<TrayMenuEntry>();
        foreach (var (key, icon) in Pages)
            entries.Add(new(_localization[$"Nav.{key}"], StreamGeometry.Parse(icon), IconData.IsFilled(icon), Run(() => _showPage?.Invoke(key))));
        entries.Add(TrayMenuEntry.Separator);
        entries.Add(new(_localization["Nav.Settings"], StreamGeometry.Parse(IconData.Settings), IconData.IsFilled(IconData.Settings), Run(() => _showPage?.Invoke("Settings"))));
        entries.Add(TrayMenuEntry.Separator);
        entries.Add(new(_localization["Tray.Exit"], null, false, Run(() => _exit?.Invoke())));
        return new TrayMenu(_localization["App.Title"], entries, Run(() => _showPage?.Invoke(null)), _localization["Tray.Open"]);
    }

    private RelayCommand Run(Action action) => new(() =>
    {
        _menu?.Close();
        action();
    });

    private void OpenMenu(PixelPoint cursor)
    {
        _menu?.Close();
        _menu = new TrayMenuWindow { DataContext = BuildMenu() };
        _menu.Closed += (sender, _) =>
        {
            if (ReferenceEquals(sender, _menu))
                _menu = null;
        };
        _menu.ShowAt(cursor);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_icon is not null)
            _icon.Tooltip = _localization["App.Title"];
    }

    public void Dispose()
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        _menu?.Close();
        _icon?.Dispose();
        _icon = null;
    }
}
