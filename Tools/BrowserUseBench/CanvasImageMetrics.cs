using System.Globalization;
using SkiaSharp;

namespace BrowserUseBench;

internal sealed record SemanticRegionCheck(
    string Name,
    double X0,
    double Y0,
    double X1,
    double Y1,
    SKColor ExpectedColor,
    double ToleranceRgb = 95.0,
    double MinFraction = 0.25);

internal sealed record CanvasEvalReport(
    double RgbSimilarity,
    double Ssim,
    double RegionAccuracy,
    double ForegroundIoU,
    double CompositeScore,
    int MatchedRegions,
    int TotalRegions,
    string Detail);

internal static class CanvasImageMetrics
{
    public static CanvasEvalReport Evaluate(
        byte[] referencePng,
        byte[] actualPng,
        IReadOnlyList<SemanticRegionCheck> regions,
        Func<SKColor, bool> isForegroundPixel)
    {
        using var refOrig = SKBitmap.Decode(referencePng);
        using var actOrig = SKBitmap.Decode(actualPng);
        if (refOrig is null || actOrig is null || refOrig.Width <= 0 || actOrig.Width <= 0)
            return new(0, 0, 0, 0, 0, 0, regions.Count, "Failed to decode reference or actual canvas bitmap.");

        var w = refOrig.Width;
        var h = refOrig.Height;
        using var refBmp = NormalizeRgba(refOrig, w, h);
        using var actBmp = NormalizeRgba(actOrig, w, h);

        var refPx = refBmp.Pixels;
        var actPx = actBmp.Pixels;
        var n = refPx.Length;

        // 1. Pixel-wise RGB similarity (1 - MAE/255)
        double rgbDiffSum = 0;
        long fgInter = 0, fgUnion = 0;
        for (var i = 0; i < n; i++)
        {
            var r = refPx[i];
            var a = actPx[i];
            rgbDiffSum += (Math.Abs(r.Red - a.Red) + Math.Abs(r.Green - a.Green) + Math.Abs(r.Blue - a.Blue)) / 3.0;

            var rFg = isForegroundPixel(r);
            var aFg = isForegroundPixel(a);
            if (rFg || aFg)
            {
                fgUnion++;
                if (rFg && aFg) fgInter++;
            }
        }
        var rgbSim = Math.Clamp(1.0 - (rgbDiffSum / Math.Max(1, n)) / 255.0, 0.0, 1.0);
        var fgIoU = fgUnion > 0 ? fgInter / (double)fgUnion : 0.0;

        // 2. Windowed 8x8 luminance + RGB SSIM
        var ssim = ComputeWindowedSsim(refPx, actPx, w, h);

        // 3. Semantic region color/presence checks
        var matchedRegions = 0;
        double regionScoreSum = 0;
        var failedRegionNames = new List<string>();
        foreach (var reg in regions)
        {
            var x0 = Math.Clamp((int)Math.Round(reg.X0 * w), 0, w - 1);
            var y0 = Math.Clamp((int)Math.Round(reg.Y0 * h), 0, h - 1);
            var x1 = Math.Clamp((int)Math.Round(reg.X1 * w), x0 + 1, w);
            var y1 = Math.Clamp((int)Math.Round(reg.Y1 * h), y0 + 1, h);

            var total = 0;
            var hit = 0;
            for (var y = y0; y < y1; y++)
            {
                var rowOff = y * w;
                for (var x = x0; x < x1; x++)
                {
                    var p = actPx[rowOff + x];
                    var dr = p.Red - reg.ExpectedColor.Red;
                    var dg = p.Green - reg.ExpectedColor.Green;
                    var db = p.Blue - reg.ExpectedColor.Blue;
                    var dist = Math.Sqrt(dr * dr + dg * dg + db * db);
                    if (dist <= reg.ToleranceRgb) hit++;
                    total++;
                }
            }
            var frac = total > 0 ? hit / (double)total : 0.0;
            var score = Math.Clamp(frac / Math.Max(0.01, reg.MinFraction), 0.0, 1.0);
            regionScoreSum += score;
            if (frac >= reg.MinFraction)
                matchedRegions++;
            else
                failedRegionNames.Add($"{reg.Name}({frac:P0})");
        }
        var regionAcc = regions.Count > 0 ? regionScoreSum / regions.Count : rgbSim;

        var composite = (0.22 * rgbSim + 0.28 * ssim + 0.35 * regionAcc + 0.15 * fgIoU) * 100.0;
        var missedText = failedRegionNames.Count > 0 ? $" missed=[{string.Join(",", failedRegionNames.Take(4))}]" : "";
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"score={composite:F1} (rgb={rgbSim * 100:F1}%, ssim={ssim * 100:F1}%, reg={matchedRegions}/{regions.Count} [{regionAcc * 100:F1}%], fgIoU={fgIoU * 100:F1}%){missedText}");
        return new(rgbSim, ssim, regionAcc, fgIoU, composite, matchedRegions, regions.Count, detail);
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
                    var cr = (byte)Math.Clamp((int)(bg * (1.0 - heat) + 235 * heat), 0, 255);
                    var cg = (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 165 : 28) * heat), 0, 255);
                    var cb = (byte)Math.Clamp((int)(bg * (1.0 - heat) + (heat > 0.65 ? 18 : 165) * heat), 0, 255);
                    diffPx[i] = new SKColor(cr, cg, cb, 255);
                }
            }
            using var diffBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            diffBmp.Pixels = diffPx;

            const int pad = 12;
            const int header = 30;
            var panelW = Math.Min(480, w);
            var panelH = Math.Max(1, (int)Math.Round(h * (panelW / (double)w)));
            var totalW = panelW * 3 + pad * 4;
            var totalH = panelH + header + pad * 2;

            using var surface = SKSurface.Create(new SKImageInfo(totalW, totalH, SKColorType.Rgba8888, SKAlphaType.Premul));
            var c = surface.Canvas;
            c.Clear(new SKColor(18, 22, 30));

            using var refImg = SKImage.FromBitmap(refBmp);
            using var actImg = SKImage.FromBitmap(actBmp);
            using var diffImg = SKImage.FromBitmap(diffBmp);
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

            c.DrawImage(refImg, new SKRect(pad, header, pad + panelW, header + panelH), sampling);
            c.DrawImage(actImg, new SKRect(pad * 2 + panelW, header, pad * 2 + panelW * 2, header + panelH), sampling);
            c.DrawImage(diffImg, new SKRect(pad * 3 + panelW * 2, header, pad * 3 + panelW * 3, header + panelH), sampling);

            using var font = new SKFont(SKTypeface.Default, 13f);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            c.DrawText("REFERENCE", pad, 20f, SKTextAlign.Left, font, paint);
            c.DrawText("AGENT CANVAS", pad * 2 + panelW, 20f, SKTextAlign.Left, font, paint);
            c.DrawText($"DIFF | {caption}", pad * 3 + panelW * 2, 20f, SKTextAlign.Left, font, paint);

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null) return false;
            File.WriteAllBytes(destPath, data.ToArray());
            return true;
        }
        catch
        {
            return false;
        }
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
        const double c1 = 6.5025;  // (0.01*255)^2
        const double c2 = 58.5225; // (0.03*255)^2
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
                        la[idx] = va;
                        lb[idx] = vb;
                        meanA += va;
                        meanB += vb;
                        idx++;
                    }
                }
                meanA /= m;
                meanB /= m;
                double varA = 0, varB = 0, cov = 0;
                for (var i = 0; i < m; i++)
                {
                    var da = la[i] - meanA;
                    var db = lb[i] - meanB;
                    varA += da * da;
                    varB += db * db;
                    cov += da * db;
                }
                varA /= m;
                varB /= m;
                cov /= m;
                var num = (2 * meanA * meanB + c1) * (2 * cov + c2);
                var den = (meanA * meanA + meanB * meanB + c1) * (varA + varB + c2);
                sum += Math.Clamp(num / den, -1.0, 1.0);
                count++;
            }
        }
        return count > 0 ? Math.Clamp(sum / count, 0.0, 1.0) : 0.0;
    }
}
