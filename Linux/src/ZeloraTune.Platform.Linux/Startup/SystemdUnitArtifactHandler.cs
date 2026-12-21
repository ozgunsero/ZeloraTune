// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.Platform.Linux.Startup;

/// <summary>
/// Backs up, removes and restores the user's own systemd units (<see cref="ArtifactKind.Service"/> with location
/// <c>user:name.service</c>): the unit file and whether it was enabled. System units are never deleted by the app —
/// they belong to packages — so <c>system:</c> locations are refused.
/// </summary>
public sealed class SystemdUnitArtifactHandler : IPlatformArtifactHandler
{
    public const string UserPrefix = "user:";

    public bool CanHandle(ArtifactKind kind) => kind == ArtifactKind.Service;

    public async Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var name = UserUnit(artifact);
        var file = Path.Combine(XdgDirectories.Current.SystemdUser, name);
        var content = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        var state = (await LinuxTool.TryReadAsync("systemctl", ["--user", "is-enabled", name], TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))?.Trim();
        var payload = Guid.NewGuid().ToString("N") + ".unit.json";
        var backup = new UnitBackup { Name = name, Content = content, Enabled = state == "enabled" };
        await File.WriteAllTextAsync(Path.Combine(destinationDirectory, payload), JsonSerializer.Serialize(backup, UnitJsonContext.Default.UnitBackup), cancellationToken).ConfigureAwait(false);
        return new ArtifactBackup(artifact, payload, content.Length);
    }

    public async Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        string name;
        try
        {
            name = UserUnit(artifact);
        }
        catch (InvalidOperationException)
        {
            return new ItemResult(artifact.Location, ItemOutcome.Skipped, 0, new LocalizedMessage("Safety.Protected"));
        }

        var file = Path.Combine(XdgDirectories.Current.SystemdUser, name);
        if (!File.Exists(file))
            return new ItemResult(artifact.Location, ItemOutcome.NotFound);
        _ = await LinuxTool.TryReadAsync("systemctl", ["--user", "disable", "--now", name], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        File.Delete(file);
        _ = await LinuxTool.TryReadAsync("systemctl", ["--user", "daemon-reload"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return new ItemResult(artifact.Location, ItemOutcome.Succeeded);
    }

    public async Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var json = await File.ReadAllTextAsync(Path.Combine(sourceDirectory, backup.PayloadFile), cancellationToken).ConfigureAwait(false);
        var unit = JsonSerializer.Deserialize(json, UnitJsonContext.Default.UnitBackup);
        if (unit is null || UserUnit(backup.Artifact) != unit.Name)
            return new ItemResult(backup.Artifact.Location, ItemOutcome.Failed);

        var folder = XdgDirectories.Current.SystemdUser;
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, unit.Name);
        if (File.Exists(file))
            return new ItemResult(backup.Artifact.Location, ItemOutcome.Skipped, 0, new LocalizedMessage("Safety.AlreadyExists"));
        await File.WriteAllTextAsync(file, unit.Content, cancellationToken).ConfigureAwait(false);
        _ = await LinuxTool.TryReadAsync("systemctl", ["--user", "daemon-reload"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (unit.Enabled)
            _ = await LinuxTool.TryReadAsync("systemctl", ["--user", "enable", unit.Name], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return new ItemResult(backup.Artifact.Location, ItemOutcome.Succeeded, unit.Content.Length);
    }

    /// <summary>The unit name of a <c>user:</c> location; anything else (system units, paths) is refused.</summary>
    private static string UserUnit(ArtifactReference artifact)
    {
        if (!artifact.Location.StartsWith(UserPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Only the user's own systemd units can be removed.");
        var name = artifact.Location[UserPrefix.Length..];
        if (name.Length == 0 || name.Contains('/', StringComparison.Ordinal) || name.StartsWith('.') || !name.Contains('.', StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid unit name.");
        return name;
    }
}

internal sealed class UnitBackup
{
    public string Name { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public bool Enabled { get; set; }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(UnitBackup))]
internal sealed partial class UnitJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
