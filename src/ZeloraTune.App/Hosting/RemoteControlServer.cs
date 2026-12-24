// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Local control channel for CommandCenter (phone → CommandCenter agent → this pipe): game mode, work mode and a quick
/// boost. The pipe never leaves the machine (network logons are denied) and only the signed-in user and SYSTEM may
/// open it. Each connection carries one JSON line in and one JSON line out. Commands are refused unless the user
/// turned on <see cref="BoosterSettings.AllowRemoteControl"/>.
/// </summary>
public sealed partial class RemoteControlServer : IAsyncDisposable
{
    /// <summary>Pipe name (<c>\\.\pipe\ZeloraTune.Remote.v1</c>); part of the contract with CommandCenter.</summary>
    public const string PipeName = "ZeloraTune.Remote.v1";

    private const int MaxRequestBytes = 1024;
    private const int MaxConnections = 4;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly BoostModeController _modes;
    private readonly IPlatformPerformanceBooster _booster;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;
    private readonly ILogger<RemoteControlServer> _logger;
    private readonly Func<Func<Task<RemoteResponse>>, Task<RemoteResponse>> _onUi;
    private readonly SemaphoreSlim _work = new(1, 1);
    private readonly SemaphoreSlim _slots = new(MaxConnections - 1, MaxConnections - 1); // one instance always listens
    private readonly CancellationTokenSource _stop = new();
    private readonly string _pipeName;
    private bool _unavailableLogged;
    private Task? _loop;

    public RemoteControlServer(
        BoostModeController modes,
        IPlatformPerformanceBooster booster,
        ISettingsService settings,
        ILocalizationService localization,
        ILogger<RemoteControlServer> logger)
        : this(modes, booster, settings, localization, logger, work => Dispatcher.UIThread.InvokeAsync(work), PipeName)
    {
    }

    internal RemoteControlServer(
        BoostModeController modes,
        IPlatformPerformanceBooster booster,
        ISettingsService settings,
        ILocalizationService localization,
        ILogger<RemoteControlServer> logger,
        Func<Func<Task<RemoteResponse>>, Task<RemoteResponse>> onUi,
        string pipeName)
    {
        _pipeName = pipeName;
        _modes = modes;
        _booster = booster;
        _settings = settings;
        _localization = localization;
        _logger = logger;
        _onUi = onUi;
    }

    /// <summary>The app version reported to clients.</summary>
    internal static string Version { get; } =
        typeof(RemoteControlServer).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" : "0.0.0.0";

    public void Start()
    {
        if (OperatingSystem.IsWindows())
            _loop = Task.Run(() => AcceptLoopAsync(_stop.Token));
    }

    // ---- pipe ----

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream? pipe = null;
        try
        {
            while (true)
            {
                pipe ??= await OpenPipeAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The client left before it was accepted.
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    pipe = null;
                    continue;
                }

                // Open the next instance before this one is served: the pipe name must never disappear while the app
                // runs, because its absence is what tells CommandCenter that Zelora Tune is closed.
                await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = TryCreatePipe(first: false);
                _ = ServeAsync(connected, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            if (pipe is not null)
                await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the pipe name, retrying until it is free: another process may hold it, and it is never shared with one.
    /// </summary>
    private async Task<NamedPipeServerStream> OpenPipeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryCreatePipe(first: true) is { } pipe)
                return pipe;
            await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private NamedPipeServerStream? TryCreatePipe(bool first)
    {
        try
        {
            return CreatePipe(_pipeName, first);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_unavailableLogged)
                LogPipeUnavailable(ex);
            _unavailableLogged = true;
            return null;
        }
    }

    private static NamedPipeServerStream CreatePipe(string name, bool first)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No user SID.");

        // Opening a further instance needs CreateNewInstance on the existing pipe. It goes to the server's own side only:
        // Administrators when elevated (as installed), so an ordinary program of the same user cannot add an instance
        // and answer in the app's place. Unelevated there is no such boundary and the user gets it.
        var server = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            : user;

