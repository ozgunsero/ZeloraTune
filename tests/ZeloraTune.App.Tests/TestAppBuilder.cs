// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Headless;
using ZeloraTune.App.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace ZeloraTune.App.Tests;

public static class TestAppBuilder
{
    /// <summary>Skia rendering (not headless drawing) so captured frames are real pixels.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
