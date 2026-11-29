using System;
using System.Globalization;
using Athena.UI.Services.ComputerUse;
using Avalonia;
using Avalonia.Media;

namespace Athena.UI.Controls;

/// <summary>
/// Minimalist, geeky, low-contrast vector cursor renderer for Athena Computer Use.
/// Uses a monochrome matte-obsidian &amp; frosted-silver palette with restrained instrument geometry
/// (micro-reticles, orbital hairline arcs, corner-bracket element highlights) so every execution
/// state is immediately legible on both light and dark webpages without neon visual noise.
/// </summary>
internal static class ComputerUseCursorDrawing
{
    // Sleek architectural pointer geometry (sharper, lighter silhouette than a bulky system arrow).
    private static readonly StreamGeometry Pointer = StreamGeometry.Parse("M 0,0 L 3.4,20.5 L 8.4,15.3 L 15.6,16.9 Z");

    // Monochrome obsidian + frosted silver core palette
    private static readonly IBrush PointerFill = new SolidColorBrush(Color.Parse("#181B20"));
    private static readonly IBrush PausedPointerFill = new SolidColorBrush(Color.Parse("#23211D"));
    private static readonly Pen PointerRim = new(new SolidColorBrush(Color.FromArgb(242, 234, 240, 246)), 1.35, lineJoin: PenLineJoin.Round);
    private static readonly Pen PointerOuterShadow = new(new SolidColorBrush(Color.FromArgb(72, 10, 12, 16)), 2.8, lineJoin: PenLineJoin.Round);

    // Muted low-contrast instrument accents (cool steel-slate for active states, muted warm stone for paused)
    private static readonly Color SlateAccent = Color.Parse("#86A0B2");
    private static readonly Color SilverAccent = Color.Parse("#CBD5E1");
    private static readonly Color WarmStoneAccent = Color.Parse("#B89B72");

    private static readonly IBrush PillBackground = new SolidColorBrush(Color.FromArgb(228, 20, 23, 28));
    private static readonly IBrush PausedPillBackground = new SolidColorBrush(Color.FromArgb(234, 28, 25, 21));
    private static readonly Pen PillBorder = new(new SolidColorBrush(Color.FromArgb(56, 226, 232, 240)), 1.0);
    private static readonly Pen PausedPillBorder = new(new SolidColorBrush(Color.FromArgb(115, 184, 155, 114)), 1.0);

