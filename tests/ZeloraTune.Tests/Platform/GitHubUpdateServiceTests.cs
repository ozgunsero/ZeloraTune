// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using ZeloraTune.Infrastructure.Updates;

namespace ZeloraTune.Tests.Platform;

public class GitHubUpdateServiceTests
{
    private const string Download = "https://github.com/ozgunsero/ZeloraTune/releases/download/1.7.0.3/";

    private static JsonElement Release(string tag, bool prerelease = false, string? extraAsset = null) => JsonElement.Parse($$"""
        {
          "tag_name": "{{tag}}", "draft": false, "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "https://github.com/ozgunsero/ZeloraTune/releases/tag/{{tag}}", "body": "notes",
          "assets": [
            {{extraAsset ?? ""}}
            { "name": "ZeloraTune-with-AI-1.7.0.3-win-arm64.exe", "size": 10, "browser_download_url": "{{Download}}ZeloraTune-with-AI-1.7.0.3-win-arm64.exe" },
            { "name": "ZeloraTune-with-AI-1.7.0.3-win-x64.exe", "size": 20, "browser_download_url": "{{Download}}ZeloraTune-with-AI-1.7.0.3-win-x64.exe" },
            { "name": "SHA256SUMS.txt", "size": 1, "browser_download_url": "{{Download}}SHA256SUMS.txt" }
          ]
        }
        """);

    [Fact]
    public void Picks_the_executable_for_the_architecture_and_the_checksum_file()
    {
        var update = GitHubReleases.ParseRelease(Release("1.7.0.3"), "-win-x64.exe", out var sums);

        Assert.NotNull(update);
        Assert.Equal(new Version(1, 7, 0, 3), update.Version);
        Assert.Equal("ZeloraTune-with-AI-1.7.0.3-win-x64.exe", update.AssetName);
        Assert.Equal(20, update.AssetSize);
        Assert.Equal(Download + "SHA256SUMS.txt", sums);
        Assert.False(update.CanInstall); // no checksum yet
    }

    [Fact]
    public void Ignores_prereleases_and_assets_hosted_elsewhere()
    {
        Assert.Null(GitHubReleases.ParseRelease(Release("1.8.0", prerelease: true), "-win-x64.exe", out _));

        var foreign = """{ "name": "evil-win-x64.exe", "size": 5, "browser_download_url": "https://evil.example/evil-win-x64.exe" },""";
        var update = GitHubReleases.ParseRelease(Release("1.7.0.3", extraAsset: foreign), "-win-x64.exe", out _);
        Assert.Equal("ZeloraTune-with-AI-1.7.0.3-win-x64.exe", update!.AssetName);
    }

    [Theory]
    [InlineData("1.7.0.3", "1.7.0.2", true)]
    [InlineData("v1.8", "1.7.0.2", true)]
    [InlineData("1.7.0.2", "1.7.0.2", false)]
    [InlineData("1.7.0", "1.7.0.0", false)]
    [InlineData("1.5.0.1", "1.7.0.2", false)]
    public void Compares_versions(string tag, string current, bool newer) =>
        Assert.Equal(newer, GitHubReleases.IsNewer(GitHubReleases.TryParseVersion(tag)!, current));

    [Fact]
    public void Reads_sha256sum_files()
    {
        var hash = new string('a', 64);
        var sums = $"{new string('b', 64)}  other.exe\r\n{hash.ToUpperInvariant()} *ZeloraTune-with-AI-1.7.0.3-win-x64.exe\n";

        Assert.Equal(hash, GitHubReleases.FindChecksum(sums, "ZeloraTune-with-AI-1.7.0.3-win-x64.exe"));
        Assert.Null(GitHubReleases.FindChecksum(sums, "missing.exe"));
        Assert.Null(GitHubReleases.FindChecksum("xyz  missing.exe", "missing.exe"));
    }

    [Theory]
    [InlineData(Download + "a.exe", true)]
    [InlineData("http://github.com/ozgunsero/ZeloraTune/releases/download/1/a.exe", false)]
    [InlineData("https://github.com/someone/ZeloraTune/releases/download/1/a.exe", false)]
    [InlineData("https://github.com.evil.example/ozgunsero/ZeloraTune/releases/download/1/a.exe", false)]
    public void Accepts_downloads_only_from_this_repository(string url, bool trusted) =>
        Assert.Equal(trusted, GitHubReleases.IsTrustedDownloadUrl(url));
}
