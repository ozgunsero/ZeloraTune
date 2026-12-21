// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Input;

namespace ZeloraTune.App.Views.Dialogs;

/// <summary>Minimal themed message / confirmation / long-text dialog. Returns <c>true</c> for the primary button.</summary>
public partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
    }

    public DialogWindow(string title, string text, bool isLongText, string primaryText, string? secondaryText)
        : this()
    {
        Title = title;
        TitleText.Text = title;

        if (isLongText)
        {
            LongText.Text = text;
            LongTextHost.IsVisible = true;
            MessageText.IsVisible = false;
            CanResize = true;
        }
        else
        {
            MessageText.Text = text;
        }

        PrimaryButton.Content = primaryText;
        PrimaryButton.Click += (_, _) => Close(true);

        if (secondaryText is null)
        {
            SecondaryButton.IsVisible = false;
        }
        else
        {
            SecondaryButton.Content = secondaryText;
            SecondaryButton.IsCancel = true;
            SecondaryButton.Click += (_, _) => Close(false);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
            Close(false);
    }
}
