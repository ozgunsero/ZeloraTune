// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Models;
using ZeloraTune.Platform.Linux.Booster;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Junk;
using ZeloraTune.Platform.Linux.Monitoring;
using ZeloraTune.Platform.Linux.Safety;
using ZeloraTune.Platform.Linux.Startup;
using ZeloraTune.Platform.Linux.Storage;
using ZeloraTune.Platform.Linux.Uninstall;

namespace ZeloraTune.Platform.Linux.Tests;

public class DistributionTests
{
    [Theory]
    [InlineData("NAME=\"Ubuntu\"\nID=ubuntu\nID_LIKE=debian\nPRETTY_NAME=\"Ubuntu 24.04.3 LTS\"\nVERSION_ID=\"24.04\"", DistroFamily.Ubuntu, PackageManagerKind.Apt)]
    [InlineData("PRETTY_NAME=\"Debian GNU/Linux 13 (trixie)\"\nNAME=\"Debian GNU/Linux\"\nVERSION_ID=\"13\"\nID=debian", DistroFamily.Debian, PackageManagerKind.Apt)]
    [InlineData("NAME=\"Linux Mint\"\nID=linuxmint\nID_LIKE=\"ubuntu debian\"\nPRETTY_NAME=\"Linux Mint 22.2\"", DistroFamily.LinuxMint, PackageManagerKind.Apt)]
    [InlineData("NAME=\"Fedora Linux\"\nID=fedora\nVERSION_ID=43\nPRETTY_NAME=\"Fedora Linux 43 (Workstation Edition)\"", DistroFamily.Fedora, PackageManagerKind.Dnf)]
    [InlineData("NAME=\"Arch Linux\"\nPRETTY_NAME=\"Arch Linux\"\nID=arch\nBUILD_ID=rolling", DistroFamily.Arch, PackageManagerKind.Pacman)]
    [InlineData("NAME=\"openSUSE Tumbleweed\"\nID=\"opensuse-tumbleweed\"\nID_LIKE=\"opensuse suse\"", DistroFamily.OpenSuse, PackageManagerKind.Zypper)]
    [InlineData("NAME=\"Pop!_OS\"\nID=pop\nID_LIKE=\"ubuntu debian\"", DistroFamily.Ubuntu, PackageManagerKind.Apt)]
    [InlineData("NAME=\"EndeavourOS\"\nID=\"endeavouros\"\nID_LIKE=\"arch\"", DistroFamily.Arch, PackageManagerKind.Pacman)]
    public void Detects_family_and_package_manager(string osRelease, DistroFamily family, PackageManagerKind manager)
    {
        var tools = new HashSet<string> { "dpkg-query", "dnf", "pacman", "zypper" };
        var distribution = LinuxDistribution.Parse(osRelease, tools.Contains);
        Assert.Equal(family, distribution.Family);
        Assert.Equal(manager, distribution.PackageManager);
    }

    [Fact]
    public void Unknown_derivative_uses_the_installed_manager()
    {
        var distribution = LinuxDistribution.Parse("ID=somethingnew", t => t == "pacman");
        Assert.Equal(DistroFamily.Other, distribution.Family);
        Assert.Equal(PackageManagerKind.Pacman, distribution.PackageManager);
    }

    [Fact]
    public void User_dirs_follow_the_desktop_language()
    {
        const string Content = "# comment\nXDG_DESKTOP_DIR=\"$HOME/Masaüstü\"\nXDG_DOWNLOAD_DIR=\"$HOME/İndirilenler\"\nXDG_TEMPLATES_DIR=\"$HOME/\"";
        Assert.Equal("/home/ada/İndirilenler", XdgDirectories.ParseUserDirectory(Content, "DOWNLOAD", "/home/ada"));
        Assert.Null(XdgDirectories.ParseUserDirectory(Content, "TEMPLATES", "/home/ada")); // = $HOME → disabled
        Assert.Null(XdgDirectories.ParseUserDirectory(Content, "MUSIC", "/home/ada"));
    }

    [Fact]
    public void Xdg_base_directories_respect_overrides()
    {
        var env = new Dictionary<string, string> { ["HOME"] = "/home/ada", ["XDG_CACHE_HOME"] = "/fast/cache", ["XDG_CONFIG_HOME"] = "relative/ignored" };
        var xdg = XdgDirectories.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.Equal("/fast/cache", xdg.Cache);
        Assert.Equal("/home/ada/.config", xdg.Config);
        Assert.Equal("/home/ada/.local/share", xdg.Data);
    }
}

