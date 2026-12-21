// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Text.Json;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Infrastructure.Updates;

/// <summary>
/// Reads the project's latest GitHub release (REST API, HTTPS). Only assets hosted under this repository's release
/// download URLs are considered; the version comes from the tag. Shared by the Windows and Linux update services.
/// </summary>
public static class GitHubReleases
{
    public const string Repository = "ozgunsero/ZeloraTune";
    public const string ChecksumFileName = "SHA256SUMS.txt";
    public const string LatestReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string ReleasePagePrefix = "https://github.com/" + Repository + "/releases/";
    public const string DownloadPrefix = "https://github.com/" + Repository + "/releases/download/";

    private const long MaxChecksumBytes = 64 * 1024;

    /// <summary>An <see cref="HttpClient"/> with a generic client name (nothing about the user or the computer).</summary>
    public static HttpClient CreateClient(string currentVersion)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ZeloraTune-Updater", currentVersion));
        return http;
    }

    /// <summary>
    /// The latest release when it is newer than <paramref name="currentVersion"/>, with the asset whose name ends in
    /// <paramref name="assetSuffix"/> and, when <paramref name="readChecksum"/>, its SHA-256 from <c>SHA256SUMS.txt</c>.
    /// </summary>
    public static async Task<AvailableUpdate?> GetNewerAsync(HttpClient http, string currentVersion, string assetSuffix, bool readChecksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null; // no release published yet
        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var streamScope = stream.ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var release = ParseRelease(document.RootElement, assetSuffix, out var checksumUrl);
        if (release is null || !IsNewer(release.Version, currentVersion))
            return null;

        if (readChecksum && release.AssetName is not null && checksumUrl is not null)
        {
            var sums = await GetSmallTextAsync(http, checksumUrl, cancellationToken).ConfigureAwait(false);
            release = release with { Sha256 = FindChecksum(sums, release.AssetName) };
        }

        return release;
    }

    /// <summary>Reads a <c>releases/latest</c> response; drafts, pre-releases and unparsable tags yield <c>null</c>.</summary>
    public static AvailableUpdate? ParseRelease(JsonElement release, string assetSuffix, out string? checksumUrl)
    {
        checksumUrl = null;
        if (release.ValueKind != JsonValueKind.Object ||
            Bool(release, "draft") || Bool(release, "prerelease") ||
            TryParseVersion(Str(release, "tag_name")) is not { } version)
            return null;

        var page = Str(release, "html_url");
        if (page is null || !page.StartsWith(ReleasePagePrefix, StringComparison.Ordinal))
            page = ReleasePagePrefix + "latest";

        string? assetName = null, assetUrl = null;
        long assetSize = 0;
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Str(asset, "name");
                var url = Str(asset, "browser_download_url");
                if (name is null || url is null || !IsTrustedDownloadUrl(url))
                    continue;
                if (string.Equals(name, ChecksumFileName, StringComparison.OrdinalIgnoreCase))
                    checksumUrl = url;
                else if (name.EndsWith(assetSuffix, StringComparison.OrdinalIgnoreCase) && assetName is null)
                    (assetName, assetUrl, assetSize) = (name, url, asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0);
            }
        }

        return new AvailableUpdate(version, page, Str(release, "body") ?? string.Empty, assetName, assetUrl, assetSize, null);
    }

    /// <summary><c>sha256sum</c> format: <c>&lt;hex&gt;  &lt;name&gt;</c> or <c>&lt;hex&gt; *&lt;name&gt;</c>.</summary>
    public static string? FindChecksum(string sums, string assetName)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit) &&
                string.Equals(parts[1].Trim().TrimStart('*'), assetName, StringComparison.OrdinalIgnoreCase))
                return parts[0].ToLowerInvariant();
        }

        return null;
    }

    public static Version? TryParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;
        var text = tag.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(text, out var version) ? version : null;
    }

    /// <summary>Compares with missing parts as 0, so 1.7.0 = 1.7.0.0.</summary>
    public static bool IsNewer(Version candidate, string current) =>
        TryParseVersion(current) is not { } running || Normalize(candidate) > Normalize(running);

    public static bool IsTrustedDownloadUrl(string url) =>
        url.StartsWith(DownloadPrefix, StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    private static async Task<string> GetSmallTextAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxChecksumBytes)
            return string.Empty;
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return text.Length > MaxChecksumBytes ? string.Empty : text;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
