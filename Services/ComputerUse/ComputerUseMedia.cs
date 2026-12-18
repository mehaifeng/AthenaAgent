using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Athena.UI.Services.ComputerUse;

/// <summary>
/// A normalized reference image attached to a Computer Use task (desktop or browser)
/// so the Computer Use vision model can directly inspect, match, compare, or reproduce it.
/// </summary>
public sealed record ComputerUseReferenceMedia(
    string Label,
    byte[] ImageBytes,
    string MimeType,
    int Width,
    int Height,
    int OriginalWidth,
    int OriginalHeight,
    string? SourcePath = null);

internal static class ComputerUseMediaLoader
{
    internal const int MaxReferenceImages = 4;
    internal const long MaxSourceFileBytes = 20L * 1024 * 1024;
    internal const int MaxNormalizedDimension = 1440;
    private const int MaxEncodedPngBytes = 1200 * 1024;
    private const int MaxPassthroughJpegBytes = 2400 * 1024;

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    };

    /// <summary>
    /// Resolves reference image paths requested by <c>run_computer_task</c> (or automatically
    /// inherits image attachments from the latest user turn when <paramref name="requestedPaths"/> is omitted).
    /// </summary>
    internal static IReadOnlyList<ComputerUseReferenceMedia> ResolveAndLoad(
        IReadOnlyList<string>? requestedPaths,
        ToolConversationMediaContext? mediaContext,
        SensitiveLocations? sensitiveLocations,
        out string? error)
    {
        error = null;

        // Explicit empty array means the caller opted out of auto-inheriting attachments.
        if (requestedPaths is { Count: 0 })
            return [];

        if (requestedPaths is null)
        {
            if (mediaContext is null || !mediaContext.AllowImageAccess || mediaContext.LatestUserTurnImageAttachments.Count == 0)
                return [];

            var inherited = new List<ComputerUseReferenceMedia>();
            foreach (var attachment in mediaContext.LatestUserTurnImageAttachments)
            {
                if (inherited.Count >= MaxReferenceImages)
                    break;
                if (string.IsNullOrWhiteSpace(attachment.StoredPath) || !File.Exists(attachment.StoredPath))
                    continue;
                if (TryLoadImageFile(attachment.StoredPath, attachment.FileName, out var loaded, out _))
                    inherited.Add(loaded!);
            }
            return inherited;
        }

        if (mediaContext is { AllowImageAccess: false })
        {
            error = "Reference image attachments are unavailable in the current degraded request mode.";
            return [];
        }

        var cleanedPaths = requestedPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToArray();

        if (cleanedPaths.Length == 0)
            return [];

        if (cleanedPaths.Length > MaxReferenceImages)
        {
            error = $"At most {MaxReferenceImages} reference images can be passed to run_computer_task at once.";
            return [];
        }

        var results = new List<ComputerUseReferenceMedia>(cleanedPaths.Length);
        var seenPaths = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var raw in cleanedPaths)
        {
            if (!TryResolveImagePath(raw, mediaContext, sensitiveLocations, out var resolvedPath, out var label, out var resolveError))
            {
                error = resolveError;
                return [];
            }

            if (!seenPaths.Add(resolvedPath))
                continue;

            if (!TryLoadImageFile(resolvedPath, label, out var media, out var loadError))
            {
                error = loadError;
                return [];
            }

            results.Add(media!);
        }

        return results;
    }

    internal static bool TryLoadImageFile(
        string fullPath,
        string? label,
        out ComputerUseReferenceMedia? media,
        out string? error)
    {
        media = null;
        error = null;

        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            error = $"Reference media file not found: '{fullPath}'.";
            return false;
        }

        var ext = Path.GetExtension(fullPath);
        if (!SupportedImageExtensions.Contains(ext))
        {
            error = $"Unsupported reference media format '{ext}' for '{Path.GetFileName(fullPath)}'. Supported image formats: PNG, JPG, JPEG, WEBP, GIF, BMP.";
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not inspect reference media '{Path.GetFileName(fullPath)}': {ex.Message}";
            return false;
        }

        if (info.Length <= 0)
        {
            error = $"Reference media file is empty: '{Path.GetFileName(fullPath)}'.";
            return false;
        }
        if (info.Length > MaxSourceFileBytes)
        {
            error = $"Reference media file '{Path.GetFileName(fullPath)}' exceeds the {MaxSourceFileBytes / (1024 * 1024)} MB limit.";
            return false;
        }

        byte[] rawBytes;
        try
        {
            rawBytes = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read reference media '{Path.GetFileName(fullPath)}': {ex.Message}";
            return false;
        }

        var displayLabel = string.IsNullOrWhiteSpace(label) ? Path.GetFileName(fullPath) : label.Trim();
        return TryNormalizeImageBytes(rawBytes, ext, displayLabel, fullPath, out media, out error);
    }

    internal static bool TryNormalizeImageBytes(
        byte[] rawBytes,
        string sourceExtension,
        string label,
        string? sourcePath,
        out ComputerUseReferenceMedia? media,
        out string? error)
    {
        media = null;
        error = null;

        using var decoded = SKBitmap.Decode(rawBytes);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            error = $"Could not decode reference image '{label}'. Ensure the file is a valid image.";
            return false;
        }

        var origW = decoded.Width;
        var origH = decoded.Height;
        var maxSide = Math.Max(origW, origH);
        var needsResize = maxSide > MaxNormalizedDimension;

        if (!needsResize)
        {
            if (sourceExtension.Equals(".png", StringComparison.OrdinalIgnoreCase) && rawBytes.Length <= MaxEncodedPngBytes)
            {
                media = new(label, rawBytes, "image/png", origW, origH, origW, origH, sourcePath);
                return true;
            }
            if ((sourceExtension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                    || sourceExtension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                && rawBytes.Length <= MaxPassthroughJpegBytes)
            {
                media = new(label, rawBytes, "image/jpeg", origW, origH, origW, origH, sourcePath);
                return true;
            }
        }

        var scale = needsResize ? MaxNormalizedDimension / (double)maxSide : 1.0;
        var targetW = Math.Max(1, (int)Math.Round(origW * scale));
        var targetH = Math.Max(1, (int)Math.Round(origH * scale));

        SKBitmap? resized = null;
        try
        {
            var source = decoded;
            if (targetW != origW || targetH != origH)
            {
                resized = decoded.Resize(
                    new SKImageInfo(targetW, targetH, decoded.ColorType, decoded.AlphaType),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is not null)
                    source = resized;
            }

            using var skImage = SKImage.FromBitmap(source);
            // Convert WebP/BMP/GIF or resized images to universally accepted PNG or high-quality JPEG.
            using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (pngData is not null && pngData.Size > 0 && pngData.Size <= MaxEncodedPngBytes)
            {
                media = new(label, pngData.ToArray(), "image/png", source.Width, source.Height, origW, origH, sourcePath);
                return true;
            }

            using var jpegData = skImage.Encode(SKEncodedImageFormat.Jpeg, 92);
            if (jpegData is not null && jpegData.Size > 0)
            {
                media = new(label, jpegData.ToArray(), "image/jpeg", source.Width, source.Height, origW, origH, sourcePath);
                return true;
            }

            if (pngData is not null && pngData.Size > 0)
            {
                media = new(label, pngData.ToArray(), "image/png", source.Width, source.Height, origW, origH, sourcePath);
                return true;
            }

            error = $"Failed to encode reference image '{label}'.";
            return false;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    internal static void AppendReferenceMediaParts(
        List<ChatMessageContentPart> parts,
        IReadOnlyList<ComputerUseReferenceMedia> media,
        bool includeCoordinateGrid = true,
        bool describeCoordinateGrid = true,
        string? customGridCaption = null)
    {
        if (media.Count == 0)
            return;

        var header = new StringBuilder();
        header.AppendLine(CultureInfo.InvariantCulture,
            $"Reference media provided by the user ({media.Count} image{(media.Count == 1 ? "" : "s")}; kept directly visible alongside the latest observation for visual comparison):");
        for (var i = 0; i < media.Count; i++)
        {
            var item = media[i];
            var ratio = item.OriginalHeight > 0 ? item.OriginalWidth / (double)item.OriginalHeight : 1.0;
            header.AppendLine(CultureInfo.InvariantCulture,
                $"- Reference {i + 1}: \"{item.Label}\" ({item.OriginalWidth} × {item.OriginalHeight} px, aspect ratio {ratio:F2}:1)");
        }
        if (!string.IsNullOrWhiteSpace(customGridCaption))
            header.AppendLine(customGridCaption);
        else if (describeCoordinateGrid)
            header.AppendLine("A subtle 10%–90% coordinate grid is overlaid on the reference image(s), and a matching pixel ruler (every 100 px) is overlaid on the live screenshot so you can map proportions and landmarks accurately.");
        header.Append("Inspect the reference image(s) closely and compare your live canvas/screen progress against them on every turn.");

        parts.Add(ChatMessageContentPart.CreateTextPart(header.ToString()));
        foreach (var item in media)
        {
            var (bytes, mime) = includeCoordinateGrid
                ? RenderReferencePercentageGrid(item.ImageBytes, item.MimeType)
                : (item.ImageBytes, item.MimeType);
            parts.Add(ChatMessageContentPart.CreateImagePart(
                BinaryData.FromBytes(bytes),
                mime,
                ChatImageDetailLevel.High));
        }
    }

    /// <summary>
    /// Overlays a subtle 10%–90% percentage coordinate grid onto an in-memory reference image
    /// so the vision model can read landmark proportions accurately without altering the original file.
    /// </summary>
    internal static (byte[] Bytes, string MimeType) RenderReferencePercentageGrid(byte[] imageBytes, string fallbackMime)
    {
        try
        {
            using var src = SKBitmap.Decode(imageBytes);
            if (src is null || src.Width < 120 || src.Height < 120)
                return (imageBytes, fallbackMime);

            var w = src.Width;
            var h = src.Height;
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            using var srcImg = SKImage.FromBitmap(src);
            canvas.DrawImage(srcImg, 0f, 0f, SKSamplingOptions.Default);

            using var dashDark = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var dashLight = SKPathEffect.CreateDash([4f, 4f], 4f);
            using var darkLine = new SKPaint
            {
                Color = new SKColor(15, 23, 42, 72),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashDark
            };
            using var lightLine = new SKPaint
            {
                Color = new SKColor(255, 255, 255, 68),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashLight
            };
            using var pillBg = new SKPaint { Color = new SKColor(15, 23, 42, 185), IsAntialias = true };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, Math.Clamp(Math.Min(w, h) * 0.017f, 11f, 14f));

            for (var pct = 10; pct <= 90; pct += 10)
            {
                var x = (float)Math.Round(w * (pct / 100.0));
                var y = (float)Math.Round(h * (pct / 100.0));
                canvas.DrawLine(x, 0, x, h, darkLine);
                canvas.DrawLine(x, 0, x, h, lightLine);
                canvas.DrawLine(0, y, w, y, darkLine);
                canvas.DrawLine(0, y, w, y, lightLine);

                var label = pct.ToString(CultureInfo.InvariantCulture);
                DrawGridPill(canvas, label, x - 11f, 3f, w, h, pillBg, textPaint, font);
                DrawGridPill(canvas, label, 3f, y - 8f, w, h, pillBg, textPaint, font);
            }

            return EncodeOverlaySnapshot(surface, imageBytes, fallbackMime);
        }
        catch
        {
            return (imageBytes, fallbackMime);
        }
    }

    /// <summary>
    /// Overlays a 1:1 screenshot-pixel coordinate ruler (100px dashed gridlines + edge ticks) onto an
    /// in-memory observation screenshot without changing its pixel dimensions.
    /// </summary>
    internal static (byte[] Bytes, string MimeType) RenderViewportPixelRuler(byte[] imageBytes, string fallbackMime)
    {
        try
        {
            using var src = SKBitmap.Decode(imageBytes);
            if (src is null || src.Width < 200 || src.Height < 200)
                return (imageBytes, fallbackMime);

            var w = src.Width;
            var h = src.Height;
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            using var srcImg = SKImage.FromBitmap(src);
            canvas.DrawImage(srcImg, 0f, 0f, SKSamplingOptions.Default);

            using var dashDark = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var dashLight = SKPathEffect.CreateDash([4f, 4f], 4f);
            using var darkLine = new SKPaint
            {
                Color = new SKColor(220, 38, 38, 64),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashDark
            };
            using var lightLine = new SKPaint
            {
                Color = new SKColor(255, 255, 255, 52),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashLight
            };
            using var minorTick = new SKPaint { Color = new SKColor(220, 38, 38, 125), StrokeWidth = 1f };
            using var pillBg = new SKPaint { Color = new SKColor(153, 27, 27, 195), IsAntialias = true };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 11f);

            for (var x = 50; x < w; x += 50)
            {
                if (x % 100 == 0)
                {
                    canvas.DrawLine(x, 0, x, h, darkLine);
                    canvas.DrawLine(x, 0, x, h, lightLine);
                    var label = x.ToString(CultureInfo.InvariantCulture);
                    DrawGridPill(canvas, label, x - 14f, 2f, w, h, pillBg, textPaint, font);
                    DrawGridPill(canvas, label, x - 14f, h - 18f, w, h, pillBg, textPaint, font);
                }
                else
                {
                    canvas.DrawLine(x, 0, x, 7, minorTick);
                    canvas.DrawLine(x, h - 7, x, h, minorTick);
                }
            }

            for (var y = 50; y < h; y += 50)
            {
                if (y % 100 == 0)
                {
                    canvas.DrawLine(0, y, w, y, darkLine);
                    canvas.DrawLine(0, y, w, y, lightLine);
                    var label = y.ToString(CultureInfo.InvariantCulture);
                    DrawGridPill(canvas, label, 2f, y - 8f, w, h, pillBg, textPaint, font);
                    DrawGridPill(canvas, label, w - 34f, y - 8f, w, h, pillBg, textPaint, font);
                }
                else
                {
                    canvas.DrawLine(0, y, 7, y, minorTick);
                    canvas.DrawLine(w - 7, y, w, y, minorTick);
                }
            }

            return EncodeOverlaySnapshot(surface, imageBytes, fallbackMime);
        }
        catch
        {
            return (imageBytes, fallbackMime);
        }
    }

    /// <summary>
    /// Crops and magnifies a sub-region of a screenshot (or reference image) in memory, annotating
    /// exact original-image pixel coordinates (or percentage coordinates) so the model can refine fine details.
    /// </summary>
    internal static (byte[] Bytes, string MimeType, string Description)? RenderMagnifiedRegion(
        byte[] sourceBytes,
        double x0, double y0, double x1, double y1,
        bool isPercentageBox,
        string label)
    {
        try
        {
            using var src = SKBitmap.Decode(sourceBytes);
            if (src is null || src.Width <= 0 || src.Height <= 0)
                return null;

            var sw = src.Width;
            var sh = src.Height;
            var left = isPercentageBox ? (int)Math.Round(Math.Clamp(x0, 0, 99) / 100.0 * sw) : (int)Math.Round(Math.Clamp(x0, 0, sw - 2));
            var top = isPercentageBox ? (int)Math.Round(Math.Clamp(y0, 0, 99) / 100.0 * sh) : (int)Math.Round(Math.Clamp(y0, 0, sh - 2));
            var right = isPercentageBox ? (int)Math.Round(Math.Clamp(x1, 1, 100) / 100.0 * sw) : (int)Math.Round(Math.Clamp(x1, 1, sw));
            var bottom = isPercentageBox ? (int)Math.Round(Math.Clamp(y1, 1, 100) / 100.0 * sh) : (int)Math.Round(Math.Clamp(y1, 1, sh));
            if (right <= left + 8 || bottom <= top + 8)
                return null;

            var cropW = right - left;
            var cropH = bottom - top;
            var scale = Math.Clamp(Math.Min(760.0 / cropW, 760.0 / cropH), 1.5, 3.0);
            var outW = Math.Max(1, (int)Math.Round(cropW * scale));
            var outH = Math.Max(1, (int)Math.Round(cropH * scale));

            using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            using var srcImg = SKImage.FromBitmap(src);
            canvas.DrawImage(srcImg, new SKRect(left, top, right, bottom), new SKRect(0, 0, outW, outH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

            using var dashCrop = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var linePaint = new SKPaint
            {
                Color = isPercentageBox ? new SKColor(15, 23, 42, 72) : new SKColor(220, 38, 38, 72),
                StrokeWidth = 1f,
                PathEffect = dashCrop
            };
            using var pillBg = new SKPaint
            {
                Color = isPercentageBox ? new SKColor(15, 23, 42, 195) : new SKColor(153, 27, 27, 195),
                IsAntialias = true
            };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 11f);

            if (isPercentageBox)
            {
                var stepPct = Math.Max(2, (int)Math.Ceiling(Math.Max(x1 - x0, y1 - y0) / 8.0));
                var startPctX = ((int)Math.Ceiling(x0 / stepPct)) * stepPct;
                for (var p = startPctX; p < x1; p += stepPct)
                {
                    var lx = (float)((p / 100.0 * sw - left) * scale);
                    canvas.DrawLine(lx, 0, lx, outH, linePaint);
                    DrawGridPill(canvas, $"{p}%", lx - 12f, 2f, outW, outH, pillBg, textPaint, font);
                }
                var startPctY = ((int)Math.Ceiling(y0 / stepPct)) * stepPct;
                for (var p = startPctY; p < y1; p += stepPct)
                {
                    var ly = (float)((p / 100.0 * sh - top) * scale);
                    canvas.DrawLine(0, ly, outW, ly, linePaint);
                    DrawGridPill(canvas, $"{p}%", 2f, ly - 8f, outW, outH, pillBg, textPaint, font);
                }
            }
            else
            {
                var stepPx = Math.Max(20, ((int)Math.Ceiling(Math.Max(cropW, cropH) / 8.0) + 9) / 10 * 10);
                var startX = ((left + stepPx - 1) / stepPx) * stepPx;
                for (var gx = startX; gx < right; gx += stepPx)
                {
                    var lx = (float)((gx - left) * scale);
                    canvas.DrawLine(lx, 0, lx, outH, linePaint);
                    DrawGridPill(canvas, gx.ToString(CultureInfo.InvariantCulture), lx - 13f, 2f, outW, outH, pillBg, textPaint, font);
                }
                var startY = ((top + stepPx - 1) / stepPx) * stepPx;
                for (var gy = startY; gy < bottom; gy += stepPx)
                {
                    var ly = (float)((gy - top) * scale);
                    canvas.DrawLine(0, ly, outW, ly, linePaint);
                    DrawGridPill(canvas, gy.ToString(CultureInfo.InvariantCulture), 2f, ly - 8f, outW, outH, pillBg, textPaint, font);
                }
            }

            var (bytes, mime) = EncodeOverlaySnapshot(surface, sourceBytes, "image/png");
            var desc = isPercentageBox
                ? FormattableString.Invariant($"Zoomed {label} ({x0:0}%..{x1:0}%, {y0:0}%..{y1:0}%), magnified {scale:F1}x")
                : FormattableString.Invariant($"Zoomed {label} (x={left}..{right}, y={top}..{bottom} in original screenshot px), magnified {scale:F1}x");
            return (bytes, mime, desc);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Overlays the target viewport/canvas pixel coordinates [x0..x1, y0..y1] directly onto an in-memory
    /// reference image (every 100px major + 50px minor ticks) so the vision model can read exact target
    /// viewport pixel coordinates straight from the reference image without mental math.
    /// </summary>
    internal static (byte[] Bytes, string MimeType) RenderReferencePixelMappedGrid(
        byte[] imageBytes,
        string fallbackMime,
        double targetX0, double targetY0, double targetX1, double targetY1)
    {
        try
        {
            using var src = SKBitmap.Decode(imageBytes);
            if (src is null || src.Width < 120 || src.Height < 120)
                return (imageBytes, fallbackMime);

            var spanX = Math.Max(1.0, targetX1 - targetX0);
            var spanY = Math.Max(1.0, targetY1 - targetY0);
            var w = src.Width;
            var h = src.Height;
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            using var srcImg = SKImage.FromBitmap(src);
            canvas.DrawImage(srcImg, 0f, 0f, SKSamplingOptions.Default);

            using var dashDark = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var dashLight = SKPathEffect.CreateDash([4f, 4f], 4f);
            using var darkLine = new SKPaint
            {
                Color = new SKColor(15, 23, 42, 78),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashDark
            };
            using var lightLine = new SKPaint
            {
                Color = new SKColor(255, 255, 255, 68),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashLight
            };
            using var minorLine = new SKPaint
            {
                Color = new SKColor(15, 23, 42, 34),
                StrokeWidth = 1f,
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                PathEffect = dashDark
            };
            using var minorTick = new SKPaint { Color = new SKColor(15, 23, 42, 145), StrokeWidth = 1f };
            using var pillBg = new SKPaint { Color = new SKColor(15, 23, 42, 200), IsAntialias = true };
            using var minorPillBg = new SKPaint { Color = new SKColor(30, 41, 59, 165), IsAntialias = true };
            using var originPillBg = new SKPaint { Color = new SKColor(153, 27, 27, 215), IsAntialias = true };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, Math.Clamp(Math.Min(w, h) * 0.016f, 11f, 13f));
            using var minorFont = new SKFont(SKTypeface.Default, Math.Clamp(Math.Min(w, h) * 0.0135f, 9.5f, 11f));
            var label50Px = spanX <= 820 && spanY <= 820;

            var startX = ((int)Math.Ceiling(targetX0 / 50.0)) * 50;
            for (var vx = startX; vx <= targetX1; vx += 50)
            {
                var px = (float)((vx - targetX0) / spanX * w);
                if (px < 1 || px > w - 1) continue;
                if (vx % 100 == 0)
                {
                    canvas.DrawLine(px, 0, px, h, darkLine);
                    canvas.DrawLine(px, 0, px, h, lightLine);
                    var label = vx.ToString(CultureInfo.InvariantCulture);
                    DrawGridPill(canvas, label, px - 14f, 2f, w, h, pillBg, textPaint, font);
                    DrawGridPill(canvas, label, px - 14f, h - 18f, w, h, pillBg, textPaint, font);
                }
                else
                {
                    canvas.DrawLine(px, 0, px, h, minorLine);
                    canvas.DrawLine(px, 0, px, 7, minorTick);
                    canvas.DrawLine(px, h - 7, px, h, minorTick);
                    if (label50Px && px > 48 && px < w - 48)
                        DrawGridPill(canvas, vx.ToString(CultureInfo.InvariantCulture), px - 12f, 2f, w, h, minorPillBg, textPaint, minorFont);
                }
            }

            var startY = ((int)Math.Ceiling(targetY0 / 50.0)) * 50;
            for (var vy = startY; vy <= targetY1; vy += 50)
            {
                var py = (float)((vy - targetY0) / spanY * h);
                if (py < 1 || py > h - 1) continue;
                if (vy % 100 == 0)
                {
                    canvas.DrawLine(0, py, w, py, darkLine);
                    canvas.DrawLine(0, py, w, py, lightLine);
                    var label = vy.ToString(CultureInfo.InvariantCulture);
                    DrawGridPill(canvas, label, 2f, py - 8f, w, h, pillBg, textPaint, font);
                    DrawGridPill(canvas, label, w - 34f, py - 8f, w, h, pillBg, textPaint, font);
                }
                else
                {
                    canvas.DrawLine(0, py, w, py, minorLine);
                    canvas.DrawLine(0, py, 7, py, minorTick);
                    canvas.DrawLine(w - 7, py, w, py, minorTick);
                    if (label50Px && py > 24 && py < h - 24)
                        DrawGridPill(canvas, vy.ToString(CultureInfo.InvariantCulture), 2f, py - 7f, w, h, minorPillBg, textPaint, minorFont);
                }
            }

            // Explicit calibrated origin badge in top-left corner so viewport pixel origin is unmistakable.
            DrawGridPill(canvas, FormattableString.Invariant($"({targetX0:0},{targetY0:0})"), 2f, 2f, w, h, originPillBg, textPaint, minorFont);

            return EncodeOverlaySnapshot(surface, imageBytes, fallbackMime);
        }
        catch
        {
            return (imageBytes, fallbackMime);
        }
    }

    /// <summary>
    /// Renders a synchronized side-by-side comparison composite (Left: Reference crop mapped to target
    /// canvas pixel coordinates; Right: Live screenshot crop with identical pixel gridlines) so the vision
    /// model can inspect fine alignment, shape, and shading differences directly.
    /// </summary>
    internal static (byte[] Bytes, string MimeType, string Description)? RenderSideBySideComparison(
        byte[] referenceBytes,
        byte[] liveScreenshotBytes,
        double x0, double y0, double x1, double y1,
        IReadOnlyList<double> refBoxPct,
        string refLabel)
    {
        try
        {
            using var refBmp = SKBitmap.Decode(referenceBytes);
            using var liveBmp = SKBitmap.Decode(liveScreenshotBytes);
            if (refBmp is null || liveBmp is null || refBmp.Width <= 0 || liveBmp.Width <= 0 || refBoxPct.Count < 4)
                return null;

            var left = (int)Math.Round(Math.Clamp(Math.Min(x0, x1), 0, liveBmp.Width - 2));
            var top = (int)Math.Round(Math.Clamp(Math.Min(y0, y1), 0, liveBmp.Height - 2));
            var right = (int)Math.Round(Math.Clamp(Math.Max(x0, x1), left + 1, liveBmp.Width));
            var bottom = (int)Math.Round(Math.Clamp(Math.Max(y0, y1), top + 1, liveBmp.Height));
            var cropW = right - left;
            var cropH = bottom - top;
            if (cropW < 12 || cropH < 12)
                return null;

            var u0 = Math.Clamp(Math.Min(refBoxPct[0], refBoxPct[2]), 0, 99);
            var v0 = Math.Clamp(Math.Min(refBoxPct[1], refBoxPct[3]), 0, 99);
            var u1 = Math.Clamp(Math.Max(refBoxPct[0], refBoxPct[2]), u0 + 1, 100);
            var v1 = Math.Clamp(Math.Max(refBoxPct[1], refBoxPct[3]), v0 + 1, 100);
            var refSrcRect = new SKRect(
                (float)(u0 / 100.0 * refBmp.Width),
                (float)(v0 / 100.0 * refBmp.Height),
                (float)(u1 / 100.0 * refBmp.Width),
                (float)(v1 / 100.0 * refBmp.Height));
            var liveSrcRect = new SKRect(left, top, right, bottom);

            var scale = Math.Clamp(Math.Min(420.0 / cropW, 520.0 / cropH), 0.45, 2.4);
            var panelW = Math.Max(120, (int)Math.Round(cropW * scale));
            var panelH = Math.Max(120, (int)Math.Round(cropH * scale));
            const int headerH = 22;
            const int gapW = 6;
            var totalW = panelW * 3 + gapW * 2;
            var totalH = panelH + headerH;

            using var refPanelBmp = new SKBitmap(new SKImageInfo(panelW, panelH, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var livePanelBmp = new SKBitmap(new SKImageInfo(panelW, panelH, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var diffPanelBmp = new SKBitmap(new SKImageInfo(panelW, panelH, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var refImg = SKImage.FromBitmap(refBmp);
            using var liveImg = SKImage.FromBitmap(liveBmp);
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            var panelRect = new SKRect(0, 0, panelW, panelH);

            using (var cRef = new SKCanvas(refPanelBmp))
                cRef.DrawImage(refImg, refSrcRect, panelRect, sampling);
            using (var cLive = new SKCanvas(livePanelBmp))
                cLive.DrawImage(liveImg, liveSrcRect, panelRect, sampling);

            // Compute fast read-only visual diff heatmap + 8x8 spatial hotspot summary (exact viewport/screen px)
            // so the vision model sees both the visual diff and the exact coordinates/colors of its top mismatches.
            var refPixels = refPanelBmp.Pixels;
            var livePixels = livePanelBmp.Pixels;
            var diffPixels = new SKColor[refPixels.Length];
            double totalDiff = 0;
            var matchedPixels = 0;
            const int hotGrid = 8;
            const int hotCells = hotGrid * hotGrid;
            var cellDiffSum = new double[hotCells];
            var cellCount = new int[hotCells];
            var cellRefR = new long[hotCells];
            var cellRefG = new long[hotCells];
            var cellRefB = new long[hotCells];
            var cellLiveR = new long[hotCells];
            var cellLiveG = new long[hotCells];
            var cellLiveB = new long[hotCells];
            var cellMismatchCount = new int[hotCells];

            for (var py = 0; py < panelH; py++)
            {
                var gy = Math.Min(hotGrid - 1, py * hotGrid / panelH);
                var rowOff = py * panelW;
                for (var px = 0; px < panelW; px++)
                {
                    var i = rowOff + px;
                    var rp = refPixels[i];
                    var lp = livePixels[i];
                    var dr = Math.Abs(rp.Red - lp.Red);
                    var dg = Math.Abs(rp.Green - lp.Green);
                    var db = Math.Abs(rp.Blue - lp.Blue);
                    var d = (dr + dg + db) / 3.0;
                    totalDiff += d;
                    if (d < 26.0) matchedPixels++;

                    var gx = Math.Min(hotGrid - 1, px * hotGrid / panelW);
                    var cell = gy * hotGrid + gx;
                    cellDiffSum[cell] += d;
                    cellCount[cell]++;
                    if (d >= 26.0)
                    {
                        cellMismatchCount[cell]++;
                        cellRefR[cell] += rp.Red;
                        cellRefG[cell] += rp.Green;
                        cellRefB[cell] += rp.Blue;
                        cellLiveR[cell] += lp.Red;
                        cellLiveG[cell] += lp.Green;
                        cellLiveB[cell] += lp.Blue;
                    }

                    var luma = (byte)Math.Clamp((int)(lp.Red * 0.299 + lp.Green * 0.587 + lp.Blue * 0.114), 0, 255);
                    var bg = (byte)(215 + (luma - 128) * 28 / 128);
                    if (d < 22)
                    {
                        diffPixels[i] = new SKColor(bg, bg, bg, 255);
                    }
                    else
                    {
                        var heat = Math.Clamp((d - 22.0) / 115.0, 0.0, 1.0);
                        var r = (byte)Math.Clamp((int)(bg * (1.0 - heat) + 235 * heat), 0, 255);
                        var g = (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 165 : 28) * heat), 0, 255);
                        var b = (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 18 : 165) * heat), 0, 255);
                        diffPixels[i] = new SKColor(r, g, b, 255);
                    }
                }
            }
            diffPanelBmp.Pixels = diffPixels;
            var meanDiff = refPixels.Length > 0 ? totalDiff / refPixels.Length : 0.0;
            var matchPct = refPixels.Length > 0 ? matchedPixels * 100.0 / refPixels.Length : 0.0;

            var hotspotList = new List<string>(4);
            var rankedCells = Enumerable.Range(0, hotCells)
                .Select(c => (Cell: c, Mean: cellCount[c] > 0 ? cellDiffSum[c] / cellCount[c] : 0.0))
                .Where(c => c.Mean >= 24.0 && cellMismatchCount[c.Cell] > 0)
                .OrderByDescending(c => c.Mean)
                .ToList();
            var used = new bool[hotCells];
            foreach (var item in rankedCells)
            {
                if (hotspotList.Count >= 4) break;
                if (used[item.Cell]) continue;
                var gy = item.Cell / hotGrid;
                var gx = item.Cell % hotGrid;
                used[item.Cell] = true;
                // Merge immediately adjacent high-mismatch cells into a single readable box when part of the same cluster
                int minGx = gx, maxGx = gx, minGy = gy, maxGy = gy;
                long rRef = cellRefR[item.Cell], gRef = cellRefG[item.Cell], bRef = cellRefB[item.Cell];
                long rLive = cellLiveR[item.Cell], gLive = cellLiveG[item.Cell], bLive = cellLiveB[item.Cell];
                long mCount = cellMismatchCount[item.Cell];
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = gx + dx;
                        var ny = gy + dy;
                        if (nx < 0 || nx >= hotGrid || ny < 0 || ny >= hotGrid) continue;
                        var nc = ny * hotGrid + nx;
                        if (used[nc] || cellMismatchCount[nc] == 0) continue;
                        var nMean = cellCount[nc] > 0 ? cellDiffSum[nc] / cellCount[nc] : 0.0;
                        if (nMean < item.Mean * 0.65) continue;
                        used[nc] = true;
                        minGx = Math.Min(minGx, nx);
                        maxGx = Math.Max(maxGx, nx);
                        minGy = Math.Min(minGy, ny);
                        maxGy = Math.Max(maxGy, ny);
                        rRef += cellRefR[nc]; gRef += cellRefG[nc]; bRef += cellRefB[nc];
                        rLive += cellLiveR[nc]; gLive += cellLiveG[nc]; bLive += cellLiveB[nc];
                        mCount += cellMismatchCount[nc];
                    }
                }
                var hx0 = left + (int)Math.Round(minGx * cropW / (double)hotGrid);
                var hx1 = left + (int)Math.Round((maxGx + 1) * cropW / (double)hotGrid);
                var hy0 = top + (int)Math.Round(minGy * cropH / (double)hotGrid);
                var hy1 = top + (int)Math.Round((maxGy + 1) * cropH / (double)hotGrid);
                var rr = (int)Math.Clamp(Math.Round(rRef / (double)mCount), 0, 255);
                var rg = (int)Math.Clamp(Math.Round(gRef / (double)mCount), 0, 255);
                var rb = (int)Math.Clamp(Math.Round(bRef / (double)mCount), 0, 255);
                var lr = (int)Math.Clamp(Math.Round(rLive / (double)mCount), 0, 255);
                var lg = (int)Math.Clamp(Math.Round(gLive / (double)mCount), 0, 255);
                var lb = (int)Math.Clamp(Math.Round(bLive / (double)mCount), 0, 255);
                hotspotList.Add(FormattableString.Invariant(
                    $"x={hx0}..{hx1},y={hy0}..{hy1} (ref #{rr:X2}{rg:X2}{rb:X2} vs live #{lr:X2}{lg:X2}{lb:X2})"));
            }

            using var surface = SKSurface.Create(new SKImageInfo(totalW, totalH, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(15, 23, 42));

            using var refPanelImg = SKImage.FromBitmap(refPanelBmp);
            using var livePanelImg = SKImage.FromBitmap(livePanelBmp);
            using var diffPanelImg = SKImage.FromBitmap(diffPanelBmp);
            var p1X = 0f;
            var p2X = (float)(panelW + gapW);
            var p3X = (float)(panelW * 2 + gapW * 2);
            canvas.DrawImage(refPanelImg, p1X, headerH, SKSamplingOptions.Default);
            canvas.DrawImage(livePanelImg, p2X, headerH, SKSamplingOptions.Default);
            canvas.DrawImage(diffPanelImg, p3X, headerH, SKSamplingOptions.Default);

            using var headerText = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var headerFont = new SKFont(SKTypeface.Default, 11.5f);
            canvas.DrawText($"REFERENCE ({refLabel})", p1X + 5f, 15f, SKTextAlign.Left, headerFont, headerText);
            canvas.DrawText("LIVE CANVAS (exact px)", p2X + 5f, 15f, SKTextAlign.Left, headerFont, headerText);
            canvas.DrawText(FormattableString.Invariant($"DIFF (magenta/orange=mismatch, mean={meanDiff:F1})"), p3X + 5f, 15f, SKTextAlign.Left, headerFont, headerText);

            using var dash = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var refGrid = new SKPaint { Color = new SKColor(15, 23, 42, 72), StrokeWidth = 1f, PathEffect = dash };
            using var liveGrid = new SKPaint { Color = new SKColor(220, 38, 38, 72), StrokeWidth = 1f, PathEffect = dash };
            using var diffGrid = new SKPaint { Color = new SKColor(30, 41, 59, 68), StrokeWidth = 1f, PathEffect = dash };
            using var refPill = new SKPaint { Color = new SKColor(15, 23, 42, 195), IsAntialias = true };
            using var livePill = new SKPaint { Color = new SKColor(153, 27, 27, 195), IsAntialias = true };
            using var diffPill = new SKPaint { Color = new SKColor(71, 85, 105, 195), IsAntialias = true };
            using var gridFont = new SKFont(SKTypeface.Default, 10f);

            var stepPx = Math.Max(20, ((int)Math.Ceiling(Math.Max(cropW, cropH) / 6.0) + 9) / 10 * 10);
            var startX = ((left + stepPx - 1) / stepPx) * stepPx;
            for (var gx = startX; gx < right; gx += stepPx)
            {
                var relX = (float)((gx - left) / (double)cropW * panelW);
                var label = gx.ToString(CultureInfo.InvariantCulture);

                canvas.DrawLine(p1X + relX, headerH, p1X + relX, headerH + panelH, refGrid);
                DrawGridPill(canvas, label, p1X + relX - 11f, headerH + 2f, panelW, headerH + panelH, refPill, headerText, gridFont);

                canvas.DrawLine(p2X + relX, headerH, p2X + relX, headerH + panelH, liveGrid);
                DrawGridPill(canvas, label, p2X + relX - 11f, headerH + 2f, panelW * 2 + gapW, headerH + panelH, livePill, headerText, gridFont);

                canvas.DrawLine(p3X + relX, headerH, p3X + relX, headerH + panelH, diffGrid);
                DrawGridPill(canvas, label, p3X + relX - 11f, headerH + 2f, totalW, headerH + panelH, diffPill, headerText, gridFont);
            }

            var startY = ((top + stepPx - 1) / stepPx) * stepPx;
            for (var gy = startY; gy < bottom; gy += stepPx)
            {
                var relY = headerH + (float)((gy - top) / (double)cropH * panelH);
                var label = gy.ToString(CultureInfo.InvariantCulture);

                canvas.DrawLine(p1X, relY, p1X + panelW, relY, refGrid);
                DrawGridPill(canvas, label, p1X + 2f, relY - 7f, panelW, totalH, refPill, headerText, gridFont);

                canvas.DrawLine(p2X, relY, p2X + panelW, relY, liveGrid);
                DrawGridPill(canvas, label, p2X + 2f, relY - 7f, panelW * 2 + gapW, totalH, livePill, headerText, gridFont);

                canvas.DrawLine(p3X, relY, p3X + panelW, relY, diffGrid);
                DrawGridPill(canvas, label, p3X + 2f, relY - 7f, totalW, totalH, diffPill, headerText, gridFont);
            }

            var (bytes, mime) = EncodeOverlaySnapshot(surface, liveScreenshotBytes, "image/png");
            var hotspotText = hotspotList.Count > 0
                ? $" | Top mismatch hotspots (exact screen px): {string.Join("; ", hotspotList)}"
                : " | No major color/shape mismatch hotspots remaining!";
            var desc = FormattableString.Invariant(
                $"3-panel visual QA comparison [REFERENCE | LIVE CANVAS | DIFF] x={left}..{right}, y={top}..{bottom} (ref {u0:0}%..{u1:0}%, {v0:0}%..{v1:0}%; pixel match={matchPct:F1}%, mean color diff={meanDiff:F1}{hotspotText})");
            return (bytes, mime, desc);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Read-only eyedropper: samples the median-filtered 5x5 average hex color at up to 12 points
    /// requested by the model on the reference image (in calibrated canvas px when calibrated, or % 0-100 otherwise).
    /// </summary>
    internal static string? SampleReferenceColors(
        byte[] referenceBytes,
        IReadOnlyList<ComputerUsePoint> points,
        (double X0, double Y0, double X1, double Y1)? calibratedBox)
    {
        if (points.Count == 0)
            return null;
        try
        {
            using var bmp = SKBitmap.Decode(referenceBytes);
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0)
                return null;

            var effectiveBox = calibratedBox;
            if (effectiveBox is { } calBox && calBox.X1 > calBox.X0 + 1 && calBox.Y1 > calBox.Y0 + 1)
            {
                // Safety net: if all requested points lie in 0..100 and at least one falls clearly outside the
                // calibrated canvas pixel rectangle (e.g., percentage coordinates sent alongside calibration),
                // interpret them in 0..100% reference space rather than clamping to the canvas border.
                var allInPctRange = points.All(p => p.X is >= 0 and <= 100 && p.Y is >= 0 and <= 100);
                var anyOutsideBox = points.Any(p => p.X < calBox.X0 - 1 || p.X > calBox.X1 + 1 || p.Y < calBox.Y0 - 1 || p.Y > calBox.Y1 + 1);
                if (allInPctRange && anyOutsideBox)
                    effectiveBox = null;
            }

            var sb = new StringBuilder();
            sb.Append("Sampled reference hex colors (3x3 median): ");
            var count = Math.Min(points.Count, 12);
            var rs = new List<byte>(9);
            var gs = new List<byte>(9);
            var bs = new List<byte>(9);
            for (var i = 0; i < count; i++)
            {
                var pt = points[i];
                double u, v;
                string coordLabel;
                if (effectiveBox is { } box && box.X1 > box.X0 + 1 && box.Y1 > box.Y0 + 1)
                {
                    u = Math.Clamp((pt.X - box.X0) / (box.X1 - box.X0), 0.0, 1.0);
                    v = Math.Clamp((pt.Y - box.Y0) / (box.Y1 - box.Y0), 0.0, 1.0);
                    coordLabel = FormattableString.Invariant($"({pt.X:0},{pt.Y:0})");
                }
                else
                {
                    u = Math.Clamp(pt.X / 100.0, 0.0, 1.0);
                    v = Math.Clamp(pt.Y / 100.0, 0.0, 1.0);
                    coordLabel = FormattableString.Invariant($"({pt.X:0}%,{pt.Y:0}%)");
                }

                var cx = Math.Clamp((int)Math.Round(u * (bmp.Width - 1)), 0, bmp.Width - 1);
                var cy = Math.Clamp((int)Math.Round(v * (bmp.Height - 1)), 0, bmp.Height - 1);
                rs.Clear();
                gs.Clear();
                bs.Clear();
                for (var dy = -1; dy <= 1; dy++)
                {
                    var sy = cy + dy;
                    if (sy < 0 || sy >= bmp.Height) continue;
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var sx = cx + dx;
                        if (sx < 0 || sx >= bmp.Width) continue;
                        var c = bmp.GetPixel(sx, sy);
                        rs.Add(c.Red);
                        gs.Add(c.Green);
                        bs.Add(c.Blue);
                    }
                }
                rs.Sort();
                gs.Sort();
                bs.Sort();
                var mid = rs.Count / 2;
                var r = rs.Count > 0 ? rs[mid] : 0;
                var g = gs.Count > 0 ? gs[mid] : 0;
                var b = bs.Count > 0 ? bs[mid] : 0;
                if (i > 0) sb.Append(", ");
                sb.Append(CultureInfo.InvariantCulture, $"{coordLabel}=#{r:X2}{g:X2}{b:X2}");
            }
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static void DrawGridPill(SKCanvas canvas, string text, float x, float y, int canvasW, int canvasH, SKPaint bg, SKPaint fg, SKFont font)
    {
        var width = font.MeasureText(text) + 6f;
        var height = MathF.Ceiling(font.Size + 4f);
        var clampedX = Math.Clamp(x, 1f, Math.Max(1f, canvasW - width - 1f));
        var clampedY = Math.Clamp(y, 1f, Math.Max(1f, canvasH - height - 1f));
        var rect = new SKRect(clampedX, clampedY, clampedX + width, clampedY + height);
        canvas.DrawRoundRect(rect, 3f, 3f, bg);
        canvas.DrawText(text, rect.Left + 3f, rect.Top + font.Size + 0.5f, SKTextAlign.Left, font, fg);
    }

    private static (byte[] Bytes, string MimeType) EncodeOverlaySnapshot(SKSurface surface, byte[] fallbackBytes, string fallbackMime)
    {
        using var snap = surface.Snapshot();
        using var png = snap.Encode(SKEncodedImageFormat.Png, 100);
        if (png is not null && png.Size > 0 && png.Size <= 480 * 1024)
            return (png.ToArray(), "image/png");
        using var jpeg = snap.Encode(SKEncodedImageFormat.Jpeg, 90);
        if (jpeg is not null && jpeg.Size > 0)
            return (jpeg.ToArray(), "image/jpeg");
        return png is not null && png.Size > 0 ? (png.ToArray(), "image/png") : (fallbackBytes, fallbackMime);
    }

    private static bool TryResolveImagePath(
        string raw,
        ToolConversationMediaContext? mediaContext,
        SensitiveLocations? sensitiveLocations,
        out string fullPath,
        out string label,
        out string? error)
    {
        fullPath = string.Empty;
        label = Path.GetFileName(raw);
        error = null;

        var trimmed = raw.Trim().Trim('"', '\'');
        if (trimmed.Length == 0)
        {
            error = "Reference media path cannot be empty.";
            return false;
        }

        // 1. Check trusted conversation image attachments first (matches by full StoredPath or FileName).
        if (mediaContext is { ConversationImageAttachments.Count: > 0 })
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            foreach (var att in mediaContext.ConversationImageAttachments)
            {
                if (string.IsNullOrWhiteSpace(att.StoredPath)) continue;
                if (string.Equals(att.StoredPath, trimmed, comparison)
                    || string.Equals(att.FileName, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(att.StoredPath), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    if (!File.Exists(att.StoredPath))
                    {
                        error = $"Attached image '{att.FileName}' is no longer available on disk.";
                        return false;
                    }
                    fullPath = Path.GetFullPath(att.StoredPath);
                    label = string.IsNullOrWhiteSpace(att.FileName) ? Path.GetFileName(fullPath) : att.FileName;
                    return true;
                }
            }
        }

        // 2. Resolve local filesystem path (~ expansion, absolute path, or relative to workspace/mounted dirs).
        var expanded = ExpandHomeAndEnv(trimmed);
        string? candidate = null;
        if (Path.IsPathRooted(expanded))
        {
            candidate = Path.GetFullPath(expanded);
        }
        else
        {
            var searchBases = new List<string>();
            if (!string.IsNullOrWhiteSpace(mediaContext?.WorkspaceDirectory))
                searchBases.Add(mediaContext.WorkspaceDirectory);
            if (mediaContext?.ActiveScopeDirectories is { Count: > 0 } scopeDirs)
            {
                foreach (var dir in scopeDirs)
                {
                    if (!string.IsNullOrWhiteSpace(dir))
                        searchBases.Add(dir);
                }
            }
            searchBases.Add(Environment.CurrentDirectory);

            foreach (var baseDir in searchBases)
            {
                try
                {
                    var combined = Path.GetFullPath(Path.Combine(baseDir, expanded));
                    if (File.Exists(combined))
                    {
                        candidate = combined;
                        break;
                    }
                }
                catch
                {
                    // Ignore invalid path combinations and try next base directory.
                }
            }

            candidate ??= Path.GetFullPath(Path.Combine(searchBases[0], expanded));
        }

        if (sensitiveLocations?.Match(candidate, mediaContext?.WorkspaceDirectory) is not null)
        {
            error = $"Access denied: reference media path '{raw}' is inside a protected sensitive location.";
            return false;
        }

        if (!File.Exists(candidate))
        {
            error = $"Reference media file not found: '{raw}'.";
            return false;
        }

        fullPath = candidate;
        label = Path.GetFileName(candidate);
        return true;
    }

    private static string ExpandHomeAndEnv(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (expanded == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, expanded[2..]);
        }
        return expanded;
    }
}
