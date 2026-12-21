// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using ZeloraTune.App.Localization;
using ZeloraTune.App.Views.Dialogs;

namespace ZeloraTune.App.Services;

/// <summary>UI dialogs for view models, without exposing Avalonia windows to them.</summary>
public interface IDialogService
{
    Task<string?> PickFolderAsync(string title);

    Task<string?> PickOpenFileAsync(string title, string filterName, string pattern);

    Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string filterName, string pattern);

    Task<bool> ConfirmAsync(string title, string message);

    Task ShowMessageAsync(string title, string message);

    /// <summary>Scrollable, selectable long text (license, notices).</summary>
    Task ShowTextAsync(string title, string text);
}

internal sealed class DialogService : IDialogService
{
    private static Window? Owner =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop ? desktop.MainWindow : null;

    public async Task<string?> PickFolderAsync(string title)
    {
        if (Owner is not { } owner)
            return null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickOpenFileAsync(string title, string filterName, string pattern)
    {
        if (Owner is not { } owner)
            return null;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = [pattern] }],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string filterName, string pattern)
    {
        if (Owner is not { } owner)
            return null;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = Path.GetExtension(pattern).TrimStart('.'),
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(filterName) { Patterns = [pattern] }],
        });
        return file?.TryGetLocalPath();
    }

    public Task<bool> ConfirmAsync(string title, string message) =>
        ShowAsync(new DialogWindow(title, message, isLongText: false, Loc.Get("Common.Yes"), Loc.Get("Common.No")));

    public Task ShowMessageAsync(string title, string message) =>
        ShowAsync(new DialogWindow(title, message, isLongText: false, Loc.Get("Common.Close"), secondaryText: null));

    public Task ShowTextAsync(string title, string text) =>
        ShowAsync(new DialogWindow(title, text, isLongText: true, Loc.Get("Common.Close"), secondaryText: null));

    private static async Task<bool> ShowAsync(DialogWindow dialog)
    {
        if (Owner is not { } owner)
            return false;
        dialog.FlowDirection = owner.FlowDirection;
        return await dialog.ShowDialog<bool>(owner);
    }
}
