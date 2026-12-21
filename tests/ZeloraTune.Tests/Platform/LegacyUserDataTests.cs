// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using ZeloraTune.Platform.Windows.Booster;
using ZeloraTune.Platform.Windows.Safety;

namespace ZeloraTune.Tests.Platform;

public sealed class LegacyUserDataTests : IDisposable
{
    private static bool CreateHardLink(string link, string existing)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "/d", "/c", "mklink", "/H", link, existing })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "zt-legacy-" + Guid.NewGuid().ToString("N"));

    private string Legacy => Path.Combine(_root, "legacy");

    private string Target => Path.Combine(_root, "target");

    public LegacyUserDataTests() => Directory.CreateDirectory(Legacy);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Copies_known_files_once_and_ignores_locales()
    {
        File.WriteAllText(Path.Combine(Legacy, "history.json"), "[]");
        Directory.CreateDirectory(Path.Combine(Legacy, "Locales"));
        File.WriteAllText(Path.Combine(Legacy, "Locales", "en-US.json"), "{}");

        Assert.Equal(1, LegacyUserData.Migrate(Legacy, Target));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(Target, "history.json")));
        Assert.False(Directory.Exists(Path.Combine(Target, "Locales")));

        File.WriteAllText(Path.Combine(Legacy, "history.json"), "[1]");
        Assert.Equal(0, LegacyUserData.Migrate(Legacy, Target)); // never overwrites the protected copy
        Assert.Equal("[]", File.ReadAllText(Path.Combine(Target, "history.json")));
    }

    [Fact]
    public void Drops_booster_service_lists_from_old_settings()
    {
        File.WriteAllText(Path.Combine(Legacy, "settings.json"),
            """{ "general": { "theme": "Dark" }, "Booster": { "GameModeServices": ["WinDefend"], "workModeServices": [], "gameModeApps": ["x"] } }""");

        LegacyUserData.Migrate(Legacy, Target);

        var json = File.ReadAllText(Path.Combine(Target, "settings.json"));
        Assert.DoesNotContain("GameModeServices", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("workModeServices", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gameModeApps", json, StringComparison.Ordinal);
        Assert.Contains("Dark", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Passes_corrupt_settings_through_unchanged()
    {
        var bytes = Encoding.UTF8.GetBytes("{ not json");
        Assert.Equal(bytes, LegacyUserData.SanitizeSettings(bytes));
    }

    [Fact]
    public void Refuses_hard_links()
    {
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "secret");
        Assert.True(CreateHardLink(Path.Combine(Legacy, "history.json"), outside));

        Assert.Null(LegacyUserData.ReadPlainFile(Path.Combine(Legacy, "history.json")));
        Assert.Equal(0, LegacyUserData.Migrate(Legacy, Target));
    }

    [Fact]
    public void User_data_folder_is_per_user_inside_the_protected_root()
    {
        var folder = LegacyUserData.UserDataDirectory(@"C:\ProgramData\ZeloraTune");
        Assert.StartsWith(@"C:\ProgramData\ZeloraTune\Users\S-1-", folder, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WinDefend")]
    [InlineData("Sense")]
    [InlineData("wscsvc")]
    [InlineData("ZtNoSuchService_7f3a")] // cannot be queried → not stopped
    public void Speed_modes_never_stop_security_services(string name) =>
        Assert.True(WindowsPerformanceBooster.IsNeverStopped(name));
}
