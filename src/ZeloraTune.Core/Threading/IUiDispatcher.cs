// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Threading;

/// <summary>
/// Marshals notifications onto the UI thread. Core/Infrastructure services raise
/// <c>PropertyChanged</c> and events through this so bindings never fire from worker threads.
/// The UI layer supplies the real implementation (Avalonia <c>Dispatcher.UIThread</c>).
/// </summary>
public interface IUiDispatcher
{
    /// <summary><c>true</c> when the caller already runs on the UI thread.</summary>
    bool CheckAccess();

    /// <summary>Queues <paramref name="action"/> on the UI thread (fire-and-forget).</summary>
    void Post(Action action);

    /// <summary>Runs <paramref name="action"/> on the UI thread and completes when it has finished.</summary>
    Task InvokeAsync(Action action);
}
