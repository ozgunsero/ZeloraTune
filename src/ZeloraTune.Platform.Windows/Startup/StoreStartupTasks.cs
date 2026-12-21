// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace ZeloraTune.Platform.Windows.Startup;

/// <summary>A Store (MSIX) app's startup task as Windows Settings and Task Manager show it.</summary>
/// <param name="FamilyName">Package family name.</param>
/// <param name="TaskId">The task's id in the package manifest.</param>
/// <param name="DisplayName">The task's display name (the app's name when the manifest gives a resource reference).</param>
/// <param name="Publisher">Package publisher display name.</param>
/// <param name="ExecutablePath">Full path of the program the task starts.</param>
/// <param name="State">0 disabled, 1 disabled by the user, 2 enabled, 3 disabled by policy, 4 enabled by policy.</param>
internal sealed record StoreStartupTask(string FamilyName, string TaskId, string DisplayName, string? Publisher, string? ExecutablePath, int State)
{
    public bool IsEnabled => State is StoreStartupTasks.Enabled or StoreStartupTasks.EnabledByPolicy;

    /// <summary>Policy-controlled tasks can only be changed by the administrator's policy.</summary>
    public bool CanToggle => State is StoreStartupTasks.Disabled or StoreStartupTasks.DisabledByUser or StoreStartupTasks.Enabled;
}

/// <summary>
/// Store app startup tasks (<c>windows.startupTask</c>). Windows keeps each task's state in the user's
/// <c>AppModel\SystemAppData\{family}\{taskId}</c> key; <c>State</c> 1 ("disabled by user") is what Settings and Task
/// Manager write when you switch an app off, and an app cannot turn itself back on from there.
/// </summary>
internal static class StoreStartupTasks
{
    public const int Disabled = 0;
    public const int DisabledByUser = 1;
    public const int Enabled = 2;
    public const int DisabledByPolicy = 3;
    public const int EnabledByPolicy = 4;

    internal const string SystemAppData = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    /// <summary>Every startup task of the packages installed for the current user that has a state.</summary>
    public static IReadOnlyList<StoreStartupTask> Read(CancellationToken cancellationToken)
    {
        Dictionary<string, global::Windows.ApplicationModel.Package> packages;
        try
        {
            packages = new Dictionary<string, global::Windows.ApplicationModel.Package>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                if (!package.IsFramework && !package.IsResourcePackage)
                    packages.TryAdd(package.Id.FamilyName, package);
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return [];
        }

        using var data = Registry.CurrentUser.OpenSubKey(SystemAppData);
        if (data is null)
            return [];

        var tasks = new List<StoreStartupTask>();
        foreach (var family in data.GetSubKeyNames())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!packages.TryGetValue(family, out var package))
                continue; // state left behind by an app that is no longer installed

            var manifest = ManifestTasks(package);
            using var familyKey = data.OpenSubKey(family);
            if (familyKey is null)
                continue;
            foreach (var taskId in familyKey.GetSubKeyNames())
            {
                using var taskKey = familyKey.OpenSubKey(taskId);
                if (taskKey?.GetValue("State") is not int state)
                    continue;
                // A never-enabled task the current version no longer declares is noise left by an older version.
                if (!manifest.TryGetValue(taskId, out var declared) && state == Disabled)
                    continue;
                tasks.Add(new StoreStartupTask(
                    family,
                    taskId,
                    declared.DisplayName ?? SafeGet(() => package.DisplayName) ?? family,
                    SafeGet(() => package.PublisherDisplayName),
                    declared.Executable,
                    state));
            }
        }

        return tasks;
    }

    /// <summary>Writes the state Settings writes: enabled (2) or disabled by the user (1, with the time it was disabled).</summary>
    public static void SetEnabled(string familyName, string taskId, bool enabled) => SetEnabled(Registry.CurrentUser, familyName, taskId, enabled);

    /// <param name="userRoot">The user's hive (tests pass a throwaway key).</param>
    /// <param name="familyName">Package family name.</param>
    /// <param name="taskId">Startup task id.</param>
    /// <param name="enabled">Switch on or off.</param>
    internal static void SetEnabled(RegistryKey userRoot, string familyName, string taskId, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(userRoot);
        using var key = userRoot.OpenSubKey($@"{SystemAppData}\{familyName}\{taskId}", writable: true)
            ?? throw new InvalidOperationException($"Startup task {familyName}\\{taskId} not found.");
        if (key.GetValue("State") is int state && state is DisabledByPolicy or EnabledByPolicy)
            throw new UnauthorizedAccessException("The startup task is controlled by policy.");

        key.SetValue("State", enabled ? Enabled : DisabledByUser, RegistryValueKind.DWord);
        if (enabled)
            key.SetValue("UserEnabledStartupOnce", 1, RegistryValueKind.DWord);
        else
            key.SetValue("LastDisabledTime", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), RegistryValueKind.QWord);
    }

    /// <summary>The <c>windows.startupTask</c> extensions of the package manifest, by task id.</summary>
    private static Dictionary<string, (string? DisplayName, string? Executable)> ManifestTasks(global::Windows.ApplicationModel.Package package)
    {
        var result = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        var folder = SafeGet(() => package.InstalledPath);
        if (folder is null)
            return result;
        try
        {
            var manifest = XDocument.Load(Path.Combine(folder, "AppxManifest.xml"));
            foreach (var extension in manifest.Descendants().Where(e => e.Name.LocalName == "Extension"
                                                                         && (string?)e.Attribute("Category") == "windows.startupTask"))
            {
                var task = extension.Elements().FirstOrDefault(e => e.Name.LocalName == "StartupTask");
                if (task?.Attribute("TaskId")?.Value is not { } taskId)
                    continue;
                var displayName = task.Attribute("DisplayName")?.Value;
                if (displayName is null || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    displayName = null;
                var executable = extension.Attribute("Executable")?.Value ?? extension.Parent?.Parent?.Attribute("Executable")?.Value;
                result[taskId] = (displayName, executable is null ? null : Path.GetFullPath(Path.Combine(folder, executable.Replace('/', '\\'))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException)
        {
        }

        return result;
    }

    private static string? SafeGet(Func<string> read)
    {
        try
        {
            var value = read();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
