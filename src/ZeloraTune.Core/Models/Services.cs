// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Models;

public enum ServiceRunState
{
    Stopped,
    Starting,
    Stopping,
    Running,
    Paused,
    Unknown,
}

public enum ServiceStartMode
{
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled,
}

/// <summary>Built-in accounts a new service can run as (no passwords are ever asked for or stored).</summary>
public enum ServiceAccount
{
    LocalSystem,
    LocalService,
    NetworkService,
}

/// <summary>One installed Windows service as the services page lists it.</summary>
/// <param name="Name">Service (key) name, e.g. <c>Spooler</c>.</param>
/// <param name="DisplayName">Name shown in the Services console.</param>
/// <param name="Description">Localized description, if the service has one.</param>
/// <param name="State">Current state (running, stopped…).</param>
/// <param name="StartMode">How it starts: automatically, on demand, or not at all.</param>
/// <param name="Command">The command line the service runs (<c>ImagePath</c>).</param>
/// <param name="Executable">The program file of <paramref name="Command"/>, when it can be resolved.</param>
/// <param name="Account">The account it runs as (<c>LocalSystem</c>, <c>NT AUTHORITY\LocalService</c>…).</param>
/// <param name="IsMicrosoft">Part of Windows or another Microsoft product.</param>
/// <param name="IsProtected">A system or security service the app never stops.</param>
/// <param name="CanStop">Whether the page may offer to stop it now.</param>
/// <param name="IsCreatedByApp">Added with Zelora Tune; only these can be removed here.</param>
/// <param name="HostedApplication">For services that run a normal program through Zelora Tune's host: that program.</param>
public sealed record SystemServiceInfo(
    string Name,
    string DisplayName,
    string? Description,
    ServiceRunState State,
    ServiceStartMode StartMode,
    string? Command,
    string? Executable,
    string? Account,
    bool IsMicrosoft,
    bool IsProtected,
    bool CanStop,
    bool IsCreatedByApp,
    string? HostedApplication);

/// <summary>A new service to register.</summary>
/// <param name="Name">Service name: letters, digits, <c>.</c>, <c>_</c> and <c>-</c>.</param>
/// <param name="DisplayName">Name shown in the Services console.</param>
/// <param name="Description">Optional description.</param>
/// <param name="ExecutablePath">Full path of the program (an <c>.exe</c>).</param>
/// <param name="Arguments">Command-line arguments, as typed.</param>
/// <param name="WorkingDirectory">Folder the program starts in (hosted programs only); empty = the program's folder.</param>
/// <param name="StartMode">How the service starts with Windows.</param>
/// <param name="Account">Built-in account the service runs as.</param>
/// <param name="UseHost">
/// Run a normal program through Zelora Tune's service host (restarts it when it exits, stops it with the service).
/// <c>false</c> registers the program itself, which must be a real Windows service.
/// </param>
/// <param name="RestartOnFailure">Restart the service (or the hosted program) when it fails.</param>
/// <param name="StartNow">Start the service as soon as it is created.</param>
public sealed record ServiceCreateRequest(
    string Name,
    string DisplayName,
    string? Description,
    string ExecutablePath,
    string? Arguments,
    string? WorkingDirectory,
    ServiceStartMode StartMode,
    ServiceAccount Account,
    bool UseHost,
    bool RestartOnFailure,
    bool StartNow);
