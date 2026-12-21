// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Updates;

/// <summary>
/// Updates from the project's GitHub releases.
/// <list type="bullet">
/// <item>The latest release comes from the GitHub REST API over HTTPS; its tag is the version.</item>
/// <item>Only an executable for this architecture, downloaded from this repository's release URLs, is accepted, and only
/// when the release also publishes <c>SHA256SUMS.txt</c>: size and SHA-256 must match before anything runs.</item>
/// <item>The download goes into the admin-only data folder, so no non-elevated process can swap it between the check and
/// the start.</item>
/// <item>Installing (or, where the platform cannot install in place, opening the release page) is left to
/// <see cref="IPlatformUpdateHost"/>.</item>
/// </list>
/// </summary>
public sealed partial class GitHubUpdateService : IUpdateService, IDisposable
{
    private const long MaxExecutableBytes = 512L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly IPlatformUpdateHost _host;
    private readonly string _updatesDirectory;
    private readonly ILogger<GitHubUpdateService> _logger;

    public GitHubUpdateService(IAppPaths paths, IPlatformUpdateHost host, ILogger<GitHubUpdateService> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _logger = logger;
        _updatesDirectory = Path.Combine(paths.ProtectedDataDirectory, "Updates");
        _http = GitHubReleases.CreateClient(host.CurrentVersion);
    }

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var release = await GitHubReleases.GetNewerAsync(_http, _host.CurrentVersion, _host.AssetSuffix, readChecksum: _host.SupportsInPlaceInstall, cancellationToken)
            .ConfigureAwait(false);
        if (release is not null)
            LogUpdateFound(release.Version, release.CanInstall);
        return release;
    }

    public async Task<string> DownloadAsync(AvailableUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!_host.SupportsInPlaceInstall || !update.CanInstall || !GitHubReleases.IsTrustedDownloadUrl(update.AssetUrl!))
            throw new InvalidOperationException("This release cannot be installed from inside the app.");
        if (update.AssetSize is <= 0 or > MaxExecutableBytes)
            throw new InvalidDataException("Unexpected download size.");

        // Inside the protected data root: inherits its admin-only access list.
        if (Directory.Exists(_updatesDirectory))
            Directory.Delete(_updatesDirectory, recursive: true);
        Directory.CreateDirectory(_updatesDirectory);
        var target = Path.Combine(_updatesDirectory, "ZeloraTune-update.exe");

        using var response = await _http.GetAsync(update.AssetUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("The download was redirected away from HTTPS.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using (input.ConfigureAwait(false))
        await using (output.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > update.AssetSize)
                    break;
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                progress?.Report((double)total / update.AssetSize);
            }
        }

        var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
        if (total != update.AssetSize || !string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            LogChecksumMismatch(update.Version);
            throw new InvalidDataException("The download does not match the published SHA-256 checksum.");
        }

        return target;
    }

    public void StartInstall(string downloadedExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadedExecutable);
        var full = Path.GetFullPath(downloadedExecutable);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(_updatesDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only a verified download can be started.");
        _host.StartInstall(full);
    }

    public void OpenReleasePage(AvailableUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.ReleasePageUrl.StartsWith(GitHubReleases.ReleasePagePrefix, StringComparison.Ordinal))
            _host.OpenInBrowser(update.ReleasePageUrl);
    }

    public void Dispose() => _http.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {Version} available (installable: {Installable}).")]
    private partial void LogUpdateFound(Version version, bool installable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Downloaded update {Version} does not match its published checksum; deleted.")]
    private partial void LogChecksumMismatch(Version version);
}