        var security = new PipeSecurity();
        security.SetOwner(server);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(server, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));

        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, MaxConnections, PipeTransmissionMode.Byte, options, MaxRequestBytes, 4096, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            string? line;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ReadTimeout);
                line = await ReadLineAsync(pipe, timeout.Token).ConfigureAwait(false);
            }

            var response = line is null ? RemoteResponse.Error("bad_request", null) : await HandleAsync(line).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(response.ToJson() + "\n");
            await pipe.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
            pipe.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Client went away or took too long; nothing to answer.
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            _slots.Release();
        }
    }

    /// <summary>Reads one UTF-8 line (without the newline); <c>null</c> when too long or the client closed early.</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (buffer[length] == (byte)'\n')
                return Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r');
            length++;
        }

        return null;
    }

    // ---- commands ----

    /// <summary>Parses and runs one request line.</summary>
    internal async Task<RemoteResponse> HandleAsync(string line)
    {
        if (!TryParse(line, out var op, out var mode, out var on))
            return RemoteResponse.Error("bad_request", CurrentMode());
        if (!_settings.Current.Booster.AllowRemoteControl)
            return RemoteResponse.Error("disabled", null);
        if (op == "status")
            return await _onUi(() => Task.FromResult(RemoteResponse.Ok(CurrentMode(), null))).ConfigureAwait(false);

        if (!await _work.WaitAsync(0).ConfigureAwait(false))
            return RemoteResponse.Error("busy", CurrentMode());
        try
        {
            LogCommand(op, mode, on);
            return await _onUi(() => RunAsync(op, mode, on)).ConfigureAwait(false);
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task<RemoteResponse> RunAsync(string op, BoostProfile? mode, bool on)
    {
        if (_modes.IsBusy)
            return RemoteResponse.Error("busy", CurrentMode());
        try
        {
            if (op == "boost")
            {
                await using var session = await _booster.BoostAsync(_modes.Options(BoostProfile.Quick)).ConfigureAwait(true);
                var r = session.Result;
                return RemoteResponse.Ok(CurrentMode(), _localization.Format("Performance.BoostResult", _localization.FormatBytes(r.BytesReleased), r.ProcessesTrimmed));
            }

            if (on)
            {
                if (_modes.ActiveMode != mode)
                    await _modes.StartAsync(mode!.Value).ConfigureAwait(true);
            }
            else if (_modes.ActiveMode == mode)
            {
                await _modes.StopAsync().ConfigureAwait(true);
            }

            if (on && _modes.ActiveMode != mode)
                return RemoteResponse.Error("failed", CurrentMode());
            return RemoteResponse.Ok(CurrentMode(), ModeMessage());
        }
#pragma warning disable CA1031 // A failed command is reported to the phone; it must never take the server down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCommandFailed(ex, op);
            return RemoteResponse.Error("failed", CurrentMode(), ex.Message);
        }
    }

    private string ModeMessage() => _modes.ActiveMode switch
    {
        BoostProfile.Game when _modes.LastResult is { } r => _localization.Format(
            "Settings.GameMode.Active", r.SuspendedServices.Count, r.ClosedApps.Count, _localization.FormatBytes(r.BytesReleased)),
        BoostProfile.Work => _localization["Settings.GameMode.WorkModeActive"],
        _ => _localization["Settings.GameMode.Off"],
    };

    private string CurrentMode() => _modes.ActiveMode switch
    {
        BoostProfile.Game => "game",
        BoostProfile.Work => "work",
        _ => "none",
    };

    internal static bool TryParse(string line, out string op, out BoostProfile? mode, out bool on)
    {
        op = string.Empty;
        mode = null;
        on = false;
        JsonElement root;
        try
        {
            root = JsonElement.Parse(line);
        }
        catch (JsonException)
        {
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var opValue) || opValue.ValueKind != JsonValueKind.String)
            return false;
        op = opValue.GetString()!;
        switch (op)
        {
            case "status":
            case "boost":
                return true;
            case "mode":
                if (!root.TryGetProperty("on", out var onValue) || onValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                on = onValue.GetBoolean();
                mode = root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() switch
                {
                    "game" => BoostProfile.Game,
                    "work" => BoostProfile.Work,
                    _ => null,
                } : null;
                return mode is not null;
            default:
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote control pipe is unavailable (name already in use?)")]
    private partial void LogPipeUnavailable(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Remote command {Op} {Mode} {On}")]
    private partial void LogCommand(string op, BoostProfile? mode, bool on);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote command {Op} failed")]
    private partial void LogCommandFailed(Exception ex, string op);
}

/// <summary>One answer on the remote control pipe.</summary>
/// <param name="IsOk">Whether the command ran.</param>
/// <param name="Mode"><c>none</c>, <c>game</c> or <c>work</c>; <c>null</c> when remote control is off.</param>
/// <param name="Message">Short localized result for the phone.</param>
/// <param name="ErrorCode"><c>disabled</c>, <c>busy</c>, <c>bad_request</c> or <c>failed</c>.</param>
internal sealed record RemoteResponse(bool IsOk, string? Mode, string? Message, string? ErrorCode)
{
    public static RemoteResponse Ok(string mode, string? message) => new(true, mode, message, null);

    public static RemoteResponse Error(string code, string? mode, string? message = null) => new(false, mode, message, code);

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteBoolean("ok", IsOk);
            json.WriteString("version", RemoteControlServer.Version);
            json.WriteString("mode", Mode);
            json.WriteString("message", Message);
            json.WriteString("error", ErrorCode);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
