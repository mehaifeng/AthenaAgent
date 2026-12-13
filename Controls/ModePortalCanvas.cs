using System;
using System.Diagnostics;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// 启动模式门廊原生 SkiaSharp 60fps 渲染控件（零放大、零跳切、缓慢自然衔接主窗口主题色）：
/// - 静息低饱和暗态、光标悬停圆形聚光唤醒写实雅典娜雕版光影与点睛彩线、中缝微让；
/// - 点击后不放大、不切屏：在原构图内舒缓唤醒所选画作，未选侧轻沉入主窗口主题底色，
///   随后选定画作逐层融汇为主窗口真实的 Canvas/Surface/Accent 主题薄雾并缓慢轻散揭幕；
/// - 隐藏时零资产解码与零计时器开销；无 Skia 租约时自动优雅回退。
/// </summary>
public sealed class ModePortalCanvas : Control
{
    public static readonly StyledProperty<bool> IsLightThemeProperty =
        AvaloniaProperty.Register<ModePortalCanvas, bool>(nameof(IsLightTheme));

    public static readonly StyledProperty<Color> ThemeCanvasColorProperty =
        AvaloniaProperty.Register<ModePortalCanvas, Color>(nameof(ThemeCanvasColor), Color.Parse("#08080A"));

    public static readonly StyledProperty<Color> ThemeSurfaceColorProperty =
        AvaloniaProperty.Register<ModePortalCanvas, Color>(nameof(ThemeSurfaceColor), Color.Parse("#121214"));

    public static readonly StyledProperty<Color> ThemeAccentColorProperty =
        AvaloniaProperty.Register<ModePortalCanvas, Color>(nameof(ThemeAccentColor), Color.Parse("#E0E0E0"));

    public static readonly StyledProperty<AppMode?> HoveredModeProperty =
        AvaloniaProperty.Register<ModePortalCanvas, AppMode?>(nameof(HoveredMode));

    public bool IsLightTheme
    {
        get => GetValue(IsLightThemeProperty);
        set => SetValue(IsLightThemeProperty, value);
    }

    public Color ThemeCanvasColor
    {
        get => GetValue(ThemeCanvasColorProperty);
        set => SetValue(ThemeCanvasColorProperty, value);
    }

    public Color ThemeSurfaceColor
    {
        get => GetValue(ThemeSurfaceColorProperty);
        set => SetValue(ThemeSurfaceColorProperty, value);
    }

    public Color ThemeAccentColor
    {
        get => GetValue(ThemeAccentColorProperty);
        set => SetValue(ThemeAccentColorProperty, value);
    }

    public AppMode? HoveredMode
    {
        get => GetValue(HoveredModeProperty);
        set => SetValue(HoveredModeProperty, value);
    }

    /// <summary>当用户点击某一侧且主界面应当开始在底层准备就绪时触发（t=0 同步切主界面模式，门廊无缝揭幕）。</summary>
    public event EventHandler<AppMode>? TransitionStarted;

    /// <summary>当主题色融汇与缓韵揭幕完全结束、门廊可关闭时触发。</summary>
    public event EventHandler<AppMode>? TransitionCompleted;

    private static readonly object AssetGate = new();
    private static SKBitmap? _peripatosDark;
    private static SKBitmap? _peripatosLight;
    private static SKBitmap? _ergasterionDark;
    private static SKBitmap? _ergasterionLight;
    private static bool _assetsLoaded;

    private DispatcherTimer? _timer;
    private bool _isTransitioning;
    private AppMode _chosenMode;
    private long _transitionStartTimestamp;
    private Point _clickOriginNormalized = new(0.5, 0.5);
    private bool _completionRaised;