    private static readonly IBrush PillTextBrush = new SolidColorBrush(Color.Parse("#E2E8F0"));
    private static readonly IBrush PillPrefixBrush = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.FromArgb(224, 20, 23, 28));
    private static readonly Pen BadgeBorderPen = new(new SolidColorBrush(Color.FromArgb(95, 203, 213, 225)), 1.0);
    private static readonly Pen ThinkingTrackPen = new(new SolidColorBrush(Color.FromArgb(46, 148, 163, 184)), 1.1);
    private static readonly Pen ThinkingArcPen = new(new SolidColorBrush(Color.FromArgb(210, 176, 194, 208)), 1.45, lineCap: PenLineCap.Round);
    private static readonly IBrush ThinkingNodeBrush = new SolidColorBrush(Color.FromArgb(235, 226, 232, 240));
    private static readonly Pen WaitingArcPen = new(new SolidColorBrush(Color.FromArgb(190, 148, 163, 184)), 1.3, lineCap: PenLineCap.Round);
    private static readonly Pen PausedRingPen = new(new SolidColorBrush(Color.FromArgb(195, 184, 155, 114)), 1.35);
    private static readonly Pen PausedBarsPen = new(new SolidColorBrush(Color.FromArgb(230, 184, 155, 114)), 1.5, lineCap: PenLineCap.Round);
    private static readonly Pen ScrollChevronPen = new(new SolidColorBrush(Color.FromArgb(230, 226, 232, 240)), 1.45, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly Typeface PillTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface PillStrongTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Medium);

    /// <summary>
    /// Draws a minimalist, low-contrast protective interaction shield over the AI-operated browser
    /// viewport. Keeps alpha &gt;= 7% across the full surface so macOS/Windows/X11 reliably absorb
    /// accidental human clicks and scroll wheels while preserving full legibility of the live webpage.
    /// </summary>
    internal static void DrawInteractionShield(
        DrawingContext context,
        Rect viewport,
        string? badgeText = null,
        double blockedPulse = 0)
    {
        if (viewport.Width <= 1 || viewport.Height <= 1) return;

        var pulse = Math.Clamp(blockedPulse, 0, 1);
        // Subtle 7% dark-slate glass tint (well above macOS's 0.05 transparent hit-test threshold).
        var washAlpha = (byte)(18 + 14 * pulse);
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(washAlpha, 15, 19, 25)), viewport);

        // Crisp 1px inset hairline perimeter + architectural 4-corner brackets.
        var frameRect = viewport.Deflate(0.5);
        var borderColor = pulse > 0.01 ? WarmStoneAccent : SlateAccent;
        var borderAlpha = (byte)(pulse > 0.01 ? 115 + 110 * pulse : 96);
        var framePen = new Pen(new SolidColorBrush(Color.FromArgb(borderAlpha, borderColor.R, borderColor.G, borderColor.B)), 1.0);
        context.DrawRectangle(null, framePen, frameRect);

        var bracketRect = viewport.Deflate(4);
        if (bracketRect.Width > 24 && bracketRect.Height > 24)
        {
            var tick = Math.Clamp(Math.Min(bracketRect.Width, bracketRect.Height) * 0.04, 7.0, 12.0);
            var tickAlpha = (byte)(pulse > 0.01 ? 170 + 75 * pulse : 145);
            var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(tickAlpha, borderColor.R, borderColor.G, borderColor.B)), 1.35, lineCap: PenLineCap.Square);
            DrawCornerBrackets(context, bracketRect, tick, tickPen);
        }

        // Restrained top-right telemetry micro-pill indicating input is locked while AI operates.
        if (string.IsNullOrWhiteSpace(badgeText) || viewport.Width < 180 || viewport.Height < 60)
            return;

        var formatted = new FormattedText(badgeText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            PillTypeface, 10.5, pulse > 0.01 ? new SolidColorBrush(Color.Parse("#F5E6D0")) : PillTextBrush);
        const double dotReserve = 12d;
        var pillW = Math.Min(viewport.Width - 20, formatted.Width + 16 + dotReserve);
        var pillH = formatted.Height + 8;
        var pillRect = new Rect(viewport.Right - pillW - 10, viewport.Top + 10, pillW, pillH);

        var pillBg = pulse > 0.01
            ? new SolidColorBrush(Color.FromArgb(228, 30, 26, 20))
            : new SolidColorBrush(Color.FromArgb(196, 18, 21, 26));
        var pillBorder = pulse > 0.01
            ? new Pen(new SolidColorBrush(Color.FromArgb((byte)(145 + 90 * pulse), WarmStoneAccent.R, WarmStoneAccent.G, WarmStoneAccent.B)), 1.0)
            : new Pen(new SolidColorBrush(Color.FromArgb(72, SlateAccent.R, SlateAccent.G, SlateAccent.B)), 1.0);
        context.DrawRectangle(pillBg, pillBorder, pillRect, 5, 5);

        var dotColor = pulse > 0.01 ? WarmStoneAccent : SlateAccent;
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(230, dotColor.R, dotColor.G, dotColor.B)),
            null, new Point(pillRect.X + 9.5, pillRect.Y + pillRect.Height / 2), 2.2, 2.2);
        context.DrawText(formatted, new Point(pillRect.X + 6.5 + dotReserve, pillRect.Y + (pillRect.Height - formatted.Height) / 2));
    }

    internal static void Draw(
        DrawingContext context,
        Point position,
        Rect viewport,
        ComputerUseCursor cursor,
        Rect? highlightBounds = null)
    {
        var state = cursor.IsTyping && cursor.State == ComputerUseCursorState.Moving
            ? ComputerUseCursorState.Typing
            : cursor.State;
        var t = cursor.StateSeconds;

        if (highlightBounds is { Width: > 1, Height: > 1 } hl)
            DrawHighlightReticle(context, hl, state, cursor.Pulse, t);

        DrawStateHalo(context, position, state, cursor, t);
        DrawPointerGlyph(context, position, state, cursor, t);
        DrawStatusPill(context, position, viewport, state, cursor, t);
    }

    private static void DrawHighlightReticle(DrawingContext context, Rect hl, ComputerUseCursorState state, double pulse, double t)
    {
        // Tightening architectural corner brackets instead of loud neon filled rectangles.
        var tighten = state == ComputerUseCursorState.Clicking && pulse < 1
            ? 2.5 - 1.5 * Math.Sin(pulse * Math.PI)
            : 2.5;
        var box = hl.Inflate(tighten);
        var accent = state == ComputerUseCursorState.Paused ? WarmStoneAccent : SlateAccent;

        var washAlpha = state switch
        {
            ComputerUseCursorState.Clicking => (byte)Math.Clamp(22 * (1 - pulse * 0.65), 6, 22),
            ComputerUseCursorState.Typing => (byte)14,
            ComputerUseCursorState.Extracting => (byte)12,
            _ => (byte)10
        };
        var wash = new SolidColorBrush(Color.FromArgb(washAlpha, accent.R, accent.G, accent.B));
        var faintOutline = new Pen(new SolidColorBrush(Color.FromArgb(62, accent.R, accent.G, accent.B)), 0.9);
        context.DrawRectangle(wash, faintOutline, box, 4, 4);

        var tick = Math.Clamp(Math.Min(box.Width, box.Height) * 0.26, 5.0, 11.0);
        var bracketPen = new Pen(new SolidColorBrush(Color.FromArgb(195, SilverAccent.R, SilverAccent.G, SilverAccent.B)), 1.3, lineCap: PenLineCap.Square);
        var outerBracketPen = new Pen(new SolidColorBrush(Color.FromArgb(105, 15, 23, 42)), 2.4, lineCap: PenLineCap.Square);
        DrawCornerBrackets(context, box, tick, outerBracketPen);
        DrawCornerBrackets(context, box, tick, bracketPen);

        if (state == ComputerUseCursorState.Typing)
        {
            var baselinePen = new Pen(new SolidColorBrush(Color.FromArgb(175, SlateAccent.R, SlateAccent.G, SlateAccent.B)), 1.4);
            context.DrawLine(baselinePen, new Point(box.X + 4, box.Bottom), new Point(box.Right - 4, box.Bottom));
        }
        else if (state == ComputerUseCursorState.Extracting)
        {
            var scanProgress = (t * 0.72) % 1.0;
            var scanY = box.Y + scanProgress * box.Height;
            var scanPen = new Pen(new SolidColorBrush(Color.FromArgb(120, SilverAccent.R, SilverAccent.G, SilverAccent.B)), 1.1);
            context.DrawLine(scanPen, new Point(box.X + 3, scanY), new Point(box.Right - 3, scanY));
        }
    }

    private static void DrawCornerBrackets(DrawingContext context, Rect r, double tick, Pen pen)
    {
        // Top-left
        context.DrawLine(pen, new Point(r.Left, r.Top + tick), new Point(r.Left, r.Top));
        context.DrawLine(pen, new Point(r.Left, r.Top), new Point(r.Left + tick, r.Top));
        // Top-right
        context.DrawLine(pen, new Point(r.Right - tick, r.Top), new Point(r.Right, r.Top));
        context.DrawLine(pen, new Point(r.Right, r.Top), new Point(r.Right, r.Top + tick));
        // Bottom-left
        context.DrawLine(pen, new Point(r.Left, r.Bottom - tick), new Point(r.Left, r.Bottom));
        context.DrawLine(pen, new Point(r.Left, r.Bottom), new Point(r.Left + tick, r.Bottom));
        // Bottom-right
        context.DrawLine(pen, new Point(r.Right - tick, r.Bottom), new Point(r.Right, r.Bottom));
        context.DrawLine(pen, new Point(r.Right, r.Bottom), new Point(r.Right, r.Bottom - tick));
    }

    private static void DrawStateHalo(DrawingContext context, Point position, ComputerUseCursorState state, ComputerUseCursor cursor, double t)
    {
        // Crisp single hairline ripple on click (subtle monochrome silver fade).
        var pulse = cursor.Pulse;
        if (pulse < 1)
        {
            var fade = 1 - pulse;
            var radius = 4 + pulse * 17;
            var shadowRing = new Pen(new SolidColorBrush(Color.FromArgb((byte)(80 * fade), 15, 20, 28)), 2.2);
            var crispRing = new Pen(new SolidColorBrush(Color.FromArgb((byte)(195 * fade), SilverAccent.R, SilverAccent.G, SilverAccent.B)), 1.25);
            context.DrawEllipse(null, shadowRing, position, radius, radius);
            context.DrawEllipse(null, crispRing, position, radius, radius);
        }

        switch (state)
        {
            case ComputerUseCursorState.Observing:
            {
                // Minimal 4-corner viewfinder reticle gently breathing around cursor origin.
                var breath = 0.5 + 0.5 * Math.Sin(t * 2.6);
                var half = 8.5 + breath * 2.5;
                var alpha = (byte)(125 + breath * 65);
                var reticleBox = new Rect(position.X - half, position.Y - half, half * 2, half * 2);
                var shadowPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.45), 12, 16, 22)), 2.2);
                var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, SlateAccent.R, SlateAccent.G, SlateAccent.B)), 1.15);
                DrawCornerBrackets(context, reticleBox, 4.2, shadowPen);
                DrawCornerBrackets(context, reticleBox, 4.2, tickPen);
                break;
            }
            case ComputerUseCursorState.Thinking:
            {
                // Single minimalist orbital hairline arc + tiny telemetry node (zero loud glow).
                const double radius = 11.5;
                var startAngle = t * 3.1;
                context.DrawEllipse(null, ThinkingTrackPen, position, radius, radius);
                DrawArc(context, position, radius, startAngle, 195, ThinkingArcPen);
                var headAngle = startAngle + 195 * Math.PI / 180.0;
                var nodePos = new Point(position.X + radius * Math.Cos(headAngle), position.Y + radius * Math.Sin(headAngle));
                context.DrawEllipse(ThinkingNodeBrush, null, nodePos, 1.9, 1.9);
                break;
            }
            case ComputerUseCursorState.Waiting:
            {
                const double radius = 10.5;
                var angle = t * 3.8;
                DrawArc(context, position, radius, angle, 75, WaitingArcPen);
                DrawArc(context, position, radius, angle + Math.PI, 75, WaitingArcPen);
                break;
            }
            case ComputerUseCursorState.Extracting:
            {
                var osc = 0.5 + 0.5 * Math.Sin(t * 3.6);
                var alpha = (byte)(120 + osc * 85);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, SlateAccent.R, SlateAccent.G, SlateAccent.B)), 1.3);
                var r = 10.5 + osc * 1.5;
                // Crisp geeky square telemetry brackets [ ]
                context.DrawLine(pen, new Point(position.X - r + 3, position.Y - 6), new Point(position.X - r, position.Y - 6));
                context.DrawLine(pen, new Point(position.X - r, position.Y - 6), new Point(position.X - r, position.Y + 6));
                context.DrawLine(pen, new Point(position.X - r, position.Y + 6), new Point(position.X - r + 3, position.Y + 6));

                context.DrawLine(pen, new Point(position.X + r - 3, position.Y - 6), new Point(position.X + r, position.Y - 6));
                context.DrawLine(pen, new Point(position.X + r, position.Y - 6), new Point(position.X + r, position.Y + 6));
                context.DrawLine(pen, new Point(position.X + r, position.Y + 6), new Point(position.X + r - 3, position.Y + 6));
                break;
            }
            case ComputerUseCursorState.Paused:
            {
                // Calm muted warm-stone ring (never screaming neon orange).
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(20, WarmStoneAccent.R, WarmStoneAccent.G, WarmStoneAccent.B)),
                    PausedRingPen, position, 11.5, 11.5);
                break;
            }
        }
    }

    private static void DrawPointerGlyph(DrawingContext context, Point position, ComputerUseCursorState state, ComputerUseCursor cursor, double t)
    {
        var fill = state == ComputerUseCursorState.Paused ? PausedPointerFill : PointerFill;

        var scale = state == ComputerUseCursorState.Clicking && cursor.ClickPress < 1
            ? 1.0 - 0.10 * Math.Sin(cursor.ClickPress * Math.PI)
            : 1.0;

        var transform = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(position.X, position.Y);
        using (context.PushTransform(transform))
        {
            context.DrawGeometry(null, PointerOuterShadow, Pointer);
            context.DrawGeometry(fill, PointerRim, Pointer);
        }

        // Restrained secondary instrument micro-glyph beside the pointer
        if (state == ComputerUseCursorState.Typing)
        {
            var blink = 0.32 + 0.68 * (0.5 + 0.5 * Math.Sin(t * 6.5));
            var shadowPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(120 * blink), 15, 20, 28)), 2.8, lineCap: PenLineCap.Round);
            var caretPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(235 * blink), SilverAccent.R, SilverAccent.G, SilverAccent.B)), 1.5, lineCap: PenLineCap.Round);
            var bx = position.X + 20;
            var by = position.Y + 4;
            context.DrawLine(shadowPen, new Point(bx, by), new Point(bx, by + 12));
            context.DrawLine(caretPen, new Point(bx - 2.5, by), new Point(bx + 2.5, by));
            context.DrawLine(caretPen, new Point(bx, by), new Point(bx, by + 12));
            context.DrawLine(caretPen, new Point(bx - 2.5, by + 12), new Point(bx + 2.5, by + 12));
        }
        else if (state == ComputerUseCursorState.Scrolling)
        {
            var nudge = 1.8 * Math.Sin(t * 6.0);
            var dir = (cursor.ScrollDirection ?? "down").ToLowerInvariant();
            var center = new Point(
                position.X + 21 + (dir == "left" ? -nudge : dir == "right" ? nudge : 0),
                position.Y + 11 + (dir == "up" ? -nudge : dir == "down" ? nudge : 0));
            context.DrawEllipse(BadgeBgBrush, BadgeBorderPen, center, 7.2, 7.2);
            DrawScrollChevron(context, center, dir, ScrollChevronPen);
        }
        else if (state == ComputerUseCursorState.Paused)
        {
            var center = new Point(position.X + 21, position.Y + 11);
            context.DrawEllipse(PausedPillBackground, PausedPillBorder, center, 7.2, 7.2);
            context.DrawLine(PausedBarsPen, new Point(center.X - 2.0, center.Y - 3.0), new Point(center.X - 2.0, center.Y + 3.0));
            context.DrawLine(PausedBarsPen, new Point(center.X + 2.0, center.Y - 3.0), new Point(center.X + 2.0, center.Y + 3.0));
        }
    }

    private static void DrawScrollChevron(DrawingContext context, Point c, string dir, Pen pen)
    {
        switch (dir)
        {
            case "up":
                context.DrawLine(pen, new Point(c.X - 3.0, c.Y + 1.2), new Point(c.X, c.Y - 2.0));
                context.DrawLine(pen, new Point(c.X, c.Y - 2.0), new Point(c.X + 3.0, c.Y + 1.2));
                break;
            case "left":
                context.DrawLine(pen, new Point(c.X + 1.2, c.Y - 3.0), new Point(c.X - 2.0, c.Y));
                context.DrawLine(pen, new Point(c.X - 2.0, c.Y), new Point(c.X + 1.2, c.Y + 3.0));
                break;
            case "right":
                context.DrawLine(pen, new Point(c.X - 1.2, c.Y - 3.0), new Point(c.X + 2.0, c.Y));
                context.DrawLine(pen, new Point(c.X + 2.0, c.Y), new Point(c.X - 1.2, c.Y + 3.0));
                break;
            default:
                context.DrawLine(pen, new Point(c.X - 3.0, c.Y - 1.2), new Point(c.X, c.Y + 2.0));
                context.DrawLine(pen, new Point(c.X, c.Y + 2.0), new Point(c.X + 3.0, c.Y - 1.2));
                break;
        }
    }

    private static void DrawStatusPill(DrawingContext context, Point position, Rect viewport, ComputerUseCursorState state, ComputerUseCursor cursor, double t)
    {
        var (prefix, detail) = BuildPillSegments(state, cursor.StatusText);
        var prefixText = new FormattedText(prefix, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, PillTypeface, 11, PillPrefixBrush);
        var detailText = string.IsNullOrEmpty(detail)
            ? null
            : new FormattedText(detail, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, PillStrongTypeface, 11, PillTextBrush);

        const double dotReserve = 12d;
        const double sepGap = 11d;
        var textWidth = prefixText.Width + (detailText is not null ? sepGap + detailText.Width : 0);
        var textHeight = Math.Max(prefixText.Height, detailText?.Height ?? 0);
        var width = textWidth + 15 + dotReserve;
        var height = textHeight + 8;

        var left = position.X + 20 + width <= viewport.Right ? position.X + 20 : position.X - width - 8;
        var top = position.Y + 22 + height <= viewport.Bottom ? position.Y + 22 : position.Y - height - 8;
        var clampedLeft = Math.Clamp(left, viewport.X + 4, Math.Max(viewport.X + 4, viewport.Right - width - 4));
        var clampedTop = Math.Clamp(top, viewport.Y + 4, Math.Max(viewport.Y + 4, viewport.Bottom - height - 4));
        var bounds = new Rect(clampedLeft, clampedTop, width, height);

        var bg = state == ComputerUseCursorState.Paused ? PausedPillBackground : PillBackground;
        var border = state == ComputerUseCursorState.Paused ? PausedPillBorder : PillBorder;
        context.DrawRectangle(bg, border, bounds, 5, 5);

        // Minimalist precision LED micro-dot (quiet pulse when active, steady muted warm-stone when paused).
        var isAnimatedDot = state is ComputerUseCursorState.Thinking or ComputerUseCursorState.Observing
            or ComputerUseCursorState.Typing or ComputerUseCursorState.Waiting or ComputerUseCursorState.Extracting;
        var pulse = isAnimatedDot ? 0.42 + 0.58 * (0.5 + 0.5 * Math.Sin(t * 4.2)) : 0.9;
        var dotBase = state == ComputerUseCursorState.Paused ? WarmStoneAccent : SlateAccent;
        var dotColor = Color.FromArgb((byte)(255 * pulse), dotBase.R, dotBase.G, dotBase.B);
        var dotCenter = new Point(bounds.X + 9.5, bounds.Y + bounds.Height / 2);
        context.DrawEllipse(new SolidColorBrush(dotColor), null, dotCenter, 2.3, 2.3);

        var textX = bounds.X + 6.5 + dotReserve;
        var prefixY = bounds.Y + (bounds.Height - prefixText.Height) / 2;
        context.DrawText(prefixText, new Point(textX, prefixY));
        if (detailText is not null)
        {
            // Crisp hairline vertical separator for clean architectural Swiss-grid alignment
            var sepX = textX + prefixText.Width + sepGap * 0.5;
            var sepPen = new Pen(new SolidColorBrush(Color.FromArgb(80, 148, 163, 184)), 1.0);
            context.DrawLine(sepPen, new Point(sepX, bounds.Y + 5.5), new Point(sepX, bounds.Bottom - 5.5));
            var detailY = bounds.Y + (bounds.Height - detailText.Height) / 2;
            context.DrawText(detailText, new Point(textX + prefixText.Width + sepGap, detailY));
        }
    }

    private static (string Prefix, string Detail) BuildPillSegments(ComputerUseCursorState state, string? customStatus)
    {
        if (!string.IsNullOrWhiteSpace(customStatus))
            return ("athena", customStatus);

        var zh = CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var suffix = state switch
        {
            ComputerUseCursorState.Observing => zh ? "扫描页面" : "inspect",
            ComputerUseCursorState.Thinking => zh ? "思考规划" : "plan",
            ComputerUseCursorState.Clicking => zh ? "点击" : "click",
            ComputerUseCursorState.Typing => zh ? "输入" : "type",
            ComputerUseCursorState.Scrolling => zh ? "滚动" : "scroll",
            ComputerUseCursorState.Waiting => zh ? "等待" : "wait",
            ComputerUseCursorState.Extracting => zh ? "提取" : "extract",
            ComputerUseCursorState.Paused => zh ? "已暂停" : "paused",
            _ => ""
        };
        return ("athena", suffix);
    }

    private static void DrawArc(DrawingContext context, Point center, double radius, double startRadians, double sweepDegrees, Pen pen)
    {
        const int segments = 18;
        var sweepRad = sweepDegrees * Math.PI / 180.0;
        var prev = new Point(center.X + radius * Math.Cos(startRadians), center.Y + radius * Math.Sin(startRadians));
        for (var i = 1; i <= segments; i++)
        {
            var angle = startRadians + sweepRad * i / segments;
            var next = new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
            context.DrawLine(pen, prev, next);
            prev = next;
        }
    }
}
