// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Services;
using ZeloraTune.Infrastructure.Smart;
using ZeloraTune.Tests.TestSupport;

namespace ZeloraTune.Tests.Smart;

/// <summary>On-device image analysis and forgotten-file rules, on generated pictures and files in a temp folder.</summary>
public sealed class SmartCleanupTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private sealed class NoExclusions : IExclusionPolicy
    {
        public bool IsPathExcluded(string fullPath) => false;

        public bool ContainsExcludedPaths(string directory) => false;

        public bool IsProcessExcluded(string processName) => false;

        public bool IsRegistryKeyExcluded(string keyPath) => false;

        public bool IsRegistryValueExcluded(string keyPath, string? valueName) => false;
    }

    /// <summary>A busy, photo-like scene: gradient sky, textured ground, random shapes with hard edges.</summary>
    private static SKBitmap Scene(int seed, int width = 1200, int height = 800)
    {
        var random = new Random(seed);
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using (var sky = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, height), [new SKColor((byte)random.Next(256), 120, 200), SKColors.White], SKShaderTileMode.Clamp) })
            canvas.DrawRect(0, 0, width, height, sky);
        using var paint = new SKPaint { IsAntialias = true };
        for (var i = 0; i < 160; i++)
        {
            paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            var x = random.Next(width);
            var y = random.Next(height);
            var r = random.Next(8, 90);
            if (i % 2 == 0)
                canvas.DrawCircle(x, y, r, paint);
            else
                canvas.DrawRect(x, y, r * 1.6f, r, paint);
        }

        for (var i = 0; i < 4000; i++)
        {
            paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            canvas.DrawPoint(random.Next(width), random.Next(height), paint);
        }

        return bitmap;
    }

    private string Save(SKBitmap bitmap, string name, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg, int quality = 90)
    {
        var path = _dir.Combine(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var data = bitmap.Encode(format, quality);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static SKBitmap Resized(SKBitmap source, int width, int height)
    {
        var target = new SKBitmap(width, height);
        source.ScalePixels(target, new SKSamplingOptions(SKCubicResampler.Mitchell));
        return target;
    }

    private static SKBitmap Blurred(SKBitmap source, float sigma)
    {
        var target = new SKBitmap(source.Width, source.Height);
        using var canvas = new SKCanvas(target);
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(sigma, sigma) };
        canvas.DrawBitmap(source, 0, 0, paint);
        return target;
    }

    [Fact]
    public void Resized_and_recompressed_copies_hash_alike_unrelated_pictures_do_not()
    {
        using var scene = Scene(1);
        using var smaller = Resized(scene, 800, 533);
        using var other = Scene(2);
        var original = ImageAnalyzer.Analyze(Save(scene, "a.jpg"), 320)!;
        var copy = ImageAnalyzer.Analyze(Save(smaller, "a-small.jpg", quality: 60), 320)!;
        var unrelated = ImageAnalyzer.Analyze(Save(other, "b.jpg"), 320)!;

        Assert.InRange(ImageAnalyzer.Distance(original.Hash, copy.Hash), 0, 6);
        Assert.InRange(ImageAnalyzer.Distance(original.Hash, unrelated.Hash), 16, 64);
        Assert.Equal((1200, 800), (original.Width, original.Height));
    }

    [Fact]
    public void Blurry_pictures_score_far_lower_sharpness_than_sharp_ones()
    {
        using var scene = Scene(3);
        using var blurred = Blurred(scene, 6);
        var sharp = ImageAnalyzer.Analyze(Save(scene, "sharp.jpg"), 320)!;
        var soft = ImageAnalyzer.Analyze(Save(blurred, "soft.jpg"), 320)!;
        var defaults = new SmartScanOptions();

        Assert.True(sharp.Sharpness > defaults.BlurThreshold * 2, $"sharp = {sharp.Sharpness}");
        Assert.True(soft.Sharpness < defaults.BlurThreshold, $"blurred = {soft.Sharpness}");
    }

    [Fact]
    public void Flat_ui_png_at_a_screen_resolution_is_a_screenshot_and_a_photo_is_not()
    {
        using var ui = new SKBitmap(1920, 1080);
        using (var canvas = new SKCanvas(ui))
        using (var paint = new SKPaint { Color = new SKColor(32, 32, 36) })
        {
            canvas.Clear(new SKColor(245, 246, 248));
            canvas.DrawRect(0, 0, 260, 1080, paint);
            paint.Color = new SKColor(20, 184, 166);
            canvas.DrawRect(300, 40, 600, 60, paint);
            using var text = new SKFont(SKTypeface.Default, 22);
            paint.Color = SKColors.Black;
            for (var i = 0; i < 20; i++)
                canvas.DrawText("Settings · General · Appearance", 320, 160 + (i * 40), text, paint);
        }

        var shot = ImageAnalyzer.Analyze(Save(ui, Path.Combine("Pictures", "Screenshots", "Screenshot 2026-10-01 101500.png"), SKEncodedImageFormat.Png), 320)!;
        using var scene = Scene(4);
        var photo = ImageAnalyzer.Analyze(Save(scene, Path.Combine("Pictures", "IMG_2041.jpg")), 320)!;

        Assert.True(shot.ScreenshotScore >= 0.9, $"screenshot = {shot.ScreenshotScore}");
        Assert.True(photo.ScreenshotScore < new SmartScanOptions().ScreenshotThreshold, $"photo = {photo.ScreenshotScore}");
    }

    [Fact]
    public void Camera_exif_is_recognized()
    {
        // SOI, APP1 "Exif" with a little-endian TIFF header and one IFD0 entry: Make (0x010F), then EOI.
        byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x0F, 0x01, 2, 0, 6, 0, 0, 0, 26, 0, 0, 0, 0, 0, 0, 0, .. "Canon\0"u8];
        byte[] app1 = [.. "Exif\0\0"u8, .. tiff];
        var length = app1.Length + 2;
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. app1, 0xFF, 0xD9];
        var camera = _dir.Combine("camera.jpg");
        File.WriteAllBytes(camera, jpeg);
        using var scene = Scene(5, 400, 400);

        Assert.True(ImageAnalyzer.HasCameraMetadata(camera));
        Assert.False(ImageAnalyzer.HasCameraMetadata(Save(scene, "no-exif.jpg")));
    }

    [Fact]
    public async Task Similar_groups_keep_the_largest_sharpest_picture_and_flag_the_rest()
    {
        using var scene = Scene(6);
        using var burst = Resized(scene, 900, 600);
        using var blurred = Blurred(scene, 6);
        using var other = Scene(7);
        Save(scene, Path.Combine("Pictures", "IMG_1.jpg"));
        Save(burst, Path.Combine("Pictures", "IMG_1 small.jpg"), quality: 70);
        Save(blurred, Path.Combine("Pictures", "IMG_1 blur.jpg"));
        Save(other, Path.Combine("Pictures", "IMG_2.jpg"));
        Save(Scene(8, 100, 100), Path.Combine("Pictures", "icon.png"), SKEncodedImageFormat.Png); // too small: ignored

        var service = new SmartCleanupService(TimeProvider.System, NullLogger<SmartCleanupService>.Instance);
        var report = await service.AnalyzeImagesAsync([_dir.Combine("Pictures")], new SmartScanOptions(), new NoExclusions());

        Assert.Equal(4, report.ImagesAnalyzed);
        var group = Assert.Single(report.SimilarGroups);
        Assert.Equal(3, group.Images.Count);
        Assert.Equal("IMG_1.jpg", Path.GetFileName(group.Best.Path)); // full size and sharp beats the blurred full-size copy
        Assert.Contains(report.Blurry, b => Path.GetFileName(b.Image.Path) == "IMG_1 blur.jpg");
        Assert.DoesNotContain(report.Blurry, b => Path.GetFileName(b.Image.Path) == "IMG_2.jpg");
    }

    [Fact]
    public async Task Screenshots_of_one_app_are_not_offered_as_similar_or_blurry_photos()
    {
        for (var i = 0; i < 3; i++)
        {
            using var ui = new SKBitmap(1920, 1080);
            using (var canvas = new SKCanvas(ui))
            using (var paint = new SKPaint { Color = new SKColor(30, 30, 34) })
            using (var font = new SKFont(SKTypeface.Default, 20))
            {
                canvas.Clear(new SKColor(245, 246, 248));
                canvas.DrawRect(0, 0, 280, 1080, paint);
                for (var line = 0; line < 25; line++)
                    canvas.DrawText($"Document {i} · line {line}", 320, 80 + (line * 36), font, paint);
            }

            Save(ui, Path.Combine("Shots", "Screenshots", $"Screenshot 2026-10-0{i + 1} 101500.png"), SKEncodedImageFormat.Png);
        }

        var service = new SmartCleanupService(TimeProvider.System, NullLogger<SmartCleanupService>.Instance);
        var report = await service.AnalyzeImagesAsync([_dir.Combine("Shots")], new SmartScanOptions(), new NoExclusions());

        Assert.Equal(3, report.Screenshots.Count);
        Assert.Empty(report.SimilarGroups);
        Assert.Empty(report.Blurry);
    }

    [Fact]
    public async Task Forgotten_files_are_found_with_their_reasons()
    {
        var now = DateTime.UtcNow;
        string File(string relative, int bytes, int ageDays)
        {
            var path = _dir.Combine(relative.Split('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, new byte[bytes]);
            System.IO.File.SetLastWriteTimeUtc(path, now.AddDays(-ageDays));
            System.IO.File.SetLastAccessTimeUtc(path, now.AddDays(-ageDays));
            return path;
        }

        File("Downloads/setup-old.exe", 1000, 60);
        File("Downloads/setup-new.exe", 1000, 3);           // recent: kept
        File("Downloads/movie.mkv.crdownload", 500, 5);
        File("Downloads/report.pdf", 2048, 10);
        File("Downloads/report (1).pdf", 2048, 10);         // same size as report.pdf
        File("Downloads/photos.zip", 4096, 200);
        File("Documents/notes.txt", 100, 400);              // small and old: not suggested

        var project = _dir.Combine("Projects", "OldApp");
        File("Projects/OldApp/OldApp.csproj", 200, 200);
        File("Projects/OldApp/bin/Debug/app.dll", 11 * 1024 * 1024, 200);
        System.IO.Directory.SetLastWriteTimeUtc(project, now.AddDays(-200));

        var service = new SmartCleanupService(TimeProvider.System, NullLogger<SmartCleanupService>.Instance);
        var found = await service.FindForgottenAsync(
            [_dir.Combine("Downloads"), _dir.Combine("Documents"), _dir.Combine("Projects")],
            new SmartScanOptions(), new NoExclusions());
        var byName = found.ToDictionary(f => Path.GetFileName(f.Path), f => f.Reason);

        Assert.Equal(ForgottenReason.OldInstaller, byName["setup-old.exe"]);
        Assert.Equal(ForgottenReason.PartialDownload, byName["movie.mkv.crdownload"]);
        Assert.Equal(ForgottenReason.DuplicateDownload, byName["report (1).pdf"]);
        Assert.Equal(ForgottenReason.OldArchive, byName["photos.zip"]);
        Assert.Equal(ForgottenReason.StaleBuildOutput, byName["bin"]);
        Assert.DoesNotContain("setup-new.exe", byName.Keys);
        Assert.DoesNotContain("report.pdf", byName.Keys);
        Assert.DoesNotContain("notes.txt", byName.Keys);
        Assert.True(found.Single(f => f.Reason == ForgottenReason.StaleBuildOutput).IsDirectory);
    }

    [Fact]
    public async Task Forgotten_file_criteria_come_from_the_user()
    {
        var now = DateTime.UtcNow;
        string File(string relative, int bytes, int ageDays)
        {
            var path = _dir.Combine(relative.Split('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, new byte[bytes]);
            System.IO.File.SetLastWriteTimeUtc(path, now.AddDays(-ageDays));
            System.IO.File.SetLastAccessTimeUtc(path, now.AddDays(-ageDays));
            return path;
        }

        // A Downloads folder moved elsewhere (not named "Downloads"), registered as such.
        File("Inbox/setup.exe", 1000, 15);
        File("Inbox/fresh.part", 100, 0);
        var project = _dir.Combine("Projects", "Small");
        File("Projects/Small/Small.csproj", 200, 200);
        File("Projects/Small/bin/app.dll", 11 * 1024 * 1024, 200);
        System.IO.Directory.SetLastWriteTimeUtc(project, now.AddDays(-200));
        string[] roots = [_dir.Combine("Inbox"), _dir.Combine("Projects")];
        var service = new SmartCleanupService(TimeProvider.System, NullLogger<SmartCleanupService>.Instance);

        // Defaults: a 15-day-old installer is not old, a fresh partial download is kept, an 11 MB bin folder counts.
        var defaults = await service.FindForgottenAsync(roots, new SmartScanOptions { DownloadFolders = [_dir.Combine("Inbox")] }, new NoExclusions());
        Assert.DoesNotContain(defaults, f => f.Reason == ForgottenReason.OldInstaller);
        Assert.DoesNotContain(defaults, f => f.Reason == ForgottenReason.PartialDownload);
        Assert.Contains(defaults, f => f.Reason == ForgottenReason.StaleBuildOutput);

        // The user's own criteria.
        var settings = new ZeloraTune.Core.Settings.SmartCleanupSettings { InstallerAgeDays = 10, PartialDownloadAgeDays = 0, BuildOutputMinimumMb = 20 };
        var custom = await service.FindForgottenAsync(roots, SmartScanOptions.From(settings, [_dir.Combine("Inbox")]), new NoExclusions());
        Assert.Contains(custom, f => f.Reason == ForgottenReason.OldInstaller && Path.GetFileName(f.Path) == "setup.exe");
        Assert.Contains(custom, f => f.Reason == ForgottenReason.PartialDownload);
        Assert.DoesNotContain(custom, f => f.Reason == ForgottenReason.StaleBuildOutput);

        // Without the folder being registered, "Inbox" is not a download folder: installers there are left alone.
        var unregistered = await service.FindForgottenAsync(roots, SmartScanOptions.From(settings), new NoExclusions());
        Assert.DoesNotContain(unregistered, f => f.Reason == ForgottenReason.OldInstaller);
    }

    [Fact]
    public void Scan_options_follow_the_settings()
    {
        var options = SmartScanOptions.From(new ZeloraTune.Core.Settings.SmartCleanupSettings
        {
            InstallerAgeDays = 7, ArchiveAgeDays = 45, UnusedAgeDays = 365, LargeFileMinimumMb = 2048,
            BuildOutputAgeDays = 30, BuildOutputMinimumMb = 50, SimilarityThreshold = 4, BlurThreshold = 90, ScreenshotConfidencePercent = 80,
        });

        Assert.Equal(TimeSpan.FromDays(7), options.InstallerAge);
        Assert.Equal(TimeSpan.FromDays(45), options.ArchiveAge);
        Assert.Equal(TimeSpan.FromDays(365), options.UnusedAge);
        Assert.Equal(2048L * 1024 * 1024, options.LargeFileBytes);
        Assert.Equal(TimeSpan.FromDays(30), options.BuildOutputAge);
        Assert.Equal(50L * 1024 * 1024, options.BuildOutputMinimumBytes);
        Assert.Equal(4, options.SimilarityThreshold);
        Assert.Equal(90, options.BlurThreshold);
        Assert.Equal(0.8, options.ScreenshotThreshold, 3);
    }

    public void Dispose() => _dir.Dispose();
}
