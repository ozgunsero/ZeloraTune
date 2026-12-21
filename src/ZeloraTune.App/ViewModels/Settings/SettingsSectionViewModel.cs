// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Settings;

/// <summary>
/// Base for one card of the Settings panel. Property changes made by the user are committed through the
/// <see cref="SettingsEditor"/>; <see cref="Load"/> (initial load, reset, import, normalization) never commits back.
/// </summary>
public abstract partial class SettingsSectionViewModel : LocalizedViewModelBase
{
    private bool _isLoading;

    protected SettingsSectionViewModel(SettingsSection section, SettingsEditor editor, ILocalizationService localization)
        : base(localization)
    {
        ArgumentNullException.ThrowIfNull(editor);
        Section = section;
        Editor = editor;
    }

    public SettingsSection Section { get; }

    protected SettingsEditor Editor { get; }

    public string Title => T($"Settings.Sections.{Section}");

    public void Load(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _isLoading = true;
        try
        {
            OnLoad(settings);
        }
        finally
        {
            _isLoading = false;
        }
    }

    protected abstract void OnLoad(AppSettings settings);

    protected void Commit(Action<AppSettings> mutation)
    {
        if (!_isLoading)
            Editor.Enqueue(Section, mutation);
    }

    [RelayCommand]
    private Task ResetAsync() => Editor.ResetAsync(Section);

    protected override void OnLanguageChanged() => OnPropertyChanged(nameof(Title));

    /// <summary>Byte ↔ UI unit conversion for NumericUpDown (which binds <see cref="decimal"/>).</summary>
    protected static decimal ToUnit(long bytes, long unit) => Math.Round((decimal)bytes / unit, 2);

    protected static long FromUnit(decimal? value, long unit) => (long)Math.Round((value ?? 0) * unit);

    protected const long Kb = 1024;
    protected const long Mb = 1024 * 1024;
}

/// <summary>Add/remove list editor (exclusions, ignored extensions, service lists).</summary>
public sealed partial class EditableListViewModel : ObservableObject
{
    private readonly Action<IReadOnlyList<string>> _onChanged;
    private readonly Func<Task<string?>>? _browse;

    public EditableListViewModel(Action<IReadOnlyList<string>> onChanged, Func<Task<string?>>? browse = null)
    {
        _onChanged = onChanged;
        _browse = browse;
    }

    public ObservableCollection<string> Items { get; } = [];

    public bool CanBrowse => _browse is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string NewItem { get; set; } = string.Empty;

    public void Load(IEnumerable<string> items)
    {
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
    }

    private bool CanAdd() => !string.IsNullOrWhiteSpace(NewItem);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        AddValue(NewItem);
        NewItem = string.Empty;
    }

    [RelayCommand]
    private void Remove(string item)
    {
        if (Items.Remove(item))
            _onChanged([.. Items]);
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (_browse is null)
            return;
        var picked = await _browse();
        if (!string.IsNullOrWhiteSpace(picked))
            AddValue(picked);
    }

    private void AddValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || Items.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            return;
        Items.Add(trimmed);
        _onChanged([.. Items]);
    }
}
