// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace ZeloraTune.App.Services;

/// <summary>OS shell integration for view models (reveal in Explorer, open System Restore).</summary>
public interface IShellService
{
    /// <summary>Opens Explorer with <paramref name="path"/> selected (or opens the folder itself).</summary>
    void Reveal(string path);

    /// <summary>Opens the Windows System Restore wizard.</summary>
    void OpenSystemRestore();
}

internal sealed class ShellService : IShellService
{
    public void Reveal(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        // explorer.exe needs exactly: /select,"C:\path" (it does not follow standard argv quoting).
        var arguments = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
        using var _ = Process.Start(new ProcessStartInfo(explorer, arguments) { UseShellExecute = false });
    }

    public void OpenSystemRestore()
    {
        using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "rstrui.exe")) { UseShellExecute = true });
    }
}
