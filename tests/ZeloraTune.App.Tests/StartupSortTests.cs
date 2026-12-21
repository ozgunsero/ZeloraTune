// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;

using Avalonia.Media.Transformation;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ZeloraTune.App.ViewModels.Performance;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

/// <summary>The clickable column headers above the startup list (Hız ve Başlangıç).</summary>
public class StartupSortTests
{
    [AvaloniaFact]
    public async Task Column_headers_sort_by_status_name_and_impact_and_flip_on_a_second_click()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformStartupManager>(new FakeStartup()));
        app.Window.Height = 1000;
        app.Shell.Navigate("Performance");
        var page = Assert.IsType<PerformanceViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !page.IsLoading && page.Entries.Count == 5, TimeSpan.FromSeconds(15));
        string[] Names() => [.. page.VisibleEntries.Select(e => e.Name)];

        // Default: impact, highest first; ties stay alphabetical.
        Assert.Equal(["Delta", "Bravo", "Echo", "Alpha", "Charlie"], Names());
        Assert.Equal("Yüksek etki önce", page.ImpactSortText);
        Assert.Null(page.NameSortText);

        // Status: enabled first (alphabetical inside each group), then disabled first.
        page.SortByCommand.Execute(PerformanceViewModel.StatusSort);
        Assert.Equal(["Alpha", "Bravo", "Delta", "Charlie", "Echo"], Names());
        Assert.Equal("Etkin olanlar önce", page.StatusSortText);
        Assert.Null(page.ImpactSortText);
        page.SortByCommand.Execute(PerformanceViewModel.StatusSort);
        Assert.Equal(["Charlie", "Echo", "Alpha", "Bravo", "Delta"], Names());
        Assert.Equal("Devre dışı olanlar önce", page.StatusSortText);

        // Name: A → Z first, then Z → A.
        page.SortByCommand.Execute(PerformanceViewModel.NameSort);
        Assert.Equal(["Alpha", "Bravo", "Charlie", "Delta", "Echo"], Names());
        Assert.Equal("A → Z", page.NameSortText);
        page.SortByCommand.Execute(PerformanceViewModel.NameSort);
        Assert.Equal(["Echo", "Delta", "Charlie", "Bravo", "Alpha"], Names());
        Assert.Equal("Z → A", page.NameSortText);

        // Impact again: highest first, then lowest first.
        page.SortByCommand.Execute(PerformanceViewModel.ImpactSort);
        Assert.Equal(["Delta", "Bravo", "Echo", "Alpha", "Charlie"], Names());
        page.SortByCommand.Execute(PerformanceViewModel.ImpactSort);
        Assert.Equal(["Alpha", "Charlie", "Bravo", "Echo", "Delta"], Names());
        Assert.Equal("Düşük etki önce", page.ImpactSortText);

        // The header row is on screen with the direction of the active column.
        ShellFixture.Pump();
        var texts = app.VisibleTexts().ToList();
        Assert.Contains("Durum", texts);
        Assert.Contains("Ad", texts);
        Assert.Contains("Etki", texts);
        Assert.Contains("Düşük etki önce", texts);
        page.SortByCommand.Execute(PerformanceViewModel.StatusSort);
        ShellFixture.Pump();
        app.Capture("performance-startup-sorted-tr");
    }

    [AvaloniaFact]
    public async Task Toggling_an_entry_does_not_move_it_while_sorted_by_status()
    {
        var startup = new FakeStartup();
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformStartupManager>(startup));
        app.Shell.Navigate("Performance");
        var page = Assert.IsType<PerformanceViewModel>(app.Shell.CurrentPage);
        await ShellTests.WaitUntilAsync(app, () => !page.IsLoading && page.Entries.Count == 5, TimeSpan.FromSeconds(15));
        page.SortByCommand.Execute(PerformanceViewModel.StatusSort);
        var before = page.VisibleEntries.Select(e => e.Name).ToArray();

        page.VisibleEntries[0].IsEnabled = false; // Alpha
        await ShellTests.WaitUntilAsync(app, () => startup.Changes.Count == 1, TimeSpan.FromSeconds(5));

        Assert.Equal(before, page.VisibleEntries.Select(e => e.Name));
    }

    [AvaloniaFact]
    public async Task Cards_have_square_corners_and_lift_on_hover()
    {
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformStartupManager>(new FakeStartup()));
        app.Shell.Navigate("Performance");
        ShellFixture.Pump();
        var card = app.Window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card") && b.IsVisible);

        Assert.Equal(new CornerRadius(0), card.CornerRadius);
        Assert.Contains(card.Transitions!, t => t is TransformOperationsTransition);
        Assert.True(card.BoxShadow.Count == 1, "rest shadow: " + card.BoxShadow);

        // The lift animates (transitions checked above); measure the end state without the animation clock.
        card.Transitions = null;
        ((IPseudoClasses)card.Classes).Add(":pointerover");
        ShellFixture.Pump();
        Assert.True(card.RenderTransform is TransformOperations t && t.Value.M32 <= -2.99, "lift: " + card.RenderTransform);
        Assert.True(card.BoxShadow.Count == 1 && card.BoxShadow[0].Color.A > 0, "hover shadow: " + card.BoxShadow);
    }

    private sealed class FakeStartup : IPlatformStartupManager
    {
        private static readonly StartupEntry[] Entries =
        [
            Entry("1", "Echo", StartupImpact.Medium, enabled: false),
            Entry("2", "Charlie", StartupImpact.Low, enabled: false),
            Entry("3", "Delta", StartupImpact.High),
            Entry("4", "Alpha", StartupImpact.Low),
            Entry("5", "Bravo", StartupImpact.Medium),
        ];

        public List<(string Id, bool Enabled)> Changes { get; } = [];

        private static StartupEntry Entry(string id, string name, StartupImpact impact, bool enabled = true) => new(
            id, name, $@"C:\Program Files\Fabrikam\{name}.exe", $@"C:\Program Files\Fabrikam\{name}.exe", "Fabrikam",
            StartupLocationKind.RegistryRun, StartupScope.CurrentUser, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
            enabled, false, impact, TimeSpan.FromSeconds(1));

        public Task<IReadOnlyList<StartupEntry>> GetEntriesAsync(bool includeOsComponents, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StartupEntry>>(Entries);

        public Task<StartupEntry> SetEnabledAsync(StartupEntry entry, bool enabled, CancellationToken cancellationToken = default)
        {
            Changes.Add((entry.Id, enabled));
            return Task.FromResult(entry with { IsEnabled = enabled });
        }

        public Task RemoveAsync(StartupEntry entry, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IReadOnlyList<ArtifactReference> GetArtifacts(StartupEntry entry) => [];
    }
}
