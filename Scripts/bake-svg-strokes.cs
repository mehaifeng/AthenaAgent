#:package SkiaSharp@4.150.1
#:package SkiaSharp.NativeAssets.Linux@4.150.1
#:property EnforceCodeStyleInBuild=false
#:property EnableNETAnalyzers=false
#:property TreatWarningsAsErrors=false
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using SkiaSharp;

// Bakes stroke-based 16x16 SVG primitives into unified, nonzero-fill SVG path data
// on the native 16x16 canvas using Skia's exact native stroke expander and PathOps Union.
// Invoked by Scripts/generate-gnome-icons.py via stdin/stdout JSON.

const float Scale = 1f;
const float ResScale = 4f;

static SKPath BakeIcon(JsonElement iconEl)
{
    var name = iconEl.GetProperty("name").GetString()!;
    SKPath? combined = null;

    try
    {
        void UnionInto(SKPath part)
        {
            if (part.IsEmpty)
                return;

            using var simplified = new SKPath();
            var clean = part.Simplify(simplified) ? simplified : part;

            if (combined is null)
            {
                combined = new SKPath(clean);
                return;
            }

            var merged = new SKPath();
            if (combined.Op(clean, SKPathOp.Union, merged))
            {
                combined.Dispose();
                combined = merged;
            }
            else
            {
                merged.Dispose();
                using var fb = new SKPathBuilder();
                fb.AddPath(combined);
                fb.AddPath(clean);
                var fallback = fb.Detach();
                combined.Dispose();
                combined = fallback;
            }
        }

        foreach (var sh in iconEl.GetProperty("shapes").EnumerateArray())
        {
            var kind = sh.GetProperty("kind").GetString()!;
            using var rawBuilder = new SKPathBuilder();

            switch (kind)
            {
                case "path":
                {
                    var d = sh.GetProperty("d").GetString() ?? "";
                    using var parsed = SKPath.ParseSvgPathData(d)
                        ?? throw new InvalidOperationException($"{name}: failed to parse SVG path: {d}");
                    using var scaled = new SKPath(parsed);
                    scaled.Transform(SKMatrix.CreateScale(Scale, Scale));
                    rawBuilder.AddPath(scaled);
                    break;
                }
                case "circle":
                {
                    float cx = sh.GetProperty("cx").GetSingle() * Scale;
                    float cy = sh.GetProperty("cy").GetSingle() * Scale;
                    float r = sh.GetProperty("r").GetSingle() * Scale;
                    rawBuilder.AddCircle(cx, cy, r);
                    break;
                }
                case "rect":
                {
                    float x = sh.GetProperty("x").GetSingle() * Scale;
                    float y = sh.GetProperty("y").GetSingle() * Scale;
                    float w = sh.GetProperty("w").GetSingle() * Scale;
                    float h = sh.GetProperty("h").GetSingle() * Scale;
                    float rx = sh.GetProperty("rx").GetSingle() * Scale;
                    float ry = sh.GetProperty("ry").GetSingle() * Scale;
                    var rect = new SKRect(x, y, x + w, y + h);
                    if (rx > 0 || ry > 0)
                        rawBuilder.AddRoundRect(rect, rx, ry);
                    else
                        rawBuilder.AddRect(rect);
                    break;
                }
                case "ellipse":
                {
                    float cx = sh.GetProperty("cx").GetSingle() * Scale;
                    float cy = sh.GetProperty("cy").GetSingle() * Scale;
                    float rx = sh.GetProperty("rx").GetSingle() * Scale;
                    float ry = sh.GetProperty("ry").GetSingle() * Scale;
                    rawBuilder.AddOval(new SKRect(cx - rx, cy - ry, cx + rx, cy + ry));
                    break;
                }
                case "line":
                {
                    rawBuilder.MoveTo(sh.GetProperty("x1").GetSingle() * Scale, sh.GetProperty("y1").GetSingle() * Scale);
                    rawBuilder.LineTo(sh.GetProperty("x2").GetSingle() * Scale, sh.GetProperty("y2").GetSingle() * Scale);
                    break;
                }
                case "polygon":
                case "polyline":
                {
                    var ptsEl = sh.GetProperty("points");
                    int count = ptsEl.GetArrayLength() / 2;
                    var pts = new SKPoint[count];
                    for (int i = 0; i < count; i++)
                    {
                        pts[i] = new SKPoint(
                            ptsEl[i * 2].GetSingle() * Scale,
                            ptsEl[i * 2 + 1].GetSingle() * Scale);
                    }
                    rawBuilder.AddPoly(pts, kind == "polygon");
                    break;
                }
                default:
                    throw new InvalidOperationException($"{name}: unsupported shape kind '{kind}'");
            }

            using var rawPath = rawBuilder.Detach();

            bool hasFill = sh.GetProperty("fill").GetBoolean();
            bool hasStroke = sh.GetProperty("stroke").GetBoolean();

            if (hasFill)
            {
                var fillRule = sh.GetProperty("fillRule").GetString();
                rawPath.FillType = fillRule == "evenodd" ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
                UnionInto(rawPath);
            }

            if (hasStroke)
            {
                float sw = sh.GetProperty("strokeWidth").GetSingle() * Scale;
                var capStr = sh.GetProperty("cap").GetString() ?? "butt";
                var joinStr = sh.GetProperty("join").GetString() ?? "miter";
                float miter = sh.GetProperty("miter").GetSingle();

                var cap = capStr switch
                {
                    "round" => SKStrokeCap.Round,
                    "square" => SKStrokeCap.Square,
                    _ => SKStrokeCap.Butt,
                };
                var join = joinStr switch
                {
                    "round" => SKStrokeJoin.Round,
                    "bevel" => SKStrokeJoin.Bevel,
                    _ => SKStrokeJoin.Miter,
                };

                using var paint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = sw,
                    StrokeCap = cap,
                    StrokeJoin = join,
                    StrokeMiter = miter,
                };

                using var strokedBuilder = new SKPathBuilder();
                if (!paint.GetFillPath(rawPath, strokedBuilder, ResScale))
                    throw new InvalidOperationException($"{name}: GetFillPath failed for {kind}");
                using var stroked = strokedBuilder.Detach();
                UnionInto(stroked);
            }
        }

        if (combined is null || combined.IsEmpty)
            throw new InvalidOperationException($"{name}: produced empty geometry");

        var finalSimplified = new SKPath();
        if (combined.Simplify(finalSimplified))
        {
            combined.Dispose();
            combined = null;
            return finalSimplified;
        }

        finalSimplified.Dispose();
        var result = combined;
        combined = null;
        return result;
    }
    catch
    {
        combined?.Dispose();
        throw;
    }
}

var inputJson = Console.In.ReadToEnd();
using var doc = JsonDocument.Parse(inputJson);

using var buffer = new MemoryStream();
using (var writer = new Utf8JsonWriter(buffer))
{
    writer.WriteStartArray();

    foreach (var iconEl in doc.RootElement.EnumerateArray())
    {
        var name = iconEl.GetProperty("name").GetString()!;
        using var outPath = BakeIcon(iconEl);
        var bounds = outPath.TightBounds;
        var svgD = outPath.ToSvgPathData();

        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("d", svgD);
        writer.WriteNumber("left", Math.Round(bounds.Left, 2));
        writer.WriteNumber("top", Math.Round(bounds.Top, 2));
        writer.WriteNumber("right", Math.Round(bounds.Right, 2));
        writer.WriteNumber("bottom", Math.Round(bounds.Bottom, 2));
        writer.WriteEndObject();
    }

    writer.WriteEndArray();
}

Console.Write(Encoding.UTF8.GetString(buffer.ToArray()));