    // Smoothly interpolated visual state
    private float _themeMix;
    private float _canvasR = 0.031f, _canvasG = 0.031f, _canvasB = 0.039f;
    private float _surfaceR = 0.071f, _surfaceG = 0.071f, _surfaceB = 0.078f;
    private float _accentR = 0.878f, _accentG = 0.878f, _accentB = 0.878f;
    private float _seamOffset;
    private float _leftSpotX = 0.26f, _leftSpotY = 0.45f, _targetLeftSpotX = 0.26f, _targetLeftSpotY = 0.45f;
    private float _rightSpotX = 0.74f, _rightSpotY = 0.45f, _targetRightSpotX = 0.74f, _targetRightSpotY = 0.45f;
    private float _leftRadius, _targetLeftRadius, _leftLit, _targetLeftLit;
    private float _rightRadius, _targetRightRadius, _rightLit, _targetRightLit;
    private float _leftPx, _leftPy, _targetLeftPx, _targetLeftPy, _leftScale = 1f, _targetLeftScale = 1f;
    private float _rightPx, _rightPy, _targetRightPx, _targetRightPy, _rightScale = 1f, _targetRightScale = 1f;

    // Slow, natural theme-bridged veil-lift timeline (~1,820 ms total)
    private const double AwakenDurationMs = 860.0;
    private const double UnchosenWashDurationMs = 820.0;
    private const double ThemeWashStartMs = 460.0;
    private const double ThemeWashDurationMs = 900.0;
    private const double VeilLiftStartMs = 960.0;
    private const double VeilLiftDurationMs = 860.0;

    static ModePortalCanvas()
    {
        AffectsRender<ModePortalCanvas>(
            IsLightThemeProperty,
            ThemeCanvasColorProperty,
            ThemeSurfaceColorProperty,
            ThemeAccentColorProperty,
            HoveredModeProperty);
    }

    public ModePortalCanvas()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SetActive(IsEffectivelyVisible);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>由外层覆盖层按可见性显式启停：隐藏时零解码、零计时器开销。</summary>
    public void SetActive(bool active)
    {
        if (!active)
        {
            StopTimer();
            return;
        }

        _isTransitioning = false;
        _completionRaised = false;
        EnsureAssetsLoaded();
        _themeMix = IsLightTheme ? 1f : 0f;
        SnapThemeColors();
        StartTimer();
        InvalidateVisual();
    }

    /// <summary>触发选定模式的非放大、缓慢自然主题色衔接与揭幕过渡（支持鼠标点击坐标或键盘触发）。</summary>
    public void BeginSelection(AppMode mode, Point? pointerPoint = null)
    {
        if (_isTransitioning) return;
        _isTransitioning = true;
        _chosenMode = mode;
        _completionRaised = false;
        _transitionStartTimestamp = Stopwatch.GetTimestamp();

        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        _clickOriginNormalized = pointerPoint is { } pt
            ? new Point(Math.Clamp(pt.X / w, 0.0, 1.0), Math.Clamp(pt.Y / h, 0.0, 1.0))
            : new Point(mode == AppMode.Peripatos ? 0.28 : 0.72, 0.48);

        // 严禁放大配图：点击后缩放与视差温和归位到静止的 1.0，让画面在原位自然融汇至主窗口主题色。
        _targetLeftScale = 1f;
        _targetRightScale = 1f;
        _targetLeftPx = 0f;
        _targetLeftPy = 0f;
        _targetRightPx = 0f;
        _targetRightPy = 0f;

        HoveredMode = mode;
        TransitionStarted?.Invoke(this, mode);

        StartTimer();
        InvalidateVisual();
    }

    /// <summary>允许代码/无头测试即时完成选择并跳过等待。</summary>
    public void CompleteImmediately(AppMode mode)
    {
        _isTransitioning = true;
        _chosenMode = mode;
        if (_completionRaised) return;
        _completionRaised = true;
        StopTimer();
        TransitionStarted?.Invoke(this, mode);
        TransitionCompleted?.Invoke(this, mode);
    }

    public void UpdatePointer(Point pos)
    {
        if (_isTransitioning) return;
        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        var nx = (float)Math.Clamp(pos.X / w, 0.0, 1.0);
        var ny = (float)Math.Clamp(pos.Y / h, 0.0, 1.0);

        var mode = nx < 0.5f ? AppMode.Peripatos : AppMode.Ergasterion;
        if (HoveredMode != mode)
        {
            SetHoverTargets(mode);
        }

        if (mode == AppMode.Peripatos)
        {
            _targetLeftSpotX = nx;
            _targetLeftSpotY = ny;
            _targetLeftPx = (0.28f - nx) * 20f;
            _targetLeftPy = (0.50f - ny) * 10f;
        }
        else
        {
            _targetRightSpotX = nx;
            _targetRightSpotY = ny;
            _targetRightPx = (0.72f - nx) * 20f;
            _targetRightPy = (0.50f - ny) * 10f;
        }
    }

