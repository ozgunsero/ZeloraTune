// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;
using ZeloraTune.Platform.Linux;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Safety;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// <c>ZeloraTune --diagnose</c>: runs every read-only platform service once and prints a JSON report — what the
/// distribution looks like to the app. Nothing is changed. The container tests of the five supported distributions
/// run it after installing the package; it is also what to attach to a bug report.
/// </summary>
internal static class Diagnostics
{
    private static readonly string[] OverlayKeys = ["Junk.Category.LinuxTrash.Name", "Junk.Category.PackageCache.Name", "Linux.HelperMissing"];

    public static int Run(ServiceProvider services)
    {
        using (services)
        {
            var failures = 0;
            using var stdout = Console.OpenStandardOutput();
            using var json = new Utf8JsonWriter(stdout, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();

            void Step(string name, Action<Utf8JsonWriter> body)
            {
                var watch = Stopwatch.StartNew();
                json.WritePropertyName(name);
                json.WriteStartObject();
                try
                {
                    body(json);
                    json.WriteBoolean("ok", true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failures++;
                    json.WriteBoolean("ok", false);
                    json.WriteString("error", $"{ex.GetType().Name}: {ex.Message}");
                }

                json.WriteNumber("ms", watch.ElapsedMilliseconds);
                json.WriteEndObject();
                json.Flush();
            }

            T Get<T>()
                where T : notnull => services.GetRequiredService<T>();

            Step("platform", w =>
            {
                var info = Get<LinuxPlatformInfo>();
                var d = info.Distribution;
                w.WriteString("description", info.OsDescription);
                w.WriteString("id", d.Id);
                w.WriteString("family", d.Family.ToString());
                w.WriteString("packageManager", d.PackageManager.ToString());
                w.WriteBoolean("flatpak", LinuxDistribution.HasFlatpak);
                w.WriteBoolean("snap", LinuxDistribution.HasSnap);
                w.WriteString("architecture", info.OsArchitecture.ToString());
                w.WriteBoolean("root", info.IsElevated);
                w.WriteBoolean("helper", Get<PrivilegedHelper>().IsAvailable);
                w.WriteBoolean("helperReader", Get<PrivilegedHelper>().IsReaderAvailable);
                w.WriteString("snapshotTool", Get<LinuxSnapshotService>().Tool.ToString());
            });

            Step("settings", _ =>
            {
                Get<ISettingsService>().LoadAsync().GetAwaiter().GetResult();
                Get<ILocalizationService>().InitializeAsync(null).GetAwaiter().GetResult();
            });

            Step("localization", w =>
            {
                var loc = Get<ILocalizationService>();
                w.WriteString("culture", loc.CurrentCulture.Name);
                w.WriteNumber("languages", loc.AvailableLanguages.Count);
                // Linux overlay keys must resolve (not echo the key back).
                foreach (var key in OverlayKeys)
                    w.WriteString(key, loc[key]);
            });

            Step("volumes", w =>
            {
                var volumes = Get<IPlatformDiskService>().GetVolumesAsync().GetAwaiter().GetResult();
                w.WriteStartArray("items");
                foreach (var v in volumes)
                    w.WriteStringValue($"{v.RootPath} {v.FileSystem} {v.MediaType} {v.UsedBytes / 1_048_576} MiB/{v.TotalBytes / 1_048_576} MiB {(v.IsSystemVolume ? "system" : string.Empty)}".Trim());
                w.WriteEndArray();
            });

            Step("monitor", w =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var snapshot = Get<IPlatformSystemMonitor>().WatchAsync(TimeSpan.FromMilliseconds(300), cts.Token).GetAsyncEnumerator(cts.Token);
                try
                {
                    if (snapshot.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    {
                        w.WriteNumber("cpuPercent", Math.Round(snapshot.Current.CpuPercent, 1));
                        w.WriteNumber("memoryUsedMiB", snapshot.Current.MemoryUsedBytes / 1_048_576);
                        w.WriteNumber("memoryTotalMiB", snapshot.Current.MemoryTotalBytes / 1_048_576);
                    }
                }
                finally
                {
                    snapshot.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            });

            Step("junk", w =>
            {
                var cleaner = Get<IJunkCleanerService>();
                var categories = Get<IPlatformJunkScanner>().GetCategories();
                w.WriteNumber("categories", categories.Count);
                w.WriteStartArray("ids");
                foreach (var c in categories)
                    w.WriteStringValue(c.Id);
                w.WriteEndArray();
                // Read-only scan of what a default run would clean.
                var ids = cleaner.Categories.Where(cleaner.IsEnabled).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
                long total = 0;
                var found = 0;
                var scan = cleaner.ScanAsync(ids).GetAsyncEnumerator();
                try
                {
                    while (scan.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    {
                        total += scan.Current.TotalBytes;
                        found += scan.Current.Items.Count;
                    }
                }
                finally
                {
                    scan.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                w.WriteNumber("defaultScanItems", found);
                w.WriteNumber("defaultScanBytes", total);
            });

            Step("uninstaller", w =>
            {
                var apps = Get<IPlatformUninstaller>().GetInstalledAppsAsync(includeSystemComponents: true).GetAwaiter().GetResult();
                w.WriteNumber("all", apps.Count);
                w.WriteNumber("apps", apps.Count(a => !a.IsSystemComponent));
                foreach (var group in apps.GroupBy(a => a.Kind))
                    w.WriteNumber(group.Key.ToString(), group.Count());
                w.WriteStartArray("sample");
                foreach (var app in apps.Where(a => !a.IsSystemComponent).Take(8))
                    w.WriteStringValue($"{app.DisplayName} {app.Version} ({app.Kind})");
                w.WriteEndArray();
            });

            Step("startup", w =>
            {
                var entries = Get<IPlatformStartupManager>().GetEntriesAsync(includeOsComponents: true).GetAwaiter().GetResult();
                w.WriteNumber("entries", entries.Count);
                w.WriteNumber("enabled", entries.Count(e => e.IsEnabled));
                w.WriteNumber("osComponents", entries.Count(e => e.IsOsComponent));
            });

            Step("processes", w =>
            {
                var processes = Get<IPlatformPerformanceBooster>().GetProcessesAsync().GetAwaiter().GetResult();
                w.WriteNumber("count", processes.Count);
                w.WriteNumber("critical", processes.Count(p => p.IsCritical));
            });

            Step("health", w =>
            {
                var probe = Get<IPlatformHealthProbe>();
                var hardware = probe.GetHardwareAsync().GetAwaiter().GetResult();
                w.WriteString("cpu", hardware.Cpu?.Name);
                w.WriteNumber("logicalProcessors", hardware.Cpu?.LogicalProcessors ?? 0);
                w.WriteNumber("gpus", hardware.Gpus.Count);
                w.WriteNumber("disks", probe.GetDiskHealthAsync().GetAwaiter().GetResult().Count);
                w.WriteNumber("temperatures", probe.GetTemperaturesAsync().GetAwaiter().GetResult().Count);
                w.WriteNumber("networkAdapters", probe.GetNetworkAdapters().Count);
                var boot = probe.GetBootInfoAsync().GetAwaiter().GetResult();
                w.WriteNumber("uptimeMinutes", (long)boot.Uptime.TotalMinutes);
                var security = probe.GetSecurityAsync().GetAwaiter().GetResult();
                w.WriteString("protection", string.Join(", ", security.Antivirus.Select(a => a.Name)));
                w.WriteString("firewall", security.FirewallEnabled?.ToString() ?? "unknown");
                w.WriteString("secureBoot", security.SecureBoot?.ToString() ?? "unknown");
                w.WriteBoolean("rebootPending", security.RebootPending);
                w.WriteString("lastUpdate", security.LastUpdateInstalled?.ToString("O"));
                var report = Get<ISystemHealthService>().EvaluateAsync().GetAwaiter().GetResult().Report;
                w.WriteNumber("score", report.Score);
            });

            Step("installation", w =>
            {
                var installation = Get<IPlatformInstallation>();
                w.WriteString("mode", installation.Mode.ToString());
                w.WriteString("executable", installation.ExecutablePath);
                w.WriteString("version", installation.Version);
                w.WriteBoolean("protected", installation.IsExecutableProtected);
                w.WriteString("installed", installation.FindInstalled()?.ExecutablePath);
            });

            json.WriteNumber("failures", failures);
            json.WriteEndObject();
            json.Flush();
            Console.WriteLine();
            return failures == 0 ? 0 : 2;
        }
    }
}
