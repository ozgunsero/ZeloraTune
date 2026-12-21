// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;
using ZeloraTune.Core.Localization;

namespace ZeloraTune.App.ViewModels;

public abstract class ViewModelBase : ObservableObject;

/// <summary>
/// View model with computed, localized text. <see cref="OnLanguageChanged"/> runs on the UI thread after every
/// language switch so derived classes can re-raise their text properties.
/// </summary>
public abstract class LocalizedViewModelBase : ViewModelBase, IDisposable
{
    private bool _disposed;

    protected LocalizedViewModelBase(ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);
        Localization = localization;
        Localization.LanguageChanged += HandleLanguageChanged;
    }

    protected ILocalizationService Localization { get; }

    protected string T(string key) => Localization[key];

    protected virtual void OnLanguageChanged()
    {
    }

    private void HandleLanguageChanged(object? sender, LanguageChangedEventArgs e) => OnLanguageChanged();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;
        _disposed = true;
        if (disposing)
            Localization.LanguageChanged -= HandleLanguageChanged;
    }
}

/// <summary>Pages that do work only while visible (e.g. live telemetry) implement this.</summary>
public interface IActivatable
{
    void Activate();

    void Deactivate();
}
