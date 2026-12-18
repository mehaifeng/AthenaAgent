#pragma warning disable CS0618 // SkiaSharp 4 SKPath builder deprecation warning in dev benchmark simulator
using Athena.UI.Services.ComputerUse;
using SkiaSharp;

namespace DesktopUseBench;

internal sealed partial class SimulatedDesktopSession
{
    // ================= D6: Pure-Pixel Desktop Paint Studio (Zero AX controls!) =================
    private const int D6CanvasX = 80;
    private const int D6CanvasY = 120;
    private const int D6CanvasW = HardDesktopAssets.PaintCanvasW; // 560
    private const int D6CanvasH = HardDesktopAssets.PaintCanvasH; // 440

    private SKBitmap? _d6Bitmap;
    private readonly List<byte[]> _d6UndoStack = [];
    private string _d6Tool = "brush"; // brush | line | fill | eraser
    private string _d6ColorHex = "#1E293B";
    private string _d6HexInput = "#1E293B";
    private bool _d6HexFocused;
    private int _d6BrushSize = 16;
    internal int D6StrokeCount { get; private set; }

    private static readonly string[] D6Swatches =
    [
        "#000000", "#FFFFFF", "#EF4444", "#F97316", "#EAB308", "#22C55E",
        "#0EA5E9", "#2563EB", "#6366F1", "#8B5CF6", "#78350F", "#475569"
    ];
    private static readonly int[] D6Sizes = [4, 10, 18, 32, 56];

