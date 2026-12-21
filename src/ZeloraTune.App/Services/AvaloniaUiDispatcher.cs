// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Threading;
using ZeloraTune.Core.Threading;

namespace ZeloraTune.App.Services;

/// <summary>
/// <see cref="IUiDispatcher"/> on the Avalonia UI thread. Before the Avalonia application exists (during
/// bootstrap in <c>Program.Main</c>) actions run inline, because there are no bindings to protect yet.
/// </summary>
internal sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => Application.Current is null || Dispatcher.UIThread.CheckAccess();

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Application.Current is null)
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public async Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess())
        {
            action();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(action);
    }
}
