// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ZeloraTune.App.Controls;

/// <summary>
/// 270° arc gauge. <see cref="Value"/> is a styled property, so a <c>DoubleTransition</c> in styles animates it
/// smoothly on the compositor; the control redraws only the arc (no layout passes).
/// </summary>
public sealed class RadialGauge : Control
{
    private const double StartAngle = 135;
    private const double SweepAngle = 270;

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<RadialGauge, double>(nameof(Value), coerce: (_, v) => double.IsFinite(v) ? Math.Clamp(v, 0, 100) : 0);

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<RadialGauge, double>(nameof(StrokeThickness), 12);

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<RadialGauge, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> ValueBrushProperty =
        AvaloniaProperty.Register<RadialGauge, IBrush?>(nameof(ValueBrush));

    /// <summary>From this value on the gauge reads <c>:fair</c> (below it, <c>:good</c>).</summary>
    public static readonly StyledProperty<double> FairThresholdProperty =
        AvaloniaProperty.Register<RadialGauge, double>(nameof(FairThreshold), 70);

    /// <summary>From this value on the gauge reads <c>:poor</c>.</summary>
    public static readonly StyledProperty<double> PoorThresholdProperty =
        AvaloniaProperty.Register<RadialGauge, double>(nameof(PoorThreshold), 90);

    static RadialGauge()
    {
        AffectsRender<RadialGauge>(ValueProperty, StrokeThicknessProperty, TrackBrushProperty, ValueBrushProperty);
    }

    public RadialGauge() => UpdateLevel();

    public double FairThreshold
    {
        get => GetValue(FairThresholdProperty);
        set => SetValue(FairThresholdProperty, value);
    }

    public double PoorThreshold
    {
        get => GetValue(PoorThresholdProperty);
        set => SetValue(PoorThresholdProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == FairThresholdProperty || change.Property == PoorThresholdProperty)
            UpdateLevel();
    }

    /// <summary>
    /// <c>:good</c>, <c>:fair</c> or <c>:poor</c> by <see cref="Value"/>, so a style can color the arc by level
    /// (the Dashboard's CPU, memory and disk gauges: green, yellow, red).
    /// </summary>
    private void UpdateLevel()
    {
        // The label shows a whole percent: judge the level by that same number, so "70 %" is never green.
        var value = Math.Round(Value, MidpointRounding.AwayFromZero);
        var poor = value >= PoorThreshold;
        var fair = !poor && value >= FairThreshold;
        PseudoClasses.Set(":poor", poor);
        PseudoClasses.Set(":fair", fair);
        PseudoClasses.Set(":good", !poor && !fair);
    }

    /// <summary>0–100.</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? ValueBrush
    {
        get => GetValue(ValueBrushProperty);
        set => SetValue(ValueBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var thickness = StrokeThickness;
        var radius = (size - thickness) / 2;
        if (radius <= 0)
            return;

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);

        if (TrackBrush is { } track)
            context.DrawGeometry(null, new Pen(track, thickness, lineCap: PenLineCap.Round), Arc(center, radius, SweepAngle));

        var sweep = SweepAngle * Value / 100;
        if (ValueBrush is { } brush && sweep > 0.5)
            context.DrawGeometry(null, new Pen(brush, thickness, lineCap: PenLineCap.Round), Arc(center, radius, sweep));
    }

    private static StreamGeometry Arc(Point center, double radius, double sweep)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(PointOnCircle(center, radius, StartAngle), isFilled: false);
        ctx.ArcTo(
            PointOnCircle(center, radius, StartAngle + sweep),
            new Size(radius, radius),
            rotationAngle: 0,
            isLargeArc: sweep > 180,
            SweepDirection.Clockwise,
            isStroked: true);
        ctx.EndFigure(isClosed: false);
        return geometry;
    }

    private static Point PointOnCircle(Point center, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
    }
}
