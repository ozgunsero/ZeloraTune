// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Platform.Linux.Common;
using ZeloraTune.Platform.Linux.Files;
using ZeloraTune.Platform.Linux.Safety;

namespace ZeloraTune.Platform.Linux.Tests;

/// <summary>A throwaway home folder with its own XDG layout.</summary>
public sealed class SandboxHome : IDisposable
{
    public SandboxHome()
    {
        Root = Path.Combine(Path.GetTempPath(), "zt-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Xdg = XdgDirectories.FromEnvironment(k => k == "HOME" ? Root : null);
        Paths = new DefaultAppPaths(Path.Combine(Xdg.Config, "ZeloraTune"), Path.Combine(Xdg.Data, "ZeloraTune"), AppContext.BaseDirectory);
    }

    public string Root { get; }

    public XdgDirectories Xdg { get; }

    public DefaultAppPaths Paths { get; }

    public string File(string relative, string content = "x")
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class ProtectionPolicyTests
{
    [Fact]
    public void Seals_system_trees_keys_and_anchors()
    {
        using var home = new SandboxHome();
        var policy = new LinuxProtectionPolicy(home.Paths, home.Xdg);

        Assert.True(policy.IsProtectedPath("/usr/bin/bash"));
        Assert.True(policy.IsProtectedPath("/etc/fstab"));
        Assert.True(policy.IsProtectedPath("/boot/vmlinuz"));
        Assert.True(policy.IsProtectedPath("/run/user/1000/bus"));
        Assert.True(policy.IsProtectedPath(Path.Combine(home.Root, ".ssh", "id_ed25519")));
        Assert.True(policy.IsProtectedPath(Path.Combine(home.Root, ".local/share/keyrings/login.keyring")));
        Assert.True(policy.IsProtectedPath(home.Root));          // anchor itself
        Assert.True(policy.IsProtectedPath(home.Xdg.Cache));     // anchor itself
        Assert.True(policy.IsProtectedPath("/"));
        Assert.True(policy.IsProtectedPath("relative/path"));

        Assert.False(policy.IsProtectedPath(Path.Combine(home.Xdg.Cache, "thumbnails", "large", "a.png")));
        Assert.False(policy.IsProtectedPath("/tmp/some-file"));
        Assert.False(policy.IsProtectedPath("/run/media/ada/USB/old.iso"));
        Assert.False(policy.IsProtectedPath("/usrlocal-is-not-usr/file"));

        Assert.True(policy.ContainsProtectedPath(home.Root));
        Assert.True(policy.ContainsProtectedPath("/"));
        Assert.False(policy.ContainsProtectedPath(Path.Combine(home.Xdg.Cache, "thumbnails")));
    }

    [Fact]
    public void Critical_processes()
    {
        using var home = new SandboxHome();
        var policy = new LinuxProtectionPolicy(home.Paths, home.Xdg);
        Assert.True(policy.IsCriticalProcess("gnome-shell"));
        Assert.True(policy.IsCriticalProcess("systemd-journald"));
        Assert.True(policy.IsCriticalProcess("/usr/bin/Xwayland"));
        Assert.False(policy.IsCriticalProcess("discord"));
        Assert.False(policy.IsProtectedRegistryKey(@"HKLM\SOFTWARE"));
    }
}

public class FileOperationTests
{
    [Fact]
    public void Trash_follows_the_freedesktop_spec_and_keeps_names_unique()
    {
        using var home = new SandboxHome();
        var a = home.File("Documents/report final.txt", "one");
        var trash = new FreedesktopTrash(home.Xdg);
        trash.Move(a);
        var b = home.File("Documents/report final.txt", "two");
        trash.Move(b);

        var files = Directory.GetFiles(Path.Combine(home.Xdg.Trash, "files")).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, files.Length);
        Assert.Equal("report final.1.txt", files[0]);
        Assert.Equal("report final.txt", files[1]);
        var info = System.IO.File.ReadAllText(Path.Combine(home.Xdg.Trash, "info", "report final.txt.trashinfo"));
        Assert.StartsWith("[Trash Info]\nPath=", info, StringComparison.Ordinal);
        Assert.Contains("report%20final.txt", info, StringComparison.Ordinal);
        Assert.Matches(@"DeletionDate=\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", info);
        Assert.False(System.IO.File.Exists(a));
    }

    [Fact]
    public async Task Delete_honours_protection_and_never_follows_links()
    {
        using var home = new SandboxHome();
        var policy = new LinuxProtectionPolicy(home.Paths, home.Xdg);
        var ops = new LinuxFileOperations(policy, NullLogger<LinuxFileOperations>.Instance, home.Xdg);

        var target = home.File("Documents/keep.txt", "precious");
        var cacheDir = Path.Combine(home.Xdg.Cache, "app");
        Directory.CreateDirectory(cacheDir);
        var link = Path.Combine(cacheDir, "link-to-doc");
        System.IO.File.CreateSymbolicLink(link, target);
        var junk = home.File(".cache/app/junk.bin", new string('x', 1000));

        var result = await ops.DeleteAsync(new DeletionRequest([link, junk, home.Xdg.Cache, "/etc/hostname"], DeletionMethod.Permanent));

        Assert.Equal(ItemOutcome.Succeeded, result.Items[0].Outcome); // the link itself
        Assert.True(System.IO.File.Exists(target));                    // never its target
        Assert.Equal(ItemOutcome.Succeeded, result.Items[1].Outcome);
        Assert.Equal(1000, result.Items[1].BytesAffected);
        Assert.Equal(ItemOutcome.Excluded, result.Items[2].Outcome);   // anchor
        Assert.Equal(ItemOutcome.Excluded, result.Items[3].Outcome);   // system tree
    }

    [Fact]
    public void Shred_refuses_links_and_overwrites_files()
    {
        using var home = new SandboxHome();
        var file = home.File("secret.txt", "top secret");
        var link = Path.Combine(home.Root, "secret-link");
        System.IO.File.CreateSymbolicLink(link, file);

        Assert.Equal(ItemOutcome.Skipped, LinuxFileOperations.Shred(link, ShredAlgorithm.ZeroFill, default).Outcome);
        var result = LinuxFileOperations.Shred(file, ShredAlgorithm.DoD522022M, default);
        Assert.Equal(ItemOutcome.Succeeded, result.Outcome);
        Assert.False(System.IO.File.Exists(file));
        Assert.Single(Directory.GetFiles(home.Root)); // only the (now dangling) link remains
    }
}

public partial class LinuxLocaleOverlayTests
{
    private static readonly string[] Languages = ["tr-TR", "en-US", "de-DE", "fr-FR", "it-IT"];

