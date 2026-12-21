// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Numerics;
using SkiaSharp;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Infrastructure.Smart;

/// <summary>
/// On-device image analysis — no model download, nothing leaves the PC.
/// <list type="bullet">
/// <item><b>Similarity:</b> 64-bit difference hash (dHash) of a 9×8 grayscale thumbnail; robust to resizing,
/// recompression and small edits, so bursts and edited copies differ in only a few bits.</item>
/// <item><b>Blur:</b> variance of the Laplacian on a ~512 px grayscale copy — sharp edges give high variance.</item>
/// <item><b>Screenshots:</b> a weighted score of independent signals (file name, folder, exact screen
/// resolution, no camera EXIF, lossless format, large flat-color areas).</item>
/// </list>
/// </summary>
public static class ImageAnalyzer
{
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".heic", ".heif",
    };

    private const int AnalysisSide = 512;

    private static readonly string[] ScreenshotNames =
    [
        "screenshot", "screen shot", "ekran görüntüsü", "ekran goruntusu", "bildschirmfoto", "capture d'écran", "capture d’écran",
        "schermata", "snip", "screen capture", "screencap", "scr_", "ss_",
    ];

    private static readonly string[] ScreenshotFolders = ["screenshots", "ekran görüntüleri", "bildschirmfotos", "captures d'écran", "screenshot"];

    /// <summary>Common display and phone resolutions (either orientation).</summary>
    private static readonly HashSet<(int, int)> ScreenSizes =
    [
        (1280, 720), (1280, 800), (1280, 1024), (1366, 768), (1440, 900), (1536, 864), (1600, 900), (1680, 1050),
        (1920, 1080), (1920, 1200), (2048, 1152), (2560, 1080), (2560, 1440), (2560, 1600), (2880, 1800), (3440, 1440),
        (3840, 1600), (3840, 2160), (5120, 1440), (5120, 2880), (2736, 1824), (2256, 1504), (3000, 2000),
        (1080, 1920), (1080, 2340), (1080, 2400), (1170, 2532), (1179, 2556), (1284, 2778), (1290, 2796), (1242, 2688),
        (750, 1334), (1440, 3200), (1440, 3120), (1600, 2560), (2048, 2732), (1668, 2388), (1640, 2360),
    ];

    /// <summary>Analyzes one picture, or returns <c>null</c> when it cannot be decoded or is too small to matter.</summary>
    public static ImageInfo? Analyze(string path, int minimumSide)
    {
        var file = new FileInfo(path);
        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return null;

        var info = codec.Info;
        var (width, height) = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom
            ? (info.Height, info.Width)
            : (info.Width, info.Height);
        if (Math.Min(width, height) < minimumSide)
            return null;

        // Decode at a reduced scale where the codec supports it (JPEG): much faster than full decoding.
        var scale = Math.Min(1f, (float)AnalysisSide * 2 / Math.Max(info.Width, info.Height));
        var size = codec.GetScaledDimensions(scale);
        using var decoded = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            return null;

        using var gray = Resize(decoded, AnalysisSide);
        var hash = DifferenceHash(gray);
        var sharpness = LaplacianVariance(gray);
        var hasCamera = HasCameraMetadata(path);
        var screenshot = ScreenshotScore(path, width, height, hasCamera, FlatColorRatio(decoded));
        return new ImageInfo(path, file.Length, width, height, hash, sharpness, hasCamera, screenshot, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// dHash: compare each cell of a 9×8 grid with its right neighbor. Cells are true area averages of a grayscale
    /// copy (not point samples), so resizing and recompression barely move the hash.
    /// </summary>
    public static ulong DifferenceHash(SKBitmap gray)
    {
        var w = gray.Width;
        var h = gray.Height;
        var p = gray.GetPixelSpan();
        Span<double> cells = stackalloc double[9 * 8];
        for (var cy = 0; cy < 8; cy++)
        {
            int y0 = cy * h / 8, y1 = Math.Max(y0 + 1, (cy + 1) * h / 8);
            for (var cx = 0; cx < 9; cx++)
            {
                int x0 = cx * w / 9, x1 = Math.Max(x0 + 1, (cx + 1) * w / 9);
                long sum = 0;
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                        sum += p[(y * w) + x];
                }

                cells[(cy * 9) + cx] = (double)sum / ((y1 - y0) * (x1 - x0));
            }
        }

        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++, bit++)
            {
                if (cells[(y * 9) + x] > cells[(y * 9) + x + 1])
                    hash |= 1UL << bit;
            }
        }

        return hash;
    }

    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>Variance of the 4-neighbor Laplacian; ~100+ for sharp photos, well below for blurry ones.</summary>
    public static double LaplacianVariance(SKBitmap gray)
    {
        var w = gray.Width;
        var h = gray.Height;
        if (w < 3 || h < 3)
            return 0;
        var p = gray.GetPixelSpan();
        double sum = 0, sumSquares = 0;
        long count = 0;
        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var i = (y * w) + x;
                double laplacian = p[i - 1] + p[i + 1] + p[i - w] + p[i + w] - (4 * p[i]);
                sum += laplacian;
                sumSquares += laplacian * laplacian;
                count++;
            }
        }

        var mean = sum / count;
        return (sumSquares / count) - (mean * mean);
    }

    /// <summary>
    /// Share of a 64×64 nearest-neighbor sample covered by its 8 most common colors: UI screenshots are dominated by
    /// flat backgrounds, photos almost never are.
    /// </summary>
    public static double FlatColorRatio(SKBitmap bitmap)
    {
        using var sample = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.ScalePixels(sample, new SKSamplingOptions(SKFilterMode.Nearest));
        var counts = new Dictionary<uint, int>();
        foreach (var pixel in sample.Pixels)
        {
            var key = (uint)pixel & 0xFFFFFFu;
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts.Values.OrderByDescending(c => c).Take(8).Sum() / (64.0 * 64);
    }

    public static double ScreenshotScore(string path, int width, int height, bool hasCamera, double flatRatio)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        var folder = (Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty).ToLowerInvariant();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        double score = 0;
        if (ScreenshotNames.Any(name.Contains))
            score += 0.6;
        if (ScreenshotFolders.Any(f => folder.Contains(f, StringComparison.Ordinal)))
            score += 0.45;
        if (ScreenSizes.Contains((width, height)) || ScreenSizes.Contains((height, width)))
            score += 0.3;
        if (!hasCamera)
            score += 0.1;
        if (extension is ".png" or ".bmp")
            score += 0.15;
        if (flatRatio >= 0.45)
            score += 0.25;
        if (hasCamera)
            score -= 0.6; // a camera made it
        return Math.Clamp(score, 0, 1);
    }

    /// <summary>Looks for EXIF Make/Model (tags 0x010F/0x0110) in a JPEG's APP1 segment.</summary>
    public static bool HasCameraMetadata(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            if (stream.Read(head) < 4 || head[0] != 0xFF || head[1] != 0xD8)
                return false; // not a JPEG: PNG/BMP screenshots carry no camera data
            stream.Position = 2;
            Span<byte> marker = stackalloc byte[4];
            while (stream.Read(marker) == 4 && marker[0] == 0xFF)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(marker[2..]) - 2;
                if (marker[1] == 0xE1 && length > 14)
                {
                    var segment = new byte[Math.Min(length, 64 * 1024)];
                    stream.ReadExactly(segment);
                    return ExifHasCameraTags(segment);
                }

                if (marker[1] is 0xDA or 0xD9)
                    return false; // image data started: no EXIF
                stream.Position += length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or EndOfStreamException)
        {
        }

        return false;
    }

    private static bool ExifHasCameraTags(byte[] segment)
    {
        if (segment.Length < 14 || segment[0] != (byte)'E' || segment[1] != (byte)'x' || segment[2] != (byte)'i' || segment[3] != (byte)'f')
            return false;
        var tiff = segment.AsSpan(6);
        var little = tiff[0] == (byte)'I';
        uint Read32(ReadOnlySpan<byte> s) => little ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
        ushort Read16(ReadOnlySpan<byte> s) => little ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);

        var ifd = (int)Read32(tiff[4..]);
        if (ifd < 8 || ifd + 2 > tiff.Length)
            return false;
        var entries = Read16(tiff[ifd..]);
        for (var i = 0; i < entries; i++)
        {
            var entry = ifd + 2 + (i * 12);
            if (entry + 12 > tiff.Length)
                break;
            if (Read16(tiff[entry..]) is 0x010F or 0x0110)
                return true;
        }

        return false;
    }

    private static SKBitmap Resize(SKBitmap source, int maxSide)
    {
        var ratio = Math.Min(1.0, (double)maxSide / Math.Max(source.Width, source.Height));
        var target = new SKBitmap(new SKImageInfo(
            Math.Max(3, (int)(source.Width * ratio)), Math.Max(3, (int)(source.Height * ratio)), SKColorType.Gray8, SKAlphaType.Opaque));
        source.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return target;
    }
}
