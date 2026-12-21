// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace ZeloraTune.App.Views;

/// <summary>Themed tray context menu: opens next to the cursor, closes when it loses focus or on Escape.</summary>
public partial class TrayMenuWindow : Window
{
    public TrayMenuWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) => Close();
    }

    /// <summary>Shows the menu with its bottom-right corner at the cursor, kept inside the screen's work area.</summary>
    public void ShowAt(PixelPoint cursor)
    {
        var screen = Screens.ScreenFromPoint(cursor) ?? Screens.Primary;
        var scaling = screen?.Scaling ?? 1;
        var content = Content as Control;
        content?.Measure(Size.Infinity);
        var desired = content?.DesiredSize ?? new Size(250, 400);
        var width = (int)Math.Ceiling(desired.Width * scaling);
        var height = (int)Math.Ceiling(desired.Height * scaling);

        var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        var x = Math.Clamp(cursor.X - width, area.X, Math.Max(area.X, area.Right - width));
        var y = Math.Clamp(cursor.Y - height, area.Y, Math.Max(area.Y, area.Bottom - height));
        Position = new PixelPoint(x, y);
        Show();
        Activate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
            Close();
    }
}
