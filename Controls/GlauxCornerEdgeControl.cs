using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// 主窗体左下角「C·角」L 形呼吸边框光带（纯 SkiaSharp 60fps 渲染，默认零点击遮挡）：
/// - 紧贴窗体左下边缘（高/宽约 230px、圆角 12px），波纹从两端向拐角缓慢起伏；
/// - 颜色完全跟随 Athena 当前 9 套配色强调色与浅/深色模式（浅色自动压柔外发光）；
/// - 支持四种视觉态：闲置慢呼吸、悬停亮涨、后台忙碌加速脉冲、主动消息高亮提醒。
/// </summary>
public sealed class GlauxCornerEdgeControl : Control
{
    public const float EdgeLength = 230f;
    public const float CornerRadius = 12f;

    public static readonly StyledProperty<bool> IsLightThemeProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(IsLightTheme));

    public static readonly StyledProperty<Color> ThemeAccentColorProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, Color>(nameof(ThemeAccentColor), Color.Parse("#E0E0E0"));

    public static readonly StyledProperty<Color> ThemeTextColorProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, Color>(nameof(ThemeTextColor), Color.Parse("#F2F2F2"));

    public static readonly StyledProperty<bool> IsCornerHoveredProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(IsCornerHovered));

    public static readonly StyledProperty<bool> IsBusyProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(IsBusy));

    public static readonly StyledProperty<bool> HasProactiveAlertProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(HasProactiveAlert));

    public static readonly StyledProperty<bool> ReducedMotionProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(ReducedMotion));

    public bool IsLightTheme { get => GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
    public Color ThemeAccentColor { get => GetValue(ThemeAccentColorProperty); set => SetValue(ThemeAccentColorProperty, value); }
    public Color ThemeTextColor { get => GetValue(ThemeTextColorProperty); set => SetValue(ThemeTextColorProperty, value); }
    public bool IsCornerHovered { get => GetValue(IsCornerHoveredProperty); set => SetValue(IsCornerHoveredProperty, value); }
    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
    public bool HasProactiveAlert { get => GetValue(HasProactiveAlertProperty); set => SetValue(HasProactiveAlertProperty, value); }
    public bool ReducedMotion { get => GetValue(ReducedMotionProperty); set => SetValue(ReducedMotionProperty, value); }

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();
    private DispatcherTimer? _timer;
    private double _lastTickSec;
    private float _phase;
    private float _hoverLerp;
    private float _alertPulse;

    static GlauxCornerEdgeControl()
    {
        AffectsRender<GlauxCornerEdgeControl>(
            IsLightThemeProperty,
            ThemeAccentColorProperty,
            ThemeTextColorProperty,
            IsCornerHoveredProperty,
            IsBusyProperty,
            HasProactiveAlertProperty,
            ReducedMotionProperty);
    }

    public GlauxCornerEdgeControl()
    {
        IsHitTestVisible = false;
        Width = 290;
        Height = 290;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
        _lastTickSec = NowSec();
    }

    /// <summary>判断相对主窗体的指针坐标是否进入左下 L 形触发区（不遮挡其他侧栏交互）。</summary>
    public static bool IsPointInTriggerZone(Point windowPoint, double windowHeight)
    {
        var x = windowPoint.X;
        var y = windowPoint.Y;
        if (x < 0 || y < 0 || windowHeight <= 0) return false;
        return (x < 24 && y > windowHeight - EdgeLength)
               || (y > windowHeight - 24 && x < EdgeLength)
               || (x < 78 && y > windowHeight - 78);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == ReducedMotionProperty)
        {
            UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        var shouldRun = VisualRoot != null && IsVisible && !ReducedMotion;
        if (shouldRun)
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(16)
                };
                _timer.Tick += OnTick;
            }
            if (!_timer.IsEnabled)
            {
                _lastTickSec = NowSec();
                _timer.Start();
            }
        }
        else
        {
            _timer?.Stop();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _timer?.Stop();
            return;
        }

        var now = NowSec();
        var dt = (float)Math.Clamp(now - _lastTickSec, 0.0, 0.05);
        _lastTickSec = now;

        var hoverTarget = IsCornerHovered ? 1f : 0f;
        _hoverLerp += (hoverTarget - _hoverLerp) * 0.09f;

        var period = IsBusy ? 2.6f : (HasProactiveAlert ? 3.4f : 6.2f);
        _phase += dt * 2f * MathF.PI / period;
        if (_phase > MathF.PI * 200f) _phase -= MathF.PI * 200f;

        var alertTarget = HasProactiveAlert ? 1f : 0f;
        _alertPulse += (alertTarget - _alertPulse) * 0.08f;

        InvalidateVisual();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var now = ReducedMotion ? 0.0 : NowSec();
        var hover = ReducedMotion ? (IsCornerHovered ? 1f : 0f) : _hoverLerp;
        var phase = ReducedMotion ? MathF.PI * 0.35f : _phase;
        var alert = ReducedMotion ? (HasProactiveAlert ? 1f : 0f) : _alertPulse;

        var accent = ThemeAccentColor;
        var core = MixColor(accent, ThemeTextColor, 0.35f);

        context.Custom(new CornerRibbonDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            accent,
            core,
            IsLightTheme,
            hover,
            alert,
            phase,
            (float)now));
    }

    private static Color MixColor(Color a, Color b, float t)
        => Color.FromArgb(
            255,
            (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255),
            (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255),
            (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255));

    private static double NowSec()
        => (Stopwatch.GetTimestamp() - ClockOrigin) / (double)Stopwatch.Frequency;

    private sealed class CornerRibbonDrawOperation(
        Rect bounds,
        Color accent,
        Color core,
        bool isLight,
        float hover,
        float alert,
        float phase,
        float timeSec) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            var h = (float)bounds.Height;
            var len = MathF.Min(EdgeLength, MathF.Min((float)bounds.Width, h) - 2f);
            if (len <= CornerRadius * 2f) return;

            var seg = len - CornerRadius;
            var arc = MathF.PI * CornerRadius * 0.5f;
            var total = 2f * seg + arc;
            var breathe = 0.5f + 0.5f * MathF.Sin(phase);
            var lift = MathF.Max(hover, alert * 0.55f);

            const int step = 2;
            var sampleCount = (int)(total / step) + 2;
            var outer = new SKPoint[sampleCount];
            var inner = new SKPoint[sampleCount];
            var count = 0;

            for (float s = 0; s <= total; s += step)
            {
                SampleL(s, seg, arc, len, h, out var px, out var py, out var nx, out var ny);
                var env = MathF.Pow(MathF.Sin(MathF.PI * s / total), 1.4f);
                var distCenter = MathF.Abs(s - total * 0.5f);
                var wave = 0.72f + 0.28f * MathF.Sin(distCenter * 0.06f + timeSec * 1.1f);
                var width = 0.4f + env * (3f + 6f * lift) * (0.35f + 0.65f * breathe) * wave;

                outer[count] = new SKPoint(px - nx, py - ny);
                inner[count] = new SKPoint(px + nx * width, py + ny * width);
                count++;
                if (count >= sampleCount) break;
            }

            if (count < 2) return;

            using var path = new SKPath();
            path.MoveTo(outer[0]);
            for (var i = 1; i < count; i++) path.LineTo(outer[i]);
            for (var i = count - 1; i >= 0; i--) path.LineTo(inner[i]);
            path.Close();

            var lightScale = isLight ? 0.48f : 1.0f;
            var midAlpha = (byte)(Math.Clamp(0.50f + 0.35f * breathe + 0.15f * lift, 0f, 1f) * 255f);
            var glowAlpha = (byte)(Math.Clamp((0.25f + 0.35f * breathe + 0.25f * lift) * lightScale, 0f, 1f) * 255f);
            var blurRadius = (10f + 12f * breathe + 8f * lift) * lightScale;

            // 外发光底层
            if (blurRadius > 0.5f && glowAlpha > 2)
            {
                using var glowFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blurRadius * 0.55f);
                using var glowPaint = new SKPaint
                {
                    Color = new SKColor(accent.R, accent.G, accent.B, glowAlpha),
                    Style = SKPaintStyle.Fill,
                    MaskFilter = glowFilter,
                    IsAntialias = true
                };
                canvas.DrawPath(path, glowPaint);
            }

            // 渐变主体光带
            using var gradient = SKShader.CreateLinearGradient(
                new SKPoint(0, h - len),
                new SKPoint(len, h),
                [
                    new SKColor(accent.R, accent.G, accent.B, 0),
                    new SKColor(core.R, core.G, core.B, midAlpha),
                    new SKColor(accent.R, accent.G, accent.B, 0)
                ],
                [0f, 0.5f, 1f],
                SKShaderTileMode.Clamp);

            using var fillPaint = new SKPaint
            {
                Shader = gradient,
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawPath(path, fillPaint);
        }

        private static void SampleL(
            float s, float seg, float arc, float len, float h,
            out float x, out float y, out float nx, out float ny)
        {
            const float inset = 0.8f;
            if (s < seg)
            {
                x = inset;
                y = h - len + s;
                nx = 1f;
                ny = 0f;
                return;
            }

            s -= seg;
            if (s < arc)
            {
                var ang = MathF.PI - s / CornerRadius;
                var cx = CornerRadius;
                var cy = h - CornerRadius;
                var c = MathF.Cos(ang);
                var si = MathF.Sin(ang);
                x = cx + (CornerRadius - inset) * c;
                y = cy + (CornerRadius - inset) * si;
                nx = -c;
                ny = -si;
                return;
            }

            s -= arc;
            x = CornerRadius + s;
            y = h - inset;
            nx = 0f;
            ny = -1f;
        }
    }
}
