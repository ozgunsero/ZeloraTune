// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Win32;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Platform.Windows.Debloat;
using Start = ZeloraTune.Platform.Windows.Debloat.ServiceStart;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// Windows debloat tweaks against a fake host: the registry lives under <c>HKCU\Software\ZeloraTune.Tests\{guid}</c>,
/// services, tasks, power plans and packages are in memory. Nothing on the real system is changed.
/// </summary>
public sealed class DebloatTests : IDisposable
{
    private readonly FakeHost _host = new();

    private WindowsDebloatService Service => new(_host);

    private async Task<DebloatState> StateOf(string id) =>
        (await Service.InspectAsync()).Single(i => i.Rule.Id == id).State;

    private async Task<DebloatChangeResult> Change(string id, bool apply) =>
        (await Service.ApplyAsync([new DebloatChange(id, apply)])).Single();

    [Fact]
    public async Task On_a_clean_system_nothing_is_applied_and_missing_services_and_tasks_make_a_tweak_unavailable()
    {
        var items = await Service.InspectAsync();

        Assert.Equal(DebloatCatalog.Rules.Count, items.Count);
        Assert.Equal(DebloatState.NotApplied, items.Single(i => i.Rule.Id == "AdvertisingId").State);
        Assert.Equal(DebloatState.NotApplied, items.Single(i => i.Rule.Id == "Telemetry").State); // its policy value still counts
        Assert.Equal(DebloatState.NotAvailable, items.Single(i => i.Rule.Id == "TelemetryTasks").State);
        Assert.Equal(DebloatState.NotAvailable, items.Single(i => i.Rule.Id == "SysMain").State);
        Assert.Equal(DebloatState.NotAvailable, items.Single(i => i.Rule.Id == "Hibernation").State);
    }

