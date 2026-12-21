// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ZeloraTune.App.Controls;

/// <summary>
/// Lightweight history chart (line + soft area fill) on a fixed 0–100 scale. The view model replaces
/// <see cref="Values"/> with a new array per sample, which triggers a single redraw.
/// </summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<Sparkline, IReadOnlyList<double>?>(nameof(Values));

    /// <summary>Number of slots on the X axis; history fills in from the right.</summary>
    public static readonly StyledProperty<int> CapacityProperty =
        AvaloniaProperty.Register<Sparkline, int>(nameof(Capacity), 60);

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<Sparkline, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<Sparkline, IBrush?>(nameof(Fill));

    static Sparkline()
    {
        AffectsRender<Sparkline>(ValuesProperty, CapacityProperty, StrokeProperty, FillProperty);
    }

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public int Capacity
    {
        get => GetValue(CapacityProperty);
        set => SetValue(CapacityProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var values = Values;
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (values is null || values.Count < 2 || width <= 0 || height <= 0)
            return;

        var capacity = Math.Max(Capacity, values.Count);
        var step = width / (capacity - 1);
        var offset = (capacity - values.Count) * step;

        Point At(int i) => new(offset + i * step, height - Math.Clamp(values[i], 0, 100) / 100 * (height - 2) - 1);

        if (Fill is { } fill)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(offset, height), isFilled: true);
                for (var i = 0; i < values.Count; i++)
                    ctx.LineTo(At(i));
                ctx.LineTo(new Point(width, height));
                ctx.EndFigure(isClosed: true);
            }

            context.DrawGeometry(fill, null, area);
        }

        if (Stroke is { } stroke)
        {
            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(At(0), isFilled: false);
                for (var i = 1; i < values.Count; i++)
                    ctx.LineTo(At(i));
                ctx.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, new Pen(stroke, 1.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        }
    }
}
