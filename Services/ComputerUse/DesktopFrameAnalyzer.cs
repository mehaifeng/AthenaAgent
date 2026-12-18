using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace Athena.UI.Services.ComputerUse;

internal static class DesktopFrameAnalyzer
{
    internal const int DefaultMaxImageDimension = 1440;
    private const int PngCompressionThresholdBytes = 180_000;
    private const int JpegQuality = 85;
    private const int GridSize = 32;
    private const int GridLength = GridSize * GridSize;

    internal readonly record struct OptimizedScreenshot(
        byte[] Bytes,
        string MimeType,
        int Width,
        int Height,
        bool WasCompressed);

    /// <summary>
    /// Downscales screenshots larger than <paramref name="maxDimension"/> and converts large PNGs
    /// (common on macOS Retina displays) to quality-85 JPEG to keep VLM payload size and latency low.
    /// Always preserves exact returned pixel dimensions so coordinate mapping remains exact.
    /// </summary>
    internal static OptimizedScreenshot OptimizeScreenshot(
        byte[] imageBytes,
        string mimeType,
        int reportedWidth,
        int reportedHeight,
        int maxDimension = DefaultMaxImageDimension)
    {
        if (imageBytes is not { Length: > 0 })
            return new(imageBytes ?? [], mimeType, reportedWidth, reportedHeight, false);

        var isPng = string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase);
        var needsResizeHint = maxDimension > 0 && (reportedWidth > maxDimension || reportedHeight > maxDimension);
        if (!needsResizeHint && (!isPng || imageBytes.Length <= PngCompressionThresholdBytes))
            return new(imageBytes, mimeType, reportedWidth, reportedHeight, false);

        try
        {
            using var bitmap = SKBitmap.Decode(imageBytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return new(imageBytes, mimeType, reportedWidth, reportedHeight, false);

            var targetW = bitmap.Width;
            var targetH = bitmap.Height;
            var resized = false;
            if (maxDimension > 0 && (targetW > maxDimension || targetH > maxDimension))
            {
                var scale = Math.Min((double)maxDimension / targetW, (double)maxDimension / targetH);
                targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                targetH = Math.Max(1, (int)Math.Round(targetH * scale));
                resized = targetW != bitmap.Width || targetH != bitmap.Height;
            }

            if (!resized && (!isPng || imageBytes.Length <= PngCompressionThresholdBytes))
                return new(imageBytes, mimeType, bitmap.Width, bitmap.Height, false);

            SKBitmap? scaled = null;
            try
            {
                var source = bitmap;
                if (resized)
                {
                    var info = new SKImageInfo(targetW, targetH, bitmap.ColorType, bitmap.AlphaType);
                    scaled = bitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (scaled is null)
                        return new(imageBytes, mimeType, bitmap.Width, bitmap.Height, false);
                    source = scaled;
                }

                using var image = SKImage.FromBitmap(source);
                using var jpegEncoded = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
                var jpegBytes = jpegEncoded?.ToArray();

                if (resized)
                {
                    using var pngEncoded = image.Encode(SKEncodedImageFormat.Png, 100);
                    var pngBytes = pngEncoded?.ToArray();
                    if (jpegBytes is not null && (pngBytes is null || jpegBytes.Length <= pngBytes.Length))
                        return new(jpegBytes, "image/jpeg", source.Width, source.Height, true);
                    if (pngBytes is not null)
                        return new(pngBytes, "image/png", source.Width, source.Height, true);
                    return new(imageBytes, mimeType, bitmap.Width, bitmap.Height, false);
                }

                if (jpegBytes is null || jpegBytes.Length >= imageBytes.Length)
                    return new(imageBytes, mimeType, bitmap.Width, bitmap.Height, false);

                return new(jpegBytes, "image/jpeg", source.Width, source.Height, true);
            }
            finally
            {
                scaled?.Dispose();
            }
        }
        catch
        {
            return new(imageBytes, mimeType, reportedWidth, reportedHeight, false);
        }
    }

