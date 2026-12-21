// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Safety;

namespace ZeloraTune.App.Services;

/// <summary>OS shell integration for view models (reveal in the file manager, open the snapshot tool).</summary>
public interface IShellService
{
    /// <summary>Opens the file manager with <paramref name="path"/> selected (or opens the folder itself).</summary>
    void Reveal(string path);

    /// <summary>Opens the system snapshot tool (Timeshift / Snapper GUI).</summary>
    void OpenSystemRestore();
}

/// <summary>
/// The freedesktop <c>org.freedesktop.FileManager1.ShowItems</c> D-Bus call selects the file in Files (Nautilus),
/// Dolphin, Nemo, Caja and Thunar; <c>xdg-open</c> on the folder is the fallback.
/// </summary>
internal sealed class ShellService(IPlatformRestorePointService restorePoints) : IShellService
{
    public void Reveal(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? full;
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            OpenFolder(folder);
            return;
        }

        // busctl starting is not enough: without a FileManager1 service (WSLg, minimal desktops) the call itself fails.
        var uri = new Uri(full).AbsoluteUri;
        _ = Task.Run(async () =>
        {
            var shown = await LinuxTool.TryReadAsync("busctl", ["--user", "call", "org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                "org.freedesktop.FileManager1", "ShowItems", "ass", "1", uri, string.Empty], TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (shown is null)
                OpenFolder(folder);
        });
    }

    private static void OpenFolder(string folder) => _ = LinuxTool.Launch("xdg-open", folder) || LinuxTool.Launch("gio", "open", folder);

    public void OpenSystemRestore()
    {
        if (restorePoints is LinuxSnapshotService snapshots)
            _ = snapshots.OpenRestoreTool();
    }
}
