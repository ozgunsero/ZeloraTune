// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Ensures one UI instance per user session. A second launch signals the first one
/// (via a named event) to show its window, then exits.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\ZeloraTune.SingleInstance"; // = RunningCopies.WindowMutexName on Windows
    private const string ActivateEventName = @"Local\ZeloraTune.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle _registration;
    private readonly EventWaitHandle? _exit;
    private readonly RegisteredWaitHandle? _exitRegistration;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activate)
    {
        _mutex = mutex;
        _activate = activate;
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _activate,
            (_, _) => ActivationRequested?.Invoke(this, EventArgs.Empty),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        // The installer asks running copies to exit before it replaces their files (see RunningCopies).
        _exit = TryOpenExitEvent();
        if (_exit is not null)
        {
            _exitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _exit,
                (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty),
                state: null,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }
    }

    /// <summary>Raised on a thread-pool thread when another launch asks this instance to show itself.</summary>
    public event EventHandler? ActivationRequested;

    /// <summary>Raised on a thread-pool thread when an installer is about to update this copy.</summary>
    public event EventHandler? ExitRequested;

    /// <returns>The guard for the first instance, or <c>null</c> after signalling the running one.</returns>
    public static SingleInstanceGuard? TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        if (createdNew)
            return new SingleInstanceGuard(mutex, activate);

        activate.Set();
        activate.Dispose();
        mutex.Dispose();
        return null;
    }

    private static EventWaitHandle? TryOpenExitEvent()
    {
#if !ZELORA_LINUX
        try
        {
            return Environment.ProcessPath is { } self
                ? new EventWaitHandle(false, EventResetMode.AutoReset, Platform.Windows.Setup.RunningCopies.ExitEventNameFor(self))
                : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return null; // not elevated: no global objects; the installer then ends the process instead
        }
#else
        return null;
#endif
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _registration.Unregister(null);
        _exitRegistration?.Unregister(null);
        _exit?.Dispose();
        _activate.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
