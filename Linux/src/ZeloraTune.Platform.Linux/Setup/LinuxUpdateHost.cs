// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Setup;

/// <summary>
/// Linux side of updates: the app is installed by the distribution's package manager (deb, rpm, Arch), so a newer
/// release is announced and its page opened; the package itself is installed by the user.
/// </summary>
public sealed class LinuxUpdateHost : IPlatformUpdateHost
{
    public string CurrentVersion => LinuxInstallation.CurrentVersion;

    public string AssetSuffix => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "-linux-arm64.tar.gz" : "-linux-x64.tar.gz";

    public bool SupportsInPlaceInstall => false;

    public void StartInstall(string verifiedExecutable) =>
        throw new PlatformNotSupportedException("Linux packages are updated through the package manager.");

    public void OpenInBrowser(string url) => _ = LinuxTool.Launch("xdg-open", url) || LinuxTool.Launch("gio", "open", url);
}