    public void ClearPointer()
    {
        if (_isTransitioning) return;
        SetHoverTargets(null);
    }

    public void SetKeyboardPreview(AppMode? mode)
    {
        if (_isTransitioning) return;
        SetHoverTargets(mode);
        if (mode == AppMode.Peripatos)
        {
            _targetLeftSpotX = 0.28f;
            _targetLeftSpotY = 0.44f;
        }
        else if (mode == AppMode.Ergasterion)
        {
            _targetRightSpotX = 0.72f;
            _targetRightSpotY = 0.44f;
        }
    }

    private void SnapThemeColors()
    {
        var c = ThemeCanvasColor;
        var s = ThemeSurfaceColor;
        var a = ThemeAccentColor;
        _canvasR = c.R / 255f; _canvasG = c.G / 255f; _canvasB = c.B / 255f;
        _surfaceR = s.R / 255f; _surfaceG = s.G / 255f; _surfaceB = s.B / 255f;
        _accentR = a.R / 255f; _accentG = a.G / 255f; _accentB = a.B / 255f;
    }

    private void SetHoverTargets(AppMode? mode)
    {
        HoveredMode = mode;
        var spotRadius = (float)Math.Clamp(Math.Max(Bounds.Width, 960) * 0.26, 260, 410);

        if (mode == AppMode.Peripatos)
        {
            _targetLeftRadius = spotRadius;
            _targetLeftLit = 1f;
            _targetLeftScale = 1.012f;
            _targetRightRadius = 0f;
            _targetRightLit = 0f;
            _targetRightScale = 0.996f;
            _targetRightPx = 0f;
            _targetRightPy = 0f;
        }
        else if (mode == AppMode.Ergasterion)
        {
            _targetRightRadius = spotRadius;
            _targetRightLit = 1f;
            _targetRightScale = 1.012f;
            _targetLeftRadius = 0f;
            _targetLeftLit = 0f;
            _targetLeftScale = 0.996f;
            _targetLeftPx = 0f;
            _targetLeftPy = 0f;
        }
        else
        {
            _targetLeftRadius = 0f;
            _targetLeftLit = 0f;
            _targetLeftScale = 1f;
            _targetLeftPx = 0f;
            _targetLeftPy = 0f;
            _targetRightRadius = 0f;
            _targetRightLit = 0f;
            _targetRightScale = 1f;
            _targetRightPx = 0f;
            _targetRightPy = 0f;
        }
    }

