// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.ViewModels;

/// <summary>A selectable value with a label that re-localizes in place (so ComboBox selection survives a language switch).</summary>
public sealed partial class Choice : ObservableObject
{
    private readonly Func<string> _label;

    public Choice(object? value, Func<string> label)
    {
        Value = value;
        _label = label;
    }

    public object? Value { get; }

    public string Label => _label();

    public void Refresh() => OnPropertyChanged(nameof(Label));

    /// <summary>Options for every (or the given) member of <typeparamref name="T"/>, labelled by <c>Enums.{Type}.{Member}</c>.</summary>
    public static IReadOnlyList<Choice> ForEnum<T>(ILocalizationService localization, params T[] values)
        where T : struct, Enum
    {
        var members = values.Length > 0 ? values : Enum.GetValues<T>();
        return members.Select(v => new Choice(v, () => localization[$"Enums.{typeof(T).Name}.{v}"])).ToArray();
    }

    public static Choice? Find(IReadOnlyList<Choice> options, object? value) =>
        options.FirstOrDefault(o => Equals(o.Value, value));

    public static void RefreshAll(IEnumerable<Choice> options)
    {
        foreach (var option in options)
            option.Refresh();
    }
}