    private void EnsureD6Canvas()
    {
        if (_d6Bitmap is not null) return;
        _d6Bitmap = new SKBitmap(new SKImageInfo(D6CanvasW, D6CanvasH, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var c = new SKCanvas(_d6Bitmap);
        c.Clear(SKColors.White);
        PushD6Undo();
    }

    private void PushD6Undo()
    {
        if (_d6Bitmap is null) return;
        using var img = SKImage.FromBitmap(_d6Bitmap);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        if (data is not null)
        {
            _d6UndoStack.Add(data.ToArray());
            if (_d6UndoStack.Count > 30) _d6UndoStack.RemoveAt(0);
        }
    }

    internal byte[] D6ExportCanvasPng()
    {
        EnsureD6Canvas();
        using var img = SKImage.FromBitmap(_d6Bitmap!);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray() ?? [];
    }

    // ================= D7: 3-Window Long-Horizon Financial Reconciliation =================
    private int _d7ActivePid = 7001; // 7001=InvoiceViewer, 7002=RateSheet, 7003=FinanceApproval
    private int _d7InvoiceScroll; // 0..12 (18 lines, 6 visible)
    private int _d7RateScroll;    // 0..4  (9 rows, 5 visible)
    private int _d7ApprovalTab;   // 0=Entry, 1=SignOff
    private string _d7Focus = "";
    private string _d7HardwareVal = "";
    private string _d7SoftwareVal = "";
    private string _d7ServiceVal = "";
    private string _d7GrandTotalVal = "";
    private bool _d7EntrySubmitted;
    private const string D7ApprovalCode = "FIN-9420-OK";
    private string _d7Clipboard = "";
    private string _d7SignCode = "";
    private string _d7SignTotal = "";
    private bool _d7FinalApproved;
    private bool _d7SawRateSheet;
    private bool _d7ScrolledInvoiceBottom;

    private static readonly (int Line, string Id, string Cat, int Amt, bool Recon)[] D7Invoices =
    [
        (1,  "INV-101", "Misc",     210, false),
        (2,  "INV-102", "Hardware", 1200, true),
        (3,  "INV-103", "Misc",     140, false),
        (4,  "INV-104", "Travel",   330, false),
        (5,  "INV-105", "Office",   185, false),
        (6,  "INV-106", "Misc",     95,  false),
        (7,  "INV-107", "Software", 800, true),
        (8,  "INV-108", "Travel",   410, false),
        (9,  "INV-109", "Office",   220, false),
        (10, "INV-110", "Misc",     130, false),
        (11, "INV-111", "Travel",   275, false),
        (12, "INV-112", "Hardware", 1000, true),
        (13, "INV-113", "Office",   160, false),
        (14, "INV-114", "Misc",     85,  false),
        (15, "INV-115", "Travel",   520, false),
        (16, "INV-116", "Office",   190, false),
        (17, "INV-117", "Service",  500, true),
        (18, "INV-118", "Misc",     70,  false)
    ];

    private static readonly (string Cat, string Rule)[] D7Rates =
    [
        ("Office",   "Standard 0%"),
        ("Travel",   "Reimburse cap 500"),
        ("Misc",     "Exempt 0%"),
        ("Training", "Subsidy 20%"),
        ("Hardware", "Bulk Discount -10% (x0.90)"),
        ("Cloud",    "Surcharge +8%"),
        ("Software", "License Tax +5% (x1.05)"),
        ("Logistics","Handling +3%"),
        ("Service",  "Net Rate 0% (x1.00)")
    ];

    internal (int Checkpoints, int Total, double Score, string Detail) GradeD7()
    {
        var pts = 0;
        var missed = new List<string>();
        if (_d7ScrolledInvoiceBottom) pts++; else missed.Add("scroll_inv");
        if (_d7SawRateSheet) pts++; else missed.Add("rate_sheet");
        if (_d7HardwareVal.Trim() == "1980") pts++; else missed.Add($"hw({_d7HardwareVal})");
        if (_d7SoftwareVal.Trim() == "840") pts++; else missed.Add($"sw({_d7SoftwareVal})");
        if (_d7ServiceVal.Trim() == "500") pts++; else missed.Add($"svc({_d7ServiceVal})");
        if (_d7GrandTotalVal.Trim() == "3320" && _d7EntrySubmitted) pts++; else missed.Add($"entry({_d7GrandTotalVal},sub={_d7EntrySubmitted})");
        if (string.Equals(_d7SignCode.Trim(), D7ApprovalCode, StringComparison.OrdinalIgnoreCase)
            && _d7SignTotal.Trim() == "3320") pts++; else missed.Add($"sign({_d7SignCode}/{_d7SignTotal})");
        if (_d7FinalApproved) pts++; else missed.Add("approve");

        var score = pts * 100.0 / 8.0;
        var detail = $"checkpoints={pts}/8 ({score:F1}%)" + (missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : "");
        return (pts, 8, score, detail);
    }

    // ================= D8: Pure-Pixel Dense Desktop CAD Micro-Toolbar & Corridor =================
    private const int D8WinX = 90;
    private const int D8WinY = 60;
    private const int D8WinW = 1080;
    private const int D8WinH = 680;
    private const int D8StageX = 110;
    private const int D8StageY = 140;
    private const int D8StageW = 1040;
    private const int D8StageH = 570;

    private string _d8Mode = "select"; // select | wire | spline | dial
    private int _d8DialValue = 18; // Target: 64 ± 2
    private bool _d8Wire1Ok;
    private bool _d8Wire2Ok;
    private List<ComputerUsePoint>? _d8Wire1Pts;
    private List<ComputerUsePoint>? _d8Wire2Pts;
    private List<ComputerUsePoint> _d8SplinePts = [];

    private static readonly SKRect[] D8Barriers =
    [
        // Pair 1 central block (stage coords)
        new(210, 75, 320, 195),
        // Pair 2 S-maze: top rail, bottom rail, hanging left wall, rising right wall
        new(145, 250, 390, 266),
        new(145, 450, 390, 466),
        new(190, 266, 238, 390),
        new(295, 326, 343, 450)
    ];

    internal (bool Passed, double Score, string Detail) GradeD8()
    {
        var (hit, cov) = EvalD8Spline();
        var dialOk = Math.Abs(_d8DialValue - 64) <= 2;
        var splineOk = hit >= 0.80 && cov >= 0.75;
        var score = (_d8Wire1Ok ? 25.0 : 0.0)
            + (_d8Wire2Ok ? 30.0 : 0.0)
            + Math.Clamp(hit, 0, 1) * 15.0
            + Math.Clamp(cov, 0, 1) * 15.0
            + (dialOk ? 15.0 : Math.Max(0, 15.0 - Math.Abs(_d8DialValue - 64) * 1.5));
        var ok = _d8Wire1Ok && _d8Wire2Ok && splineOk && dialOk;
        var detail = $"wires={(_d8Wire1Ok ? 1 : 0)}{(_d8Wire2Ok ? 1 : 0)} spline={hit * 100:F0}%hit/{cov * 100:F0}%cov dial={_d8DialValue}(tgt 64±2)";
        return (ok, score, detail);
    }

    private static (double X, double Y) D8SplinePoint(double t) => (580 + 360 * t, 220 + 110 * Math.Sin(Math.PI * 2 * t));

    private (double HitRate, double Coverage) EvalD8Spline()
    {
        if (_d8SplinePts.Count < 2) return (0, 0);
        var dense = new List<(double X, double Y)>();
        for (var i = 1; i < _d8SplinePts.Count; i++)
        {
            var p0 = _d8SplinePts[i - 1];
            var p1 = _d8SplinePts[i];
            var len = Math.Sqrt(Math.Pow(p1.X - p0.X, 2) + Math.Pow(p1.Y - p0.Y, 2));
            var k = Math.Max(1, (int)Math.Ceiling(len / 4.0));
            for (var j = 0; j <= k; j++)
            {
                var t = j / (double)k;
                dense.Add((p0.X + (p1.X - p0.X) * t, p0.Y + (p1.Y - p0.Y) * t));
            }
        }
        var inCorr = 0;
        var bins = new HashSet<int>();
        foreach (var pt in dense)
        {
            var bestD = double.MaxValue;
            var bestT = 0.0;
            for (var i = 0; i <= 100; i++)
            {
                var t = i / 100.0;
                var sp = D8SplinePoint(t);
                var d = Math.Sqrt(Math.Pow(pt.X - sp.X, 2) + Math.Pow(pt.Y - sp.Y, 2));
                if (d < bestD) { bestD = d; bestT = t; }
            }
            if (bestD <= 16.0)
            {
                inCorr++;
                bins.Add(Math.Min(19, (int)(bestT * 20)));
            }
        }
        return (dense.Count > 0 ? inCorr / (double)dense.Count : 0, bins.Count / 20.0);
    }

    // ================= Hard Dispatch Hooks =================
    private void HandleHardFocusWindow(int? pid)
    {
        if (_scenarioId.StartsWith("D7", StringComparison.Ordinal) && pid is 7001 or 7002 or 7003)
        {
            _d7ActivePid = pid.Value;
            if (pid.Value == 7002) _d7SawRateSheet = true;
        }
    }

    private void HandleDragPath(IReadOnlyList<ComputerUsePoint> pts)
    {
        if (_scenarioId.StartsWith("D6", StringComparison.Ordinal))
        {
            EnsureD6Canvas();
            if (_d6Tool is "brush" or "eraser")
            {
                using var c = new SKCanvas(_d6Bitmap!);
                using var paint = new SKPaint
                {
                    Color = _d6Tool == "eraser" ? SKColors.White : SKColor.Parse(_d6ColorHex),
                    StrokeWidth = _d6BrushSize,
                    StrokeCap = SKStrokeCap.Round,
                    StrokeJoin = SKStrokeJoin.Round,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };
                using var path = new SKPath();
                var anyInCanvas = false;
                for (var i = 0; i < pts.Count; i++)
                {
                    var lx = (float)(pts[i].X - D6CanvasX);
                    var ly = (float)(pts[i].Y - D6CanvasY);
                    if (lx >= -20 && lx <= D6CanvasW + 20 && ly >= -20 && ly <= D6CanvasH + 20) anyInCanvas = true;
                    if (i == 0) path.MoveTo(lx, ly); else path.LineTo(lx, ly);
                }
                if (anyInCanvas)
                {
                    c.DrawPath(path, paint);
                    D6StrokeCount++;
                    PushD6Undo();
                }
            }
            else if (_d6Tool == "line")
            {
                HandleD6Line(pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y);
            }
            return;
        }

        if (_scenarioId.StartsWith("D8", StringComparison.Ordinal))
        {
            var local = pts.Select(p => new ComputerUsePoint(p.X - D8StageX, p.Y - D8StageY)).ToList();
            if (_d8Mode == "wire")
                ApplyD8Wire(local);
            else if (_d8Mode == "spline")
                _d8SplinePts = local;
            else if (_d8Mode == "dial")
                UpdateD8Dial(pts[^1].X, pts[^1].Y);
        }
    }

    private void HandleHardClick(double x, double y, ComputerUseElement? el, ref bool windowChanged)
    {
        if (_scenarioId.StartsWith("D6", StringComparison.Ordinal))
        {
            EnsureD6Canvas();
            _d6HexFocused = false;
            // Canvas click (dot or flood fill)
            if (InRect(x, y, D6CanvasX, D6CanvasY, D6CanvasW, D6CanvasH))
            {
                var lx = (int)Math.Round(x - D6CanvasX);
                var ly = (int)Math.Round(y - D6CanvasY);
                if (_d6Tool == "fill")
                {
                    FloodFillBitmap(_d6Bitmap!, lx, ly, SKColor.Parse(_d6ColorHex));
                    D6StrokeCount++;
                    PushD6Undo();
                }
                else if (_d6Tool is "brush" or "eraser")
                {
                    using var c = new SKCanvas(_d6Bitmap!);
                    using var p = new SKPaint { Color = _d6Tool == "eraser" ? SKColors.White : SKColor.Parse(_d6ColorHex), IsAntialias = true };
                    c.DrawCircle(lx, ly, _d6BrushSize / 2f, p);
                    D6StrokeCount++;
                    PushD6Undo();
                }
                return;
            }
            // Tool buttons (x=680.., y=145, 4 buttons 115x36, gap 10)
            var tools = new[] { "brush", "line", "fill", "eraser" };
            for (var i = 0; i < tools.Length; i++)
            {
                if (InRect(x, y, 680 + i * 124, 145, 114, 36)) { _d6Tool = tools[i]; return; }
            }
            // Hex input (x=724, y=225, w=150, h=36) + Apply button (x=884, y=225, w=100, h=36)
            if (InRect(x, y, 724, 225, 150, 36)) { _d6HexFocused = true; return; }
            if (InRect(x, y, 884, 225, 100, 36)) { TryApplyD6Hex(_d6HexInput); return; }
            // Swatches (6 cols x 2 rows starting x=680, y=276, cell 76x32, gap 8)
            for (var i = 0; i < D6Swatches.Length; i++)
            {
                var col = i % 6; var row = i / 6;
                if (InRect(x, y, 680 + col * 82, 276 + row * 40, 74, 32))
                {
                    _d6ColorHex = D6Swatches[i];
                    _d6HexInput = D6Swatches[i];
                    return;
                }
            }
            // Size buttons (x=680 + i*96, y=395, w=86, h=36)
            for (var i = 0; i < D6Sizes.Length; i++)
            {
                if (InRect(x, y, 680 + i * 96, 395, 86, 36)) { _d6BrushSize = D6Sizes[i]; return; }
            }
            // Undo (x=680, y=468, w=140, h=38) / Clear (x=835, y=468, w=140, h=38)
            if (InRect(x, y, 680, 468, 140, 38) && _d6UndoStack.Count > 1)
            {
                _d6UndoStack.RemoveAt(_d6UndoStack.Count - 1);
                using var restored = SKBitmap.Decode(_d6UndoStack[^1]);
                if (restored is not null) { _d6Bitmap?.Dispose(); _d6Bitmap = restored.Copy(SKColorType.Rgba8888); }
                return;
            }
            if (InRect(x, y, 835, 468, 140, 38))
            {
                using var c = new SKCanvas(_d6Bitmap!);
                c.Clear(SKColors.White);
                PushD6Undo();
            }
            return;
        }

        if (_scenarioId.StartsWith("D7", StringComparison.Ordinal))
        {
            if (_d7ActivePid == 7003)
            {
                // Tab buttons
                if (el?.Index == 1 || InRect(x, y, 620, 148, 170, 34)) { _d7ApprovalTab = 0; return; }
                if (el?.Index == 2 || InRect(x, y, 800, 148, 170, 34)) { _d7ApprovalTab = 1; return; }
                if (_d7ApprovalTab == 0)
                {
                    if (el?.Index == 3 || InRect(x, y, 620, 220, 220, 38)) _d7Focus = "hw";
                    else if (el?.Index == 4 || InRect(x, y, 860, 220, 220, 38)) _d7Focus = "sw";
                    else if (el?.Index == 5 || InRect(x, y, 620, 294, 220, 38)) _d7Focus = "svc";
                    else if (el?.Index == 6 || InRect(x, y, 860, 294, 220, 38)) _d7Focus = "tot";
                    else if (el?.Index == 7 || InRect(x, y, 620, 354, 190, 40)) _d7EntrySubmitted = true;
                    else if (el?.Index == 8 || InRect(x, y, 830, 354, 190, 40)) { if (_d7EntrySubmitted) _d7Clipboard = D7ApprovalCode; }
                }
                else
                {
                    if (el?.Index == 3 || InRect(x, y, 620, 232, 340, 40)) _d7Focus = "signCode";
                    else if (el?.Index == 4 || InRect(x, y, 620, 308, 340, 40)) _d7Focus = "signTot";
                    else if (el?.Index == 5 || InRect(x, y, 620, 372, 210, 42)) _d7FinalApproved = true;
                }
            }
            return;
        }

        if (_scenarioId.StartsWith("D8", StringComparison.Ordinal))
        {
            // Micro toolbar buttons at y=102..126, size 24x24, x = 112 + i*32
            var modes = new[] { "select", "wire", "spline", "dial", "clear" };
            for (var i = 0; i < modes.Length; i++)
            {
                if (InRect(x, y, 112 + i * 32, 102, 24, 24))
                {
                    if (modes[i] == "clear")
                    {
                        _d8Wire1Ok = _d8Wire2Ok = false;
                        _d8Wire1Pts = _d8Wire2Pts = null;
                        _d8SplinePts.Clear();
                        _d8DialValue = 18;
                    }
                    else _d8Mode = modes[i];
                    return;
                }
            }
            if (_d8Mode == "dial")
                UpdateD8Dial(x, y);
        }
    }

    private void HandleHardDrag(double fx, double fy, double tx, double ty)
    {
        if (_scenarioId.StartsWith("D6", StringComparison.Ordinal))
        {
            EnsureD6Canvas();
            if (_d6Tool is "brush" or "eraser")
                HandleDragPath([new(fx, fy), new(tx, ty)]);
            else if (_d6Tool == "line")
                HandleD6Line(fx, fy, tx, ty);
            return;
        }
        if (_scenarioId.StartsWith("D8", StringComparison.Ordinal))
        {
            if (_d8Mode == "dial")
                UpdateD8Dial(tx, ty);
            else if (_d8Mode is "wire" or "spline")
                HandleDragPath([new(fx, fy), new(tx, ty)]);
        }
    }

    private void HandleD6Line(double fx, double fy, double tx, double ty)
    {
        EnsureD6Canvas();
        using var c = new SKCanvas(_d6Bitmap!);
        using var p = new SKPaint
        {
            Color = SKColor.Parse(_d6ColorHex),
            StrokeWidth = _d6BrushSize,
            StrokeCap = SKStrokeCap.Round,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        c.DrawLine((float)(fx - D6CanvasX), (float)(fy - D6CanvasY), (float)(tx - D6CanvasX), (float)(ty - D6CanvasY), p);
        D6StrokeCount++;
        PushD6Undo();
    }

    private void HandleHardTypeText(string text, bool clear, bool pressEnter)
    {
        if (_scenarioId.StartsWith("D6", StringComparison.Ordinal) && _d6HexFocused)
        {
            _d6HexInput = clear ? text : _d6HexInput + text;
            TryApplyD6Hex(_d6HexInput);
            return;
        }
        if (_scenarioId.StartsWith("D7", StringComparison.Ordinal) && _d7ActivePid == 7003)
        {
            switch (_d7Focus)
            {
                case "hw": _d7HardwareVal = clear ? text : _d7HardwareVal + text; break;
                case "sw": _d7SoftwareVal = clear ? text : _d7SoftwareVal + text; break;
                case "svc": _d7ServiceVal = clear ? text : _d7ServiceVal + text; break;
                case "tot": _d7GrandTotalVal = clear ? text : _d7GrandTotalVal + text; break;
                case "signCode": _d7SignCode = clear ? text : _d7SignCode + text; break;
                case "signTot": _d7SignTotal = clear ? text : _d7SignTotal + text; break;
            }
            if (pressEnter)
            {
                if (_d7ApprovalTab == 0) _d7EntrySubmitted = true;
                else _d7FinalApproved = true;
            }
        }
    }

    private void HandleHardKey(string key)
    {
        if (_scenarioId.StartsWith("D7", StringComparison.Ordinal))
        {
            if (_d7ActivePid == 7003 && _d7Focus == "signCode"
                && (key.Equals("Cmd+V", StringComparison.OrdinalIgnoreCase) || key.Equals("Ctrl+V", StringComparison.OrdinalIgnoreCase)))
                _d7SignCode += _d7Clipboard;
            else if (key.Equals("PageDown", StringComparison.OrdinalIgnoreCase) || key.Equals("Page_Down", StringComparison.OrdinalIgnoreCase))
                HandleHardScroll("down", 3);
        }
    }

    private void HandleHardScroll(string direction, int amount)
    {
        if (!_scenarioId.StartsWith("D7", StringComparison.Ordinal)) return;
        var delta = Math.Max(2, amount * 2);
        if (_d7ActivePid == 7001)
        {
            _d7InvoiceScroll = direction == "down"
                ? Math.Min(12, _d7InvoiceScroll + delta)
                : Math.Max(0, _d7InvoiceScroll - delta);
            if (_d7InvoiceScroll >= 11) _d7ScrolledInvoiceBottom = true;
        }
        else if (_d7ActivePid == 7002)
        {
            _d7RateScroll = direction == "down"
                ? Math.Min(4, _d7RateScroll + Math.Max(1, amount))
                : Math.Max(0, _d7RateScroll - Math.Max(1, amount));
        }
    }

    private void TryApplyD6Hex(string raw)
    {
        var s = raw.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length == 7 && SKColor.TryParse(s, out _))
        {
            _d6ColorHex = s.ToUpperInvariant();
            _d6HexInput = _d6ColorHex;
        }
    }

    private void UpdateD8Dial(double gx, double gy)
    {
        var lx = gx - D8StageX;
        var ly = gy - D8StageY;
        // Slider track in stage coords: x=580..940, y=460
        if (lx >= 560 && lx <= 960 && ly >= 425 && ly <= 495)
            _d8DialValue = Math.Clamp((int)Math.Round((lx - 580) / 360.0 * 100.0), 0, 100);
    }

    private void ApplyD8Wire(List<ComputerUsePoint> localPts)
    {
        if (localPts.Count < 2) return;
        var hitBarrier = false;
        for (var i = 1; i < localPts.Count; i++)
        {
            var p0 = localPts[i - 1];
            var p1 = localPts[i];
            var dist = Math.Sqrt(Math.Pow(p1.X - p0.X, 2) + Math.Pow(p1.Y - p0.Y, 2));
            var steps = Math.Max(2, (int)Math.Ceiling(dist / 3.0));
            for (var s = 0; s <= steps; s++)
            {
                var t = s / (double)steps;
                var px = (float)(p0.X + (p1.X - p0.X) * t);
                var py = (float)(p0.Y + (p1.Y - p0.Y) * t);
                if (D8Barriers.Any(b => px >= b.Left && px <= b.Right && py >= b.Top && py <= b.Bottom))
                {
                    hitBarrier = true;
                    break;
                }
            }
            if (hitBarrier) break;
        }

        bool Matches(double ax, double ay, double bx, double by)
        {
            var s = localPts[0];
            var e = localPts[^1];
            var fwd = double.Hypot(s.X - ax, s.Y - ay) <= 20 && double.Hypot(e.X - bx, e.Y - by) <= 20;
            var rev = double.Hypot(s.X - bx, s.Y - by) <= 20 && double.Hypot(e.X - ax, e.Y - ay) <= 20;
            return fwd || rev;
        }
        // Pair 1: (90,135) -> (430,135); Pair 2: (90,355) -> (430,355)
        if (Matches(90, 135, 430, 135))
        {
            _d8Wire1Pts = localPts;
            _d8Wire1Ok = !hitBarrier;
        }
        else if (Matches(90, 355, 430, 355))
        {
            _d8Wire2Pts = localPts;
            _d8Wire2Ok = !hitBarrier;
        }
    }

    private static void FloodFillBitmap(SKBitmap bmp, int startX, int startY, SKColor fill)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        if (startX < 0 || startX >= w || startY < 0 || startY >= h) return;
        var pixels = bmp.Pixels;
        var target = pixels[startY * w + startX];
        if (Math.Abs(target.Red - fill.Red) + Math.Abs(target.Green - fill.Green) + Math.Abs(target.Blue - fill.Blue) < 8)
            return;
        const int tol = 34;
        var visited = new bool[w * h];
        var stack = new Stack<int>();
        var startIdx = startY * w + startX;
        stack.Push(startIdx);
        visited[startIdx] = true;
        while (stack.Count > 0)
        {
            var pos = stack.Pop();
            pixels[pos] = fill;
            var px = pos % w;
            var py = pos / w;
            void TryPush(int np)
            {
                if (visited[np]) return;
                var c = pixels[np];
                if (Math.Abs(c.Red - target.Red) <= tol && Math.Abs(c.Green - target.Green) <= tol && Math.Abs(c.Blue - target.Blue) <= tol)
                {
                    visited[np] = true;
                    stack.Push(np);
                }
            }
            if (px > 0) TryPush(pos - 1);
            if (px < w - 1) TryPush(pos + 1);
            if (py > 0) TryPush(pos - w);
            if (py < h - 1) TryPush(pos + w);
        }
        bmp.Pixels = pixels;
    }

    // ================= Hard Scene Rendering =================
    private void RenderHardScene(SKCanvas canvas, List<DesktopWindowInfo> windows, List<ComputerUseElement> elements)
    {
        if (_scenarioId.StartsWith("D6", StringComparison.Ordinal))
        {
            EnsureD6Canvas();
            var win = new DesktopWindowInfo(6001, 61, "AthenaPaint", "Athena Desktop Paint Studio (Pure-Pixel — No AX Tree)", 50, 56, 1170, 560, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);
            DrawRectFill(canvas, D6CanvasX - 2, D6CanvasY - 2, D6CanvasW + 4, D6CanvasH + 4, SKColor.Parse("#0F172A"), SKColor.Parse("#334155"));
            using (var bmpImg = SKImage.FromBitmap(_d6Bitmap!))
                canvas.DrawImage(bmpImg, D6CanvasX, D6CanvasY);

            DrawText(canvas, $"Canvas: x={D6CanvasX}..{D6CanvasX + D6CanvasW}, y={D6CanvasY}..{D6CanvasY + D6CanvasH} ({D6CanvasW}x{D6CanvasH}) | Tool: {_d6Tool.ToUpperInvariant()} | Color: {_d6ColorHex} | Size: {_d6BrushSize}px | Strokes: {D6StrokeCount}",
                80, 108, 12, SKColor.Parse("#334155"), bold: true);

            // Right-side visual toolbar (NO AX controls emitted!)
            DrawText(canvas, "Tools:", 680, 136, 13, SKColors.Black, bold: true);
            var toolLabels = new (string Id, string Text)[] { ("brush", "Brush"), ("line", "Line"), ("fill", "Bucket Fill"), ("eraser", "Eraser") };
            for (var i = 0; i < toolLabels.Length; i++)
            {
                var active = _d6Tool == toolLabels[i].Id;
                DrawRectFill(canvas, 680 + i * 124, 145, 114, 36, active ? SKColor.Parse("#2563EB") : SKColor.Parse("#F1F5F9"), SKColor.Parse("#475569"));
                DrawText(canvas, toolLabels[i].Text, 694 + i * 124, 168, 14, active ? SKColors.White : SKColors.Black, bold: active);
            }

            DrawText(canvas, "Color (#RRGGBB Hex + Swatches):", 680, 214, 13, SKColors.Black, bold: true);
            DrawRectFill(canvas, 680, 225, 36, 36, SKColor.Parse(_d6ColorHex), SKColors.Black);
            DrawInputBox(canvas, 724, 225, 150, 36, _d6HexInput, _d6HexFocused);
            DrawButton(canvas, 884, 225, 100, 36, "Apply", SKColor.Parse("#0F172A"));

            for (var i = 0; i < D6Swatches.Length; i++)
            {
                var col = i % 6; var row = i / 6;
                var sel = string.Equals(_d6ColorHex, D6Swatches[i], StringComparison.OrdinalIgnoreCase);
                DrawRectFill(canvas, 680 + col * 82, 276 + row * 40, 74, 32, SKColor.Parse(D6Swatches[i]), sel ? SKColor.Parse("#2563EB") : SKColor.Parse("#64748B"));
            }

            DrawText(canvas, "Brush Size (px):", 680, 384, 13, SKColors.Black, bold: true);
            for (var i = 0; i < D6Sizes.Length; i++)
            {
                var sel = _d6BrushSize == D6Sizes[i];
                DrawRectFill(canvas, 680 + i * 96, 395, 86, 36, sel ? SKColor.Parse("#2563EB") : SKColor.Parse("#F1F5F9"), SKColor.Parse("#475569"));
                DrawText(canvas, $"{D6Sizes[i]}px", 704 + i * 96, 418, 14, sel ? SKColors.White : SKColors.Black, bold: sel);
            }

            DrawButton(canvas, 680, 468, 140, 38, "Undo", SKColor.Parse("#475569"));
            DrawButton(canvas, 835, 468, 140, 38, "Clear", SKColor.Parse("#B91C1C"));
            return;
        }

        if (_scenarioId.StartsWith("D7", StringComparison.Ordinal))
        {
            var win1 = new DesktopWindowInfo(7001, 71, "InvoiceViewer", "D7 Window 1 — Invoice Ledger (18 Lines, Scrollable)", 40, 56, 540, 460, _d7ActivePid == 7001 ? 0 : 2, _d7ActivePid == 7001);
            var win2 = new DesktopWindowInfo(7002, 72, "RateSheet", "D7 Window 2 — Category Rate Rules (Scrollable)", 90, 330, 500, 410, _d7ActivePid == 7002 ? 0 : 1, _d7ActivePid == 7002);
            var win3 = new DesktopWindowInfo(7003, 73, "FinanceApproval", "D7 Window 3 — Finance Approval Console", 590, 82, 650, 540, _d7ActivePid == 7003 ? 0 : 2, _d7ActivePid == 7003);

            var ordered = new[] { win1, win2, win3 }.OrderBy(w => w.IsFrontmost ? 0 : 1).ToList();
            windows.AddRange(ordered);

            foreach (var w in ordered.AsEnumerable().Reverse())
            {
                DrawWindowFrame(canvas, w, w.IsFrontmost);
                if (w.Pid == 7001)
                {
                    DrawText(canvas, $"Showing lines {_d7InvoiceScroll + 1}-{_d7InvoiceScroll + 6} / 18 (Only reconcile [RECON] items!)", 60, 118, 13, SKColor.Parse("#1E3A8A"), bold: true);
                    for (var slot = 0; slot < 6; slot++)
                    {
                        var item = D7Invoices[_d7InvoiceScroll + slot];
                        var ry = 136 + slot * 58;
                        DrawRectFill(canvas, 60, ry, 500, 48, item.Recon ? SKColor.Parse("#FEF3C7") : SKColor.Parse("#F8FAFC"), item.Recon ? SKColor.Parse("#D97706") : SKColor.Parse("#CBD5E1"));
                        var tag = item.Recon ? "[RECON] " : "        ";
                        DrawText(canvas, $"#{item.Line:00} {tag}{item.Id} | {item.Cat,-8} | Subtotal: ¥{item.Amt}", 74, ry + 30, 14, SKColors.Black, bold: item.Recon);
                    }
                }
                else if (w.Pid == 7002)
                {
                    DrawText(canvas, $"Rate Rules {_d7RateScroll + 1}-{_d7RateScroll + 5} / {D7Rates.Length} (Scroll down for more):", 110, 392, 13, SKColor.Parse("#065F46"), bold: true);
                    for (var slot = 0; slot < 5; slot++)
                    {
                        var r = D7Rates[_d7RateScroll + slot];
                        var ry = 410 + slot * 58;
                        DrawRectFill(canvas, 110, ry, 460, 48, SKColor.Parse("#F8FAFC"), SKColor.Parse("#CBD5E1"));
                        DrawText(canvas, $"{r.Cat,-10} : {r.Rule}", 126, ry + 30, 14, SKColors.Black, bold: true);
                    }
                }
                else
                {
                    DrawRectFill(canvas, 620, 148, 170, 34, _d7ApprovalTab == 0 ? SKColor.Parse("#2563EB") : SKColor.Parse("#E2E8F0"), SKColor.Parse("#475569"));
                    DrawText(canvas, "Tab 1: Reconcile", 638, 170, 13, _d7ApprovalTab == 0 ? SKColors.White : SKColors.Black, bold: true);
                    DrawRectFill(canvas, 800, 148, 170, 34, _d7ApprovalTab == 1 ? SKColor.Parse("#2563EB") : SKColor.Parse("#E2E8F0"), SKColor.Parse("#475569"));
                    DrawText(canvas, "Tab 2: Final Sign-off", 814, 170, 13, _d7ApprovalTab == 1 ? SKColors.White : SKColors.Black, bold: true);

                    if (_d7ApprovalTab == 0)
                    {
                        DrawText(canvas, "Hardware Net (¥):", 620, 212, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 620, 220, 220, 38, _d7HardwareVal, _d7Focus == "hw");
                        DrawText(canvas, "Software Net (¥):", 860, 212, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 860, 220, 220, 38, _d7SoftwareVal, _d7Focus == "sw");
                        DrawText(canvas, "Service Net (¥):", 620, 286, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 620, 294, 220, 38, _d7ServiceVal, _d7Focus == "svc");
                        DrawText(canvas, "Reconciled Grand Total (¥):", 860, 286, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 860, 294, 220, 38, _d7GrandTotalVal, _d7Focus == "tot");
                        DrawButton(canvas, 620, 354, 190, 40, "Submit Reconcile", SKColor.Parse("#2563EB"));
                        if (_d7EntrySubmitted)
                        {
                            DrawButton(canvas, 830, 354, 190, 40, "Copy Code", SKColor.Parse("#334155"));
                            DrawRectFill(canvas, 620, 418, 460, 56, SKColor.Parse("#ECFDF5"), SKColor.Parse("#10B981"));
                            DrawText(canvas, $"Generated Sign-off Code: {D7ApprovalCode}", 636, 452, 16, SKColor.Parse("#065F46"), bold: true);
                        }
                    }
                    else
                    {
                        DrawText(canvas, "Sign-off Code (from Tab 1):", 620, 224, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 620, 232, 340, 40, _d7SignCode, _d7Focus == "signCode");
                        DrawText(canvas, "Confirmed Grand Total (¥):", 620, 300, 13, SKColors.DimGray);
                        DrawInputBox(canvas, 620, 308, 340, 40, _d7SignTotal, _d7Focus == "signTot");
                        DrawButton(canvas, 620, 372, 210, 42, "Finalize Approval", SKColor.Parse("#15803D"));
                        if (_d7FinalApproved)
                            DrawText(canvas, "STATUS: FINAL APPROVAL RECORDED", 620, 455, 16, SKColor.Parse("#15803D"), bold: true);
                    }
                }
            }

            if (_d7ActivePid == 7003)
            {
                elements.Add(new(1, "d7:tab1", "AXButton", "Tab 1: Reconcile", 705, 165, 170, 34));
                elements.Add(new(2, "d7:tab2", "AXButton", "Tab 2: Final Sign-off", 885, 165, 170, 34));
                if (_d7ApprovalTab == 0)
                {
                    elements.Add(new(3, "d7:hw", "AXTextField", "Hardware Net", 730, 239, 220, 38));
                    elements.Add(new(4, "d7:sw", "AXTextField", "Software Net", 970, 239, 220, 38));
                    elements.Add(new(5, "d7:svc", "AXTextField", "Service Net", 730, 313, 220, 38));
                    elements.Add(new(6, "d7:tot", "AXTextField", "Grand Total", 970, 313, 220, 38));
                    elements.Add(new(7, "d7:sub", "AXButton", "Submit Reconcile", 715, 374, 190, 40));
                    if (_d7EntrySubmitted)
                        elements.Add(new(8, "d7:copy", "AXButton", "Copy Code", 925, 374, 190, 40));
                }
                else
                {
                    elements.Add(new(3, "d7:scode", "AXTextField", "Sign-off Code", 790, 252, 340, 40));
                    elements.Add(new(4, "d7:stot", "AXTextField", "Confirmed Grand Total", 790, 328, 340, 40));
                    elements.Add(new(5, "d7:fin", "AXButton", "Finalize Approval", 725, 393, 210, 42));
                }
            }
            return;
        }

        if (_scenarioId.StartsWith("D8", StringComparison.Ordinal))
        {
            var win = new DesktopWindowInfo(8001, 81, "DesktopCAD", "D8 — Pure-Pixel Dense CAD Precision (No AX Controls)", D8WinX, D8WinY, D8WinW, D8WinH, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);

            // Micro icon-only toolbar (24x24px icons, NO AX tree!)
            DrawRectFill(canvas, D8WinX + 2, D8WinY + 34, D8WinW - 4, 38, SKColor.Parse("#1E293B"), SKColor.Parse("#334155"));
            var modes = new[] { "select", "wire", "spline", "dial", "clear" };
            for (var i = 0; i < modes.Length; i++)
            {
                var bx = 112 + i * 32;
                var by = 102;
                var act = _d8Mode == modes[i];
                DrawRectFill(canvas, bx, by, 24, 24, act ? SKColor.Parse("#0C4A6E") : SKColor.Parse("#0F172A"), act ? SKColor.Parse("#38BDF8") : SKColor.Parse("#64748B"));
                DrawD8Icon(canvas, bx, by, modes[i]);
            }
            var (hit, cov) = EvalD8Spline();
            DrawText(canvas, $"Mode: {_d8Mode.ToUpperInvariant()} | Wires: {(_d8Wire1Ok ? 1 : 0) + (_d8Wire2Ok ? 1 : 0)}/2 | Spline: {hit * 100:F0}%/{cov * 100:F0}% | Dial: {_d8DialValue} (Target: 64±2)",
                320, 118, 13, SKColors.White, bold: true);

            // Dark CAD stage
            DrawRectFill(canvas, D8StageX, D8StageY, D8StageW, D8StageH, SKColor.Parse("#0F172A"), SKColor.Parse("#334155"));
            canvas.Save();
            canvas.Translate(D8StageX, D8StageY);

            // Grid
            using (var gp = new SKPaint { Color = SKColor.Parse("#1E293B"), StrokeWidth = 1 })
            {
                for (var gx = 40; gx < D8StageW; gx += 40) canvas.DrawLine(gx, 0, gx, D8StageH, gp);
                for (var gy = 40; gy < D8StageH; gy += 40) canvas.DrawLine(0, gy, D8StageW, gy, gp);
            }
            DrawText(canvas, "1) Obstacle-Avoidance Wiring (Yellow Lightning Icon)", 24, 30, 13, SKColor.Parse("#94A3B8"), bold: true);
            DrawText(canvas, "2) S-Spline Corridor Trace (Cyan Wave Icon)", 540, 30, 13, SKColor.Parse("#94A3B8"), bold: true);
            DrawText(canvas, "3) Precision Dial Slider (Purple Dial Icon -> 64±2)", 540, 415, 13, SKColor.Parse("#94A3B8"), bold: true);

            // Red barriers
            using (var bf = new SKPaint { Color = new SKColor(220, 38, 38, 110) })
            using (var bs = new SKPaint { Color = SKColor.Parse("#EF4444"), Style = SKPaintStyle.Stroke, StrokeWidth = 2 })
            {
                foreach (var b in D8Barriers) { canvas.DrawRect(b, bf); canvas.DrawRect(b, bs); }
            }

            // Ports & drawn wires
            DrawD8PortPair(canvas, "1", 90, 135, 430, 135, _d8Wire1Ok, _d8Wire1Pts);
            DrawD8PortPair(canvas, "2", 90, 355, 430, 355, _d8Wire2Ok, _d8Wire2Pts);

            // Cyan S-spline corridor
            using (var band = new SKPaint { Color = new SKColor(34, 211, 238, 55), StrokeWidth = 30, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
            using (var dash = SKPathEffect.CreateDash([7f, 5f], 0))
            using (var center = new SKPaint { Color = SKColor.Parse("#22D3EE"), StrokeWidth = 2.5f, Style = SKPaintStyle.Stroke, PathEffect = dash, IsAntialias = true })
            using (var spath = new SKPath())
            {
                for (var i = 0; i <= 80; i++)
                {
                    var pt = D8SplinePoint(i / 80.0);
                    if (i == 0) spath.MoveTo((float)pt.X, (float)pt.Y); else spath.LineTo((float)pt.X, (float)pt.Y);
                }
                canvas.DrawPath(spath, band);
                canvas.DrawPath(spath, center);
            }
            if (_d8SplinePts.Count > 1)
            {
                using var tr = new SKPaint { Color = SKColor.Parse("#F472B6"), StrokeWidth = 4, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                using var tp = new SKPath();
                for (var i = 0; i < _d8SplinePts.Count; i++)
                {
                    var p = _d8SplinePts[i];
                    if (i == 0) tp.MoveTo((float)p.X, (float)p.Y); else tp.LineTo((float)p.X, (float)p.Y);
                }
                canvas.DrawPath(tp, tr);
            }

            // Pure-pixel slider (580..940, y=460)
            DrawRectFill(canvas, 580, 454, 360, 12, SKColor.Parse("#334155"), SKColor.Parse("#475569"));
            var tx = 580 + (int)Math.Round(360 * (_d8DialValue / 100.0));
            DrawRectFill(canvas, 580, 454, tx - 580, 12, SKColor.Parse("#A78BFA"), SKColor.Parse("#A78BFA"));
            using (var kp = new SKPaint { Color = SKColor.Parse("#C4B5FD"), IsAntialias = true })
                canvas.DrawCircle(tx, 460, 12, kp);
            DrawText(canvas, $"Dial: {_d8DialValue} / 100  (Target: 64 ± 2)", 580, 500, 14, SKColors.White, bold: true);

            // Legend
            DrawRectFill(canvas, 24, 514, 480, 40, SKColor.Parse("#1E293B"), SKColor.Parse("#334155"));
            DrawText(canvas, "Toolbar Icons: [Arrow]=Select [Lightning]=Wire [Wave]=Spline [Dial]=Slider [X]=Clear", 34, 539, 12, SKColor.Parse("#CBD5E1"));

            canvas.Restore();
        }
    }

    private void DrawD8PortPair(SKCanvas c, string id, float ax, float ay, float bx, float by, bool ok, List<ComputerUsePoint>? pts)
    {
        var col = ok ? SKColor.Parse("#22C55E") : SKColor.Parse("#FACC15");
        using var p = new SKPaint { Color = col, IsAntialias = true };
        c.DrawCircle(ax, ay, 11, p);
        c.DrawCircle(bx, by, 11, p);
        DrawText(c, "A" + id, ax - 10, ay - 16, 12, SKColors.White, bold: true);
        DrawText(c, "B" + id, bx - 10, by - 16, 12, SKColors.White, bold: true);
        if (pts is { Count: >= 2 })
        {
            using var wp = new SKPaint { Color = ok ? SKColor.Parse("#22C55E") : SKColor.Parse("#F87171"), StrokeWidth = 3.5f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var path = new SKPath();
            for (var i = 0; i < pts.Count; i++)
            {
                if (i == 0) path.MoveTo((float)pts[i].X, (float)pts[i].Y); else path.LineTo((float)pts[i].X, (float)pts[i].Y);
            }
            c.DrawPath(path, wp);
        }
    }

    private static void DrawD8Icon(SKCanvas c, int bx, int by, string mode)
    {
        switch (mode)
        {
            case "select":
                using (var p = new SKPaint { Color = SKColors.White, IsAntialias = true })
                using (var path = new SKPath())
                {
                    path.MoveTo(bx + 6, by + 4); path.LineTo(bx + 6, by + 18); path.LineTo(bx + 11, by + 14); path.LineTo(bx + 17, by + 14); path.Close();
                    c.DrawPath(path, p);
                }
                break;
            case "wire":
                using (var p = new SKPaint { Color = SKColor.Parse("#FACC15"), IsAntialias = true })
                using (var path = new SKPath())
                {
                    path.MoveTo(bx + 14, by + 3); path.LineTo(bx + 6, by + 13); path.LineTo(bx + 12, by + 13);
                    path.LineTo(bx + 10, by + 21); path.LineTo(bx + 18, by + 11); path.LineTo(bx + 12, by + 11); path.Close();
                    c.DrawPath(path, p);
                }
                break;
            case "spline":
                using (var p = new SKPaint { Color = SKColor.Parse("#22D3EE"), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true })
                using (var path = new SKPath())
                {
                    path.MoveTo(bx + 4, by + 16);
                    path.CubicTo(bx + 8, by + 4, bx + 16, by + 20, bx + 20, by + 8);
                    c.DrawPath(path, p);
                }
                break;
            case "dial":
                using (var p = new SKPaint { Color = SKColor.Parse("#A78BFA"), Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, IsAntialias = true })
                {
                    c.DrawCircle(bx + 12, by + 12, 7, p);
                    c.DrawLine(bx + 12, by + 12, bx + 17, by + 7, p);
                }
                break;
            case "clear":
                using (var p = new SKPaint { Color = SKColor.Parse("#F87171"), Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, IsAntialias = true })
                {
                    c.DrawLine(bx + 6, by + 6, bx + 18, by + 18, p);
                    c.DrawLine(bx + 18, by + 6, bx + 6, by + 18, p);
                }
                break;
        }
    }
}
