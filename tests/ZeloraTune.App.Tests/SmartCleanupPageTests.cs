// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using ZeloraTune.App.ViewModels.Smart;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.Tests;

public class SmartCleanupPageTests
{
    /// <summary>Records requests and deletes inside the sandbox instead of touching the real Recycle Bin.</summary>
    private sealed class RecordingFileOperations : IPlatformFileOperations
    {
        public List<DeletionRequest> Requests { get; } = [];

        public Task<BatchResult> DeleteAsync(DeletionRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var items = request.Paths.Select(p =>
            {
                var size = new FileInfo(p).Length;
                File.Delete(p);
                return new ItemResult(p, ItemOutcome.Succeeded, size);
            }).ToList();
            return Task.FromResult(new BatchResult(items));
        }

        public Task<IReadOnlyList<ProcessReference>> GetLockingProcessesAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProcessReference>>([]);

        public bool ScheduleDeleteOnReboot(string path) => false;
    }

    private static SKBitmap Scene(int seed, int width, int height)
    {
        var random = new Random(seed);
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor((byte)random.Next(256), 140, 210));
        using var paint = new SKPaint { IsAntialias = true };
        for (var i = 0; i < 160; i++)
        {
            paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            canvas.DrawCircle(random.Next(width), random.Next(height), random.Next(8, 90), paint);
        }

        return bitmap;
    }

    private static void Save(SKBitmap bitmap, string path, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var data = bitmap.Encode(format, 88);
        File.WriteAllBytes(path, data.ToArray());
    }

    [AvaloniaFact]
    public async Task Smart_page_suggests_similar_blurry_screenshots_and_forgotten_files_and_recycles_marked_ones()
    {
        var files = new RecordingFileOperations();
        await using var app = await ShellFixture.StartAsync("tr-TR", configure: s => s.AddSingleton<IPlatformFileOperations>(files));
        var pictures = Path.Combine(app.Scratch, "Pictures");
        var downloads = Path.Combine(app.Scratch, "Downloads");

        using (var scene = Scene(11, 1600, 1067))
        using (var small = new SKBitmap(1000, 667))
        using (var blurred = new SKBitmap(1600, 1067))
        {
            scene.ScalePixels(small, new SKSamplingOptions(SKCubicResampler.Mitchell));
            using (var canvas = new SKCanvas(blurred))
            using (var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(7, 7) })
                canvas.DrawBitmap(scene, 0, 0, paint);
            Save(scene, Path.Combine(pictures, "Tatil", "IMG_0101.jpg"));
            Save(small, Path.Combine(pictures, "Tatil", "IMG_0101 (paylaşım).jpg"));
            Save(blurred, Path.Combine(pictures, "Tatil", "IMG_0102.jpg"));
        }

        using (var other = Scene(12, 1200, 800))
            Save(other, Path.Combine(pictures, "kedi.jpg"));
        using (var ui = new SKBitmap(1920, 1080))
        {
            using (var canvas = new SKCanvas(ui))
            using (var paint = new SKPaint { Color = new SKColor(30, 30, 34) })
            {
                canvas.Clear(SKColors.WhiteSmoke);
                canvas.DrawRect(0, 0, 280, 1080, paint);
            }

            Save(ui, Path.Combine(pictures, "Screenshots", "Ekran görüntüsü 2026-09-30 141512.png"), SKEncodedImageFormat.Png);
        }

        Directory.CreateDirectory(downloads);
        var installer = Path.Combine(downloads, "OldTool-setup.exe");
        await File.WriteAllBytesAsync(installer, new byte[300_000]);
        File.SetLastWriteTimeUtc(installer, DateTime.UtcNow.AddDays(-120));
        File.SetLastAccessTimeUtc(installer, DateTime.UtcNow.AddDays(-120));

        app.Window.Width = 1400;
        app.Window.Height = 1000;
        app.Shell.Navigate("Smart");
        var page = Assert.IsType<SmartCleanupViewModel>(app.Shell.CurrentPage);
        Assert.True(page.ShowIntro);
        app.Capture("smart-intro-tr");

        page.Roots.Clear();
        page.Roots.Add(pictures);
        page.Roots.Add(downloads);
        await page.ScanCommand.ExecuteAsync(null);
        await ShellTests.WaitUntilAsync(app, () => page.HasScanned, TimeSpan.FromSeconds(20));

        var group = Assert.Single(page.SimilarGroups);
        Assert.Equal(3, group.Images.Count);
        Assert.Equal("IMG_0101.jpg", group.Images.Single(i => i.IsBest).Name);
        Assert.Contains(page.Blurry, i => i.Name == "IMG_0102.jpg");
        Assert.Contains(page.Screenshots, i => i.Name.StartsWith("Ekran görüntüsü", StringComparison.Ordinal));
        Assert.Contains(page.Forgotten, f => f.Item.Reason == ForgottenReason.OldInstaller);
        Assert.DoesNotContain(page.Blurry, i => i.Name == "kedi.jpg");
        Assert.Equal(SmartCleanupViewModel.SimilarTab, page.SelectedTab);

        // Nothing is marked until the user asks; "mark suggestions" keeps the best shot of the group.
        Assert.DoesNotContain(group.Images, i => i.IsMarked);
        page.MarkSuggestionsCommand.Execute(null);
        Assert.Equal(2, group.Images.Count(i => i.IsMarked));
        group.Images.Single(i => i.IsBest).IsMarked = true; // last unmarked picture of the group: refused
        Assert.False(group.Images.Single(i => i.IsBest).IsMarked);
        await ShellTests.WaitUntilAsync(app, () => group.Images.All(i => i.Thumbnail is not null), TimeSpan.FromSeconds(10));
        app.Capture("smart-similar-tr");

        page.SelectedTab = SmartCleanupViewModel.ForgottenTab;
        page.MarkSuggestionsCommand.Execute(null);
        app.Capture("smart-forgotten-tr");
        page.SelectedTab = SmartCleanupViewModel.ScreenshotsTab;
        app.Capture("smart-screenshots-tr");

        await page.RemoveCommand.ExecuteAsync(null);

        var request = Assert.Single(files.Requests);
        Assert.Equal(DeletionMethod.RecycleBin, request.Method);
        Assert.Single(app.Dialogs.Confirmations);
        Assert.False(File.Exists(installer));
        Assert.True(File.Exists(Path.Combine(pictures, "Tatil", "IMG_0101.jpg")));
        Assert.False(File.Exists(Path.Combine(pictures, "Tatil", "IMG_0102.jpg")));
        Assert.Empty(page.SimilarGroups); // one picture left: no longer a group
        Assert.Empty(page.Forgotten);
        Assert.DoesNotContain(page.Blurry, i => i.Name == "IMG_0102.jpg");
    }
}
