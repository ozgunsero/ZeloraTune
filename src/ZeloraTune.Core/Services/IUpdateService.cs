// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Services;

/// <summary>A newer release published on the project's GitHub page.</summary>
/// <param name="Version">Release version (from the tag).</param>
/// <param name="ReleasePageUrl">The release's web page.</param>
/// <param name="Notes">Release notes (Markdown), possibly empty.</param>
/// <param name="AssetName">Executable for this computer's architecture, or <c>null</c> when the release has none.</param>
/// <param name="AssetUrl">Download address of <paramref name="AssetName"/>.</param>
/// <param name="AssetSize">Size the release reports for the executable.</param>
/// <param name="Sha256">Expected SHA-256 (lower-case hex) from the release's checksum file, or <c>null</c>.</param>
public sealed record AvailableUpdate(
    Version Version,
    string ReleasePageUrl,
    string Notes,
    string? AssetName,
    string? AssetUrl,
    long AssetSize,
    string? Sha256)
{
    /// <summary>Only a release with a matching executable and checksum can be installed from inside the app.</summary>
    public bool CanInstall => AssetUrl is not null && Sha256 is not null;
}

/// <summary>Looks for, downloads and hands over to newer releases.</summary>
public interface IUpdateService
{
    /// <summary>The newest release when it is newer than the running version; <c>null</c> when up to date.</summary>
    /// <exception cref="HttpRequestException">GitHub could not be reached.</exception>
    Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the executable into the admin-only data folder and verifies its size and SHA-256.
    /// Returns the verified file.
    /// </summary>
    /// <exception cref="InvalidDataException">The download does not match the published checksum.</exception>
    Task<string> DownloadAsync(AvailableUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the verified download as the installer of the installed copy; it waits for this process to exit, updates
    /// the installation in place and opens the new version. The caller then exits.
    /// </summary>
    void StartInstall(string downloadedExecutable);

    /// <summary>Opens the release page in the user's browser (with normal rights).</summary>
    void OpenReleasePage(AvailableUpdate update);
}
