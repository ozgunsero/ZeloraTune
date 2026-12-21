// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.ViewModels.RegistryCare;

/// <summary>
/// The "what exactly will be deleted" pane of the registry review screens: the selected key's values (the value being
/// removed is highlighted), its number of sub-keys, and a button to open it in Registry Editor.
/// </summary>
public sealed partial class RegistryPreviewViewModel(IPlatformRegistryBrowser browser, ILocalizationService localization) : ObservableObject
{
    private const int MaxValues = 64;
    private ArtifactReference? _artifact;
    private int _subKeys;
    private bool _exists;
    private bool _truncated;

    public ObservableCollection<RegistryValueRowViewModel> Values { get; } = [];

    [ObservableProperty]
    public partial bool HasSelection { get; private set; }

    public string KeyPath => _artifact?.Location ?? string.Empty;

    /// <summary>"The whole key with 3 sub-keys will be deleted" / "Only the highlighted value will be deleted".</summary>
    public string ScopeText => _artifact switch
    {
        null => string.Empty,
        _ when !_exists => localization["Registry.Preview.Missing"],
        { Kind: ArtifactKind.RegistryKey } when _subKeys == 0 => localization["Registry.Preview.WholeKeyOnly"],
        { Kind: ArtifactKind.RegistryKey } => localization.Format("Registry.Preview.WholeKey", _subKeys),
        _ => localization["Registry.Preview.OneValue"],
    };

    public string? MoreText => _truncated ? localization.Format("Registry.Preview.More", MaxValues) : null;

    public bool HasNoValues => HasSelection && _exists && Values.Count == 0;

    public void Show(ArtifactReference? artifact)
    {
        _artifact = artifact is { Kind: ArtifactKind.RegistryKey or ArtifactKind.RegistryValue or ArtifactKind.FirewallRule } ? artifact : null;
        Values.Clear();
        if (_artifact is not null)
        {
            var preview = browser.Preview(_artifact.Location, MaxValues);
            (_exists, _subKeys, _truncated) = (preview.Exists, preview.SubKeyCount, preview.Truncated);
            foreach (var value in preview.Values)
            {
                var removed = _artifact.Kind == ArtifactKind.RegistryKey || string.Equals(value.Name, _artifact.ValueName, StringComparison.OrdinalIgnoreCase);
                Values.Add(new RegistryValueRowViewModel(value.Name.Length == 0 ? localization["Registry.Preview.Default"] : value.Name, value.Kind, value.Data, removed));
            }
        }

        HasSelection = _artifact is not null;
        Refresh();
    }

    [RelayCommand]
    private void OpenInEditor()
    {
        if (_artifact is not null)
            browser.OpenInEditor(_artifact.Location);
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(KeyPath));
        OnPropertyChanged(nameof(ScopeText));
        OnPropertyChanged(nameof(MoreText));
        OnPropertyChanged(nameof(HasNoValues));
    }
}

/// <param name="Name">Value name ("(Default)" for the unnamed value).</param>
/// <param name="Kind">REG_SZ, REG_DWORD…</param>
/// <param name="Data">Data as text.</param>
/// <param name="IsRemoved">Deleted with the selected item.</param>
public sealed record RegistryValueRowViewModel(string Name, string Kind, string Data, bool IsRemoved);
