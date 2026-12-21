// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ServiceProcess;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// Windows services: the service's registry key is exported before <c>sc delete</c>. Restoring re-imports the key;
/// the Service Control Manager picks it up after a restart, which the result reports.
/// </summary>
public sealed class ServiceArtifactHandler : IPlatformArtifactHandler
{
    private const string Payload = "service.reg";

    internal static string KeyOf(string serviceName) => $@"HKLM\SYSTEM\CurrentControlSet\Services\{serviceName}";

    public bool CanHandle(ArtifactKind kind) => kind == ArtifactKind.Service;

    public async Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        Directory.CreateDirectory(destinationDirectory);
        var file = Path.Combine(destinationDirectory, Payload);
        var result = await SystemTool.RunAsync("reg.exe", ["export", KeyOf(artifact.Location), file, "/y", "/reg:64"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException($"Service backup failed ({result.ExitCode}): {result.Combined}");
        return new ArtifactBackup(artifact, Payload, new FileInfo(file).Length);
    }

    public async Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        try
        {
            using var service = new ServiceController(artifact.Location);
            if (service.Status is not ServiceControllerStatus.Stopped and not ServiceControllerStatus.StopPending && service.CanStop)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
        }
        catch (InvalidOperationException)
        {
            // Not installed (any more) or cannot be controlled; sc delete reports the real outcome.
        }
        catch (System.ServiceProcess.TimeoutException)
        {
        }

        var result = await SystemTool.RunAsync("sc.exe", ["delete", artifact.Location], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode switch
        {
            0 => new ItemResult(artifact.Location, ItemOutcome.Succeeded),
            1060 => new ItemResult(artifact.Location, ItemOutcome.NotFound),          // ERROR_SERVICE_DOES_NOT_EXIST
            5 => new ItemResult(artifact.Location, ItemOutcome.AccessDenied),
            1072 => new ItemResult(artifact.Location, ItemOutcome.ScheduledForReboot), // ERROR_SERVICE_MARKED_FOR_DELETE
            _ => new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", result.Combined)),
        };
    }

    public async Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var result = await SystemTool.RunAsync("reg.exe", ["import", Path.Combine(sourceDirectory, backup.PayloadFile), "/reg:64"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? new ItemResult(backup.Artifact.Location, ItemOutcome.ScheduledForReboot, 0, new LocalizedMessage("Safety.RebootRequired"))
            : new ItemResult(backup.Artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", result.Combined));
    }
}

/// <summary>
/// Scheduled tasks: the task definition is copied verbatim from <c>%WINDIR%\System32\Tasks</c> (UTF-16 XML), deleted with
/// <c>schtasks /Delete</c>, and re-registered from the saved XML with <c>schtasks /Create /XML</c>.
/// </summary>
public sealed class ScheduledTaskArtifactHandler : IPlatformArtifactHandler
{
    private const string Payload = "task.xml";

    internal static string TasksRoot => Path.Combine(Environment.SystemDirectory, "Tasks");

    /// <summary>Task path ("\Vendor\Updater") → definition file.</summary>
    internal static string DefinitionFile(string taskPath) => Path.Combine(TasksRoot, taskPath.TrimStart('\\'));

    public bool CanHandle(ArtifactKind kind) => kind == ArtifactKind.ScheduledTask;

    public async Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        Directory.CreateDirectory(destinationDirectory);
        var source = DefinitionFile(artifact.Location);
        var target = Path.Combine(destinationDirectory, Payload);
        await Task.Run(() => File.Copy(source, target, overwrite: true), cancellationToken).ConfigureAwait(false);
        return new ArtifactBackup(artifact, Payload, new FileInfo(target).Length);
    }

    public async Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (!File.Exists(DefinitionFile(artifact.Location)))
            return new ItemResult(artifact.Location, ItemOutcome.NotFound);
        var result = await SystemTool.RunAsync("schtasks.exe", ["/Delete", "/TN", artifact.Location, "/F"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? new ItemResult(artifact.Location, ItemOutcome.Succeeded)
            : new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", result.Combined));
    }

    public async Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (File.Exists(DefinitionFile(backup.Artifact.Location)))
            return new ItemResult(backup.Artifact.Location, ItemOutcome.Skipped, 0, new LocalizedMessage("Safety.AlreadyExists"));
        var result = await SystemTool.RunAsync(
            "schtasks.exe",
            ["/Create", "/TN", backup.Artifact.Location, "/XML", Path.Combine(sourceDirectory, backup.PayloadFile)],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? new ItemResult(backup.Artifact.Location, ItemOutcome.Succeeded)
            : new ItemResult(backup.Artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", result.Combined));
    }
}
