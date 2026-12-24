// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Platform;

/// <summary>
/// Windows services: list them, start and stop them, register a program as a new service and remove the services
/// added here. System and security services are never stopped, and only services created with the app can be removed.
/// </summary>
public interface IPlatformServiceManager
{
    /// <summary><c>false</c> on platforms without Windows services (the page is then hidden).</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Whether normal programs can be run as services through the host. That needs the installed copy: the service
    /// starts the program from the admin-only program folder, never from a folder other users can change.
    /// </summary>
    bool CanHostApplications { get; }

    Task<IReadOnlyList<SystemServiceInfo>> GetServicesAsync(CancellationToken cancellationToken = default);

    Task<ItemResult> StartAsync(string name, CancellationToken cancellationToken = default);

    Task<ItemResult> StopAsync(string name, CancellationToken cancellationToken = default);

    Task<ItemResult> RestartAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Localization key of the first problem with the request, or <c>null</c> when it can be created.</summary>
    string? Validate(ServiceCreateRequest request);

    /// <summary>
    /// Whether a non-admin user could replace the program (or its folder). A service runs it with high rights, so the
    /// page warns before registering such a program.
    /// </summary>
    bool IsWritableByStandardUsers(string executablePath);

    Task<ItemResult> CreateAsync(ServiceCreateRequest request, CancellationToken cancellationToken = default);

    /// <summary>Stops and deletes a service created with the app; any other service is refused.</summary>
    Task<ItemResult> DeleteAsync(string name, CancellationToken cancellationToken = default);
}
