// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.Localization;

/// <summary>Static access to the localization service for XAML markup extensions (which cannot use DI).</summary>
public static class Loc
{
    public static ILocalizationService? Service { get; internal set; }

    public static string Get(string key) => Service?[key] ?? key;
}

/// <summary>
/// <c>Text="{l:Loc Nav.Dashboard}"</c> — a live-updating localized string.
/// Binds to <see cref="ILocalizationService.Revision"/>, which changes on every language switch or dictionary
/// reload, and converts it to the string for <see cref="Key"/>. No restart, no per-view plumbing.
/// </summary>
public sealed class LocExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = string.Empty;

    public object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding(nameof(ILocalizationService.Revision))
        {
            Source = Loc.Service,
            Mode = BindingMode.OneWay,
            Converter = LocalizeConverter.Instance,
            ConverterParameter = Key,
            FallbackValue = Key,
        };
}

/// <summary>Ignores the bound value; returns the localized string named by the converter parameter.</summary>
public sealed class LocalizeConverter : IValueConverter
{
    public static LocalizeConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        parameter is string key ? Loc.Get(key) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}
