// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.ViewModels;

/// <summary>One sidebar entry. The page is created on first navigation and then cached.</summary>
public sealed partial class NavItemViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Func<ViewModelBase> _pageFactory;
    private ViewModelBase? _page;

    public NavItemViewModel(string key, string iconData, ILocalizationService localization, Func<ViewModelBase> pageFactory)
    {
        Key = key;
        Icon = StreamGeometry.Parse(iconData);
        IsIconFilled = IconData.IsFilled(iconData);
        _localization = localization;
        _pageFactory = pageFactory;
    }

    public string Key { get; }

    public Geometry Icon { get; }

    public bool IsIconFilled { get; }

    /// <summary>The colored module icon (<c>ModuleIcon.{Key}</c> in Themes/ModuleIcons.axaml), or null to use <see cref="Icon"/>.</summary>
    public IImage? ModuleIcon =>
        Avalonia.Application.Current?.TryGetResource($"ModuleIcon.{Key}", null, out var icon) == true ? icon as IImage : null;

    public string Title => _localization[$"Nav.{Key}"];

    public ViewModelBase Page => _page ??= _pageFactory();

    public void Refresh() => OnPropertyChanged(nameof(Title));
}
