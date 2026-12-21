// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Setup;

/// <summary>
/// Windows side of updates. The installed copy installs a verified download by starting it as its installer
/// (<c>--install --wait-for-pid=… --launch</c>): the new version waits for this process to exit, updates the installation
/// in place (same folder, settings kept) and opens itself. A portable copy is updated by hand from the release page.
/// </summary>
public sealed class WindowsUpdateHost(IPlatformInstallation installation) : IPlatformUpdateHost
{
    public const string WaitForPidPrefix = "--wait-for-pid=";
    public const string LaunchArgument = "--launch";

    public string CurrentVersion => WindowsInstallation.CurrentVersion;

    public string AssetSuffix => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "-win-arm64.exe" : "-win-x64.exe";

    public bool SupportsInPlaceInstall => installation.Mode == InstallationMode.Installed;

    public void StartInstall(string verifiedExecutable)
    {
        var start = new ProcessStartInfo(verifiedExecutable) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
        start.ArgumentList.Add("--install");
        start.ArgumentList.Add(WaitForPidPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(LaunchArgument);
        Process.Start(start)?.Dispose();
    }

    /// <summary>The browser must not inherit administrator rights.</summary>
    public void OpenInBrowser(string url) =>
        UnelevatedProcess.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), url, null).Dispose();
}
