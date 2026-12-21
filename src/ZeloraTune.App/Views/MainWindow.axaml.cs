// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZeloraTune.App.ViewModels;

namespace ZeloraTune.App.Views;

public partial class MainWindow : Window
{
    private static readonly IPageTransition PageTransition = new CompositePageTransition
    {
        PageTransitions =
        {
            new CrossFade(TimeSpan.FromMilliseconds(180)),
            new PageSlide(TimeSpan.FromMilliseconds(220), PageSlide.SlideAxis.Vertical)
            {
                SlideInEasing = new CubicEaseOut(),
                SlideOutEasing = new CubicEaseIn(),
            },
        },
    };

    private const string DrawnTitlePart = "PART_TitleTextPanel";

    private MainWindowViewModel? _viewModel;
    private WindowState _stateBeforeFullScreen = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        WindowDecorationProperties.SetElementRole(TitleBar, WindowDecorationsElementRole.TitleBar);
        // The button sits inside the drag area; it must stay clickable.
        WindowDecorationProperties.SetElementRole(ExitFullScreenButton, WindowDecorationsElementRole.User);
        // Esc/F11 must work whatever has focus, even if a control already handled the key.
        AddHandler(KeyDownEvent, OnFullScreenKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Back to the size the window had before full screen (normal or maximized).</summary>
    public void LeaveFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
            WindowState = _stateBeforeFullScreen;
    }

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
            LeaveFullScreen();
        else
            WindowState = WindowState.FullScreen;
    }

    private void OnFullScreenKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None)
            return;
        if (e.Key == Key.Escape && WindowState == WindowState.FullScreen)
        {
            LeaveFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
    }

    private void OnExitFullScreenClick(object? sender, RoutedEventArgs e) => LeaveFullScreen();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(HideDrawnTitle, DispatcherPriority.Loaded);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as MainWindowViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyGlass(_viewModel.GlassEnabled);
            ApplyMotion(_viewModel.AnimationsEnabled);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty)
            UpdateBackdrop();
        else if (change.Property == WindowStateProperty || change.Property == ActualThemeVariantProperty || change.Property == IsExtendedIntoWindowDecorationsProperty)
            Dispatcher.UIThread.Post(HideDrawnTitle, DispatcherPriority.Loaded);

        if (change.Property == WindowStateProperty)
        {
            var (previous, current) = change.GetOldAndNewValue<WindowState>();
            if (current == WindowState.FullScreen && previous is WindowState.Normal or WindowState.Maximized)
                _stateBeforeFullScreen = previous;
            ExitFullScreenButton.IsVisible = current == WindowState.FullScreen;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null)
            return;
        if (e.PropertyName is nameof(MainWindowViewModel.GlassEnabled) or nameof(MainWindowViewModel.TransparencyEnabled) or nameof(MainWindowViewModel.WindowOpacity))
            ApplyGlass(_viewModel.GlassEnabled);
        else if (e.PropertyName == nameof(MainWindowViewModel.AnimationsEnabled))
            ApplyMotion(_viewModel.AnimationsEnabled);
    }

    /// <summary>
    /// Avalonia 12 draws its own title-bar overlay (window title + caption buttons) in the host above this window, where
    /// app styles do not reach. The window draws its own logo + title, so hide the overlay's title text (it would sit on
    /// top of them); the window title itself stays for the taskbar and Alt+Tab. Re-applied whenever the decorations may have been rebuilt.
    /// </summary>
    private void HideDrawnTitle()
    {
        Visual root = this;
        while (root.GetVisualParent() is { } parent)
            root = parent;
        if (ReferenceEquals(root, this))
            return; // no drawn decorations (system title bar or headless)

        foreach (var control in root.GetVisualDescendants().OfType<Control>())
        {
            if (control.Name == DrawnTitlePart)
                control.IsVisible = false;
        }
    }

    /// <summary>
    /// Mica (Windows 11) → Acrylic (Windows 10) → solid. The base layer adapts to what the OS granted. Window
    /// transparency (on, below 100 %) asks for a plain transparent window instead: unlike Mica/Acrylic it does not depend on Windows'
    /// "Transparency effects" setting, and the solid base layer is faded to that opacity.
    /// </summary>
    private void ApplyGlass(bool enabled)
    {
        TransparencyLevelHint = SeeThrough
            ? [WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None]
            : enabled && SupportsBlur
            ? [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
            : [WindowTransparencyLevel.None];
        UpdateBackdrop();
    }

#if ZELORA_LINUX
    // X11 reports a transparent window whenever a compositor runs, but only KWin actually blurs behind it; elsewhere
    // (GNOME, WSLg) the glass brush would just make the window see-through.
    private static bool SupportsBlur { get; } =
        (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("KDE", StringComparison.OrdinalIgnoreCase);
#else
    private static bool SupportsBlur => true;
#endif

    private bool SeeThrough => _viewModel is { TransparencyEnabled: true, WindowOpacity: < 100 };

    private void UpdateBackdrop()
    {
        if (SeeThrough && ActualTransparencyLevel == WindowTransparencyLevel.Transparent)
        {
            BackdropLayer[!Border.BackgroundProperty] = this.GetResourceObservable("WindowSolidBrush").ToBinding();
            BackdropLayer.Opacity = _viewModel!.WindowOpacity / 100.0;
            return;
        }

        BackdropLayer.Opacity = 1;
        var translucent = ActualTransparencyLevel != WindowTransparencyLevel.None && _viewModel?.GlassEnabled == true && SupportsBlur;
        BackdropLayer[!Border.BackgroundProperty] = this.GetResourceObservable(translucent ? "WindowGlassBrush" : "WindowSolidBrush").ToBinding();
    }

    private void ApplyMotion(bool enabled)
    {
        Root.Classes.Set("motion", enabled);
        PageHost.PageTransition = enabled ? PageTransition : null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        // Ctrl+, opens Settings (common desktop convention).
        if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control)
        {
            _viewModel?.Navigate("Settings");
            e.Handled = true;
        }
    }
}
