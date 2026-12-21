// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;
using ZeloraTune.Infrastructure.Duplicates;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Duplicates;

public class DuplicateFinderTests
{
    private sealed class NoExclusions : IExclusionPolicy
    {
        public bool IsPathExcluded(string fullPath) => false;

        public bool ContainsExcludedPaths(string directory) => false;

        public bool IsProcessExcluded(string processName) => false;

        public bool IsRegistryKeyExcluded(string keyPath) => false;

        public bool IsRegistryValueExcluded(string keyPath, string? valueName) => false;
    }

    private static DuplicateScanOptions Options(HashAlgorithmKind algorithm = HashAlgorithmKind.Sha256, params string[] roots) =>
        new(roots, MinimumFileSizeBytes: 1, MaximumFileSizeBytes: null, algorithm, new HashSet<string>(), IncludeHidden: true, FollowReparsePoints: false, MaxDegreeOfParallelism: 0);

    private static byte[] Content(int size, byte seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<List<DuplicateGroup>> FindAsync(DuplicateScanOptions options)
    {
        var groups = new List<DuplicateGroup>();
        await foreach (var group in new DuplicateFinder(new FileHasher()).FindAsync(options, new NoExclusions()))
            groups.Add(group);
        return groups;
    }

    [Theory]
    [InlineData(HashAlgorithmKind.Sha256)]
    [InlineData(HashAlgorithmKind.Blake3)]
    [InlineData(HashAlgorithmKind.XxHash64)]
    public async Task Finds_identical_files_and_separates_files_that_differ_only_in_the_middle(HashAlgorithmKind algorithm)
    {
        using var dir = new TempDirectory();
        var original = Content(100_000, 1);
        var middleChanged = (byte[])original.Clone();
        middleChanged[50_000] ^= 0xFF; // same size, same head and tail → identical partial hash

        Directory.CreateDirectory(dir.Combine("a"));
        Directory.CreateDirectory(dir.Combine("b"));
        await File.WriteAllBytesAsync(dir.Combine("a", "photo.jpg"), original);
        await File.WriteAllBytesAsync(dir.Combine("b", "photo (copy).jpg"), original);
        await File.WriteAllBytesAsync(dir.Combine("b", "edited.jpg"), middleChanged);
        await File.WriteAllBytesAsync(dir.Combine("a", "unique.bin"), Content(100_000, 2));
        await File.WriteAllBytesAsync(dir.Combine("a", "empty1.txt"), []);
        await File.WriteAllBytesAsync(dir.Combine("b", "empty2.txt"), []);

        var groups = await FindAsync(Options(algorithm, dir.Path));

        var group = Assert.Single(groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(FileKind.Photo, group.Kind);
        Assert.Equal(100_000, group.WastedBytes);
        Assert.DoesNotContain(group.Files, f => f.Path.EndsWith("edited.jpg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Small_files_are_compared_by_full_content()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(dir.Combine("x.txt"), "hello");
        await File.WriteAllTextAsync(dir.Combine("y.txt"), "hello");
        await File.WriteAllTextAsync(dir.Combine("z.txt"), "world");

        var group = Assert.Single(await FindAsync(Options(roots: dir.Path)));

        Assert.Equal(2, group.Files.Count);
    }

    [Fact]
    public async Task Hard_links_are_not_reported_as_duplicates()
    {
        using var dir = new TempDirectory();
        var file = dir.Combine("data.bin");
        await File.WriteAllBytesAsync(file, Content(10_000, 3));
        using (var mklink = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
               {
                   ArgumentList = { "/c", "mklink", "/H", dir.Combine("hardlink.bin"), file },
                   CreateNoWindow = true,
                   UseShellExecute = false,
                   RedirectStandardOutput = true,
               })!)
        {
            await mklink.WaitForExitAsync();
        }

        Assert.True(File.Exists(dir.Combine("hardlink.bin")));
        Assert.Empty(await FindAsync(Options(roots: dir.Path)));
    }

    [Fact]
    public async Task Overlapping_roots_do_not_double_count()
    {
        using var dir = new TempDirectory();
        var inner = Directory.CreateDirectory(dir.Combine("inner")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(inner, "only-one.bin"), Content(5_000, 4));

        Assert.Empty(await FindAsync(Options(roots: [dir.Path, inner])));
    }

    [Fact]
    public async Task Ignored_extensions_and_size_limits_are_honoured()
    {
        using var dir = new TempDirectory();
        var data = Content(2_000, 5);
        await File.WriteAllBytesAsync(dir.Combine("a.tmp"), data);
        await File.WriteAllBytesAsync(dir.Combine("b.tmp"), data);

        var options = Options(roots: dir.Path) with { IgnoredExtensions = new HashSet<string> { ".tmp" } };
        Assert.Empty(await FindAsync(options));

        var tooSmall = Options(roots: dir.Path) with { MinimumFileSizeBytes = 5_000 };
        Assert.Empty(await FindAsync(tooSmall));
    }

    [Theory]
    [InlineData(SmartSelectRule.KeepNewest, "new.jpg")]
    [InlineData(SmartSelectRule.KeepOldest, "old.jpg")]
    [InlineData(SmartSelectRule.KeepShortestPath, "s.jpg")]
    [InlineData(SmartSelectRule.KeepLongestPath, "a-very-long-file-name.jpg")]
    public void Smart_select_keeps_exactly_one_copy(SmartSelectRule rule, string expectedKeep)
    {
        var t = DateTimeOffset.UtcNow;
        var group = new DuplicateGroup("h", 10, FileKind.Photo,
        [
            new DuplicateFile(@"C:\p\new.jpg", 10, t, t),
            new DuplicateFile(@"C:\p\old.jpg", 10, t, t.AddYears(-3)),
            new DuplicateFile(@"C:\p\s.jpg", 10, t, t.AddDays(-1)),
            new DuplicateFile(@"C:\p\a-very-long-file-name.jpg", 10, t, t.AddDays(-2)),
        ]);

        var remove = new DuplicateFinder(new FileHasher()).SelectForRemoval(group, rule);

        Assert.Equal(3, remove.Count);
        Assert.DoesNotContain(remove, f => f.Path.EndsWith(expectedKeep, StringComparison.Ordinal));
    }

    [Fact]
    public void Preferred_folder_rule_keeps_the_copy_inside_it()
    {
        var t = DateTimeOffset.UtcNow;
        var group = new DuplicateGroup("h", 10, FileKind.Photo,
        [
            new DuplicateFile(@"C:\Downloads\x.jpg", 10, t, t),
            new DuplicateFile(@"C:\Photos\Album\x.jpg", 10, t, t.AddDays(-9)),
        ]);

        var remove = new DuplicateFinder(new FileHasher()).SelectForRemoval(group, SmartSelectRule.KeepFirstInPreferredFolder, @"C:\Photos");

        Assert.Equal(@"C:\Downloads\x.jpg", Assert.Single(remove).Path);
    }
}