    /// <summary>
    /// Computes a lightweight 16×16 perceptual grayscale grid plus SHA-256 hash so stagnation detection
    /// distinguishes real UI progress from trivial noise such as menu-bar clock ticks or blinking carets.
    /// </summary>
    internal static DesktopFrameFingerprint ComputeFingerprint(
        byte[] imageBytes,
        string frontmostWindowKey,
        int width,
        int height)
    {
        var sha = imageBytes is { Length: > 0 } ? SHA256.HashData(imageBytes) : [];
        var grid = Array.Empty<byte>();
        byte[]? rgbGrid = null;
        if (imageBytes is { Length: > 8 })
        {
            try
            {
                using var bitmap = SKBitmap.Decode(imageBytes);
                if (bitmap is { Width: > 0, Height: > 0 })
                {
                    using var bgra = bitmap.ColorType == SKColorType.Bgra8888
                        ? null
                        : bitmap.Copy(SKColorType.Bgra8888);
                    var src = bgra ?? bitmap;
                    var w = src.Width;
                    var h = src.Height;
                    var span = src.GetPixelSpan();
                    if (span.Length >= w * h * 4)
                    {
                        var sums = new long[GridLength];
                        var rSums = new long[GridLength];
                        var gSums = new long[GridLength];
                        var bSums = new long[GridLength];
                        var counts = new int[GridLength];
                        var step = (w > 640 || h > 480) ? 2 : 1;
                        for (var y = 0; y < h; y += step)
                        {
                            var gy = Math.Min(GridSize - 1, y * GridSize / h);
                            var rowBase = y * w * 4;
                            var gridRow = gy * GridSize;
                            for (var x = 0; x < w; x += step)
                            {
                                var gx = Math.Min(GridSize - 1, x * GridSize / w);
                                var idx = rowBase + x * 4;
                                // BGRA8888: B=0, G=1, R=2
                                var b = span[idx];
                                var g = span[idx + 1];
                                var r = span[idx + 2];
                                var lum = (77 * r + 150 * g + 29 * b) >> 8;
                                var cell = gridRow + gx;
                                sums[cell] += lum;
                                rSums[cell] += r;
                                gSums[cell] += g;
                                bSums[cell] += b;
                                counts[cell]++;
                            }
                        }
                        grid = new byte[GridLength];
                        rgbGrid = new byte[GridLength * 3];
                        for (var i = 0; i < GridLength; i++)
                        {
                            var c = counts[i];
                            if (c > 0)
                            {
                                grid[i] = (byte)Math.Clamp((int)(sums[i] / c), 0, 255);
                                rgbGrid[i * 3] = (byte)Math.Clamp((int)(rSums[i] / c), 0, 255);
                                rgbGrid[i * 3 + 1] = (byte)Math.Clamp((int)(gSums[i] / c), 0, 255);
                                rgbGrid[i * 3 + 2] = (byte)Math.Clamp((int)(bSums[i] / c), 0, 255);
                            }
                        }
                    }
                }
            }
            catch
            {
                grid = [];
                rgbGrid = null;
            }
        }

        return new DesktopFrameFingerprint(grid, sha, frontmostWindowKey ?? "", width, height, rgbGrid);
    }

