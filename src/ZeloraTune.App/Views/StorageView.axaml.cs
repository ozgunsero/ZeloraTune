// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Input;
using ZeloraTune.App.ViewModels.Storage;

namespace ZeloraTune.App.Views;

public partial class StorageView : UserControl
{
    public StorageView()
    {
        InitializeComponent();
    }

    /// <summary>Double-click a folder row to drill into it (files reveal in Explorer).</summary>
    private void OnChildDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ChildrenGrid.SelectedItem is StorageNodeViewModel node && DataContext is StorageViewModel page)
            page.OpenCommand.Execute(node);
    }
}
