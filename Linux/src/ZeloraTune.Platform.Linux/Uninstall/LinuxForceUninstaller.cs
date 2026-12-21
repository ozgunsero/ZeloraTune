// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Interop;

namespace ZeloraTune.Platform.Linux.Uninstall;

/// <summary>
/// Force removal on Linux: the leftover scan plus the app's own registration (an AppImage's file and menu entry) and
/// the processes it is running — found by executable path, Flatpak sandbox id, snap mount or the AppImage runtime's
/// <c>APPIMAGE</c> variable. Packages themselves are never forced out of the package database.
/// </summary>
public sealed class LinuxForceUninstaller(IPlatformLeftoverScanner leftovers, IPlatformUninstaller uninstaller, IPlatformProtectionPolicy protection) : IPlatformForceUninstaller
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);

    public async Task<ForceUninstallAnalysis> AnalyzeAsync(InstalledApp app, IExclusionPolicy exclusions, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        var items = new List<Leftover>(await leftovers.ScanAsync(app, exclusions, progress, cancellationToken).ConfigureAwait(false));
        foreach (var artifact in uninstaller.GetRegistrationArtifacts(app))
        {
            if (items.All(i => i.Artifact.Location != artifact.Location) && File.Exists(artifact.Location) && !exclusions.IsPathExcluded(artifact.Location))
                items.Add(new Leftover(artifact, new FileInfo(artifact.Location).Length, LeftoverConfidence.High, new LocalizedMessage("Leftover.Reason.Registration")));
        }

        var processes = await Task.Run(() => FindProcesses(app), cancellationToken).ConfigureAwait(false);
        return new ForceUninstallAnalysis(app, processes, items);
    }

    public Task<IReadOnlyList<ItemResult>> EndProcessesAsync(IReadOnlyList<RunningProcessInfo> processes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processes);
        return Task.Run<IReadOnlyList<ItemResult>>(() =>
        {
            var results = new List<ItemResult>();
            foreach (var info in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (protection.IsCriticalProcess(info.Name))
                {
                    results.Add(new ItemResult(info.Name, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Protected")));
                    continue;
                }

                try
                {
                    using var process = Process.GetProcessById(info.ProcessId);
                    _ = LibC.Kill(info.ProcessId, LibC.SigTerm);
                    if (!process.WaitForExit(ExitTimeout))
                        process.Kill(entireProcessTree: true);
                    results.Add(new ItemResult(info.Name, ItemOutcome.Succeeded));
                }
                catch (ArgumentException)
                {
                    results.Add(new ItemResult(info.Name, ItemOutcome.Succeeded)); // already gone
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    results.Add(new ItemResult(info.Name, ItemOutcome.AccessDenied, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
                }
            }

            return results;
        }, cancellationToken);
    }

    private static List<RunningProcessInfo> FindProcesses(InstalledApp app)
    {
        var manager = app.PlatformData.GetValueOrDefault(LinuxUninstaller.ManagerKey);
        var package = app.PlatformData.GetValueOrDefault(LinuxUninstaller.PackageKey);
        var image = app.PlatformData.GetValueOrDefault(LinuxUninstaller.AppImageKey);
        string? program = null;
        if (app.PlatformData.GetValueOrDefault(LinuxUninstaller.DesktopFileKey) is { } desktop && DesktopEntry.TryLoad(desktop)?.Program is { } p)
            program = Path.IsPathRooted(p) ? p : LinuxTool.TrustedDirectories.Select(d => Path.Combine(d, p)).FirstOrDefault(File.Exists);
        var folder = app.InstallLocation is { Length: > 1 } location && manager is not ("flatpak" or "snap") ? location.TrimEnd('/') + "/" : null;

        var result = new List<RunningProcessInfo>();
        foreach (var pid in ProcFs.ProcessIds())
        {
            var exe = ProcFs.ExecutablePath(pid);
            var match = manager switch
            {
                "flatpak" => ProcFs.Read($"/proc/{pid}/root/.flatpak-info")?.Contains($"name={package}\n", StringComparison.Ordinal) == true,
                "snap" => exe?.StartsWith($"/snap/{package}/", StringComparison.Ordinal) == true,
                "appimage" => image is not null && ProcFs.Read($"/proc/{pid}/environ")?.Split('\0').Contains("APPIMAGE=" + image) == true,
                _ => (program is not null && exe == program) || (folder is not null && exe?.StartsWith(folder, StringComparison.Ordinal) == true),
            };
            if (match && ProcFs.ProcessName(pid) is { } name)
                result.Add(new RunningProcessInfo(pid, name, exe ?? name));
        }

        return result;
    }
}
