#pragma warning disable CS0618 // SkiaSharp 4 SKPath builder deprecation warning in dev benchmark asset generator
using System.Globalization;
using SkiaSharp;

namespace DesktopUseBench;

internal sealed record DesktopRegionCheck(
    string Name,
    double X0,
    double Y0,
    double X1,
    double Y1,
    SKColor ExpectedColor,
    double ToleranceRgb = 95.0,
    double MinFraction = 0.22);

internal sealed record DesktopCanvasEvalReport(
    double RgbSimilarity,
    double Ssim,
    double RegionAccuracy,
    double ForegroundIoU,
    double CompositeScore,
    int MatchedRegions,
    int TotalRegions,
    string Detail);

internal static class HardDesktopAssets
{
    public const int PaintCanvasW = 560;
    public const int PaintCanvasH = 440;

    /// <summary>
    /// Stylized Athena Owl Emblem Portrait (560x440):
    /// Concentric eyes, golden beak, symmetrical wings, curved ear tufts, cream chest, warm gold medallion on slate backdrop.
    /// </summary>
    public static byte[] RenderAthenaOwlRef()
    {
        const int w = PaintCanvasW, h = PaintCanvasH;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SKColor.Parse("#1E293B"));

        // Warm circular gold medallion
        using (var medPaint = new SKPaint { Color = SKColor.Parse("#F59E0B"), IsAntialias = true })
            c.DrawCircle(280, 220, 175, medPaint);

        // Dark slate outer wings (symmetrical curved ovals)
        using (var wingPaint = new SKPaint { Color = SKColor.Parse("#334155"), IsAntialias = true })
        {
            c.DrawOval(180, 286, 50, 92, wingPaint);
            c.DrawOval(380, 286, 50, 92, wingPaint);
        }

        // Owl body & head silhouette (#475569)
        using (var bodyPaint = new SKPaint { Color = SKColor.Parse("#475569"), IsAntialias = true })
        {
            c.DrawOval(280, 285, 96, 108, bodyPaint);
            c.DrawCircle(280, 182, 86, bodyPaint);

            // Curved ear tufts
            using var leftEar = new SKPath();
            leftEar.MoveTo(205, 140);
            leftEar.LineTo(176, 86);
            leftEar.LineTo(246, 112);
            leftEar.Close();
            c.DrawPath(leftEar, bodyPaint);

            using var rightEar = new SKPath();
            rightEar.MoveTo(355, 140);
            rightEar.LineTo(384, 86);
            rightEar.LineTo(314, 112);
            rightEar.Close();
            c.DrawPath(rightEar, bodyPaint);
        }

        // Warm cream chest oval
        using (var chestPaint = new SKPaint { Color = SKColor.Parse("#F8FAFC"), IsAntialias = true })
            c.DrawOval(280, 305, 58, 68, chestPaint);