    [Fact]
    public void Every_language_has_the_same_keys_and_placeholders()
    {
        var dictionaries = Languages.ToDictionary(l => l, l => Flatten(Path.Combine(AppContext.BaseDirectory, "Locales.Linux", l + ".json")));
        var master = dictionaries["tr-TR"];
        Assert.True(master.Count > 100);
        foreach (var (language, dictionary) in dictionaries)
        {
            Assert.Equal(master.Keys.Order(StringComparer.Ordinal), dictionary.Keys.Order(StringComparer.Ordinal));
            foreach (var (key, text) in master)
                Assert.True(Placeholders(text).SequenceEqual(Placeholders(dictionary[key])), $"{language}: {key}");
        }
    }

    private static Dictionary<string, string> Flatten(string file)
    {
        using var document = JsonDocument.Parse(System.IO.File.ReadAllText(file));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(JsonElement element, string prefix)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.StartsWith('_'))
                    continue;
                if (property.Value.ValueKind == JsonValueKind.Object)
                    Walk(property.Value, prefix + property.Name + ".");
                else
                    result[prefix + property.Name] = property.Value.GetString()!;
            }
        }

        Walk(document.RootElement, string.Empty);
        return result;
    }

    private static IEnumerable<string> Placeholders(string text) => PlaceholderRegex().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\d+(?::[^}]*)?\}")]
    private static partial Regex PlaceholderRegex();
}
