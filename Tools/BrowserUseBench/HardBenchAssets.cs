#pragma warning disable CS0618 // SkiaSharp 4 SKPath builder deprecation warning in dev benchmark asset generator
using SkiaSharp;

namespace BrowserUseBench;

/// <summary>
/// Deterministic SkiaSharp visual reference image generators for fine-grained CUA benchmarks:
/// - S9: Coastal Lighthouse &amp; Sailboat Sunset (640x480 multi-layer illustration with curves, stripes, reflections, birds)
/// - S11: Visual Kanban Target State (purely visual card emblems, columns, order, and priority dots)
/// - S13: Microservice Architecture Flowchart Target (5 colored labeled nodes + 6 directed edges including feedback)
/// </summary>
internal static class HardBenchAssets
{
    public static byte[] RenderCoastalLighthouseRef()
    {
        const int w = 640, h = 480;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SKColors.White);

        // 1. Layered sunset sky (3 crisp bands)
        FillRect(c, 0, 0, w, 110, "#1E3A5F");
        FillRect(c, 0, 110, w, 85, "#E07A5F");
        FillRect(c, 0, 195, w, 75, "#F4C95D");

        // 2. Glowing sun disc
        using (var sunPaint = new SKPaint { Color = SKColor.Parse("#FFF3B0"), IsAntialias = true })
            c.DrawCircle(470, 218, 42, sunPaint);

        // 3. Deep ocean
        FillRect(c, 0, 270, w, 210, "#1B4965");

        // 4. Golden sun reflection ripples on ocean
        using (var reflPaint = new SKPaint
        {
            Color = SKColor.Parse("#F4C95D"),
            StrokeWidth = 8,
            StrokeCap = SKStrokeCap.Round,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        })
        {
            c.DrawLine(420, 290, 520, 290, reflPaint);
            c.DrawLine(435, 316, 505, 316, reflPaint);
            c.DrawLine(446, 344, 496, 344, reflPaint);
            c.DrawLine(456, 372, 486, 372, reflPaint);
        }

        // 5. Curved white wave crests
        using (var wavePaint = new SKPaint
        {
            Color = SKColor.Parse("#CBD5E1"),
            StrokeWidth = 4,
            StrokeCap = SKStrokeCap.Round,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        })
        {
            DrawWave(c, 240, 325, 330, 325, -10, wavePaint);
            DrawWave(c, 270, 415, 385, 415, -12, wavePaint);
            DrawWave(c, 485, 430, 595, 430, -10, wavePaint);
        }

        // 6. Dark rocky coastal cliff on the left
        using (var cliffPath = new SKPath())
        {
            cliffPath.MoveTo(0, 300);
            cliffPath.LineTo(125, 300);
            cliffPath.LineTo(180, 330);
            cliffPath.LineTo(222, 390);
            cliffPath.LineTo(240, 480);
            cliffPath.LineTo(0, 480);
            cliffPath.Close();
            using var cliffPaint = new SKPaint { Color = SKColor.Parse("#2B2D42"), IsAntialias = true };
            c.DrawPath(cliffPath, cliffPaint);
        }

        // 7. Lighthouse tower standing on cliff (white tapered tower + 2 bold red stripes)
        using (var towerPath = new SKPath())
        {
            towerPath.MoveTo(88, 128);
            towerPath.LineTo(140, 128);
            towerPath.LineTo(154, 304);
            towerPath.LineTo(74, 304);
            towerPath.Close();
            using var whitePaint = new SKPaint { Color = SKColor.Parse("#F8FAFC"), IsAntialias = true };
            c.DrawPath(towerPath, whitePaint);

            c.Save();
            c.ClipPath(towerPath);
            FillRect(c, 60, 162, 110, 36, "#D62828");
            FillRect(c, 60, 232, 110, 36, "#D62828");
            c.Restore();
        }

        // Lantern room + glowing beacon + conical red roof
        FillRect(c, 82, 100, 64, 28, "#1D3557");
        FillRect(c, 98, 105, 32, 18, "#FFD166");
        using (var roofPath = new SKPath())
        {
            roofPath.MoveTo(78, 100);
            roofPath.LineTo(114, 66);
            roofPath.LineTo(150, 100);
            roofPath.Close();
            using var roofPaint = new SKPaint { Color = SKColor.Parse("#B5171A"), IsAntialias = true };
            c.DrawPath(roofPath, roofPaint);
        }

