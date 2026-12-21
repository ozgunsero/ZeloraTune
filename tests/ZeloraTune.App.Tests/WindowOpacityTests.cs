// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace ZeloraTune.App.Tests;

/// <summary>Settings → General → Window transparency: a see-through window that does not need Windows' transparency effects.</summary>
public class WindowOpacityTests
{
    [AvaloniaFact]
    public async Task Transparency_switch_asks_for_a_plain_transparent_window_and_off_goes_back_to_glass()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        Assert.False(app.Settings.Current.General.EnableWindowTransparency); // off by default
        Assert.Equal(WindowTransparencyLevel.Mica, app.Window.TransparencyLevelHint[0]);

        // The bar alone does nothing while the switch is off.
        await app.Settings.UpdateAsync(s => s.General.WindowOpacityPercent = 60);
        await ShellTests.WaitUntilAsync(app, () => app.Shell.WindowOpacity == 60);
        Assert.Equal(WindowTransparencyLevel.Mica, app.Window.TransparencyLevelHint[0]);

        await app.Settings.UpdateAsync(s => s.General.EnableWindowTransparency = true);
        await ShellTests.WaitUntilAsync(app, () => app.Shell.TransparencyEnabled);
        Assert.Equal(WindowTransparencyLevel.Transparent, app.Window.TransparencyLevelHint[0]);

        await app.Settings.UpdateAsync(s => s.General.EnableWindowTransparency = false);
        await ShellTests.WaitUntilAsync(app, () => !app.Shell.TransparencyEnabled);
        Assert.Equal(WindowTransparencyLevel.Mica, app.Window.TransparencyLevelHint[0]);
    }

    [AvaloniaFact]
    public async Task Settings_has_a_switch_and_a_bar_that_works_only_while_the_switch_is_on()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR");
        var settings = app.Services.GetRequiredService<ViewModels.Settings.SettingsViewModel>();
        app.Shell.Navigate("Settings");
        app.Capture("settings-transparency-off-tr");

        var bar = app.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Maximum == 100 && s.Minimum == 40);
        Assert.False(bar.IsEffectivelyEnabled);
        Assert.True(bar.Bounds.Width >= 150, $"bar width {bar.Bounds.Width}");

        settings.General.WindowTransparency = true;
        await ShellTests.WaitUntilAsync(app, () => app.Settings.Current.General.EnableWindowTransparency, TimeSpan.FromSeconds(3));
        Assert.True(bar.IsEffectivelyEnabled);

        bar.Value = 65; // snaps to the 5 % step
        await ShellTests.WaitUntilAsync(app, () => app.Settings.Current.General.WindowOpacityPercent == 65, TimeSpan.FromSeconds(3));
        Assert.Equal("%65", settings.General.WindowOpacityText);
        app.Capture("settings-transparency-on-tr");
    }
}
