// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;
using ZeloraTune.Platform.Windows.Interop;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Platform.Windows.Startup;

/// <summary>
/// Startup entries from every place Windows launches programs automatically. Enabling/disabling is reversible and
/// uses the same mechanisms as Task Manager (the <c>StartupApproved</c> flags), Task Scheduler and the Service Control
/// Manager. Impact is an estimate from the program's size and kind — Windows does not expose per-entry boot cost.
/// </summary>
public sealed partial class WindowsStartupManager : IPlatformStartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Run32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";
    private const string TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly string _disabledServicesFile;
    private readonly ILogger<WindowsStartupManager> _logger;

    public WindowsStartupManager(IAppPaths paths, ILogger<WindowsStartupManager> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _disabledServicesFile = Path.Combine(paths.DataDirectory, "startup-disabled-services.json");
        _logger = logger;
    }

    public Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<StartupEntry>>(() =>
        {
            var entries = new List<StartupEntry>();
            entries.AddRange(RegistryEntries(RegistryHive.CurrentUser, RunKey, StartupLocationKind.RegistryRun, StartupScope.CurrentUser, "Run"));
            entries.AddRange(RegistryEntries(RegistryHive.CurrentUser, RunOnceKey, StartupLocationKind.RegistryRunOnce, StartupScope.CurrentUser, null));
            entries.AddRange(RegistryEntries(RegistryHive.LocalMachine, RunKey, StartupLocationKind.RegistryRun, StartupScope.AllUsers, "Run"));
            entries.AddRange(RegistryEntries(RegistryHive.LocalMachine, Run32Key, StartupLocationKind.RegistryRun, StartupScope.AllUsers, "Run32"));
            entries.AddRange(RegistryEntries(RegistryHive.LocalMachine, RunOnceKey, StartupLocationKind.RegistryRunOnce, StartupScope.AllUsers, null));
            entries.AddRange(RegistryEntries(RegistryHive.LocalMachine, RunOnce32Key, StartupLocationKind.RegistryRunOnce, StartupScope.AllUsers, null));
            entries.AddRange(FolderEntries(Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupScope.CurrentUser));
            entries.AddRange(FolderEntries(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupScope.AllUsers));
            entries.AddRange(TaskEntries(cancellationToken));
            entries.AddRange(StoreAppEntries(cancellationToken));
            entries.AddRange(ServiceEntries(cancellationToken));

            return entries
                .Where(e => includeOsComponents || !e.IsOsComponent)
                .OrderByDescending(e => e.Impact)
                .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);

    public async Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.CanToggle)
            throw new NotSupportedException($"{entry.Location} entries cannot be toggled.");

        var id = EntryId.Parse(entry.Id);
        switch (entry.Location)
        {
            case StartupLocationKind.RegistryRun:
            case StartupLocationKind.StartupFolder:
                WriteApproval(id.Hive, id.ApprovalKey!, id.Name, enabled);
                break;

            case StartupLocationKind.ScheduledTask:
                await SetTaskEnabledAsync(id.Name, enabled, cancellationToken).ConfigureAwait(false);
                break;

            case StartupLocationKind.StoreApp:
                StoreStartupTasks.SetEnabled(id.Key, id.Name, enabled);
                break;

            case StartupLocationKind.Service:
            {
                var result = await SystemTool.RunAsync("sc.exe", ["config", id.Name, "start=", enabled ? "auto" : "demand"], cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    // The service's own security descriptor may refuse the Service Control Manager while its
                    // registry key still lets administrators set the start type (applies from the next boot).
                    // Self-protecting software refuses both: UnauthorizedAccessException.
                    LogServiceConfigFailed(id.Name, result.Combined);
                    SetServiceStartInRegistry(id.Name, enabled);
                }

                UpdateDisabledServices(id.Name, disabled: !enabled);
                break;
            }

            default:
                throw new NotSupportedException();
        }

        return entry with { IsEnabled = enabled };
    }

    private static readonly Lazy<bool> Elevated = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    });

    /// <summary>
    /// Flips the task's Enabled flag through the Task Scheduler API. Unlike <c>schtasks /Change</c>, which registers the
    /// whole task again (refused for tasks that run as another account or with a stored password), this only needs
    /// write access to the task. Falls back to schtasks when the API is unavailable.
    /// </summary>
    internal static async Task SetTaskEnabledAsync(string taskPath, bool enabled, CancellationToken cancellationToken)
    {
        if (TrySetTaskEnabledViaApi(taskPath, enabled))
            return;
        var result = await SystemTool.RunAsync("schtasks.exe", ["/Change", "/TN", taskPath, enabled ? "/ENABLE" : "/DISABLE"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Combined);
    }

    /// <returns><c>false</c> when the Task Scheduler API could not be used (the caller falls back).</returns>
    /// <exception cref="UnauthorizedAccessException">The task refuses changes even from administrators.</exception>
    private static bool TrySetTaskEnabledViaApi(string taskPath, bool enabled)
    {
        if (Type.GetTypeFromProgID("Schedule.Service") is not { } type)
            return false;
        object? service = null;
        object? folder = null;
        object? task = null;
        try
        {
            service = Activator.CreateInstance(type);
            dynamic scheduler = service!;
            scheduler.Connect();
            folder = scheduler.GetFolder(@"\");
            task = ((dynamic)folder!).GetTask(taskPath);
            ((dynamic)task!).Enabled = enabled;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070005))
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
#pragma warning disable CA1031 // Any other COM/binder failure falls back to schtasks.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
        finally
        {
            foreach (var com in new[] { task, folder, service })
            {
                if (com is not null && Marshal.IsComObject(com))
                    Marshal.FinalReleaseComObject(com);
            }
        }
    }

    /// <summary>Automatic (2) or manual (3) start, written straight to the service's key.</summary>
    private static void SetServiceStartInRegistry(string name, bool enabled)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKey}\{name}", writable: true)
                ?? throw new InvalidOperationException($"Service '{name}' not found.");
            key.SetValue("Start", enabled ? 2 : 3, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException ex)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }

    /// <summary>
    /// <c>true</c> when neither the Service Control Manager nor the service's registry key accepts a start-type
    /// change from this (elevated) process: the owning software protects itself. The check changes nothing.
    /// </summary>
    internal static bool IsServiceProtected(string name)
    {
        if (!Elevated.Value)
            return false; // without elevation everything is refused; that is not "protected"
        var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.ScManagerConnect);
        if (manager == 0)
            return false;
        try
        {
            var service = NativeMethods.OpenService(manager, name, NativeMethods.ServiceChangeConfig);
            if (service != 0)
            {
                NativeMethods.CloseServiceHandle(service);
                return false;
            }

            if (Marshal.GetLastPInvokeError() != NativeMethods.ErrorAccessDenied)
                return false;
        }
        finally
        {
            NativeMethods.CloseServiceHandle(manager);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKey}\{name}", writable: true);
            return key is null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public async Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.CanRemove)
            throw new NotSupportedException($"{entry.Location} entries cannot be removed.");

        foreach (var artifact in GetArtifacts(entry))
        {
            var handler = artifact.Kind switch
            {
                ArtifactKind.ScheduledTask => (IPlatformArtifactHandler)new ScheduledTaskArtifactHandler(),
                ArtifactKind.File => null,
                _ => new RegistryArtifactHandler(),
            };
            if (handler is null)
                File.Delete(artifact.Location);
            else
                await handler.DeleteAsync(artifact, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The artifacts that make up an entry, so it can be quarantined before removal and restored later.</summary>
    public IReadOnlyList<ArtifactReference> GetArtifacts(StartupEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = EntryId.Parse(entry.Id);
        var hive = RegistryPath.ShortName(id.Hive);
        return entry.Location switch
        {
            StartupLocationKind.RegistryRun or StartupLocationKind.RegistryRunOnce => id.ApprovalKey is { } approval
                ? [new(ArtifactKind.RegistryValue, $@"{hive}\{id.Key}", id.Name), new(ArtifactKind.RegistryValue, $@"{hive}\{ApprovedRoot}\{approval}", id.Name)]
                : [new(ArtifactKind.RegistryValue, $@"{hive}\{id.Key}", id.Name)],
            StartupLocationKind.StartupFolder => [new(ArtifactKind.File, entry.LocationDetail)],
            StartupLocationKind.ScheduledTask => [new(ArtifactKind.ScheduledTask, id.Name)],
            _ => [],
        };
    }

    // ---------- registry Run / RunOnce ----------

    private static IEnumerable<StartupEntry> RegistryEntries(RegistryHive hive, string key, StartupLocationKind kind, StartupScope scope, string? approvalKey)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);
        using var run = root.OpenSubKey(key);
        if (run is null)
            yield break;

        foreach (var name in run.GetValueNames().Where(n => n.Length > 0))
        {
            var command = run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
            var (exe, _) = CommandLines.Split(command);
            var enabled = approvalKey is null || ReadApproval(hive, approvalKey, name);
            var publisher = Publisher(exe);
            var (impact, delay) = EstimateImpact(exe, StartupLocationKind.RegistryRun);
            yield return new StartupEntry(
                EntryId.Format(hive, key, approvalKey, name, "reg"),
                name,
                command,
                exe,
                publisher,
                kind,
                scope,
                $@"{RegistryPath.ShortName(hive)}\{key}",
                enabled,
                IsOsComponent(exe, publisher),
                impact,
                delay,
                CanToggle: kind == StartupLocationKind.RegistryRun,
                CanRemove: true);
        }
    }

    // ---------- Startup folders ----------

    private static IEnumerable<StartupEntry> FolderEntries(string folder, StartupScope scope)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            yield break;
        var hive = scope == StartupScope.CurrentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                continue;

            var (target, args) = fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellLink.Read(file) : (file, string.Empty);
            var publisher = Publisher(target);
            var (impact, delay) = EstimateImpact(target, StartupLocationKind.StartupFolder);
            yield return new StartupEntry(
                EntryId.Format(hive, folder, "StartupFolder", fileName, "folder"),
                Path.GetFileNameWithoutExtension(fileName),
                string.IsNullOrEmpty(args) ? target ?? file : $"{target} {args}",
                target,
                publisher,
                StartupLocationKind.StartupFolder,
                scope,
                file,
                ReadApproval(hive, "StartupFolder", fileName),
                IsOsComponent(target, publisher),
                impact,
                delay);
        }
    }

    // ---------- Task Scheduler (boot / logon triggers) ----------

    private static IEnumerable<StartupEntry> TaskEntries(CancellationToken cancellationToken)
    {
        var root = ScheduledTaskArtifactHandler.TasksRoot;
        if (!Directory.Exists(root))
            yield break;

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = TryReadTask(root, file);
            if (entry is not null)
                yield return entry;
        }
    }

    private static StartupEntry? TryReadTask(string root, string file)
    {
        try
        {
            XNamespace ns = TaskNamespace;
            var doc = XDocument.Load(file);
            var triggers = doc.Root?.Element(ns + "Triggers");
            if (triggers is null || !(triggers.Elements(ns + "BootTrigger").Any() || triggers.Elements(ns + "LogonTrigger").Any()))
                return null;

            var exec = doc.Root!.Element(ns + "Actions")?.Element(ns + "Exec");
            if (exec is null)
                return null;

            var command = exec.Element(ns + "Command")?.Value ?? string.Empty;
            var arguments = exec.Element(ns + "Arguments")?.Value ?? string.Empty;
            var (exe, _) = CommandLines.Split(command.Contains(' ', StringComparison.Ordinal) && !command.StartsWith('"') ? $"\"{command}\"" : command);
            var enabled = !string.Equals(doc.Root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value, "false", StringComparison.OrdinalIgnoreCase);
            var taskPath = "\\" + Path.GetRelativePath(root, file);
            var publisher = Publisher(exe) ?? doc.Root.Element(ns + "RegistrationInfo")?.Element(ns + "Author")?.Value;
            var isOs = taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || IsOsComponent(exe, publisher);
            var (impact, delay) = EstimateImpact(exe, StartupLocationKind.ScheduledTask);

            return new StartupEntry(
                EntryId.Format(RegistryHive.LocalMachine, string.Empty, null, taskPath, "task"),
                Path.GetFileName(file),
                $"{command} {arguments}".Trim(),
                exe,
                publisher,
                StartupLocationKind.ScheduledTask,
                StartupScope.AllUsers,
                taskPath,
                enabled,
                isOs,
                impact,
                delay);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------- Store app startup tasks ----------

    /// <summary>
    /// Store apps start through their own startup task, not a Run key — e.g. the ChatGPT desktop app, WhatsApp, Spotify.
    /// Task Manager lists them; without them a switched-off service of the same name looked like the app was off.
    /// </summary>
    private static IEnumerable<StartupEntry> StoreAppEntries(CancellationToken cancellationToken)
    {
        foreach (var task in StoreStartupTasks.Read(cancellationToken))
        {
            var (impact, delay) = EstimateImpact(task.ExecutablePath, StartupLocationKind.StoreApp);
            yield return new StartupEntry(
                EntryId.Format(RegistryHive.CurrentUser, task.FamilyName, null, task.TaskId, "appx"),
                task.DisplayName,
                task.ExecutablePath ?? task.FamilyName,
                task.ExecutablePath,
                task.Publisher,
                StartupLocationKind.StoreApp,
                StartupScope.CurrentUser,
                task.FamilyName,
                task.IsEnabled,
                IsOsComponent(task.ExecutablePath, task.Publisher),
                impact,
                delay,
                CanToggle: task.CanToggle,
                CanRemove: false,
                IsProtected: !task.CanToggle);
        }
    }

    // ---------- services ----------

    private IEnumerable<StartupEntry> ServiceEntries(CancellationToken cancellationToken)
    {
        var disabledByUs = ReadDisabledServices();
        string[] names;
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(ServicesKey);
            names = services?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = TryReadService(name, disabledByUs.Contains(name));
            if (entry is not null)
                yield return entry;
        }
    }

    /// <summary>One unreadable service key (ACL-protected) must never hide the others.</summary>
    private static StartupEntry? TryReadService(string name, bool disabledByUs)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKey}\{name}");
            if (key?.GetValue("Start") is not int start || key.GetValue("Type") is not int type)
                return null;
            if ((type & 0x30) == 0)
                return null; // drivers and file-system services are never shown
            if (start != 2 && !disabledByUs)
                return null;

            var imagePath = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
            var (exe, _) = CommandLines.Split(imagePath);
            if (exe is not null && Path.GetFileName(exe).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
            {
                using var parameters = key.OpenSubKey("Parameters");
                exe = parameters?.GetValue("ServiceDll") is string dll ? Environment.ExpandEnvironmentVariables(dll) : exe;
            }

            var publisher = Publisher(exe);
            var (impact, delay) = EstimateImpact(exe, StartupLocationKind.Service);
            var isProtected = IsServiceProtected(name);
            return new StartupEntry(
                EntryId.Format(RegistryHive.LocalMachine, ServicesKey, null, name, "svc"),
                DisplayName(key, name),
                imagePath ?? string.Empty,
                exe,
                publisher,
                StartupLocationKind.Service,
                StartupScope.AllUsers,
                name,
                start == 2,
                IsOsComponent(exe, publisher),
                impact,
                delay,
                CanToggle: !isProtected,
                CanRemove: false,
                IsProtected: isProtected);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "sc config refused for service {Service}: {Output}; writing the start type to the registry.")]
    private partial void LogServiceConfigFailed(string service, string output);

    private static string DisplayName(RegistryKey key, string fallback)
    {
        var raw = key.GetValue("DisplayName")?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        return raw.StartsWith('@') ? IndirectString.Resolve(raw) ?? fallback : raw;
    }

    private HashSet<string> ReadDisabledServices()
    {
        try
        {
            return File.Exists(_disabledServicesFile)
                ? JsonSerializer.Deserialize(File.ReadAllText(_disabledServicesFile), StartupJsonContext.Default.HashSetString) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    private void UpdateDisabledServices(string name, bool disabled)
    {
        var set = ReadDisabledServices();
        if (disabled ? set.Add(name) : set.Remove(name))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_disabledServicesFile)!);
            File.WriteAllText(_disabledServicesFile, JsonSerializer.Serialize(set, StartupJsonContext.Default.HashSetString));
        }
    }

    // ---------- StartupApproved ----------

    /// <summary>
    /// StartupApproved values are 12-byte blobs written by Task Manager: byte 0 even = enabled (02), odd = disabled (03),
    /// bytes 4–11 = FILETIME of when it was disabled. A missing value means enabled.
    /// </summary>
    private static bool ReadApproval(RegistryHive hive, string approvalKey, string name)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);
        using var key = root.OpenSubKey($@"{ApprovedRoot}\{approvalKey}");
        return key?.GetValue(name) is not byte[] { Length: > 0 } blob || (blob[0] & 1) == 0;
    }

    private static void WriteApproval(RegistryHive hive, string approvalKey, string name, bool enabled)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryPath.NativeView);
        using var key = root.CreateSubKey($@"{ApprovedRoot}\{approvalKey}", writable: true);
        var blob = new byte[12];
        blob[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled)
            BitConverter.TryWriteBytes(blob.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());
        key.SetValue(name, blob, RegistryValueKind.Binary);
    }

    // ---------- helpers ----------

    private static string? Publisher(string? exe)
    {
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return null;
        try
        {
            var company = FileVersionInfo.GetVersionInfo(exe).CompanyName?.Trim();
            return string.IsNullOrEmpty(company) ? null : company;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Part of Windows itself: a Microsoft program that runs from the Windows folder (e.g. the Security notification
    /// icon). Microsoft apps installed like any other (OneDrive, Edge, Teams, Store apps) are listed as Task Manager
    /// lists them, so the user can switch them off.
    /// </summary>
    internal static bool IsOsComponent(string? exe, string? publisher)
    {
        if (!IsMicrosoft(publisher))
            return false;
        if (string.IsNullOrEmpty(exe))
            return true;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return Environment.ExpandEnvironmentVariables(exe).StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMicrosoft(string? publisher) =>
        publisher is not null && publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Heuristic estimate: larger binaries load more code at sign-in; services start before the desktop.
    /// Thresholds roughly match Task Manager's buckets for typical tray applications.
    /// </summary>
    internal static (StartupImpact Impact, TimeSpan? Delay) EstimateImpact(string? exe, StartupLocationKind kind)
    {
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return (StartupImpact.NotMeasured, null);

        long size;
        try
        {
            size = new FileInfo(exe).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (StartupImpact.NotMeasured, null); // e.g. inside WindowsApps
        }

        var impact = size switch
        {
            >= 30L * 1024 * 1024 => StartupImpact.High,
            >= 8L * 1024 * 1024 => StartupImpact.Medium,
            _ => StartupImpact.Low,
        };
        if (kind == StartupLocationKind.Service && impact == StartupImpact.Low)
            impact = StartupImpact.Medium;

        var delay = impact switch
        {
            StartupImpact.High => TimeSpan.FromSeconds(2.0),
            StartupImpact.Medium => TimeSpan.FromSeconds(0.8),
            _ => TimeSpan.FromSeconds(0.25),
        };
        return (impact, delay);
    }

    /// <summary>Stable id: <c>{kind}|{hive}|{key}|{approvalKey}|{name}</c>.</summary>
    internal readonly record struct EntryId(string Kind, RegistryHive Hive, string Key, string? ApprovalKey, string Name)
    {
        public static string Format(RegistryHive hive, string key, string? approvalKey, string name, string kind) =>
            string.Join('|', kind, ((int)hive).ToString(CultureInfo.InvariantCulture), key, approvalKey ?? string.Empty, name);

        public static EntryId Parse(string id)
        {
            var parts = id.Split('|', 5);
            if (parts.Length != 5)
                throw new FormatException($"Invalid startup entry id '{id}'.");
            return new EntryId(parts[0], (RegistryHive)int.Parse(parts[1], CultureInfo.InvariantCulture), parts[2], parts[3].Length == 0 ? null : parts[3], parts[4]);
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(HashSet<string>))]
internal sealed partial class StartupJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