        // 8. Sailboat on right sea
        using (var hullPath = new SKPath())
        {
            hullPath.MoveTo(325, 366);
            hullPath.LineTo(435, 366);
            hullPath.LineTo(416, 394);
            hullPath.LineTo(344, 394);
            hullPath.Close();
            using var hullPaint = new SKPaint { Color = SKColor.Parse("#5C3A21"), IsAntialias = true };
            c.DrawPath(hullPath, hullPaint);
        }
        using (var mastPaint = new SKPaint { Color = SKColor.Parse("#334155"), StrokeWidth = 4, IsAntialias = true })
            c.DrawLine(380, 286, 380, 366, mastPaint);

        using (var mainSail = new SKPath())
        {
            mainSail.MoveTo(377, 290);
            mainSail.LineTo(377, 360);
            mainSail.LineTo(328, 360);
            mainSail.Close();
            using var p = new SKPaint { Color = SKColor.Parse("#F8FAFC"), IsAntialias = true };
            c.DrawPath(mainSail, p);
        }
        using (var jibSail = new SKPath())
        {
            jibSail.MoveTo(384, 302);
            jibSail.LineTo(430, 360);
            jibSail.LineTo(384, 360);
            jibSail.Close();
            using var p = new SKPaint { Color = SKColor.Parse("#E2E8F0"), IsAntialias = true };
            c.DrawPath(jibSail, p);
        }

        // 9. Three dark gull V-silhouettes in upper sky
        using (var birdPaint = new SKPaint
        {
            Color = SKColor.Parse("#0F172A"),
            StrokeWidth = 3.5f,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        })
        {
            DrawGull(c, 360, 74, 16, birdPaint);
            DrawGull(c, 422, 54, 14, birdPaint);
            DrawGull(c, 488, 84, 15, birdPaint);
        }

        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static IReadOnlyList<SemanticRegionCheck> CoastalLighthouseRegions { get; } =
    [
        new("UpperSky",     0.26, 0.03, 0.56, 0.20, SKColor.Parse("#1E3A5F"), 75, 0.45),
        new("MidSkyCoral",  0.28, 0.25, 0.62, 0.39, SKColor.Parse("#E07A5F"), 85, 0.40),
        new("HorizonGold",  0.28, 0.43, 0.62, 0.54, SKColor.Parse("#F4C95D"), 85, 0.40),
        new("SunDisc",      0.69, 0.40, 0.78, 0.51, SKColor.Parse("#FFF3B0"), 85, 0.35),
        new("DeepOcean",    0.78, 0.62, 0.96, 0.85, SKColor.Parse("#1B4965"), 80, 0.45),
        new("CoastalCliff", 0.03, 0.68, 0.30, 0.95, SKColor.Parse("#2B2D42"), 85, 0.45),
        new("TowerRedBand", 0.13, 0.34, 0.23, 0.57, SKColor.Parse("#D62828"), 95, 0.18),
        new("LanternGlow",  0.14, 0.20, 0.22, 0.27, SKColor.Parse("#FFD166"), 105, 0.14),
        new("SailboatSail", 0.52, 0.61, 0.66, 0.75, SKColor.Parse("#F8FAFC"), 85, 0.22),
        new("SailboatHull", 0.53, 0.76, 0.66, 0.83, SKColor.Parse("#5C3A21"), 95, 0.20)
    ];

    public static bool IsCoastalLighthouseForeground(SKColor p)
    {
        // Exclude pure sky/ocean background hues & white untouched canvas
        if (ColorDist(p, SKColors.White) < 25) return false;
        if (ColorDist(p, SKColor.Parse("#1E3A5F")) < 55) return false;
        if (ColorDist(p, SKColor.Parse("#E07A5F")) < 55) return false;
        if (ColorDist(p, SKColor.Parse("#F4C95D")) < 55) return false;
        if (ColorDist(p, SKColor.Parse("#1B4965")) < 55) return false;
        return true;
    }

