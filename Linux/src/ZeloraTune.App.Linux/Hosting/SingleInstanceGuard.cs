// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net.Sockets;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// One UI instance per user session, through a Unix domain socket in <c>$XDG_RUNTIME_DIR</c> (private to the user).
/// A second launch connects and asks the first one to show its window, then exits.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Socket _listener;
    private readonly string _path;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;

    private SingleInstanceGuard(Socket listener, string path)
    {
        _listener = listener;
        _path = path;
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Raised on a thread-pool thread when another launch asks this instance to show itself.</summary>
    public event EventHandler? ActivationRequested;

    internal static string SocketPath
    {
        get
        {
            var runtime = XdgDirectories.Current.Runtime;
            var uid = LibC.UserId?.ToString(CultureInfo.InvariantCulture) ?? Environment.UserName;
            return runtime is not null && Directory.Exists(runtime)
                ? Path.Combine(runtime, "zeloratune.sock")
                : Path.Combine(Path.GetTempPath(), $"zeloratune-{uid}.sock");
        }
    }

    /// <returns>The guard for the first instance, or <c>null</c> after signalling the running one.</returns>
    public static SingleInstanceGuard? TryAcquire()
    {
        var path = SocketPath;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (TrySignal(path))
                return null;

            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                if (File.Exists(path))
                    File.Delete(path); // stale socket of a crashed instance (nobody answered above)
                listener.Bind(new UnixDomainSocketEndPoint(path));
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(4);
                return new SingleInstanceGuard(listener, path);
            }
            catch (SocketException)
            {
                listener.Dispose(); // another instance won the race; signal it on the next attempt
            }
        }

        return null;
    }

    private static bool TrySignal(string path)
    {
        if (!File.Exists(path))
            return false;
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            client.Connect(new UnixDomainSocketEndPoint(path));
            client.Send("activate\n"u8);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var connection = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                var buffer = new byte[16];
                _ = await connection.ReceiveAsync(buffer, SocketFlags.None, _stop.Token).ConfigureAwait(false);
                ActivationRequested?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stop.Cancel();
        _listener.Dispose();
        _stop.Dispose();
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }
    }
}