public class ProcAndMountTests
{
    [Fact]
    public void Parses_mount_table_with_escapes()
    {
        var mounts = Mounts.Parse(
            "/dev/nvme0n1p2 / ext4 rw,relatime 0 0\n" +
            "/dev/sdb1 /media/ada/My\\040Disk exfat rw 0 0\n" +
            "tmpfs /tmp tmpfs rw 0 0\n" +
            "/dev/loop3 /snap/core22/1234 squashfs ro 0 0\n" +
            "server:/export /mnt/nas nfs4 rw 0 0\n");
        Assert.Equal(5, mounts.Count);
        Assert.Equal("/media/ada/My Disk", mounts[1].MountPoint);
        Assert.True(mounts[0].IsUserVolume);
        Assert.True(mounts[1].IsUserVolume);
        Assert.False(mounts[2].IsUserVolume);
        Assert.False(mounts[3].IsUserVolume);
        Assert.True(mounts[4].IsNetwork);
    }

    [Fact]
    public void Parses_cpu_memory_and_process_stats()
    {
        var cpu = ProcFs.ParseCpuTimes("cpu  100 0 50 800 50 0 0 0 0 0\ncpu0 1 2 3 4\n");
        Assert.Equal(new CpuTimes(850, 1000), cpu);

        var (total, available, cached) = ProcFs.ParseMemoryInfo("MemTotal:       16000000 kB\nMemFree:  1000 kB\nMemAvailable:    8000000 kB\nCached:  2000000 kB\n");
        Assert.Equal(16000000L * 1024, total);
        Assert.Equal(8000000L * 1024, available);
        Assert.Equal(2000000L * 1024, cached);

        // The process name may contain spaces and parentheses.
        Assert.Equal(30, ProcFs.ParseProcessCpuTicks("1234 (Web (Content)) S 1 1234 1234 0 -1 4194560 100 0 0 0 20 10 0 0 20 0 1 0"));
    }

    [Fact]
    public void Parses_diskstats_io_ticks()
    {
        var ticks = LinuxSystemMonitor.DiskActivitySampler.ParseIoTicks(
            " 259       0 nvme0n1 1000 0 2000 300 400 0 500 600 0 777 900 0 0 0 0\n   8       0 sda 1 0 2 3 4 0 5 6 0 42 9 0 0 0 0\n");
        Assert.Equal(777, ticks["nvme0n1"]);
        Assert.Equal(42, ticks["sda"]);
    }
}

public class PackageParserTests
{
    [Fact]
    public void Apt_autoremove_simulation()
    {
        var names = PackageCaches.ParseAptAutoremove("NOTE: simulation\nRemv libfoo1 [1.2-3] [amd64]\nRemv linux-headers-6.8.0-40 [6.8.0-40.40]\nConf x\n");
        Assert.Equal(["libfoo1", "linux-headers-6.8.0-40"], names);
    }

    [Fact]
    public void Pacman_sizes_and_info()
    {
        Assert.Equal((long)(12.5 * 1024 * 1024), PackageCaches.ParsePacmanSize("12.50 MiB"));
        var info = LinuxUninstaller.ParsePacmanInfo("Name            : firefox\nVersion         : 131.0-1\nArchitecture    : x86_64\nPackager        : Jan <jan@archlinux.org>\nInstalled Size  : 250.00 MiB\nInstall Date    : Tue 01 Oct 2026 10:00:00 AM UTC\n\nName : vim\nVersion : 9.1-1\n");
        Assert.Equal(2, info.Count);
        Assert.Equal("firefox", info[0].Name);
        Assert.Equal("Jan", info[0].Publisher);
        Assert.Equal(250L * 1024 * 1024, info[0].SizeBytes);
    }

    [Fact]
    public void Dpkg_and_rpm_rows()
    {
        var deb = LinuxUninstaller.ParseDpkg("ii \tvlc\t3.0.20-3\t200\tDebian Multimedia <x@y>\tamd64\nrc \told\t1\t1\tx\tamd64\n");
        Assert.Single(deb);
        Assert.Equal(200 * 1024, deb[0].SizeBytes);
        Assert.Equal("Debian Multimedia", deb[0].Publisher);

        var rpm = LinuxUninstaller.ParseRpm("gimp\t2.10.38-1.fc43\t150000000\tFedora Project\tx86_64\t1760000000\ngpg-pubkey\t1\t0\t(none)\t(none)\t0\n");
        Assert.Single(rpm);
        Assert.Equal("Fedora Project", rpm[0].Publisher);
        Assert.NotNull(rpm[0].Installed);
    }