    /// <summary>
    /// 640x480 studio speaker portrait illustration for S15: tests fine facial features (glasses, eyes, smile),
    /// asymmetrical hair, layered blazer/collar/tie, cheek shading, and foreground desk + microphone.
    /// </summary>
    public static byte[] RenderStudioPortraitRef()
    {
        const int w = 640, h = 480;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;

        // 1. Warm ivory studio backdrop + soft tan studio halo behind head
        c.Clear(SKColor.Parse("#F4EFE6"));
        using (var halo = new SKPaint { Color = SKColor.Parse("#E6D5BC"), IsAntialias = true })
            c.DrawCircle(310, 215, 165, halo);

        // 2. Blazer torso & shoulders (#1E293B)
        using (var blazer = new SKPaint { Color = SKColor.Parse("#1E293B"), IsAntialias = true })
        using (var bp = new SKPath())
        {
            bp.MoveTo(105, 420);
            bp.QuadTo(135, 315, 225, 298);
            bp.LineTo(395, 298);
            bp.QuadTo(485, 315, 515, 420);
            bp.Close();
            c.DrawPath(bp, blazer);
        }

        // 3. White shirt V & collar (#F8FAFC)
        using (var shirt = new SKPaint { Color = SKColor.Parse("#F8FAFC"), IsAntialias = true })
        using (var sp = new SKPath())
        {
            sp.MoveTo(255, 294);
            sp.LineTo(365, 294);
            sp.LineTo(310, 412);
            sp.Close();
            c.DrawPath(sp, shirt);
        }

        // 4. Crimson tie (#B91C1C)
        using (var tie = new SKPaint { Color = SKColor.Parse("#B91C1C"), IsAntialias = true })
        using (var tp = new SKPath())
        {
            tp.MoveTo(298, 304);
            tp.LineTo(322, 304);
            tp.LineTo(318, 326);
            tp.LineTo(326, 396);
            tp.LineTo(310, 414);
            tp.LineTo(294, 396);
            tp.LineTo(302, 326);
            tp.Close();
            c.DrawPath(tp, tie);
        }

        // 5. Neck (#D9A989) + cast shadow (#B5805F)
        using (var neckP = new SKPaint { Color = SKColor.Parse("#D9A989"), IsAntialias = true })
            c.DrawRect(284, 245, 52, 62, neckP);
        using (var neckSh = new SKPaint { Color = SKColor.Parse("#B5805F"), IsAntialias = true })
            c.DrawOval(310, 260, 26, 16, neckSh);

        // 6. Ears & Face oval (#ECC1A1) + right-side cheek shadow (#D4A17E)
        using (var earP = new SKPaint { Color = SKColor.Parse("#DFAF8D"), IsAntialias = true })
        {
            c.DrawOval(236, 186, 12, 22, earP);
            c.DrawOval(384, 186, 12, 22, earP);
        }
        using (var faceP = new SKPaint { Color = SKColor.Parse("#ECC1A1"), IsAntialias = true })
            c.DrawOval(310, 178, 72, 88, faceP);
        using (var cheekSh = new SKPaint { Color = SKColor.Parse("#D4A17E"), IsAntialias = true })
        using (var cp = new SKPath())
        {
            cp.MoveTo(342, 118);
            cp.QuadTo(382, 160, 376, 215);
            cp.QuadTo(356, 255, 318, 263);
            cp.QuadTo(344, 235, 348, 178);
            cp.Close();
            c.DrawPath(cp, cheekSh);
        }

        // 7. Asymmetrical dark espresso hair (#231F20)
        using (var hairP = new SKPaint { Color = SKColor.Parse("#231F20"), IsAntialias = true })
        using (var hp = new SKPath())
        {
            hp.MoveTo(234, 176);
            hp.QuadTo(226, 102, 282, 82);
            hp.QuadTo(348, 72, 382, 116);
            hp.QuadTo(394, 146, 386, 176);
            hp.LineTo(376, 162);
            hp.QuadTo(366, 126, 326, 120);
            hp.QuadTo(278, 116, 252, 144);
            hp.LineTo(242, 172);
            hp.Close();
            c.DrawPath(hp, hairP);
        }

        // 8. Eyebrows, eyes, thin rectangular glasses (#1E293B), nose, smile
        using (var eyeWhite = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            c.DrawOval(280, 176, 13, 8, eyeWhite);
            c.DrawOval(340, 176, 13, 8, eyeWhite);
        }
        using (var pupil = new SKPaint { Color = SKColor.Parse("#1E293B"), IsAntialias = true })
        {
            c.DrawCircle(281, 176, 5.5f, pupil);
            c.DrawCircle(339, 176, 5.5f, pupil);
        }
        using (var frameP = new SKPaint { Color = SKColor.Parse("#1E293B"), Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, IsAntialias = true })
        {
            c.DrawRoundRect(new SKRect(256, 160, 303, 192), 6, 6, frameP);
            c.DrawRoundRect(new SKRect(317, 160, 364, 192), 6, 6, frameP);
            c.DrawLine(303, 174, 317, 174, frameP);
            c.DrawLine(242, 172, 256, 172, frameP);
            c.DrawLine(364, 172, 378, 172, frameP);
        }
        using (var browP = new SKPaint { Color = SKColor.Parse("#231F20"), Style = SKPaintStyle.Stroke, StrokeWidth = 4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        {
            c.DrawLine(262, 150, 297, 148, browP);
            c.DrawLine(323, 148, 358, 150, browP);
        }
        using (var noseP = new SKPaint { Color = SKColor.Parse("#B5805F"), Style = SKPaintStyle.Stroke, StrokeWidth = 2.8f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        {
            c.DrawLine(310, 180, 306, 208, noseP);
            c.DrawLine(306, 208, 316, 210, noseP);
        }
        using (var mouthP = new SKPaint { Color = SKColor.Parse("#9F4A42"), Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        using (var mp = new SKPath())
        {
            mp.MoveTo(286, 226);
            mp.QuadTo(310, 240, 334, 226);
            c.DrawPath(mp, mouthP);
        }

        // 9. Foreground wooden desk (#4A2C2A) & podium lip
        FillRect(c, 0, 412, w, 68, "#4A2C2A");
        FillRect(c, 0, 412, w, 8, "#6D433E");

        // 10. Foreground studio microphone (right side)
        using (var standP = new SKPaint { Color = SKColor.Parse("#475569"), Style = SKPaintStyle.Stroke, StrokeWidth = 7f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        {
            c.DrawLine(478, 416, 466, 344, standP);
            c.DrawLine(444, 416, 512, 416, standP);
        }
        using (var micBody = new SKPaint { Color = SKColor.Parse("#64748B"), IsAntialias = true })
            c.DrawRoundRect(new SKRect(444, 294, 484, 348), 18, 18, micBody);
        using (var micTop = new SKPaint { Color = SKColor.Parse("#94A3B8"), IsAntialias = true })
            c.DrawRoundRect(new SKRect(448, 298, 480, 326), 14, 14, micTop);

        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static IReadOnlyList<SemanticRegionCheck> StudioPortraitRegions { get; } =
    [
        new("StudioBackdrop", 0.04, 0.06, 0.22, 0.45, SKColor.Parse("#F4EFE6"), 65, 0.45),
        new("StudioHalo",     0.24, 0.14, 0.36, 0.32, SKColor.Parse("#E6D5BC"), 70, 0.30),
        new("DarkHairTop",    0.40, 0.16, 0.58, 0.25, SKColor.Parse("#231F20"), 80, 0.35),
        new("FaceLightSkin",  0.39, 0.39, 0.49, 0.50, SKColor.Parse("#ECC1A1"), 80, 0.40),
        new("FaceShadowSide", 0.53, 0.36, 0.59, 0.48, SKColor.Parse("#D4A17E"), 85, 0.25),
        new("LeftEyeFrame",   0.40, 0.33, 0.48, 0.41, SKColor.Parse("#1E293B"), 95, 0.12),
        new("RightEyeFrame",  0.49, 0.33, 0.57, 0.41, SKColor.Parse("#1E293B"), 95, 0.12),
        new("BlazerLeft",     0.21, 0.67, 0.37, 0.84, SKColor.Parse("#1E293B"), 80, 0.45),
        new("WhiteShirt",     0.42, 0.64, 0.46, 0.76, SKColor.Parse("#F8FAFC"), 85, 0.22),
        new("CrimsonTie",     0.46, 0.65, 0.51, 0.83, SKColor.Parse("#B91C1C"), 95, 0.25),
        new("WoodenDesk",     0.08, 0.88, 0.92, 0.98, SKColor.Parse("#4A2C2A"), 80, 0.45),
        new("StudioMic",      0.69, 0.61, 0.76, 0.73, SKColor.Parse("#64748B"), 95, 0.20)
    ];

    public static bool IsStudioPortraitForeground(SKColor p)
    {
        if (ColorDist(p, SKColors.White) < 22) return false;
        if (ColorDist(p, SKColor.Parse("#F4EFE6")) < 45) return false;
        if (ColorDist(p, SKColor.Parse("#E6D5BC")) < 45) return false;
        return true;
    }

    public static byte[] RenderKanbanTargetRef()
    {
        const int w = 960, h = 540;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SKColor.Parse("#F1F5F9"));

        using var tf = SKFontManager.Default.MatchCharacter('中') ?? SKTypeface.Default;
        using var titleFont = new SKFont(tf, 18f) { Embolden = true };
        using var colFont = new SKFont(tf, 15f) { Embolden = true };
        using var txtPaint = new SKPaint { Color = SKColor.Parse("#0F172A"), IsAntialias = true };
        c.DrawText("TARGET KANBAN LAYOUT (Match column, vertical order, and priority dot)", 24, 34, SKTextAlign.Left, titleFont, txtPaint);

        var cols = new (string Name, (string Shape, string Color1, string Color2, string DotColor)[] Cards)[]
        {
            ("Backlog", [
                ("circle", "#F97316", "#0D9488", "#DC2626"),  // Card 5: Coral Circle + Teal Cross, Crimson dot
                ("square", "#475569", "#F43F5E", "#94A3B8")   // Card 6: Slate Square + Rose Arc, Gray dot
            ]),
            ("In Progress", [
                ("diamond", "#10B981", "#1E3A8A", "#F59E0B"), // Card 3: Emerald Diamond + Navy Ring, Amber dot
                ("triangle", "#EF4444", "#EAB308", "#DC2626") // Card 1: Red Triangle + Gold Dot, Crimson dot
            ]),
            ("Done", [
                ("star", "#9333EA", "#F59E0B", "#94A3B8"),    // Card 4: Purple Star + Amber Stripe, Gray dot
                ("hex", "#2563EB", "#06B6D4", "#F59E0B")      // Card 2: Blue Hexagon + Cyan Bar, Amber dot
            ])
        };

        for (var ci = 0; ci < 3; ci++)
        {
            var cx = 24 + ci * 310;
            DrawRoundedBox(c, cx, 56, 290, 456, 12, "#FFFFFF", "#CBD5E1");
            c.DrawText(cols[ci].Name, cx + 16, 86, SKTextAlign.Left, colFont, txtPaint);

            for (var ri = 0; ri < cols[ci].Cards.Length; ri++)
            {
                var card = cols[ci].Cards[ri];
                var cy = 108 + ri * 140;
                DrawRoundedBox(c, cx + 14, cy, 262, 120, 10, "#F8FAFC", "#94A3B8");
                DrawEmblem(c, cx + 30, cy + 20, card.Shape, card.Color1, card.Color2);
                // Priority dot at top-right of card
                using var dotPaint = new SKPaint { Color = SKColor.Parse(card.DotColor), IsAntialias = true };
                c.DrawCircle(cx + 248, cy + 28, 12, dotPaint);
                using var dotRing = new SKPaint { Color = SKColor.Parse("#0F172A"), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
                c.DrawCircle(cx + 248, cy + 28, 12, dotRing);
            }
        }

        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static byte[] RenderArchDiagramRef()
    {
        const int w = 720, h = 500;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SKColor.Parse("#F8FAFC"));

        // Subtle grid
        using (var gridP = new SKPaint { Color = SKColor.Parse("#E2E8F0"), StrokeWidth = 1 })
        {
            for (var gx = 40; gx < w; gx += 40) c.DrawLine(gx, 0, gx, h, gridP);
            for (var gy = 40; gy < h; gy += 40) c.DrawLine(0, gy, w, gy, gridP);
        }

        var nodes = new (string Label, string Color, float Cx, float Cy)[]
        {
            ("Client",  "#2563EB", 120, 130),
            ("Gateway", "#4F46E5", 360, 130),
            ("Auth",    "#D97706", 590, 130),
            ("Worker",  "#059669", 360, 355),
            ("Cache",   "#E11D48", 590, 355)
        };

        var edges = new (int From, int To, bool Curved)[]
        {
            (0, 1, false), // Client -> Gateway
            (1, 2, false), // Gateway -> Auth
            (1, 3, false), // Gateway -> Worker
            (3, 4, false), // Worker -> Cache
            (2, 4, false), // Auth -> Cache
            (4, 1, true)   // Cache -> Gateway (diagonal/curved feedback)
        };

        using var edgePaint = new SKPaint
        {
            Color = SKColor.Parse("#1E293B"),
            StrokeWidth = 3f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var arrowFill = new SKPaint { Color = SKColor.Parse("#1E293B"), IsAntialias = true };

        foreach (var (fi, ti, curved) in edges)
        {
            var a = nodes[fi];
            var b = nodes[ti];
            var dx = b.Cx - a.Cx;
            var dy = b.Cy - a.Cy;
            var len = MathF.Sqrt(dx * dx + dy * dy);
            var ux = dx / len;
            var uy = dy / len;
            var sx = a.Cx + ux * 60;
            var sy = a.Cy + uy * 30;
            var ex = b.Cx - ux * 64;
            var ey = b.Cy - uy * 34;

            if (curved)
            {
                using var path = new SKPath();
                var mx = (sx + ex) / 2f + 24f;
                var my = (sy + ey) / 2f - 24f;
                path.MoveTo(sx, sy);
                path.QuadTo(mx, my, ex, ey);
                c.DrawPath(path, edgePaint);
                DrawArrowHead(c, mx, my, ex, ey, arrowFill);
            }
            else
            {
                c.DrawLine(sx, sy, ex, ey, edgePaint);
                DrawArrowHead(c, sx, sy, ex, ey, arrowFill);
            }
        }

        using var font = new SKFont(SKTypeface.Default, 16f) { Embolden = true };
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        foreach (var (label, hex, cx, cy) in nodes)
        {
            DrawRoundedBox(c, cx - 58, cy - 28, 116, 56, 10, hex, "#0F172A");
            c.DrawText(label, cx, cy + 6, SKTextAlign.Center, font, white);
        }

        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void DrawArrowHead(SKCanvas c, float x0, float y0, float x1, float y1, SKPaint fill)
    {
        var ang = MathF.Atan2(y1 - y0, x1 - x0);
        const float sz = 12f;
        using var p = new SKPath();
        p.MoveTo(x1, y1);
        p.LineTo(x1 - sz * MathF.Cos(ang - 0.45f), y1 - sz * MathF.Sin(ang - 0.45f));
        p.LineTo(x1 - sz * MathF.Cos(ang + 0.45f), y1 - sz * MathF.Sin(ang + 0.45f));
        p.Close();
        c.DrawPath(p, fill);
    }

    private static void DrawEmblem(SKCanvas c, float x, float y, string shape, string color1, string color2)
    {
        using var p1 = new SKPaint { Color = SKColor.Parse(color1), IsAntialias = true };
        using var p2 = new SKPaint { Color = SKColor.Parse(color2), IsAntialias = true };
        using var p2Stroke = new SKPaint { Color = SKColor.Parse(color2), Style = SKPaintStyle.Stroke, StrokeWidth = 6f, IsAntialias = true };
        var cx = x + 40;
        var cy = y + 40;

        switch (shape)
        {
            case "triangle":
                using (var path = new SKPath())
                {
                    path.MoveTo(cx, y + 6);
                    path.LineTo(x + 74, y + 72);
                    path.LineTo(x + 6, y + 72);
                    path.Close();
                    c.DrawPath(path, p1);
                }
                c.DrawCircle(cx, cy + 12, 11, p2);
                break;
            case "hex":
                using (var path = new SKPath())
                {
                    for (var i = 0; i < 6; i++)
                    {
                        var a = MathF.PI / 3f * i - MathF.PI / 6f;
                        var px = cx + 34 * MathF.Cos(a);
                        var py = cy + 34 * MathF.Sin(a);
                        if (i == 0) path.MoveTo(px, py); else path.LineTo(px, py);
                    }
                    path.Close();
                    c.DrawPath(path, p1);
                }
                c.DrawRect(cx - 22, cy - 6, 44, 12, p2);
                break;
            case "diamond":
                using (var path = new SKPath())
                {
                    path.MoveTo(cx, y + 4);
                    path.LineTo(x + 76, cy);
                    path.LineTo(cx, y + 76);
                    path.LineTo(x + 4, cy);
                    path.Close();
                    c.DrawPath(path, p1);
                }
                c.DrawCircle(cx, cy, 14, p2Stroke);
                break;
            case "star":
                using (var path = new SKPath())
                {
                    for (var i = 0; i < 10; i++)
                    {
                        var r = i % 2 == 0 ? 36f : 15f;
                        var a = -MathF.PI / 2f + i * MathF.PI / 5f;
                        var px = cx + r * MathF.Cos(a);
                        var py = cy + r * MathF.Sin(a);
                        if (i == 0) path.MoveTo(px, py); else path.LineTo(px, py);
                    }
                    path.Close();
                    c.DrawPath(path, p1);
                }
                c.DrawRect(x + 8, cy + 16, 64, 10, p2);
                break;
            case "circle":
                c.DrawCircle(cx, cy, 34, p1);
                c.DrawLine(cx - 16, cy, cx + 16, cy, p2Stroke);
                c.DrawLine(cx, cy - 16, cx, cy + 16, p2Stroke);
                break;
            case "square":
                c.DrawRoundRect(x + 8, y + 8, 64, 64, 8, 8, p1);
                using (var arc = new SKPath())
                {
                    arc.AddArc(new SKRect(cx - 20, cy - 20, cx + 20, cy + 20), 200, 140);
                    c.DrawPath(arc, p2Stroke);
                }
                break;
        }
    }

    private static void DrawWave(SKCanvas c, float x0, float y0, float x1, float y1, float amp, SKPaint p)
    {
        using var path = new SKPath();
        var mx1 = x0 + (x1 - x0) * 0.25f;
        var mx2 = x0 + (x1 - x0) * 0.5f;
        var mx3 = x0 + (x1 - x0) * 0.75f;
        path.MoveTo(x0, y0);
        path.QuadTo(mx1, y0 + amp, mx2, y0);
        path.QuadTo(mx3, y1 - amp, x1, y1);
        c.DrawPath(path, p);
    }

    private static void DrawGull(SKCanvas c, float cx, float cy, float span, SKPaint p)
    {
        using var path = new SKPath();
        path.MoveTo(cx - span, cy - 2);
        path.QuadTo(cx - span * 0.5f, cy - 10, cx, cy + 3);
        path.QuadTo(cx + span * 0.5f, cy - 10, cx + span, cy - 2);
        c.DrawPath(path, p);
    }

    private static void FillRect(SKCanvas c, float x, float y, float w, float h, string hex)
    {
        using var p = new SKPaint { Color = SKColor.Parse(hex), Style = SKPaintStyle.Fill };
        c.DrawRect(x, y, w, h, p);
    }

    private static void DrawRoundedBox(SKCanvas c, float x, float y, float w, float h, float r, string fillHex, string strokeHex)
    {
        using var fp = new SKPaint { Color = SKColor.Parse(fillHex), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var sp = new SKPaint { Color = SKColor.Parse(strokeHex), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
        var rect = new SKRect(x, y, x + w, y + h);
        c.DrawRoundRect(rect, r, r, fp);
        c.DrawRoundRect(rect, r, r, sp);
    }

    private static double ColorDist(SKColor a, SKColor b)
    {
        var dr = a.Red - b.Red;
        var dg = a.Green - b.Green;
        var db = a.Blue - b.Blue;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }
}
