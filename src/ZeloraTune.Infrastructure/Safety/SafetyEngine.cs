// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Safety;

/// <summary>
/// Single choke point for every irreversible change: honours exclusions and protection, creates a restore point when
/// the settings ask for one, and quarantines before deleting. An artifact whose backup failed is never deleted.
/// </summary>
public sealed partial class SafetyEngine(
    ISettingsService settings,
    IPlatformRestorePointService restorePoints,
    IQuarantineVault vault,
    IEnumerable<IPlatformArtifactHandler> handlers,
    IExclusionPolicy exclusions,
    TimeProvider time,
    ILogger<SafetyEngine> logger) : ISafetyEngine
{
    private readonly IReadOnlyList<IPlatformArtifactHandler> _handlers = handlers.ToArray();

    public async Task<SafetyCheckpoint> PrepareAsync(SafetyOperation operation, string description, CancellationToken cancellationToken = default)
    {
        var safety = settings.Current.Safety;
        var wanted = operation == SafetyOperation.ForceUninstall
            ? safety.CreateRestorePointBeforeForceUninstall
            : safety.CreateRestorePointBeforeRegistryChanges;

        RestorePointResult? restorePoint = null;
        if (wanted)
        {
            if (restorePoints.IsSupported)
            {
                restorePoint = await restorePoints.CreateAsync(description, cancellationToken).ConfigureAwait(false);
                if (!restorePoint.Created)
                    LogRestorePointNotCreated(operation, restorePoint.Message?.ToString() ?? string.Empty);
            }
            else
            {
                restorePoint = new RestorePointResult(false, null, new LocalizedMessage("Safety.RestorePointUnsupported"));
            }
        }

        return new SafetyCheckpoint(operation, restorePoint, time.GetUtcNow());
    }

    public async Task<(QuarantineEntry? Entry, BatchResult Result)> QuarantineAndDeleteAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        var results = new List<ItemResult>(artifacts.Count);

        var allowed = new List<ArtifactReference>(artifacts.Count);
        foreach (var artifact in artifacts)
        {
            if (IsExcluded(artifact))
                results.Add(new ItemResult(artifact.Location, ItemOutcome.Excluded, 0, new LocalizedMessage("Safety.Excluded")));
            else
                allowed.Add(artifact);
        }

        progress?.Report(new OperationProgress("Progress.Stage.BackingUp", 0, allowed.Count));

        QuarantineEntry? entry = null;
        IReadOnlyCollection<ArtifactReference> deletable = allowed;
        if (settings.Current.Safety.QuarantineEnabled && allowed.Count > 0)
        {
            entry = await vault.CreateAsync(operation, description, allowed, cancellationToken).ConfigureAwait(false);
            var backedUp = entry.Backups.Select(b => b.Artifact).ToHashSet();
            foreach (var missing in allowed.Where(a => !backedUp.Contains(a)))
                results.Add(new ItemResult(missing.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Safety.BackupFailed")));
            deletable = allowed.Where(backedUp.Contains).ToArray();
        }

        var done = 0;
        foreach (var artifact in deletable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handler = _handlers.FirstOrDefault(h => h.CanHandle(artifact.Kind));
            results.Add(handler is null
                ? new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Safety.NoHandler"))
                : await handler.DeleteAsync(artifact, cancellationToken).ConfigureAwait(false));
            progress?.Report(new OperationProgress("Progress.Stage.Cleaning", ++done, deletable.Count, CurrentItem: artifact.Location));
        }

        return (entry is { Backups.Count: > 0 } ? entry : null, new BatchResult(results));
    }

    public async Task<QuarantineEntry?> BackupAsync(
        SafetyOperation operation,
        string description,
        IReadOnlyList<ArtifactReference> artifacts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        if (!settings.Current.Safety.QuarantineEnabled || artifacts.Count == 0)
            return null;

        // The vault keeps no entry when nothing could be backed up.
        var entry = await vault.CreateAsync(operation, description, artifacts, cancellationToken).ConfigureAwait(false);
        return entry.Backups.Count > 0 ? entry : null;
    }

    private bool IsExcluded(ArtifactReference artifact) => artifact.Kind switch
    {
        ArtifactKind.File => exclusions.IsPathExcluded(artifact.Location),
        ArtifactKind.Directory => exclusions.IsPathExcluded(artifact.Location) || exclusions.ContainsExcludedPaths(artifact.Location),
        ArtifactKind.RegistryKey => exclusions.IsRegistryKeyExcluded(artifact.Location),
        ArtifactKind.RegistryValue or ArtifactKind.FirewallRule => exclusions.IsRegistryValueExcluded(artifact.Location, artifact.ValueName),
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore point before {Operation} was not created: {Reason}")]
    private partial void LogRestorePointNotCreated(SafetyOperation operation, string reason);
}