    [Fact]
    public void Flatpak_lists()
    {
        var apps = LinuxUninstaller.ParseFlatpakList("org.gimp.GIMP\tGNU Image Manipulation Program\t2.10.38\t1.1 GB\tsystem\tflathub\tx86_64\n");
        var gimp = Assert.Single(apps);
        Assert.Equal(AppPackageKind.Flatpak, gimp.Kind);
        Assert.Equal("system", gimp.PlatformData["Installation"]);
        Assert.Equal(1_100_000_000, gimp.EstimatedSizeBytes);

        var unused = PackageCaches.ParseFlatpakUnused("\n        ID                         Branch    Op\n 1.     org.gnome.Platform         46        r\n 2. [-] org.kde.Platform x86_64   6.6   r\n\nProceed with these changes to the system installation? [Y/n]: n\n").ToList();
        Assert.Equal(["org.gnome.Platform//46", "org.kde.Platform//6.6"], unused);
        Assert.Equal(1_200_000_000, PackageCaches.ParseFlatpakInstalledSize("     Installed: 1.2 GB\n"));
    }

    [Fact]
    public void Snap_disabled_revisions_and_journal_usage()
    {
        var disabled = PackageCaches.ParseDisabledSnaps(
            "Name      Version  Rev    Tracking       Publisher   Notes\nfirefox   131.0    4848   latest/stable  mozilla**   disabled\nfirefox   132.0    4900   latest/stable  mozilla**   -\ncore22    2024     1612   latest/stable  canonical** base,disabled\n").ToList();
        Assert.Equal([("firefox", "4848"), ("core22", "1612")], disabled);
        Assert.Equal((long)(1.5 * 1024 * 1024 * 1024), PackageCaches.ParseJournalUsage("Archived and active journals take up 1.5G in the file system."));
    }
}

public class SnapshotAndStartupParserTests
{
    [Fact]
    public void Timeshift_and_snapper_lists()
    {
        var timeshift = LinuxSnapshotService.ParseTimeshift(
            "Device : /dev/sda2\n------\nNum     Name                 Tags  Description\n------\n0    >  2026-10-01_12-00-01  O     Before cleanup\n1    >  2026-10-02_03-00-00  D\n");
        Assert.Equal(2, timeshift.Count);
        Assert.Equal("Before cleanup", timeshift[0].Description);
        Assert.Equal(string.Empty, timeshift[1].Description);

        var snapper = LinuxSnapshotService.ParseSnapper("number,date,description\n0,,current\n12,\"2026-10-01 12:00:01\",\"Zelora Tune, before \"\"cleanup\"\"\"\n");
        var entry = Assert.Single(snapper);
        Assert.Equal(12, entry.SequenceNumber);
        Assert.Equal("Zelora Tune, before \"cleanup\"", entry.Description);
    }

    [Fact]
    public void Systemd_blame_and_unit_files()
    {
        var blame = LinuxStartupManager.ParseBlame("1min 2.500s plymouth-quit-wait.service\n   3.210s NetworkManager-wait-online.service\n    870ms docker.service\n");
        Assert.Equal(TimeSpan.FromSeconds(62.5), blame["plymouth-quit-wait.service"]);
        Assert.Equal(TimeSpan.FromMilliseconds(870), blame["docker.service"]);
        Assert.Equal(StartupImpact.High, LinuxStartupManager.Impact(blame["NetworkManager-wait-online.service"]).Impact);
        Assert.Equal(StartupImpact.Low, LinuxStartupManager.Impact(blame["docker.service"]).Impact);

        var units = LinuxStartupManager.ParseUnitFiles("docker.service enabled enabled\ncups.service disabled enabled\n");
        Assert.Equal("enabled", units["docker.service"]);
        Assert.Equal("disabled", units["cups.service"]);
    }

    [Fact]
    public void Boot_duration_from_systemd_analyze()
    {
        const string Output = "Startup finished in 4.100s (firmware) + 2.000s (loader) + 1.500s (kernel) + 6.200s (userspace) = 13.800s \ngraphical.target reached after 5.900s in userspace.";
        Assert.Equal(TimeSpan.FromSeconds(13.5), LinuxHealthProbe.ParseBootDuration(Output));
        Assert.Equal(TimeSpan.FromSeconds(13.8), LinuxHealthProbe.ParseBootDuration("Startup finished in 1.500s (kernel) + 12.300s (userspace) = 13.800s"));
        Assert.Equal(TimeSpan.FromSeconds(62.5), LinuxHealthProbe.ParseSystemdSpan("1min 2.500s"));
    }

