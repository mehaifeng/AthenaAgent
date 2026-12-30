using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// 主窗体左下角「C·角」L 形呼吸边框光带（纯 SkiaSharp 60fps 渲染，全程零点击遮挡）：
/// - 紧贴窗体左下边缘（高/宽约 230px、圆角 12px），波纹从两端向拐角柔和起伏；
/// - 当 Glaux 圆形入口按钮滑出（<see cref="IsCornerHovered"/> 为真）时，律动条平滑淡出让位；
/// - 当 Glaux 有未读消息且窗口不在前台（<see cref="HasUnreadMessage"/> 为真）时，自动变色并加快律动速率：
///   默认主题保持无彩色深浅对比（浅色灰黑、深色灰白），其余 8 套彩色主题自适应切换高辨识提醒色。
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

    public static readonly StyledProperty<bool> HasUnreadMessageProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(HasUnreadMessage));

    public static readonly StyledProperty<bool> ReducedMotionProperty =
        AvaloniaProperty.Register<GlauxCornerEdgeControl, bool>(nameof(ReducedMotion));

    public bool IsLightTheme { get => GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
    public Color ThemeAccentColor { get => GetValue(ThemeAccentColorProperty); set => SetValue(ThemeAccentColorProperty, value); }
    public Color ThemeTextColor { get => GetValue(ThemeTextColorProperty); set => SetValue(ThemeTextColorProperty, value); }
    public bool IsCornerHovered { get => GetValue(IsCornerHoveredProperty); set => SetValue(IsCornerHoveredProperty, value); }
    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
    public bool HasUnreadMessage { get => GetValue(HasUnreadMessageProperty); set => SetValue(HasUnreadMessageProperty, value); }
    public bool ReducedMotion { get => GetValue(ReducedMotionProperty); set => SetValue(ReducedMotionProperty, value); }

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();
    private readonly List<Visual> _observedAncestors = new();
    private DispatcherTimer? _timer;
    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    private double _lastTickSec;
    private float _phase;
    private float _wavePhase;
    private float _visibilityLerp = 1f;
    private float _alertLerp;

    internal float CurrentVisibility => ReducedMotion ? (IsCornerHovered ? 0f : 1f) : _visibilityLerp;

    static GlauxCornerEdgeControl()
    {
        AffectsRender<GlauxCornerEdgeControl>(
            IsLightThemeProperty,
            ThemeAccentColorProperty,
            ThemeTextColorProperty,
            IsCornerHoveredProperty,
            IsBusyProperty,
            HasUnreadMessageProperty,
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

    /// <summary>判断相对主窗体的指针坐标是否进入左下 L 形触发区（覆盖 56×56 滑出按钮热区且不遮挡其他侧栏）。</summary>
    public static bool IsPointInTriggerZone(Point windowPoint, double windowHeight)
    {
        var x = windowPoint.X;
        var y = windowPoint.Y;
        if (x < 0 || y < 0 || windowHeight <= 0) return false;
        return (x < 24 && y > windowHeight - EdgeLength)
               || (y > windowHeight - 24 && x < EdgeLength)
               || (x < 88 && y > windowHeight - 88);
    }

    /// <summary>
    /// 按当前配色与明暗模式解析已读常态色与未读提醒色：
    /// - 默认无彩色主题：仅通过同色系深浅对比区分（浅色态柔灰 → 未读灰黑；深色态柔灰 → 未读灰白）；
    /// - 暖沙色系（Sandstone）：未读切换为清透翡翠青；
    /// - 其余 7 套彩色主题：未读切换为暖琥珀金。
    /// </summary>
    internal static (Color IdleAccent, Color IdleCore, Color AlertAccent, Color AlertCore, bool IsAchromatic)
        ResolveRibbonColors(Color themeAccent, Color themeText, bool isLight)
    {
        RgbToHsl(themeAccent, out var hueDeg, out var sat);

        if (sat < 0.08)
        {
            if (isLight)
            {
                // 默认浅色：已读用克制浅中灰，未读加深为浓郁灰黑色
                return (
                    IdleAccent: Color.Parse("#8C8C94"),
                    IdleCore: Color.Parse("#6E6E76"),
                    AlertAccent: Color.Parse("#222226"),
                    AlertCore: Color.Parse("#0F0F12"),
                    IsAchromatic: true);
            }

            // 默认深色：已读用克制中暗灰，未读提亮为通透灰白色
            return (
                IdleAccent: Color.Parse("#74747E"),
                IdleCore: Color.Parse("#9A9AA4"),
                AlertAccent: Color.Parse("#DCDCE2"),
                AlertCore: Color.Parse("#F5F5F8"),
                IsAchromatic: true);
        }

        var idleCore = MixColor(themeAccent, themeText, 0.35f);
        if (hueDeg is >= 20.0 and <= 65.0)
        {
            // Sandstone 暖沙主题：未读使用高辨识翡翠青
            return isLight
                ? (themeAccent, idleCore, Color.Parse("#0D9488"), Color.Parse("#14B8A6"), false)
                : (themeAccent, idleCore, Color.Parse("#38D9C0"), Color.Parse("#A7F3D0"), false);
        }

        // 其余彩色主题：未读使用温暖明亮的琥珀金
        return isLight
            ? (themeAccent, idleCore, Color.Parse("#D97706"), Color.Parse("#F59E0B"), false)
            : (themeAccent, idleCore, Color.Parse("#FFAD33"), Color.Parse("#FFE08A"), false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachAncestorVisibilityListeners();
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachAncestorVisibilityListeners();
        _timer?.Stop();
    }

    private void AttachAncestorVisibilityListeners()
    {
        DetachAncestorVisibilityListeners();
        var current = this.GetVisualParent();
        while (current != null)
        {
            current.PropertyChanged += OnAncestorPropertyChanged;
            _observedAncestors.Add(current);
            current = current.GetVisualParent();
        }
    }

    private void DetachAncestorVisibilityListeners()
    {
        foreach (var ancestor in _observedAncestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _observedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
            UpdateTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty
            || change.Property == ReducedMotionProperty
            || change.Property == IsCornerHoveredProperty
            || change.Property == IsBusyProperty
            || change.Property == HasUnreadMessageProperty)
        {
            UpdateTimer();
        }
    }

    private TimeSpan DesiredInterval()
    {
        var fading = (IsCornerHovered && _visibilityLerp > 0.004f) || (!IsCornerHovered && _visibilityLerp < 0.996f);
        if (fading || HasUnreadMessage || IsBusy)
            return TimeSpan.FromMilliseconds(25);
        return TimeSpan.FromMilliseconds(50);
    }

    private void UpdateTimer()
    {
        var fullyHiddenByHover = IsCornerHovered && _visibilityLerp <= 0.004f && !HasUnreadMessage;
        var shouldRun = VisualRoot != null && IsEffectivelyVisible && !ReducedMotion && !fullyHiddenByHover;
        if (shouldRun)
        {
            var interval = DesiredInterval();
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = interval
                };
                _timer.Tick += OnTick;
            }
            else if (_timer.Interval != interval)
            {
                _timer.Interval = interval;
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
        if (!IsEffectivelyVisible || VisualRoot == null)
        {
            _timer?.Stop();
            return;
        }

        var now = NowSec();
        var dt = (float)Math.Clamp(now - _lastTickSec, 0.0, 0.08);
        _lastTickSec = now;

        // Glaux 按钮滑出时平滑淡出，收回时平滑淡入
        var visibilityTarget = IsCornerHovered ? 0f : 1f;
        _visibilityLerp += (visibilityTarget - _visibilityLerp) * 0.18f;
        if (MathF.Abs(_visibilityLerp - visibilityTarget) < 0.004f)
            _visibilityLerp = visibilityTarget;

        var alertTarget = HasUnreadMessage ? 1f : 0f;
        _alertLerp += (alertTarget - _alertLerp) * 0.14f;

        if (IsCornerHovered && _visibilityLerp <= 0.004f && !HasUnreadMessage)
        {
            _timer?.Stop();
            InvalidateVisual();
            return;
        }

        // 律动速率：闲置 6.2s → 忙碌 2.8s → 未读提醒 2.1s（明显加快、轻快醒目）
        var period = HasUnreadMessage ? 2.1f : (IsBusy ? 2.8f : 6.2f);
        var waveSpeed = HasUnreadMessage ? 3.2f : (IsBusy ? 2.2f : 1.1f);

        _phase += dt * 2f * MathF.PI / period;
        if (_phase > MathF.PI * 200f) _phase -= MathF.PI * 200f;

        _wavePhase += dt * waveSpeed;
        if (_wavePhase > MathF.PI * 200f) _wavePhase -= MathF.PI * 200f;

        var desired = DesiredInterval();
        if (_timer != null && _timer.Interval != desired)
            _timer.Interval = desired;

        InvalidateVisual();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var visibility = ReducedMotion ? (IsCornerHovered ? 0f : 1f) : _visibilityLerp;
        if (visibility <= 0.005f) return;

        var phase = ReducedMotion ? MathF.PI * 0.35f : _phase;
        var wavePhase = ReducedMotion ? 0f : _wavePhase;
        var alert = ReducedMotion ? (HasUnreadMessage ? 1f : 0f) : _alertLerp;

        var (idleAccent, idleCore, alertAccent, alertCore, isAchromatic) =
            ResolveRibbonColors(ThemeAccentColor, ThemeTextColor, IsLightTheme);

        var activeAccent = MixColor(idleAccent, alertAccent, alert);
        var activeCore = MixColor(idleCore, alertCore, alert);

        context.Custom(new CornerRibbonDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            activeAccent,
            activeCore,
            IsLightTheme,
            isAchromatic,
            visibility,
            alert,
            IsBusy ? 1f : 0f,
            phase,
            wavePhase));
    }

    private static Color MixColor(Color a, Color b, float t)
        => Color.FromArgb(
            255,
            (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255),
            (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255),
            (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255));

    private static void RgbToHsl(Color color, out double hueDeg, out double saturation)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) * 0.5;
        var d = max - min;
        if (d < 1e-6)
        {
            hueDeg = 0;
            saturation = 0;
            return;
        }

        saturation = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h;
        if (max == r) h = ((g - b) / d + (g < b ? 6.0 : 0.0)) / 6.0;
        else if (max == g) h = ((b - r) / d + 2.0) / 6.0;
        else h = ((r - g) / d + 4.0) / 6.0;
        hueDeg = h * 360.0;
    }

    private static double NowSec()
        => (Stopwatch.GetTimestamp() - ClockOrigin) / (double)Stopwatch.Frequency;

    private sealed class CornerRibbonDrawOperation(
        Rect bounds,
        Color accent,
        Color core,
        bool isLight,
        bool isAchromatic,
        float visibility,
        float alert,
        float busy,
        float phase,
        float wavePhase) : ICustomDrawOperation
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
            var energy = MathF.Max(alert, busy * 0.45f);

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
                var wave = 0.72f + 0.28f * MathF.Sin(distCenter * 0.06f + wavePhase);
                var width = 0.4f + env * (3.0f + 3.4f * energy) * (0.38f + 0.62f * breathe) * wave;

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

            // 默认主题下：已读态克制柔和，未读态大幅拉高灰黑/灰白浓度对比
            var idleAlphaBase = isAchromatic ? 0.36f : 0.48f;
            var alertAlphaBoost = isAchromatic ? 0.46f : 0.34f;
            var lightGlowScale = isLight ? (0.48f + 0.26f * alert) : 1.0f;

            var midAlpha = (byte)(Math.Clamp((idleAlphaBase + 0.24f * breathe + alertAlphaBoost * alert + 0.12f * busy) * visibility, 0f, 1f) * 255f);
            var glowAlpha = (byte)(Math.Clamp((0.20f + 0.28f * breathe + 0.34f * alert + 0.14f * busy) * lightGlowScale * visibility, 0f, 1f) * 255f);
            var blurRadius = (9f + 11f * breathe + 7f * alert) * lightGlowScale;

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
