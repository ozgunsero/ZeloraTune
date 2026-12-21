// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;

namespace ZeloraTune.App.Views;

public partial class FilterBarView : UserControl
{
    /// <summary>Below this width the search box gets its own row (it would otherwise be squeezed under the buttons).</summary>
    private const double CompactWidth = 600;

    private bool? _compact;

    public FilterBarView()
    {
        InitializeComponent();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // Without a search box (e.g. next to a page's own search) one row always fits.
        ApplyLayout(SearchBox.IsVisible && e.NewSize.Width < CompactWidth);
    }

    private void ApplyLayout(bool compact)
    {
        if (_compact == compact)
            return;
        _compact = compact;

        // Compact: [search ───────────────] / [result …… filters · sort · direction · clear]
        var row = compact ? 1 : 0;
        Grid.SetColumnSpan(SearchBox, compact ? 5 : 1);
        Grid.SetRow(LeadingResult, row);
        foreach (var control in new Control[] { FiltersButton, SortBox, DirectionButton, TrailingPanel })
            Grid.SetRow(control, row);
        Layout.RowSpacing = compact ? 8 : 0;
    }
}
