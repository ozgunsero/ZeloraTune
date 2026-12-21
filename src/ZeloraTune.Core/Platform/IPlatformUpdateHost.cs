// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Platform;

/// <summary>The platform side of updates: which release asset fits, and how an update is installed or opened.</summary>
public interface IPlatformUpdateHost
{
    /// <summary>The running version (e.g. <c>1.7.0.3</c>).</summary>
    string CurrentVersion { get; }

    /// <summary>End of the release asset name for this computer (e.g. <c>-win-x64.exe</c>).</summary>
    string AssetSuffix { get; }

    /// <summary><c>true</c> when this copy can install a verified download itself (Windows, installed copy).</summary>
    bool SupportsInPlaceInstall { get; }

    /// <summary>Starts a verified download as the installer of this copy; the caller exits afterwards.</summary>
    void StartInstall(string verifiedExecutable);

    /// <summary>Opens a web page in the user's browser with normal user rights.</summary>
    void OpenInBrowser(string url);
}