        // Chest feather chevron accents
        using (var chevPaint = new SKPaint { Color = SKColor.Parse("#94A3B8"), Style = SKPaintStyle.Stroke, StrokeWidth = 4, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        {
            foreach (var (cx, cy) in new[] { (258f, 286f), (302f, 286f), (280f, 314f), (258f, 338f), (302f, 338f) })
            {
                c.DrawLine(cx - 10, cy - 4, cx, cy + 5, chevPaint);
                c.DrawLine(cx, cy + 5, cx + 10, cy - 4, chevPaint);
            }
        }

        // Concentric eyes (white sclera -> bright amber iris -> obsidian pupil -> white catchlight)
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var iris = new SKPaint { Color = SKColor.Parse("#FBBF24"), IsAntialias = true };
        using var pupil = new SKPaint { Color = SKColor.Parse("#0F172A"), IsAntialias = true };
        foreach (var ex in new[] { 234f, 326f })
        {
            c.DrawCircle(ex, 184, 34, white);
            c.DrawCircle(ex, 184, 21, iris);
            c.DrawCircle(ex, 184, 11, pupil);
            c.DrawCircle(ex - 5, 179, 4, white);
        }

        // Crisp diamond orange beak
        using (var beak = new SKPath())
        {
            beak.MoveTo(280, 206);
            beak.LineTo(298, 228);
            beak.LineTo(280, 254);
            beak.LineTo(262, 228);
            beak.Close();
            using var beakPaint = new SKPaint { Color = SKColor.Parse("#EA580C"), IsAntialias = true };
            c.DrawPath(beak, beakPaint);
        }

        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static IReadOnlyList<DesktopRegionCheck> AthenaOwlRegions { get; } =
    [
        new("CornerBackdrop", 0.02, 0.02, 0.16, 0.18, SKColor.Parse("#1E293B"), 75, 0.50),
        new("GoldMedallion",  0.70, 0.25, 0.80, 0.45, SKColor.Parse("#F59E0B"), 85, 0.40),
        new("LeftWing",       0.24, 0.56, 0.34, 0.78, SKColor.Parse("#334155"), 85, 0.35),
        new("RightWing",      0.66, 0.56, 0.76, 0.78, SKColor.Parse("#334155"), 85, 0.35),
        new("HeadCrown",      0.42, 0.23, 0.58, 0.34, SKColor.Parse("#475569"), 85, 0.40),
        new("CreamChest",     0.42, 0.62, 0.58, 0.82, SKColor.Parse("#F8FAFC"), 85, 0.35),
        new("LeftEyeWhite",   0.36, 0.35, 0.47, 0.49, SKColors.White,           95, 0.20),
        new("RightEyeWhite",  0.53, 0.35, 0.64, 0.49, SKColors.White,           95, 0.20),
        new("OrangeBeak",     0.47, 0.48, 0.53, 0.57, SKColor.Parse("#EA580C"), 100, 0.25)
    ];

    public static bool IsOwlForeground(SKColor p)
    {
        if (ColorDist(p, SKColors.White) < 20) return false;
        if (ColorDist(p, SKColor.Parse("#1E293B")) < 50) return false;
        if (ColorDist(p, SKColor.Parse("#F59E0B")) < 55) return false;
        return true;
    }

    public static DesktopCanvasEvalReport Evaluate(
        byte[] referencePng,
        byte[] actualPng,
        IReadOnlyList<DesktopRegionCheck> regions,
        Func<SKColor, bool> isForeground)
    {
        using var refOrig = SKBitmap.Decode(referencePng);
        using var actOrig = SKBitmap.Decode(actualPng);
        if (refOrig is null || actOrig is null || refOrig.Width <= 0 || actOrig.Width <= 0)
            return new(0, 0, 0, 0, 0, 0, regions.Count, "Failed to decode bitmap.");

        var w = refOrig.Width;
        var h = refOrig.Height;
        using var refBmp = NormalizeRgba(refOrig, w, h);
        using var actBmp = NormalizeRgba(actOrig, w, h);

        var refPx = refBmp.Pixels;
        var actPx = actBmp.Pixels;
        var n = refPx.Length;

        double rgbDiffSum = 0;
        long fgInter = 0, fgUnion = 0;
        for (var i = 0; i < n; i++)
        {
            var r = refPx[i];
            var a = actPx[i];
            rgbDiffSum += (Math.Abs(r.Red - a.Red) + Math.Abs(r.Green - a.Green) + Math.Abs(r.Blue - a.Blue)) / 3.0;
            var rFg = isForeground(r);
            var aFg = isForeground(a);
            if (rFg || aFg)
            {
                fgUnion++;
                if (rFg && aFg) fgInter++;
            }
        }
        var rgbSim = Math.Clamp(1.0 - (rgbDiffSum / Math.Max(1, n)) / 255.0, 0.0, 1.0);
        var fgIoU = fgUnion > 0 ? fgInter / (double)fgUnion : 0.0;
        var ssim = ComputeWindowedSsim(refPx, actPx, w, h);

        var matched = 0;
        double regScoreSum = 0;
        var missedNames = new List<string>();
        foreach (var reg in regions)
        {
            var x0 = Math.Clamp((int)Math.Round(reg.X0 * w), 0, w - 1);
            var y0 = Math.Clamp((int)Math.Round(reg.Y0 * h), 0, h - 1);
            var x1 = Math.Clamp((int)Math.Round(reg.X1 * w), x0 + 1, w);
            var y1 = Math.Clamp((int)Math.Round(reg.Y1 * h), y0 + 1, h);
            int total = 0, hit = 0;
            for (var y = y0; y < y1; y++)
            {
                var rowOff = y * w;
                for (var x = x0; x < x1; x++)
                {
                    if (ColorDist(actPx[rowOff + x], reg.ExpectedColor) <= reg.ToleranceRgb) hit++;
                    total++;
                }
            }
            var frac = total > 0 ? hit / (double)total : 0.0;
            regScoreSum += Math.Clamp(frac / Math.Max(0.01, reg.MinFraction), 0.0, 1.0);
            if (frac >= reg.MinFraction) matched++;
            else missedNames.Add($"{reg.Name}({frac:P0})");
        }
        var regionAcc = regions.Count > 0 ? regScoreSum / regions.Count : rgbSim;
        var composite = (0.22 * rgbSim + 0.28 * ssim + 0.35 * regionAcc + 0.15 * fgIoU) * 100.0;
        var missedText = missedNames.Count > 0 ? $" missed=[{string.Join(",", missedNames.Take(4))}]" : "";
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"score={composite:F1} (rgb={rgbSim * 100:F1}%, ssim={ssim * 100:F1}%, reg={matched}/{regions.Count} [{regionAcc * 100:F1}%], fgIoU={fgIoU * 100:F1}%){missedText}");
        return new(rgbSim, ssim, regionAcc, fgIoU, composite, matched, regions.Count, detail);
    }

    public static bool WriteThreePanelComparison(byte[] refPng, byte[] actualPng, string destPath, string caption)
    {
        try
        {
            using var refOrig = SKBitmap.Decode(refPng);
            using var actOrig = SKBitmap.Decode(actualPng);
            if (refOrig is null || actOrig is null) return false;
            var w = refOrig.Width;
            var h = refOrig.Height;
            using var refBmp = NormalizeRgba(refOrig, w, h);
            using var actBmp = NormalizeRgba(actOrig, w, h);

            var refPx = refBmp.Pixels;
            var actPx = actBmp.Pixels;
            var diffPx = new SKColor[refPx.Length];
            for (var i = 0; i < refPx.Length; i++)
            {
                var r = refPx[i];
                var a = actPx[i];
                var d = (Math.Abs(r.Red - a.Red) + Math.Abs(r.Green - a.Green) + Math.Abs(r.Blue - a.Blue)) / 3.0;
                var luma = (byte)Math.Clamp((int)(a.Red * 0.299 + a.Green * 0.587 + a.Blue * 0.114), 0, 255);
                var bg = (byte)(215 + (luma - 128) * 28 / 128);
                if (d < 22)
                    diffPx[i] = new SKColor(bg, bg, bg, 255);
                else
                {
                    var heat = Math.Clamp((d - 22.0) / 115.0, 0.0, 1.0);
                    diffPx[i] = new SKColor(
                        (byte)Math.Clamp((int)(bg * (1.0 - heat) + 235 * heat), 0, 255),
                        (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 165 : 28) * heat), 0, 255),
                        (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 18 : 165) * heat), 0, 255),
                        255);
                }
            }
            using var diffBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            diffBmp.Pixels = diffPx;

            const int pad = 12, header = 30;
            var panelW = Math.Min(460, w);
            var panelH = Math.Max(1, (int)Math.Round(h * (panelW / (double)w)));
            using var surface = SKSurface.Create(new SKImageInfo(panelW * 3 + pad * 4, panelH + header + pad * 2, SKColorType.Rgba8888, SKAlphaType.Premul));
            var c = surface.Canvas;
            c.Clear(new SKColor(18, 22, 30));
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            using var refImg = SKImage.FromBitmap(refBmp);
            using var actImg = SKImage.FromBitmap(actBmp);
            using var diffImg = SKImage.FromBitmap(diffBmp);
            c.DrawImage(refImg, new SKRect(pad, header, pad + panelW, header + panelH), sampling);
            c.DrawImage(actImg, new SKRect(pad * 2 + panelW, header, pad * 2 + panelW * 2, header + panelH), sampling);
            c.DrawImage(diffImg, new SKRect(pad * 3 + panelW * 2, header, pad * 3 + panelW * 3, header + panelH), sampling);
            using var font = new SKFont(SKTypeface.Default, 13f);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            c.DrawText("REFERENCE", pad, 20f, SKTextAlign.Left, font, paint);
            c.DrawText("DESKTOP CANVAS", pad * 2 + panelW, 20f, SKTextAlign.Left, font, paint);
            c.DrawText($"DIFF | {caption}", pad * 3 + panelW * 2, 20f, SKTextAlign.Left, font, paint);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null) return false;
            File.WriteAllBytes(destPath, data.ToArray());
            return true;
        }
        catch { return false; }
    }

    private static SKBitmap NormalizeRgba(SKBitmap src, int w, int h)
    {
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return dst;
    }

    private static double ComputeWindowedSsim(SKColor[] a, SKColor[] b, int w, int h)
    {
        const int win = 8;
        const double c1 = 6.5025, c2 = 58.5225;
        double sum = 0;
        var count = 0;
        for (var y = 0; y + win <= h; y += win)
        {
            for (var x = 0; x + win <= w; x += win)
            {
                double meanA = 0, meanB = 0;
                const int m = win * win;
                Span<double> la = stackalloc double[m];
                Span<double> lb = stackalloc double[m];
                var idx = 0;
                for (var dy = 0; dy < win; dy++)
                {
                    var row = (y + dy) * w;
                    for (var dx = 0; dx < win; dx++)
                    {
                        var pa = a[row + x + dx];
                        var pb = b[row + x + dx];
                        var va = 0.299 * pa.Red + 0.587 * pa.Green + 0.114 * pa.Blue;
                        var vb = 0.299 * pb.Red + 0.587 * pb.Green + 0.114 * pb.Blue;
                        la[idx] = va; lb[idx] = vb;
                        meanA += va; meanB += vb;
                        idx++;
                    }
                }
                meanA /= m; meanB /= m;
                double varA = 0, varB = 0, cov = 0;
                for (var i = 0; i < m; i++)
                {
                    var da = la[i] - meanA; var db = lb[i] - meanB;
                    varA += da * da; varB += db * db; cov += da * db;
                }
                varA /= m; varB /= m; cov /= m;
                sum += Math.Clamp(((2 * meanA * meanB + c1) * (2 * cov + c2)) / ((meanA * meanA + meanB * meanB + c1) * (varA + varB + c2)), -1.0, 1.0);
                count++;
            }
        }
        return count > 0 ? Math.Clamp(sum / count, 0.0, 1.0) : 0.0;
    }

    private static double ColorDist(SKColor a, SKColor b)
    {
        var dr = a.Red - b.Red;
        var dg = a.Green - b.Green;
        var db = a.Blue - b.Blue;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }
}
