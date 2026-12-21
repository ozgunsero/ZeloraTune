// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using ZeloraTune.App.Controls;

namespace ZeloraTune.App.Tests;

/// <summary>The Dashboard's CPU, memory and disk gauges color their arc by level: green, yellow, red.</summary>
public class GaugeLevelTests
{
    [AvaloniaTheory]
    [InlineData(22, 70, "GaugeGoodBrush")]
    [InlineData(69.4, 70, "GaugeGoodBrush")]
    [InlineData(69.6, 70, "GaugeFairBrush")] // shown as "70 %"
    [InlineData(70, 70, "GaugeFairBrush")]
    [InlineData(85, 70, "GaugeFairBrush")]
    [InlineData(90, 70, "GaugePoorBrush")]
    [InlineData(100, 70, "GaugePoorBrush")]
    [InlineData(75, 80, "GaugeGoodBrush")] // disk: yellow only from 80 %
    [InlineData(85, 80, "GaugeFairBrush")]
    public void Level_gauge_takes_the_color_of_its_level(double value, double fairThreshold, string brushKey)
    {
        var gauge = new RadialGauge { Classes = { "level" }, FairThreshold = fairThreshold };
        var window = new Window { Content = gauge };
        window.Show();

        gauge.Value = value;

        Assert.True(Application.Current!.TryGetResource(brushKey, window.ActualThemeVariant, out var expected));
        Assert.Same(expected, gauge.ValueBrush);
        window.Close();
    }

    [AvaloniaFact]
    public void Level_follows_a_changing_value()
    {
        var gauge = new RadialGauge { Classes = { "level" } };
        var window = new Window { Content = gauge };
        window.Show();

        gauge.Value = 95;
        Assert.Contains(":poor", gauge.Classes);
        gauge.Value = 40;
        Assert.Contains(":good", gauge.Classes);
        Assert.DoesNotContain(":poor", gauge.Classes);
        window.Close();
    }

    [AvaloniaFact]
    public void Gauge_without_the_level_class_keeps_its_own_brush()
    {
        var own = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Blue);
        var gauge = new RadialGauge { ValueBrush = own, Value = 95 };
        var window = new Window { Content = gauge };
        window.Show();

        Assert.Same(own, gauge.ValueBrush);
        window.Close();
    }
}
