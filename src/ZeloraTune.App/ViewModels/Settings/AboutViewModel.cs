// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.App.ViewModels.Settings;

/// <summary>
/// The About page (its own entry in the sidebar). Version, updates, installation and legal details come from
/// <see cref="SettingsViewModel"/>, which owns the update and install flows.
/// </summary>
public sealed class AboutViewModel(SettingsViewModel settings) : ViewModelBase
{
    public SettingsViewModel Settings { get; } = settings ?? throw new ArgumentNullException(nameof(settings));
}