    [Fact]
    public void Cpu_from_cpuinfo()
    {
        var cpuinfo = string.Join('\n', Enumerable.Range(0, 4).Select(i =>
            $"processor\t: {i}\nmodel name\t: AMD Ryzen 7 5700X3D 8-Core Processor\nphysical id\t: 0\ncore id\t\t: {i / 2}\n"));
        var cpu = LinuxHealthProbe.ReadCpu(cpuinfo, "4100000");
        Assert.NotNull(cpu);
        Assert.Equal(2, cpu.Cores);
        Assert.Equal(4, cpu.LogicalProcessors);
        Assert.Equal(4100, cpu.MaxClockMhz);
    }

    [Fact]
    public void Fragmentation_score()
    {
        Assert.Equal(12, LinuxDiskService.ParseFragmentationScore(" Done.\n\n Total/best extents\t\t\t\t3000/2900\n Fragmentation score\t\t\t\t12\n [0-30 no problem: 31-55 a little bit fragmented: 56- needs defrag]"));
    }
}

public class DesktopEntryTests
{
    [Fact]
    public void Parses_localized_names_and_exec()
    {
        var entry = DesktopEntry.Parse("/x/app.desktop", "[Desktop Entry]\nType=Application\nName=Files\nName[tr]=Dosyalar\nExec=env GTK_THEME=x \"/opt/My App/bin/app\" %U\nHidden=false\nOnlyShowIn=GNOME;Unity;\n[Desktop Action new]\nName=Ignored\n");
        Assert.Equal("/opt/My App/bin/app", entry.Program);
        Assert.True(entry.AppliesTo("ubuntu:GNOME"));
        Assert.False(entry.AppliesTo("KDE"));
        Assert.False(entry.Hidden);
    }

    [Fact]
    public void Sets_a_key_inside_the_main_group()
    {
        var content = DesktopEntry.WithKey("[Desktop Entry]\nName=App\nExec=app\n\n[Desktop Action x]\nName=X\n", "Hidden", "true");
        var entry = DesktopEntry.Parse("/x/app.desktop", content);
        Assert.True(entry.Hidden);
        Assert.Contains("[Desktop Action x]\nName=X", content, StringComparison.Ordinal);
        Assert.Equal(1, content.Split('\n').Count(l => l.StartsWith("Hidden=", StringComparison.Ordinal)));
    }

    [Fact]
    public void Autostart_entry_quotes_the_path()
    {
        var text = LinuxAutoLaunch.BuildEntry("/home/ada/Apps/Zelora Tune/ZeloraTune", "--minimized");
        Assert.Contains("Exec=\"/home/ada/Apps/Zelora Tune/ZeloraTune\" --minimized", text, StringComparison.Ordinal);
        var entry = DesktopEntry.Parse("/x/zeloratune.desktop", text);
        Assert.Equal("/home/ada/Apps/Zelora Tune/ZeloraTune", entry.Program);
    }

    [Fact]
    public void Timer_units()
    {
        var settings = new Core.Settings.AutomationSettings { Frequency = Core.Settings.ScheduleFrequency.Weekly, DayOfWeek = DayOfWeek.Sunday, TimeOfDay = new TimeOnly(3, 30) };
        Assert.Contains("OnCalendar=Sun *-*-* 03:30:00", SystemdTimerScheduler.BuildCleanupTimer(settings), StringComparison.Ordinal);
        settings.Frequency = Core.Settings.ScheduleFrequency.Monthly;
        settings.DayOfMonth = 5;
        Assert.Contains("OnCalendar=*-*-05 03:30:00", SystemdTimerScheduler.BuildCleanupTimer(settings), StringComparison.Ordinal);
        var service = SystemdTimerScheduler.BuildService("/home/ada/100% sure/ZeloraTune", "--scheduled-clean", settings);
        Assert.Contains("ExecStart=\"/home/ada/100%% sure/ZeloraTune\" --scheduled-clean", service, StringComparison.Ordinal);
        Assert.Contains("ConditionACPower=true", service, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cups", "cups.service")]
    [InlineData("apt-daily.timer", "apt-daily.timer")]
    [InlineData("../../etc/passwd", null)]
    [InlineData("-x", null)]
    [InlineData("a b", null)]
    public void Unit_names_are_validated(string input, string? expected) =>
        Assert.Equal(expected, LinuxPerformanceBooster.Normalize(input));
}
