// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ZeloraTune.App.Controls;

/// <summary>One rectangle of the treemap.</summary>
/// <param name="Label">Primary text.</param>
/// <param name="Detail">Secondary text (formatted size).</param>
/// <param name="Size">Area weight.</param>
/// <param name="Kind">0 = folder, 1 = file, 2 = grouped small files — drives the color family.</param>
/// <param name="Tag">Passed to <see cref="Treemap.ItemCommand"/> on click.</param>
public sealed record TreemapItem(string Label, string Detail, double Size, int Kind, object? Tag);

/// <summary>
/// Squarified treemap (Bruls, Huizing &amp; van Wijk) of one level. Layout runs only when items or size change;
/// rendering is a flat list of rounded rectangles, so hovering and resizing stay smooth.
/// </summary>
public sealed class Treemap : Control
{
    public static readonly StyledProperty<IReadOnlyList<TreemapItem>?> ItemsProperty =
        AvaloniaProperty.Register<Treemap, IReadOnlyList<TreemapItem>?>(nameof(Items));

    public static readonly StyledProperty<ICommand?> ItemCommandProperty =
        AvaloniaProperty.Register<Treemap, ICommand?>(nameof(ItemCommand));

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<Treemap, IBrush?>(nameof(LabelBrush), Brushes.White);

    private static readonly Color[] FolderPalette =
    [
        Color.Parse("#0E7490"), Color.Parse("#0F766E"), Color.Parse("#1D4ED8"), Color.Parse("#6D28D9"),
        Color.Parse("#0369A1"), Color.Parse("#047857"), Color.Parse("#4338CA"), Color.Parse("#7E22CE"),
    ];

    private static readonly Color FileColor = Color.Parse("#B45309");
    private static readonly Color GroupColor = Color.Parse("#475569");
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private List<(Rect Rect, TreemapItem Item, int Index)> _layout = [];
    private Size _layoutSize;
    private int _hover = -1;

    static Treemap()
    {
        AffectsRender<Treemap>(ItemsProperty, LabelBrushProperty);
        ItemsProperty.Changed.AddClassHandler<Treemap>((t, _) => t.InvalidateLayoutCache());
    }

    public Treemap()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public IReadOnlyList<TreemapItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public ICommand? ItemCommand
    {
        get => GetValue(ItemCommandProperty);
        set => SetValue(ItemCommandProperty, value);
    }

    public IBrush? LabelBrush
    {
        get => GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        EnsureLayout();
        for (var i = 0; i < _layout.Count; i++)
        {
            var (rect, item, index) = _layout[i];
            var inner = rect.Deflate(1.5);
            if (inner.Width < 1 || inner.Height < 1)
                continue;

            var color = item.Kind switch
            {
                1 => FileColor,
                2 => GroupColor,
                _ => FolderPalette[index % FolderPalette.Length],
            };
            var brush = new SolidColorBrush(color, i == _hover ? 1.0 : 0.82);
            context.DrawRectangle(brush, null, new RoundedRect(inner, 6));

            if (inner.Width < 56 || inner.Height < 30)
                continue;

            using (context.PushClip(inner.Deflate(6)))
            {
                var label = Text(item.Label, 13, inner.Width - 14);
                context.DrawText(label, inner.TopLeft + new Point(8, 6));
                if (inner.Height >= 48)
                    context.DrawText(Text(item.Detail, 11.5, inner.Width - 14, 0.75), inner.TopLeft + new Point(8, 8 + label.Height));
            }
        }
    }

    private FormattedText Text(string text, double size, double maxWidth, double opacity = 1)
    {
        var brush = LabelBrush is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, opacity) : LabelBrush;
        return new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, size, brush)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var hit = HitTest(e.GetPosition(this));
        if (hit == _hover)
            return;
        _hover = hit;
        ToolTip.SetTip(this, hit >= 0 ? $"{_layout[hit].Item.Label}\n{_layout[hit].Item.Detail}" : null);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = -1;
        ToolTip.SetTip(this, null);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        var hit = HitTest(e.GetPosition(this));
        if (hit < 0)
            return;
        var tag = _layout[hit].Item.Tag;
        if (ItemCommand?.CanExecute(tag) == true)
            ItemCommand.Execute(tag);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateLayoutCache();
    }

    private int HitTest(Point point)
    {
        for (var i = 0; i < _layout.Count; i++)
        {
            if (_layout[i].Rect.Contains(point))
                return i;
        }

        return -1;
    }

    private void InvalidateLayoutCache()
    {
        _layoutSize = default;
        _hover = -1;
        InvalidateVisual();
    }

    private void EnsureLayout()
    {
        var size = Bounds.Size;
        if (size == _layoutSize)
            return;
        _layoutSize = size;
        _layout = [];
        var items = Items;
        if (items is null || items.Count == 0 || size.Width < 2 || size.Height < 2)
            return;

        var weighted = items.Select((item, index) => (item, index)).Where(x => x.item.Size > 0).OrderByDescending(x => x.item.Size).ToList();
        var total = weighted.Sum(x => x.item.Size);
        if (total <= 0)
            return;

        // Normalize weights to areas.
        var area = size.Width * size.Height;
        var areas = weighted.Select(x => x.item.Size / total * area).ToList();
        Squarify(weighted, areas, 0, new Rect(size));
    }

    private void Squarify(List<(TreemapItem Item, int Index)> items, List<double> areas, int start, Rect bounds)
    {
        while (start < items.Count)
        {
            var shortSide = Math.Min(bounds.Width, bounds.Height);
            if (shortSide <= 0)
                return;

            // Grow the row while the worst aspect ratio improves.
            var end = start + 1;
            var rowSum = areas[start];
            var worst = WorstRatio(areas, start, end, rowSum, shortSide);
            while (end < items.Count)
            {
                var candidateSum = rowSum + areas[end];
                var candidate = WorstRatio(areas, start, end + 1, candidateSum, shortSide);
                if (candidate > worst)
                    break;
                rowSum = candidateSum;
                worst = candidate;
                end++;
            }

            // Lay the row along the short side.
            var horizontal = bounds.Width >= bounds.Height;
            var thickness = rowSum / shortSide;
            var offset = 0d;
            for (var i = start; i < end; i++)
            {
                var length = areas[i] / thickness;
                var rect = horizontal
                    ? new Rect(bounds.X, bounds.Y + offset, thickness, length)
                    : new Rect(bounds.X + offset, bounds.Y, length, thickness);
                _layout.Add((rect, items[i].Item, items[i].Index));
                offset += length;
            }

            bounds = horizontal
                ? new Rect(bounds.X + thickness, bounds.Y, Math.Max(0, bounds.Width - thickness), bounds.Height)
                : new Rect(bounds.X, bounds.Y + thickness, bounds.Width, Math.Max(0, bounds.Height - thickness));
            start = end;
        }
    }

    private static double WorstRatio(List<double> areas, int start, int end, double sum, double side)
    {
        double max = 0, min = double.MaxValue;
        for (var i = start; i < end; i++)
        {
            max = Math.Max(max, areas[i]);
            min = Math.Min(min, areas[i]);
        }

        var sideSquared = side * side;
        var sumSquared = sum * sum;
        return Math.Max(sideSquared * max / sumSquared, sumSquared / (sideSquared * min));
    }
}