    [Fact]
    public async Task Every_registry_tweak_applies_and_reverts_to_the_windows_default_without_leaving_empty_policy_keys()
    {
        var registryOnly = DebloatCatalog.Rules.Where(r => r.Parts.All(p => p is RegistryValuePart or RegistryKeyPart)).ToList();
        Assert.NotEmpty(registryOnly);

        foreach (var rule in registryOnly)
        {
            var applied = await Change(rule.Info.Id, apply: true);
            Assert.True(applied.Outcome == ItemOutcome.Succeeded, $"{rule.Info.Id}: {applied.Outcome}");
            Assert.Equal(DebloatState.Applied, applied.State);

            var reverted = await Change(rule.Info.Id, apply: false);
            Assert.True(reverted.Outcome == ItemOutcome.Succeeded, $"{rule.Info.Id}: {reverted.Outcome}");
            Assert.Equal(DebloatState.NotApplied, reverted.State);
        }

        // Reverting policies deletes the value and the key it created; user settings get their default value back.
        Assert.False(_host.KeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection"));
        Assert.False(_host.KeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh"));
        Assert.Equal(1, _host.Value(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled"));
        Assert.Equal("6", _host.Value(RegistryHive.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1"));
        Assert.False(_host.KeyExists(RegistryHive.CurrentUser, DebloatCatalog.ClassicMenuKey));
    }

    [Fact]
    public async Task A_tweak_changed_partly_by_hand_shows_as_partial()
    {
        _host.Set(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0);
        Assert.Equal(DebloatState.Partial, await StateOf("Suggestions"));

        await Change("Suggestions", apply: true);
        Assert.Equal(DebloatState.Applied, await StateOf("Suggestions"));
    }

    [Fact]
    public async Task Classic_context_menu_creates_the_empty_server_key_and_reverting_removes_it()
    {
        await Change("ClassicContextMenu", apply: true);
        using (var key = _host.OpenBaseKey(RegistryHive.CurrentUser).OpenSubKey(DebloatCatalog.ClassicMenuKey + @"\InprocServer32"))
        {
            Assert.NotNull(key);
            Assert.Equal(string.Empty, key.GetValue(string.Empty));
        }

        await Change("ClassicContextMenu", apply: false);
        Assert.False(_host.KeyExists(RegistryHive.CurrentUser, DebloatCatalog.ClassicMenuKey));
    }

    [Fact]
    public async Task Services_are_disabled_and_stopped_then_restored_to_their_default_start_type_and_started()
    {
        _host.AddService("DiagTrack", 2);
        _host.AddService("dmwappushservice", 3);

        var applied = await Change("Telemetry", apply: true);
        Assert.Equal(DebloatState.Applied, applied.State);
        Assert.Equal(4, _host.ServiceStart("DiagTrack"));
        Assert.Equal(4, _host.ServiceStart("dmwappushservice"));
        Assert.Contains(("DiagTrack", false), _host.RunRequests);

        var reverted = await Change("Telemetry", apply: false);
        Assert.Equal(DebloatState.NotApplied, reverted.State);
        Assert.Equal(2, _host.ServiceStart("DiagTrack"));
        Assert.Equal(3, _host.ServiceStart("dmwappushservice"));
        Assert.Contains(("DiagTrack", true), _host.RunRequests);
        Assert.DoesNotContain(("dmwappushservice", true), _host.RunRequests); // manual services are not started
    }

    [Fact]
    public async Task Search_indexing_reverts_to_delayed_automatic_start()
    {
        _host.AddService("WSearch", 2, delayed: true);
        await Change("SearchIndexing", apply: true);
        Assert.Equal(4, _host.ServiceStart("WSearch"));

        await Change("SearchIndexing", apply: false);
        Assert.Equal(2, _host.ServiceStart("WSearch"));
        Assert.Equal(1, _host.Value(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\WSearch", "DelayedAutostart"));
        Assert.Equal(DebloatState.NotApplied, await StateOf("SearchIndexing"));
    }

    [Fact]
    public async Task Telemetry_tasks_are_disabled_and_reenabled_and_missing_ones_are_skipped()
    {
        _host.Tasks[@"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser"] = true;
        _host.Tasks[@"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator"] = true;

        Assert.Equal(DebloatState.NotApplied, await StateOf("TelemetryTasks"));
        await Change("TelemetryTasks", apply: true);
        Assert.All(_host.Tasks.Values, enabled => Assert.False(enabled));
        Assert.Equal(2, _host.Tasks.Count);
        Assert.Equal(DebloatState.Applied, await StateOf("TelemetryTasks"));

        await Change("TelemetryTasks", apply: false);
        Assert.All(_host.Tasks.Values, Assert.True);
    }

    [Fact]
    public async Task Ultimate_performance_is_duplicated_once_under_a_fixed_guid_and_reverting_returns_to_balanced()
    {
        await Change("UltimatePerformance", apply: true);
        await Change("UltimatePerformance", apply: true);

        Assert.Single(_host.PowerCfg, a => a[0] == "/duplicatescheme" && a[2] == DebloatCatalog.UltimatePlan.ToString());
        Assert.Equal(DebloatCatalog.UltimatePlan, _host.ActiveScheme);
        Assert.Equal(DebloatState.Applied, await StateOf("UltimatePerformance"));

        await Change("UltimatePerformance", apply: false);
        Assert.Equal(DebloatCatalog.BalancedPlan, _host.ActiveScheme);
        Assert.DoesNotContain(DebloatCatalog.UltimatePlan, _host.Schemes);
    }

    [Fact]
    public async Task Hibernation_is_switched_with_powercfg_and_a_failure_is_reported()
    {
        _host.Set(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled", 1);
        var result = await Change("Hibernation", apply: true);
        Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
        Assert.Contains(_host.PowerCfg, a => a.SequenceEqual(["/hibernate", "off"]));

        _host.FailPowerCfg = "The request is not supported.";
        var failed = await Change("Hibernation", apply: false);
        Assert.Equal(ItemOutcome.Failed, failed.Outcome);
        Assert.Equal(DebloatState.Applied, failed.State);
        Assert.Equal("Common.ErrorDetail", failed.Message?.Key);
    }

    [Fact]
    public async Task Mouse_settings_are_pushed_to_the_session_after_a_change()
    {
        await Change("MouseAcceleration", apply: true);
        Assert.Equal((0, 0, 0), _host.Mouse);
        await Change("MouseAcceleration", apply: false);
        Assert.Equal((1, 6, 10), _host.Mouse);
    }

    [Fact]
    public async Task Windows_11_only_tweaks_are_unavailable_on_windows_10_and_never_applied()
    {
        _host.Build = 19045;
        Assert.Equal(DebloatState.NotAvailable, await StateOf("ClassicContextMenu"));
        Assert.Equal(DebloatState.NotAvailable, await StateOf("Recall"));

        var result = await Change("ClassicContextMenu", apply: true);
        Assert.Equal(ItemOutcome.Skipped, result.Outcome);
        Assert.False(_host.KeyExists(RegistryHive.CurrentUser, DebloatCatalog.ClassicMenuKey));
    }

    [Fact]
    public void Backup_lists_only_existing_keys_and_services_once()
    {
        _host.Set(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 1);
        _host.AddService("DiagTrack", 2);

        var artifacts = Service.GetBackupArtifacts([new("Suggestions", true), new("LockScreenTips", true), new("Telemetry", true)]);

        Assert.Contains(new ArtifactReference(ArtifactKind.RegistryKey, @"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager"), artifacts);
        Assert.Contains(new ArtifactReference(ArtifactKind.Service, "DiagTrack"), artifacts);
        Assert.DoesNotContain(artifacts, a => a.Location.Contains("DataCollection", StringComparison.Ordinal)); // policy key does not exist yet
        Assert.DoesNotContain(artifacts, a => a.Location == "dmwappushservice");
        Assert.Equal(artifacts.Count, artifacts.Distinct().Count());
    }

    [Fact]
    public void Presets_build_on_the_recommended_one_which_contains_only_safe_tweaks()
    {
        var recommended = DebloatCatalog.Rules.Where(r => r.Info.Presets.Contains(DebloatPreset.Recommended)).ToList();
        Assert.NotEmpty(recommended);
        Assert.All(recommended, r => Assert.Equal(DebloatRisk.Safe, r.Info.Risk));
        Assert.All(recommended, r => Assert.Contains(DebloatPreset.Gaming, r.Info.Presets));
        Assert.All(recommended, r => Assert.Contains(DebloatPreset.Strict, r.Info.Presets));
        Assert.Equal(DebloatCatalog.Rules.Count, DebloatCatalog.Rules.Select(r => r.Info.Id).Distinct().Count());
    }

    // ---------- pre-installed apps ----------

    [Theory]
    [InlineData("Microsoft.WindowsStore")]
    [InlineData("Microsoft.DesktopAppInstaller")]
    [InlineData("Microsoft.VCLibs.140.00")]
    [InlineData("Microsoft.UI.Xaml.2.8")]
    [InlineData("Microsoft.WindowsAppRuntime.1.6")]
    [InlineData("Microsoft.Windows.ShellExperienceHost")]
    public void Protected_packages_are_never_classified_as_removable(string name)
    {
        Assert.True(AppxBloatCatalog.IsProtected(name));
        Assert.Null(AppxBloatCatalog.Classify(name));
    }

    [Theory]
    [InlineData("Microsoft.BingNews", AppxBloatCategory.SafeToRemove)]
    [InlineData("king.com.CandyCrushSaga", AppxBloatCategory.SafeToRemove)]
    [InlineData("Clipchamp.Clipchamp", AppxBloatCategory.SafeToRemove)]
    [InlineData("Microsoft.Windows.Photos", AppxBloatCategory.Caution)]
    [InlineData("Microsoft.XboxGamingOverlay", AppxBloatCategory.Caution)]
    public void Known_bloat_is_classified(string name, AppxBloatCategory category) =>
        Assert.Equal(category, AppxBloatCatalog.Classify(name));

    [Fact]
    public async Task Only_catalogued_packages_are_listed_with_their_provisioning()
    {
        _host.Installed.AddRange(
        [
            Package("Microsoft.BingNews", "Microsoft News"),
            Package("Microsoft.WindowsStore", "Microsoft Store"),
            Package("Contoso.Unknown", "Something else"),
            Package("Microsoft.Paint", "Paint"),
        ]);
        _host.Provisioned.AddRange([Package("Microsoft.BingNews", "Microsoft News"), Package("Microsoft.BingWeather", "Weather")]);

        var packages = await Service.FindPackagesAsync();

        Assert.Equal(["Microsoft News", "Paint", "Weather"], packages.Select(p => p.DisplayName));
        Assert.True(packages[0].IsProvisioned && packages[0].IsInstalled);
        Assert.False(packages[1].IsProvisioned);
        Assert.False(packages[2].IsInstalled);
        Assert.Equal(AppxBloatCategory.Caution, packages[1].Category);
    }

    [Fact]
    public async Task Removal_refuses_protected_unknown_or_forged_packages_whatever_the_caller_passes()
    {
        AppxBloatPackage Forged(string name, string family) => new(name, family, family + "_full", name, null, "1.0", AppxBloatCategory.SafeToRemove, false);

        var results = await Service.RemovePackagesAsync(
        [
            Forged("Microsoft.WindowsStore", "Microsoft.WindowsStore_8wekyb3d8bbwe"),
            Forged("Contoso.Unknown", "Contoso.Unknown_abc"),
            Forged("Microsoft.BingNews", "Microsoft.WindowsStore_8wekyb3d8bbwe"),   // name says safe, family is the Store
            Forged("Microsoft.BingNews", "Microsoft.BingNews_8wekyb3d8bbwe\" & calc"), // not a family name
        ], deprovision: true);

        Assert.All(results, r => Assert.Equal(ItemOutcome.Excluded, r.Outcome));
        Assert.Empty(_host.Removed);
        Assert.Empty(_host.Deprovisioned);
    }

    [Fact]
    public async Task Removal_removes_for_the_user_and_deprovisions_when_asked()
    {
        var news = new AppxBloatPackage("Microsoft.BingNews", "Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews_1.0_x64__8wekyb3d8bbwe", "News", null, "1.0", AppxBloatCategory.SafeToRemove, IsProvisioned: true);
        var weather = new AppxBloatPackage("Microsoft.BingWeather", "Microsoft.BingWeather_8wekyb3d8bbwe", null, "Weather", null, "1.0", AppxBloatCategory.SafeToRemove, IsProvisioned: true);

        var results = await Service.RemovePackagesAsync([news, weather], deprovision: true);

        Assert.All(results, r => Assert.Equal(ItemOutcome.Succeeded, r.Outcome));
        Assert.Equal(["Microsoft.BingNews_1.0_x64__8wekyb3d8bbwe"], _host.Removed);
        Assert.Equal(["Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingWeather_8wekyb3d8bbwe"], _host.Deprovisioned);

        var notDeprovisioned = await Service.RemovePackagesAsync([weather], deprovision: false);
        Assert.Equal(ItemOutcome.Skipped, notDeprovisioned.Single().Outcome);
    }

    [Fact]
    public void Store_page_opens_only_for_valid_family_names()
    {
        Assert.True(Service.OpenStorePage("Microsoft.BingNews_8wekyb3d8bbwe"));
        Assert.False(Service.OpenStorePage("x\" /c calc"));
        Assert.Equal(["ms-windows-store://pdp/?PFN=Microsoft.BingNews_8wekyb3d8bbwe"], _host.Opened);
    }

    private static AppxPackageInfo Package(string name, string display) =>
        new(name, name + "_8wekyb3d8bbwe", name + "_1.0.0.0_x64__8wekyb3d8bbwe", display, "Microsoft", "1.0.0.0");

    public void Dispose() => _host.Dispose();

    private sealed class FakeHost : IDebloatHost, IDisposable
    {
        private readonly string _root = $@"Software\ZeloraTune.Tests\{Guid.NewGuid():N}";

        public int Build { get; set; } = 26100;

        public Dictionary<string, bool> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(string Name, bool Run)> RunRequests { get; } = [];

        public List<Guid> Schemes { get; } = [DebloatCatalog.BalancedPlan];

        public Guid ActiveScheme { get; private set; } = DebloatCatalog.BalancedPlan;

        public List<string[]> PowerCfg { get; } = [];

        public string? FailPowerCfg { get; set; }

        public (int Speed, int T1, int T2) Mouse { get; private set; } = (-1, -1, -1);

        public List<AppxPackageInfo> Installed { get; } = [];

        public List<AppxPackageInfo> Provisioned { get; } = [];

        public List<string> Removed { get; } = [];

        public List<string> Deprovisioned { get; } = [];

        public List<string> Opened { get; } = [];

        public int BuildNumber => Build;

        public RegistryKey OpenBaseKey(RegistryHive hive) =>
            Registry.CurrentUser.CreateSubKey($@"{_root}\{(hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}");

        public void Set(RegistryHive hive, string key, string name, object value)
        {
            using var root = OpenBaseKey(hive);
            using var k = root.CreateSubKey(key);
            k.SetValue(name, value);
        }

        public object? Value(RegistryHive hive, string key, string name)
        {
            using var root = OpenBaseKey(hive);
            using var k = root.OpenSubKey(key);
            return k?.GetValue(name);
        }

        public bool KeyExists(RegistryHive hive, string key)
        {
            using var root = OpenBaseKey(hive);
            using var k = root.OpenSubKey(key);
            return k is not null;
        }

        public void AddService(string name, int start, bool delayed = false)
        {
            Set(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{name}", "Start", start);
            if (delayed)
                Set(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{name}", "DelayedAutostart", 1);
        }

        public int? ServiceStart(string name) => Value(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{name}", "Start") as int?;

        public Task SetServiceStartAsync(string name, ServiceStart start, CancellationToken cancellationToken)
        {
            Set(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{name}", "Start", start switch
            {
                Start.Automatic or Start.AutomaticDelayed => 2,
                Start.Manual => 3,
                _ => 4,
            });
            using var root = OpenBaseKey(RegistryHive.LocalMachine);
            using var key = root.CreateSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            if (start == Start.AutomaticDelayed)
                key.SetValue("DelayedAutostart", 1);
            else
                key.DeleteValue("DelayedAutostart", throwOnMissingValue: false);
            return Task.CompletedTask;
        }

        public Task SetServiceRunningAsync(string name, bool run, CancellationToken cancellationToken)
        {
            RunRequests.Add((name, run));
            return Task.CompletedTask;
        }

        public Task<bool?> IsTaskEnabledAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(Tasks.TryGetValue(path, out var enabled) ? enabled : (bool?)null);

        public Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken)
        {
            Tasks[path] = enabled;
            return Task.CompletedTask;
        }

        public Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken) => Task.FromResult<Guid?>(ActiveScheme);

        public Task<IReadOnlyList<Guid>> ListPowerSchemesAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([.. Schemes]);

        public Task RunPowerCfgAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (FailPowerCfg is { } error)
                throw new InvalidOperationException(error);
            PowerCfg.Add([.. arguments]);
            switch (arguments[0])
            {
                case "/duplicatescheme":
                    Schemes.Add(Guid.Parse(arguments[2]));
                    break;
                case "/setactive":
                    ActiveScheme = Guid.Parse(arguments[1]);
                    break;
                case "/delete":
                    Schemes.Remove(Guid.Parse(arguments[1]));
                    break;
                case "/hibernate":
                    Set(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled", arguments[1] == "on" ? 1 : 0);
                    break;
            }

            return Task.CompletedTask;
        }

        public void RefreshMouseSettings(int speed, int threshold1, int threshold2) => Mouse = (speed, threshold1, threshold2);

        public IReadOnlyList<AppxPackageInfo> FindInstalledPackages() => Installed;

        public IReadOnlyList<AppxPackageInfo> FindProvisionedPackages() => Provisioned;

        public Task RemovePackageAsync(string fullName, CancellationToken cancellationToken)
        {
            Removed.Add(fullName);
            return Task.CompletedTask;
        }

        public Task DeprovisionPackageAsync(string familyName, CancellationToken cancellationToken)
        {
            Deprovisioned.Add(familyName);
            return Task.CompletedTask;
        }

        public bool OpenUri(string uri)
        {
            Opened.Add(uri);
            return true;
        }

        public Task<bool> RestartExplorerAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
    }
}