    private void StartTimer()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnTick);
        _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer == null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible)
        {
            StopTimer();
            return;
        }

        var targetTheme = IsLightTheme ? 1f : 0f;
        _themeMix += (targetTheme - _themeMix) * 0.14f;

        var c = ThemeCanvasColor;
        var s = ThemeSurfaceColor;
        var a = ThemeAccentColor;
        _canvasR += (c.R / 255f - _canvasR) * 0.14f;
        _canvasG += (c.G / 255f - _canvasG) * 0.14f;
        _canvasB += (c.B / 255f - _canvasB) * 0.14f;
        _surfaceR += (s.R / 255f - _surfaceR) * 0.14f;
        _surfaceG += (s.G / 255f - _surfaceG) * 0.14f;
        _surfaceB += (s.B / 255f - _surfaceB) * 0.14f;
        _accentR += (a.R / 255f - _accentR) * 0.14f;
        _accentG += (a.G / 255f - _accentG) * 0.14f;
        _accentB += (a.B / 255f - _accentB) * 0.14f;

        var relaxFactor = _isTransitioning ? 0.055f : 0.08f;
        var targetSeam = _isTransitioning
            ? 0f
            : HoveredMode switch
            {
                AppMode.Peripatos => 0.020f,
                AppMode.Ergasterion => -0.020f,
                _ => 0f
            };
        _seamOffset += (targetSeam - _seamOffset) * relaxFactor;

        _leftSpotX += (_targetLeftSpotX - _leftSpotX) * 0.15f;
        _leftSpotY += (_targetLeftSpotY - _leftSpotY) * 0.15f;
        _leftRadius += (_targetLeftRadius - _leftRadius) * 0.11f;
        _leftLit += (_targetLeftLit - _leftLit) * 0.11f;
        _leftPx += (_targetLeftPx - _leftPx) * relaxFactor;
        _leftPy += (_targetLeftPy - _leftPy) * relaxFactor;
        _leftScale += (_targetLeftScale - _leftScale) * relaxFactor;

        _rightSpotX += (_targetRightSpotX - _rightSpotX) * 0.15f;
        _rightSpotY += (_targetRightSpotY - _rightSpotY) * 0.15f;
        _rightRadius += (_targetRightRadius - _rightRadius) * 0.11f;
        _rightLit += (_targetRightLit - _rightLit) * 0.11f;
        _rightPx += (_targetRightPx - _rightPx) * relaxFactor;
        _rightPy += (_targetRightPy - _rightPy) * relaxFactor;
        _rightScale += (_targetRightScale - _rightScale) * relaxFactor;

        InvalidateVisual();

        if (_isTransitioning)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_transitionStartTimestamp).TotalMilliseconds;
            if (elapsedMs >= VeilLiftStartMs + VeilLiftDurationMs + 30.0 && !_completionRaised)
            {
                _completionRaised = true;
                StopTimer();
                TransitionCompleted?.Invoke(this, _chosenMode);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        var hoverSide = HoveredMode switch
        {
            AppMode.Peripatos => -1f,
            AppMode.Ergasterion => 1f,
            _ => 0f
        };

        float chosenSide = 0f;
        float awaken = 0f;
        float unchosenWash = 0f;
        float themeWash = 0f;
        float veilLift = 0f;
        if (_isTransitioning)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_transitionStartTimestamp).TotalMilliseconds;
            chosenSide = _chosenMode == AppMode.Peripatos ? -1f : 1f;
            awaken = (float)EaseOutSine(Math.Clamp(elapsedMs / AwakenDurationMs, 0.0, 1.0));
            unchosenWash = (float)EaseInOutSine(Math.Clamp(elapsedMs / UnchosenWashDurationMs, 0.0, 1.0));
            themeWash = elapsedMs > ThemeWashStartMs
                ? (float)EaseInOutSine(Math.Clamp((elapsedMs - ThemeWashStartMs) / ThemeWashDurationMs, 0.0, 1.0))
                : 0f;
            veilLift = elapsedMs > VeilLiftStartMs
                ? (float)EaseInOutSine(Math.Clamp((elapsedMs - VeilLiftStartMs) / VeilLiftDurationMs, 0.0, 1.0))
                : 0f;
        }

        context.Custom(new PortalDrawOperation(
            bounds,
            _peripatosDark, _peripatosLight,
            _ergasterionDark, _ergasterionLight,
            _themeMix,
            new[] { _canvasR, _canvasG, _canvasB },
            new[] { _surfaceR, _surfaceG, _surfaceB },
            new[] { _accentR, _accentG, _accentB },
            _seamOffset, hoverSide,
            new SKPoint(_leftSpotX, _leftSpotY), _leftRadius, _leftLit,
            new SKPoint(_rightSpotX, _rightSpotY), _rightRadius, _rightLit,
            new SKPoint(_leftPx, _leftPy), new SKPoint(_rightPx, _rightPy),
            _leftScale, _rightScale,
            chosenSide, _clickOriginNormalized, awaken, unchosenWash, themeWash, veilLift));
    }

    private static double EaseOutSine(double t) => Math.Sin(t * Math.PI * 0.5);
    private static double EaseInOutSine(double t) => 0.5 - 0.5 * Math.Cos(Math.PI * t);

    private static void EnsureAssetsLoaded()
    {
        if (_assetsLoaded) return;
        lock (AssetGate)
        {
            if (_assetsLoaded) return;
            _assetsLoaded = true;
            _peripatosDark = LoadSkBitmap("Portal/PeripatosDark.webp");
            _peripatosLight = LoadSkBitmap("Portal/PeripatosLight.webp");
            _ergasterionDark = LoadSkBitmap("Portal/ErgasterionDark.webp");
            _ergasterionLight = LoadSkBitmap("Portal/ErgasterionLight.webp");
        }
    }

    private static SKBitmap? LoadSkBitmap(string relativeAsset)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Athena.UI/Assets/" + relativeAsset));
            return SKBitmap.Decode(stream);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ModePortalCanvas failed to decode asset {Asset}", relativeAsset);
            return null;
        }
    }

    private sealed class PortalDrawOperation(
        Rect bounds,
        SKBitmap? leftDark,
        SKBitmap? leftLight,
        SKBitmap? rightDark,
        SKBitmap? rightLight,
        float themeMix,
        float[] themeCanvas,
        float[] themeSurface,
        float[] themeAccent,
        float seamOffset,
        float hoverSide,
        SKPoint leftSpot,
        float leftRadius,
        float leftLit,
        SKPoint rightSpot,
        float rightRadius,
        float rightLit,
        SKPoint leftParallax,
        SKPoint rightParallax,
        float leftScale,
        float rightScale,
        float chosenSide,
        Point clickOrigin,
        float awaken,
        float unchosenWash,
        float themeWash,
        float veilLift) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (Math.Abs(chosenSide) > 0.5f && veilLift >= 0.998f) return;
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var w = (float)bounds.Width;
            var h = (float)bounds.Height;

            var effect = ModePortalShaders.PortalEffect;
            if (effect == null || leftDark == null || leftLight == null || rightDark == null || rightLight == null)
            {
                var bg = new SKColor(
                    (byte)Math.Clamp(Math.Round(themeCanvas[0] * 255f), 0, 255),
                    (byte)Math.Clamp(Math.Round(themeCanvas[1] * 255f), 0, 255),
                    (byte)Math.Clamp(Math.Round(themeCanvas[2] * 255f), 0, 255));
                var alpha = Math.Abs(chosenSide) > 0.5f ? (byte)((1f - veilLift) * 255) : (byte)255;
                using var fallbackPaint = new SKPaint { Color = bg.WithAlpha(alpha) };
                canvas.DrawRect(0, 0, w, h, fallbackPaint);
                return;
            }

            using var sLD = SKShader.CreateBitmap(leftDark, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sLL = SKShader.CreateBitmap(leftLight, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sRD = SKShader.CreateBitmap(rightDark, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sRL = SKShader.CreateBitmap(rightLight, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);

            using var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["uRes"] = new[] { w, h },
                ["uImgRes"] = new[] { (float)leftDark.Width, (float)leftDark.Height },
                ["uThemeMix"] = themeMix,
                ["uThemeCanvas"] = themeCanvas,
                ["uThemeSurface"] = themeSurface,
                ["uThemeAccent"] = themeAccent,
                ["uSeamOffset"] = seamOffset,
                ["uHoverSide"] = hoverSide,
                ["uLeftSpot"] = new[] { leftSpot.X, leftSpot.Y },
                ["uLeftRadius"] = leftRadius,
                ["uLeftLit"] = leftLit,
                ["uRightSpot"] = new[] { rightSpot.X, rightSpot.Y },
                ["uRightRadius"] = rightRadius,
                ["uRightLit"] = rightLit,
                ["uLeftParallax"] = new[] { leftParallax.X, leftParallax.Y },
                ["uRightParallax"] = new[] { rightParallax.X, rightParallax.Y },
                ["uLeftScale"] = leftScale,
                ["uRightScale"] = rightScale,
                ["uChosenSide"] = chosenSide,
                ["uOrigin"] = new[] { (float)clickOrigin.X, (float)clickOrigin.Y },
                ["uAwaken"] = awaken,
                ["uUnchosenWash"] = unchosenWash,
                ["uThemeWash"] = themeWash,
                ["uVeilLift"] = veilLift
            };

            using var children = new SKRuntimeEffectChildren(effect)
            {
                ["uLeftDark"] = sLD,
                ["uLeftLight"] = sLL,
                ["uRightDark"] = sRD,
                ["uRightLight"] = sRL
            };

            using var shader = effect.ToShader(uniforms, children);
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawRect(0, 0, w, h, paint);
        }
    }
}
