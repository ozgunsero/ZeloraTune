// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Safety;

/// <summary>
/// Registry keys are exported/imported with <c>reg.exe</c> (standard .reg files the user can also inspect or merge
/// by hand). Single values — including Windows Firewall rules, which live as values under
/// <c>FirewallPolicy\FirewallRules</c> — are stored as typed JSON so restoring one never touches its siblings.
/// </summary>
public sealed class RegistryArtifactHandler : IPlatformArtifactHandler
{
    internal const string FirewallRulesKey = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    private const string KeyPayload = "key.reg";
    private const string ValuePayload = "value.json";

    public bool CanHandle(ArtifactKind kind) => kind is ArtifactKind.RegistryKey or ArtifactKind.RegistryValue or ArtifactKind.FirewallRule;

    public async Task<ArtifactBackup> BackupAsync(ArtifactReference artifact, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        Directory.CreateDirectory(destinationDirectory);

        if (artifact.Kind == ArtifactKind.RegistryKey)
        {
            var file = Path.Combine(destinationDirectory, KeyPayload);
            var result = await SystemTool.RunAsync("reg.exe", ["export", artifact.Location, file, "/y", RegViewSwitch], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded || !File.Exists(file))
                throw new InvalidOperationException($"reg export failed ({result.ExitCode}): {result.Combined}");
            return new ArtifactBackup(artifact, KeyPayload, new FileInfo(file).Length);
        }

        var name = artifact.ValueName ?? string.Empty;
        using var key = RegistryPath.Open(artifact.Location)
            ?? throw new InvalidOperationException($"Registry key not found: {artifact.Location}");
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            ?? throw new InvalidOperationException($"Registry value not found: {artifact}");
        var snapshot = RegistryValueSnapshot.From(key.GetValueKind(name), raw);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, PlatformJsonContext.Default.RegistryValueSnapshot);
        await File.WriteAllBytesAsync(Path.Combine(destinationDirectory, ValuePayload), bytes, cancellationToken).ConfigureAwait(false);
        return new ArtifactBackup(artifact, ValuePayload, snapshot.ApproximateSize);
    }

    public Task<ItemResult> DeleteAsync(ArtifactReference artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        try
        {
            if (artifact.Kind == ArtifactKind.RegistryKey)
            {
                if (!RegistryPath.TryParse(artifact.Location, out var hive, out var subKey) || subKey.Length == 0)
                    return Task.FromResult(new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Safety.InvalidRegistryPath")));

                using var root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);
                using (var existing = root.OpenSubKey(subKey))
                {
                    if (existing is null)
                        return Task.FromResult(new ItemResult(artifact.Location, ItemOutcome.NotFound));
                }

                root.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
                return Task.FromResult(new ItemResult(artifact.Location, ItemOutcome.Succeeded));
            }

            using var key = RegistryPath.Open(artifact.Location, writable: true);
            var name = artifact.ValueName ?? string.Empty;
            if (key is null || key.GetValue(name) is null)
                return Task.FromResult(new ItemResult(artifact.ToString(), ItemOutcome.NotFound));
            key.DeleteValue(name, throwOnMissingValue: false);
            return Task.FromResult(new ItemResult(artifact.ToString(), ItemOutcome.Succeeded));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return Task.FromResult(new ItemResult(artifact.ToString(), ItemOutcome.AccessDenied));
        }
        catch (IOException ex)
        {
            return Task.FromResult(new ItemResult(artifact.ToString(), ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
        }
    }

    public async Task<ItemResult> RestoreAsync(ArtifactBackup backup, string sourceDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var payload = Path.Combine(sourceDirectory, backup.PayloadFile);
        var artifact = backup.Artifact;

        if (artifact.Kind == ArtifactKind.RegistryKey)
        {
            var result = await SystemTool.RunAsync("reg.exe", ["import", payload, RegViewSwitch], cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.Succeeded
                ? new ItemResult(artifact.Location, ItemOutcome.Succeeded, backup.SizeBytes)
                : new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", result.Combined));
        }

        try
        {
            var snapshot = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(payload, cancellationToken).ConfigureAwait(false), PlatformJsonContext.Default.RegistryValueSnapshot)
                ?? throw new InvalidOperationException("Empty registry value backup.");

            if (!RegistryPath.TryParse(artifact.Location, out var hive, out var subKey))
                return new ItemResult(artifact.Location, ItemOutcome.Failed, 0, new LocalizedMessage("Safety.InvalidRegistryPath"));
            using var root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);
            using var key = root.CreateSubKey(subKey, writable: true);
            var name = artifact.ValueName ?? string.Empty;
            if (key.GetValue(name) is not null)
                return new ItemResult(artifact.ToString(), ItemOutcome.Skipped, 0, new LocalizedMessage("Safety.AlreadyExists"));

            key.SetValue(name, snapshot.ToValue(), snapshot.Kind);
            return new ItemResult(artifact.ToString(), ItemOutcome.Succeeded, backup.SizeBytes);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return new ItemResult(artifact.ToString(), ItemOutcome.AccessDenied);
        }
    }

    /// <summary>Forces the 64-bit view for <c>reg.exe</c> so paths mean the same as in <see cref="RegistryPath"/>.</summary>
    private static string RegViewSwitch => Environment.Is64BitOperatingSystem ? "/reg:64" : "/reg:32";
}

/// <summary>Typed, JSON-friendly copy of a registry value.</summary>
public sealed record RegistryValueSnapshot(RegistryValueKind Kind, string? Text, string[]? MultiText, string? Base64, long? Number)
{
    public long ApproximateSize => (Text?.Length ?? 0) * 2 + (MultiText?.Sum(t => t.Length * 2) ?? 0) + (Base64?.Length ?? 0) * 3 / 4 + (Number is null ? 0 : 8);

    public static RegistryValueSnapshot From(RegistryValueKind kind, object value) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => new(kind, (string)value, null, null, null),
        RegistryValueKind.MultiString => new(kind, null, (string[])value, null, null),
        RegistryValueKind.DWord => new(kind, null, null, null, (int)value),
        RegistryValueKind.QWord => new(kind, null, null, null, (long)value),
        _ => new(RegistryValueKind.Binary, null, null, Convert.ToBase64String(value as byte[] ?? []), null),
    };

    public object ToValue() => Kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => Text ?? string.Empty,
        RegistryValueKind.MultiString => MultiText ?? [],
        RegistryValueKind.DWord => unchecked((int)(Number ?? 0)),
        RegistryValueKind.QWord => Number ?? 0,
        _ => Convert.FromBase64String(Base64 ?? string.Empty),
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RegistryValueSnapshot))]
internal sealed partial class PlatformJsonContext : JsonSerializerContext;
