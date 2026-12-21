// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using ZeloraTune.Core.Models;

namespace ZeloraTune.App.Controls;

/// <summary>
/// The classic surface-scan grid: one square per LBA range, colored by read response. Drawn in a single render pass
/// (no element per cell), so thousands of cells update smoothly during a scan. Bad cells pulse; clicking a cell selects it.
/// </summary>
public sealed class SectorMap : Control
{
    public static readonly StyledProperty<IReadOnlyList<SectorBlockModel>?> BlocksProperty =
        AvaloniaProperty.Register<SectorMap, IReadOnlyList<SectorBlockModel>?>(nameof(Blocks));

    /// <summary>Bumped by the view model whenever cells change (the list itself is updated in place).</summary>
    public static readonly StyledProperty<int> VersionProperty =
        AvaloniaProperty.Register<SectorMap, int>(nameof(Version));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SectorMap, int>(nameof(SelectedIndex), -1, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<IBrush?> PendingBrushProperty =
        AvaloniaProperty.Register<SectorMap, IBrush?>(nameof(PendingBrush), new ImmutableSolidColorBrush(Color.Parse("#334155")));

    public static readonly StyledProperty<IBrush?> SelectionBrushProperty =
        AvaloniaProperty.Register<SectorMap, IBrush?>(nameof(SelectionBrush), Brushes.White);

    public const double Cell = 9;
    public const double Gap = 2;

    public static readonly ImmutableSolidColorBrush Optimal = new(Color.Parse("#10B981"));
    public static readonly ImmutableSolidColorBrush Slow = new(Color.Parse("#FBBF24"));
    public static readonly ImmutableSolidColorBrush Degraded = new(Color.Parse("#F97316"));
    public static readonly ImmutableSolidColorBrush Bad = new(Color.Parse("#EF4444"));
    public static readonly ImmutableSolidColorBrush Repaired = new(Color.Parse("#00F0FF"));

    private readonly DispatcherTimer _pulse;
    private double _phase;

    static SectorMap()
    {
        AffectsRender<SectorMap>(BlocksProperty, VersionProperty, SelectedIndexProperty, PendingBrushProperty, SelectionBrushProperty);
        AffectsMeasure<SectorMap>(BlocksProperty);
    }

    public SectorMap()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = true;
        _pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Render, (_, _) =>
        {
            _phase = (_phase + 0.12) % (Math.PI * 2);
            InvalidateVisual();
        });
    }

    public IReadOnlyList<SectorBlockModel>? Blocks
    {
        get => GetValue(BlocksProperty);
        set => SetValue(BlocksProperty, value);
    }

    public int Version
    {
        get => GetValue(VersionProperty);
        set => SetValue(VersionProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public IBrush? PendingBrush
    {
        get => GetValue(PendingBrushProperty);
        set => SetValue(PendingBrushProperty, value);
    }

    public IBrush? SelectionBrush
    {
        get => GetValue(SelectionBrushProperty);
        set => SetValue(SelectionBrushProperty, value);
    }

    public static IBrush? BrushFor(SectorState state) => state switch
    {
        SectorState.Optimal => Optimal,
        SectorState.Slow => Slow,
        SectorState.Degraded => Degraded,
        SectorState.Bad => Bad,
        SectorState.Repaired => Repaired,
        _ => null,
    };

    private static int Columns(double width) => Math.Max(1, (int)((width + Gap) / (Cell + Gap)));

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Blocks?.Count ?? 0;
        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        var rows = count == 0 ? 0 : (count + Columns(width) - 1) / Columns(width);
        return new Size(width, Math.Max(Cell, rows * (Cell + Gap) - Gap));
    }

    public override void Render(DrawingContext context)
    {
        var blocks = Blocks;
        if (blocks is null || blocks.Count == 0)
            return;

        var columns = Columns(Bounds.Width);
        var pulse = 0.55 + 0.45 * Math.Sin(_phase);
        var anyBad = false;
        for (var i = 0; i < blocks.Count; i++)
        {
            // During a scan the list is filled cell by cell: an empty slot is a cell not read yet.
            var state = blocks[i]?.State ?? SectorState.Pending;
            var rect = CellRect(i, columns);
            if (state == SectorState.Bad)
            {
                anyBad = true;
                using (context.PushOpacity(pulse))
                    context.FillRectangle(Bad, rect, 2);
            }
            else if ((BrushFor(state) ?? PendingBrush) is { } brush)
            {
                context.FillRectangle(brush, rect, 2);
            }
        }

        if (SelectedIndex >= 0 && SelectedIndex < blocks.Count && SelectionBrush is { } selection)
            context.DrawRectangle(new Pen(selection, 2), CellRect(SelectedIndex, columns).Inflate(1.5), 3);

        // The pulse runs only while there is something to pulse.
        if (anyBad && !_pulse.IsEnabled)
            _pulse.Start();
        else if (!anyBad && _pulse.IsEnabled)
            _pulse.Stop();
    }

    private static Rect CellRect(int index, int columns) =>
        new((index % columns) * (Cell + Gap), (index / columns) * (Cell + Gap), Cell, Cell);

    /// <summary>The cell under a point, or -1.</summary>
    public int HitTest(Point point)
    {
        var count = Blocks?.Count ?? 0;
        if (point.X < 0 || point.Y < 0)
            return -1;
        var column = (int)(point.X / (Cell + Gap));
        var row = (int)(point.Y / (Cell + Gap));
        var columns = Columns(Bounds.Width);
        if (column >= columns)
            return -1;
        var index = row * columns + column;
        return index < count ? index : -1;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var index = HitTest(e.GetPosition(this));
        if (index >= 0)
            SelectedIndex = index;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _pulse.Stop();
        base.OnDetachedFromVisualTree(e);
    }
}
