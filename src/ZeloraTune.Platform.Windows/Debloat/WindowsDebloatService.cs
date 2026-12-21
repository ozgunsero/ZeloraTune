// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Debloat;

/// <summary>
/// Windows debloat, privacy and system tweaks (<see cref="DebloatCatalog"/>) and pre-installed app removal
/// (<see cref="AppxBloatCatalog"/>). Each tweak's state is read from the settings it touches, so the page always shows
/// what is really in effect — including changes made by hand or by other tools — and every tweak can be reverted to
/// the Windows default it documents.
/// </summary>
public sealed partial class WindowsDebloatService : IDebloatService
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";
    private const string PowerKey = @"SYSTEM\CurrentControlSet\Control\Power";

    private enum PartState
    {
        Applied,
        NotApplied,
        Missing,
    }

    private readonly IDebloatHost _host;
    private readonly ILogger _logger;

    public WindowsDebloatService(ILogger<WindowsDebloatService> logger)
        : this(new WindowsDebloatHost(), logger)
    {
    }

    internal WindowsDebloatService(IDebloatHost host, ILogger? logger = null)
    {
        _host = host;
        _logger = logger ?? NullLogger.Instance;
    }

    public bool IsSupported => true;

    public IReadOnlyList<DebloatRuleInfo> Rules { get; } = DebloatCatalog.Rules.Select(r => r.Info).ToArray();

    public Task<IReadOnlyList<DebloatRuleItem>> InspectAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var items = new List<DebloatRuleItem>(DebloatCatalog.Rules.Count);
        foreach (var rule in DebloatCatalog.Rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(new DebloatRuleItem(rule.Info, await ReadStateAsync(rule, cancellationToken).ConfigureAwait(false)));
        }

        return (IReadOnlyList<DebloatRuleItem>)items;
    }, cancellationToken);

    public IReadOnlyList<ArtifactReference> GetBackupArtifacts(IReadOnlyCollection<DebloatChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var artifacts = new List<ArtifactReference>();
        foreach (var part in changes.Select(c => DebloatCatalog.Find(c.RuleId)).OfType<TweakRule>().SelectMany(r => r.Parts))
        {
            switch (part)
            {
                case RegistryValuePart value when KeyExists(value.Hive, value.Key):
                    artifacts.Add(new ArtifactReference(ArtifactKind.RegistryKey, RegistryPath.Combine(value.Hive, value.Key)));
                    break;
                case RegistryKeyPart key when KeyExists(key.Hive, key.Key):
                    artifacts.Add(new ArtifactReference(ArtifactKind.RegistryKey, RegistryPath.Combine(key.Hive, key.Key)));
                    break;
                case ServicePart service when KeyExists(RegistryHive.LocalMachine, $@"{ServicesKey}\{service.Name}"):
                    artifacts.Add(new ArtifactReference(ArtifactKind.Service, service.Name));
                    break;
            }
        }

        return ArtifactSet.WithoutNested(artifacts);
    }

    public Task<IReadOnlyList<DebloatChangeResult>> ApplyAsync(
        IReadOnlyList<DebloatChange> changes,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(changes);
        var results = new List<DebloatChangeResult>(changes.Count);
        var done = 0;
        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress("Debloat.Stage.Applying", done, changes.Count, CurrentItem: change.RuleId));
            results.Add(await ApplyOneAsync(change, cancellationToken).ConfigureAwait(false));
            done++;
        }

        progress?.Report(new OperationProgress("Debloat.Stage.Applying", done, changes.Count));
        return (IReadOnlyList<DebloatChangeResult>)results;
    }, cancellationToken);

    public Task<IReadOnlyList<AppxBloatPackage>> FindPackagesAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var installed = _host.FindInstalledPackages();
        var provisioned = _host.FindProvisionedPackages();
        var provisionedFamilies = provisioned.Select(p => p.FamilyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packages = new Dictionary<string, AppxBloatPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in installed)
        {
            if (AppxBloatCatalog.Classify(package.Name) is not { } category || packages.ContainsKey(package.FamilyName))
                continue;
            packages[package.FamilyName] = new AppxBloatPackage(package.Name, package.FamilyName, package.FullName, package.DisplayName,
                package.Publisher, package.Version, category, provisionedFamilies.Contains(package.FamilyName));
        }

        // Provisioned only: not installed for this user, but Windows installs it for every new account.
        foreach (var package in provisioned)
        {
            if (AppxBloatCatalog.Classify(package.Name) is not { } category || packages.ContainsKey(package.FamilyName))
                continue;
            packages[package.FamilyName] = new AppxBloatPackage(package.Name, package.FamilyName, null, package.DisplayName,
                package.Publisher, package.Version, category, IsProvisioned: true);
        }

        return (IReadOnlyList<AppxBloatPackage>)packages.Values.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }, cancellationToken);

    public Task<IReadOnlyList<ItemResult>> RemovePackagesAsync(
        IReadOnlyList<AppxBloatPackage> packages,
        bool deprovision,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(packages);
        var results = new List<ItemResult>(packages.Count);
        var done = 0;
        foreach (var package in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress("Debloat.Stage.Removing", done++, packages.Count, CurrentItem: package.DisplayName));

            // The hard lock: whatever the caller passes, protected or unknown packages are never removed.
            if (AppxBloatCatalog.Classify(package.Name) is null || !AppxBloatCatalog.IsValidFamilyName(package.FamilyName)
                || !package.FamilyName.StartsWith(package.Name + "_", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new ItemResult(package.FamilyName, ItemOutcome.Excluded, 0, new LocalizedMessage("Debloat.Apps.Protected")));
                continue;
            }

            try
            {
                if (package.FullName is { } fullName)
                    await _host.RemovePackageAsync(fullName, cancellationToken).ConfigureAwait(false);
                if (deprovision && package.IsProvisioned)
                    await _host.DeprovisionPackageAsync(package.FamilyName, cancellationToken).ConfigureAwait(false);
                results.Add(new ItemResult(package.FamilyName, package.FullName is null && !deprovision ? ItemOutcome.Skipped : ItemOutcome.Succeeded));
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or UnauthorizedAccessException)
            {
                LogPackageRemovalFailed(package.FamilyName, ex);
                results.Add(new ItemResult(package.FamilyName, ItemOutcome.Failed, 0, new LocalizedMessage("Common.ErrorDetail", ex.Message)));
            }
        }

        progress?.Report(new OperationProgress("Debloat.Stage.Removing", done, packages.Count));
        return (IReadOnlyList<ItemResult>)results;
    }, cancellationToken);

    public bool OpenStorePage(string familyName) =>
        AppxBloatCatalog.IsValidFamilyName(familyName) && _host.OpenUri("ms-windows-store://pdp/?PFN=" + familyName);

    public Task<bool> RestartExplorerAsync(CancellationToken cancellationToken = default) => _host.RestartExplorerAsync(cancellationToken);

    // ---------- state ----------

    private async Task<DebloatState> ReadStateAsync(TweakRule rule, CancellationToken cancellationToken)
    {
        if (_host.BuildNumber < rule.MinBuild)
            return DebloatState.NotAvailable;

        var applied = 0;
        var present = 0;
        foreach (var part in rule.Parts)
        {
            var state = await ReadAsync(part, cancellationToken).ConfigureAwait(false);
            if (state == PartState.Missing)
                continue;
            present++;
            if (state == PartState.Applied)
                applied++;
        }

        return present == 0 ? DebloatState.NotAvailable
            : applied == present ? DebloatState.Applied
            : applied == 0 ? DebloatState.NotApplied
            : DebloatState.Partial;
    }

    private async Task<PartState> ReadAsync(TweakPart part, CancellationToken cancellationToken)
    {
        try
        {
            switch (part)
            {
                case RegistryValuePart value:
                {
                    using var key = OpenKey(value.Hive, value.Key);
                    return key?.GetValue(value.Name) is { } current && SameValue(current, value.Applied) ? PartState.Applied : PartState.NotApplied;
                }

                case RegistryKeyPart keyPart:
                {
                    using var key = OpenKey(keyPart.Hive, $@"{keyPart.Key}\{keyPart.SubKey}");
                    return key is not null && key.GetValue(string.Empty) is string { Length: 0 } ? PartState.Applied : PartState.NotApplied;
                }

                case ServicePart service:
                    return ReadServiceStart(service.Name) is { } start
                        ? start == service.Applied ? PartState.Applied : PartState.NotApplied
                        : PartState.Missing;

                case TaskPart task:
                    return await _host.IsTaskEnabledAsync(task.Path, cancellationToken).ConfigureAwait(false) switch
                    {
                        null => PartState.Missing,
                        false => PartState.Applied,
                        true => PartState.NotApplied,
                    };

                case PowerPlanPart:
                    return await _host.GetActivePowerSchemeAsync(cancellationToken).ConfigureAwait(false) is { } active
                           && (active == DebloatCatalog.UltimatePlan || active == DebloatCatalog.UltimateTemplate)
                        ? PartState.Applied
                        : PartState.NotApplied;

                case HibernationPart:
                {
                    using var key = OpenKey(RegistryHive.LocalMachine, PowerKey);
                    return key?.GetValue("HibernateEnabled") is int enabled ? enabled == 0 ? PartState.Applied : PartState.NotApplied : PartState.Missing;
                }

                default:
                    return PartState.Missing;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return PartState.NotApplied;
        }
    }

    private ServiceStart? ReadServiceStart(string name)
    {
        using var key = OpenKey(RegistryHive.LocalMachine, $@"{ServicesKey}\{name}");
        if (key?.GetValue("Start") is not int start)
            return null;
        return start switch
        {
            2 => key.GetValue("DelayedAutostart") is 1 ? ServiceStart.AutomaticDelayed : ServiceStart.Automatic,
            3 => ServiceStart.Manual,
            4 => ServiceStart.Disabled,
            _ => ServiceStart.Automatic, // boot/system drivers never appear in the catalog
        };
    }

    private static bool SameValue(object current, object expected) => (current, expected) switch
    {
        (int a, int b) => a == b,
        (string a, string b) => string.Equals(a.Trim(), b, StringComparison.Ordinal),
        _ => false,
    };

    // ---------- apply / revert ----------

    private async Task<DebloatChangeResult> ApplyOneAsync(DebloatChange change, CancellationToken cancellationToken)
    {
        if (DebloatCatalog.Find(change.RuleId) is not { } rule)
            return new DebloatChangeResult(change.RuleId, change.Apply, ItemOutcome.NotFound, DebloatState.NotAvailable);
        if (_host.BuildNumber < rule.MinBuild)
            return new DebloatChangeResult(change.RuleId, change.Apply, ItemOutcome.Skipped, DebloatState.NotAvailable);

        LocalizedMessage? error = null;
        foreach (var part in rule.Parts)
        {
            try
            {
                await ChangeAsync(part, change.Apply, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
                LogTweakFailed(rule.Info.Id, ex);
                error ??= new LocalizedMessage("Debloat.AccessDenied");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or COMException)
            {
                LogTweakFailed(rule.Info.Id, ex);
                error ??= new LocalizedMessage("Common.ErrorDetail", ex.Message);
            }
        }

        if (rule.RefreshesMouse)
            RefreshMouse();

        var state = await ReadStateAsync(rule, cancellationToken).ConfigureAwait(false);
        var reached = change.Apply ? state == DebloatState.Applied : state is DebloatState.NotApplied or DebloatState.NotAvailable;
        return reached
            ? new DebloatChangeResult(change.RuleId, change.Apply, ItemOutcome.Succeeded, state)
            : new DebloatChangeResult(change.RuleId, change.Apply, error?.Key == "Debloat.AccessDenied" ? ItemOutcome.AccessDenied : ItemOutcome.Failed, state,
                error ?? new LocalizedMessage("Debloat.NotFullyApplied"));
    }

    private async Task ChangeAsync(TweakPart part, bool apply, CancellationToken cancellationToken)
    {
        switch (part)
        {
            case RegistryValuePart value:
                SetRegistryValue(value, apply);
                break;

            case RegistryKeyPart keyPart:
                using (var root = _host.OpenBaseKey(keyPart.Hive))
                {
                    if (apply)
                    {
                        using var key = root.CreateSubKey($@"{keyPart.Key}\{keyPart.SubKey}", writable: true);
                        key.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
                    }
                    else
                    {
                        root.DeleteSubKeyTree(keyPart.Key, throwOnMissingSubKey: false);
                    }
                }

                break;

            case ServicePart service:
                if (ReadServiceStart(service.Name) is null)
                    break;
                var start = apply ? service.Applied : service.Default;
                await _host.SetServiceStartAsync(service.Name, start, cancellationToken).ConfigureAwait(false);
                if (start == ServiceStart.Disabled)
                    await _host.SetServiceRunningAsync(service.Name, run: false, cancellationToken).ConfigureAwait(false);
                else if (start is ServiceStart.Automatic or ServiceStart.AutomaticDelayed)
                    await _host.SetServiceRunningAsync(service.Name, run: true, cancellationToken).ConfigureAwait(false);
                break;

            case TaskPart task:
                if (await _host.IsTaskEnabledAsync(task.Path, cancellationToken).ConfigureAwait(false) is not null)
                    await _host.SetTaskEnabledAsync(task.Path, enabled: !apply, cancellationToken).ConfigureAwait(false);
                break;

            case PowerPlanPart:
                await ChangePowerPlanAsync(apply, cancellationToken).ConfigureAwait(false);
                break;

            case HibernationPart:
                await _host.RunPowerCfgAsync(["/hibernate", apply ? "off" : "on"], cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private void SetRegistryValue(RegistryValuePart value, bool apply)
    {
        using var root = _host.OpenBaseKey(value.Hive);
        var target = apply ? value.Applied : value.Default;
        if (target is not null)
        {
            using var key = root.CreateSubKey(value.Key, writable: true);
            key.SetValue(value.Name, target, value.Kind);
            return;
        }

        using (var key = root.OpenSubKey(value.Key, writable: true))
        {
            if (key is null)
                return;
            key.DeleteValue(value.Name, throwOnMissingValue: false);
            if (key.ValueCount > 0 || key.SubKeyCount > 0 || !IsPolicyKey(value.Key))
                return;
        }

        // A policy key the tweak created and left empty goes too, so reverting leaves no trace.
        root.DeleteSubKey(value.Key, throwOnMissingSubKey: false);
    }

    private static bool IsPolicyKey(string key) => key.Contains(@"\Policies\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Applying duplicates the hidden Ultimate Performance template under the app's own GUID (once) and activates it;
    /// reverting activates Windows' Balanced plan and deletes that copy.
    /// </summary>
    private async Task ChangePowerPlanAsync(bool apply, CancellationToken cancellationToken)
    {
        var ours = DebloatCatalog.UltimatePlan.ToString();
        var schemes = await _host.ListPowerSchemesAsync(cancellationToken).ConfigureAwait(false);
        if (apply)
        {
            if (!schemes.Contains(DebloatCatalog.UltimatePlan))
                await _host.RunPowerCfgAsync(["/duplicatescheme", DebloatCatalog.UltimateTemplate.ToString(), ours], cancellationToken).ConfigureAwait(false);
            await _host.RunPowerCfgAsync(["/setactive", ours], cancellationToken).ConfigureAwait(false);
            return;
        }

        await _host.RunPowerCfgAsync(["/setactive", DebloatCatalog.BalancedPlan.ToString()], cancellationToken).ConfigureAwait(false);
        if (schemes.Contains(DebloatCatalog.UltimatePlan))
            await _host.RunPowerCfgAsync(["/delete", ours], cancellationToken).ConfigureAwait(false);
    }

    private void RefreshMouse()
    {
        using var key = OpenKey(RegistryHive.CurrentUser, @"Control Panel\Mouse");
        _host.RefreshMouseSettings(Number(key, "MouseSpeed", 1), Number(key, "MouseThreshold1", 6), Number(key, "MouseThreshold2", 10));

        static int Number(RegistryKey? key, string name, int fallback) =>
            int.TryParse(key?.GetValue(name) as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    // ---------- registry helpers ----------

    private RegistryKey? OpenKey(RegistryHive hive, string subKey)
    {
        using var root = _host.OpenBaseKey(hive);
        return root.OpenSubKey(subKey);
    }

    private bool KeyExists(RegistryHive hive, string subKey)
    {
        try
        {
            using var key = OpenKey(hive, subKey);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tweak {Rule} could not be fully changed.")]
    private partial void LogTweakFailed(string rule, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Package {Package} could not be removed.")]
    private partial void LogPackageRemovalFailed(string package, Exception exception);
}