    /// <summary>
    /// Compares two desktop frame fingerprints using RGB perceptual cells (detecting both luminance and
    /// isoluminant chrominance changes such as colored strokes or color swatch toggles) while ignoring
    /// tiny localized ambient changes such as a top-right menu-bar clock tick.
    /// </summary>
    internal static DesktopVisualDiff Compare(DesktopFrameFingerprint? before, DesktopFrameFingerprint? after)
    {
        if (before is null || after is null)
            return new(VisuallyChanged: true, ExactSameBytes: false, WindowChanged: true, MeanAbsDiff: 255, ChangedBlockFraction: 1);

        var windowChanged = !string.Equals(before.FrontmostWindowKey, after.FrontmostWindowKey, StringComparison.Ordinal);
        var exactSame = before.Sha256.Length > 0 && before.Sha256.AsSpan().SequenceEqual(after.Sha256);
        if (windowChanged)
            return new(VisuallyChanged: true, ExactSameBytes: exactSame, WindowChanged: true, MeanAbsDiff: 0, ChangedBlockFraction: 0);
        if (exactSame)
            return new(VisuallyChanged: false, ExactSameBytes: true, WindowChanged: false, MeanAbsDiff: 0, ChangedBlockFraction: 0);

        if (before.Grid16x16.Length != GridLength || after.Grid16x16.Length != GridLength)
            return new(VisuallyChanged: true, ExactSameBytes: false, WindowChanged: false, MeanAbsDiff: 255, ChangedBlockFraction: 1);

        var hasRgb = before.RgbGrid32x32 is { Length: GridLength * 3 } && after.RgbGrid32x32 is { Length: GridLength * 3 };
        long totalDiff = 0;
        var changedBlocks = 0;
        var maxNonTopBarDiff = 0;
        var maxAnyDiff = 0;

        for (var i = 0; i < GridLength; i++)
        {
            var diff = Math.Abs(before.Grid16x16[i] - after.Grid16x16[i]);
            if (hasRgb)
            {
                var off = i * 3;
                var dr = Math.Abs(before.RgbGrid32x32![off] - after.RgbGrid32x32![off]);
                var dg = Math.Abs(before.RgbGrid32x32[off + 1] - after.RgbGrid32x32[off + 1]);
                var db = Math.Abs(before.RgbGrid32x32[off + 2] - after.RgbGrid32x32[off + 2]);
                var maxCh = Math.Max(dr, Math.Max(dg, db));
                if (maxCh > diff) diff = maxCh;
            }
            totalDiff += diff;
            if (diff > maxAnyDiff) maxAnyDiff = diff;

            var row = i / GridSize;
            var col = i % GridSize;
            var isTopRightClockZone = row == 0 && col >= (GridSize * 3 / 4);
            if (!isTopRightClockZone && diff > maxNonTopBarDiff)
                maxNonTopBarDiff = diff;

            if (diff >= 5 && !isTopRightClockZone)
                changedBlocks++;
        }

        var meanAbsDiff = totalDiff / (double)GridLength;
        var changedFraction = changedBlocks / (double)GridLength;
        var visuallyChanged = meanAbsDiff >= 0.30
            || changedBlocks >= 2
            || maxNonTopBarDiff >= 7
            || maxAnyDiff >= 16;

        return new(visuallyChanged, ExactSameBytes: false, WindowChanged: false, meanAbsDiff, changedFraction);
    }

    internal static (bool HasSecurityGate, string? Summary) DetectSecurityGate(
        IReadOnlyList<DesktopWindowInfo>? windows,
        IReadOnlyList<ComputerUseElement>? elements,
        string? tree)
    {
        var secureElement = elements?.FirstOrDefault(e =>
            e.Role.Contains("SecureTextField", StringComparison.OrdinalIgnoreCase)
            || e.Role.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || e.Label.Contains("管理员密码", StringComparison.OrdinalIgnoreCase)
            || e.Label.Contains("Admin Password", StringComparison.OrdinalIgnoreCase));
        if (secureElement is not null)
        {
            var label = string.IsNullOrWhiteSpace(secureElement.Label) ? secureElement.Role : secureElement.Label;
            return (true, $"Password / secure authentication field detected ({label})");
        }

        var frontmost = windows?.FirstOrDefault(w => w.IsFrontmost) ?? windows?.FirstOrDefault();
        if (frontmost is not null)
        {
            var combined = $"{frontmost.AppName} {frontmost.Title}";
            if (combined.Contains("SecurityAgent", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("CoreServicesUIAgent", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Keychain", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Touch ID", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("User Account Control", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("系统安全认证", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("系统安全验证", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("钥匙串", StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"OS security/authentication window active ({frontmost.AppName} — {frontmost.Title})");
            }
        }

        if (!string.IsNullOrWhiteSpace(tree)
            && (tree.Contains("AXSecureTextField", StringComparison.OrdinalIgnoreCase)
                || tree.Contains("SecurityAgent", StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "Security or password authentication dialog detected.");
        }

        return (false, null);
    }
}
