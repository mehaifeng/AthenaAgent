using System;
using System.Diagnostics;
using System.Threading;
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
/// 模式选择门廊原生 SkiaSharp 60fps 渲染控件（零放大、零跳切、进退镜像对称的主题色薄雾过渡）：
/// - 常驻入口入场态：退出动效的精确反向——主窗口实时主题色薄雾自按钮处舒缓铺开，
///   雅典娜双像按「沾染主题强调色的雕版高光与彩线 → 排线 → 纸底暗部」从雾中缓缓浮现；
/// - 静息/悬停态：低饱和静谧底色、光标圆形聚光唤醒写实雕版光影与点睛色、中缝微让；
/// - 选中退出态：原地唤醒并缓慢融汇为主窗口实时 Canvas/Surface/Accent 主题色薄雾，呼吸般轻散揭幕；
/// - 返回取消态：约 680ms 反向融回主题色薄雾并轻散退回当前会话界面；
/// - 隐藏时零资产解码与零计时器开销；无 Skia 租约时自动优雅回退。
/// </summary>
public sealed class ModePortalCanvas : Control
{
    private enum PortalMotionPhase
    {
        Idle,
        Entering,
        Selecting,
        Dismissing
    }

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

    /// <summary>反向主题薄雾入场接近显形时触发，让门廊标题文字柔和浮现。</summary>
    public event EventHandler? EntranceChromeReady;

    /// <summary>当用户点击某一侧且主界面应当开始在底层准备就绪时触发（t=0 同步切主界面模式，门廊无缝揭幕）。</summary>
    public event EventHandler<AppMode>? TransitionStarted;

    /// <summary>当主题色融汇与缓韵揭幕完全结束、门廊可关闭时触发。</summary>
    public event EventHandler<AppMode>? TransitionCompleted;

    /// <summary>当用户按 Esc 或点击返回且主题薄雾轻散完成时触发。</summary>
    public event EventHandler? DismissCompleted;

    private static readonly object AssetGate = new();
    private static SKImage? _peripatosDark;
    private static SKImage? _peripatosLight;
    private static SKImage? _ergasterionDark;
    private static SKImage? _ergasterionLight;
    private static bool _assetsLoaded;

    private DispatcherTimer? _timer;
    private bool _isActive;
    private bool _hasRenderedFrame;
    private PortalMotionPhase _phase = PortalMotionPhase.Idle;
    private AppMode _chosenMode;
    private long _phaseStartTimestamp;
    private Point _originNormalized = new(0.5, 0.5);
    private bool _completionRaised;
    private bool _entranceChromeSignaled;
    private float _committedEnterFog;
    private float _committedEnterReveal;

    internal bool IsActive => _isActive;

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

    // Reverse theme-veil entrance timeline (~1,560 ms total — exact slow mirror of exit)
    private const double EnterFogDurationMs = 760.0;
    private const double EnterRevealStartMs = 460.0;
    private const double EnterRevealDurationMs = 1040.0;
    private const double EnterChromeReadyMs = 1220.0;
    private const double EnterTotalMs = 1560.0;

    // Graceful reverse theme-veil dismiss timeline (~680 ms total)
    private const double DismissWashDurationMs = 360.0;
    private const double DismissLiftStartMs = 220.0;
    private const double DismissLiftDurationMs = 460.0;

    // Slow, natural theme-bridged veil-lift exit timeline (~1,820 ms total)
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
        if (_isActive)
        {
            // 冷启动首次打开门廊时，ModePortalOverlayView 在模板挂树前已调用 SetActive(true, playReverseEntrance: true)；
            // 此处严禁以默认参数覆盖正在进行的 Entering/Selecting/Dismissing 状态，只需确保资产与渲染计时器就绪。
            EnsureAssetsLoaded();
            if (!_completionRaised)
            {
                StartTimer();
            }
            InvalidateVisual();
            return;
        }

        if (IsEffectivelyVisible)
        {
            SetActive(true);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>由外层覆盖层按可见性显式启停：隐藏时零解码、零计时器开销。</summary>
    public void SetActive(bool active, bool playReverseEntrance = false, Point? entranceOriginNormalized = null)
    {
        if (!active)
        {
            _isActive = false;
            _hasRenderedFrame = false;
            StopTimer();
            _phase = PortalMotionPhase.Idle;
            return;
        }

        _isActive = true;
        _hasRenderedFrame = false;
        EnsureAssetsLoaded();
        _themeMix = IsLightTheme ? 1f : 0f;
        SnapThemeColors();
        ResetHoverStateImmediate();
        _completionRaised = false;
        _entranceChromeSignaled = !playReverseEntrance;
        Volatile.Write(ref _committedEnterFog, playReverseEntrance ? 0f : 1f);
        Volatile.Write(ref _committedEnterReveal, playReverseEntrance ? 0f : 1f);

        if (playReverseEntrance)
        {
            _phase = PortalMotionPhase.Entering;
            _phaseStartTimestamp = Stopwatch.GetTimestamp();
            _originNormalized = entranceOriginNormalized is { } o
                ? new Point(Math.Clamp(o.X, 0.0, 1.0), Math.Clamp(o.Y, 0.0, 1.0))
                : new Point(0.11, 0.08);
        }
        else
        {
            _phase = PortalMotionPhase.Idle;
            _originNormalized = new Point(0.5, 0.5);
        }

        StartTimer();
        InvalidateVisual();
    }

    /// <summary>触发选定模式的非放大、缓慢自然主题色衔接与揭幕过渡（支持鼠标点击坐标或键盘触发）。</summary>
    public void BeginSelection(AppMode mode, Point? pointerPoint = null)
    {
        if (_phase is PortalMotionPhase.Selecting or PortalMotionPhase.Dismissing) return;
        _isActive = true;
        _phase = PortalMotionPhase.Selecting;
        _chosenMode = mode;
        _completionRaised = false;
        _phaseStartTimestamp = Stopwatch.GetTimestamp();

        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        _originNormalized = pointerPoint is { } pt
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

    /// <summary>由「返回」按钮或 Esc 触发：沿用同款主题色薄雾柔和退回当前会话界面。</summary>
    public void BeginDismiss()
    {
        if (_phase is PortalMotionPhase.Selecting or PortalMotionPhase.Dismissing) return;
        _isActive = true;
        _phase = PortalMotionPhase.Dismissing;
        _completionRaised = false;
        _phaseStartTimestamp = Stopwatch.GetTimestamp();
        _originNormalized = new Point(0.11, 0.08);
        SetHoverTargets(null);
        StartTimer();
        InvalidateVisual();
    }

    /// <summary>允许代码/无头测试即时完成选择并跳过等待。</summary>
    public void CompleteImmediately(AppMode mode)
    {
        _phase = PortalMotionPhase.Selecting;
        _chosenMode = mode;
        if (_completionRaised) return;
        _completionRaised = true;
        _isActive = false;
        StopTimer();
        TransitionStarted?.Invoke(this, mode);
        TransitionCompleted?.Invoke(this, mode);
    }

    public void UpdatePointer(Point pos)
    {
        if (_phase != PortalMotionPhase.Idle) return;
        EnsureTimerRunningIfActive();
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
        if (_phase != PortalMotionPhase.Idle) return;
        EnsureTimerRunningIfActive();
        SetHoverTargets(null);
    }

    public void SetKeyboardPreview(AppMode? mode)
    {
        if (_phase != PortalMotionPhase.Idle) return;
        EnsureTimerRunningIfActive();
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

    private void EnsureTimerRunningIfActive()
    {
        if (_isActive && _timer == null && !_completionRaised)
        {
            StartTimer();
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

    private void ResetHoverStateImmediate()
    {
        SetHoverTargets(null);
        _seamOffset = 0f;
        _leftRadius = 0f; _leftLit = 0f; _leftScale = 1f; _leftPx = 0f; _leftPy = 0f;
        _rightRadius = 0f; _rightLit = 0f; _rightScale = 1f; _rightPx = 0f; _rightPy = 0f;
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
        if (!_isActive)
        {
            StopTimer();
            return;
        }

        if (!IsEffectivelyVisible)
        {
            // 窗口暂时隐藏/最小化时跳过重绘；但必须继续结算 Entering/Selecting/Dismissing 定时阶段，
            // 防止 EntranceChromeReady / TransitionCompleted / DismissCompleted 丢失造成永久卡态。
            // 进入 Idle 后才停表休眠，待窗口恢复渲染或交互时由 Render / 指针事件自动唤醒。
            if (_phase == PortalMotionPhase.Idle)
            {
                StopTimer();
                return;
            }

            AdvanceTimedPhase();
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

        var relaxFactor = _phase == PortalMotionPhase.Idle ? 0.08f : 0.055f;
        var targetSeam = _phase != PortalMotionPhase.Idle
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
        AdvanceTimedPhase();
    }

    private void AdvanceTimedPhase()
    {
        if (_phase == PortalMotionPhase.Entering)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            // 窗口可见时，必须确认画布已实际绘制出「主窗体被完全遮盖且双像已清晰显形」的帧，
            // 再通知文字层渐显，杜绝慢帧/软渲染场景下时钟跑过导致文字抢先浮现在主窗体上。
            // 窗口隐藏时跳回纯时间推进，保持隐藏/恢复韧性不卡态。
            var portraitFrameCommitted = !IsEffectivelyVisible
                || (Volatile.Read(ref _committedEnterFog) >= 0.99f
                    && Volatile.Read(ref _committedEnterReveal) >= 0.75f);
            if (!_entranceChromeSignaled && elapsedMs >= EnterChromeReadyMs && portraitFrameCommitted)
            {
                _entranceChromeSignaled = true;
                EntranceChromeReady?.Invoke(this, EventArgs.Empty);
            }
            if (elapsedMs >= EnterTotalMs && (_entranceChromeSignaled || !IsEffectivelyVisible))
            {
                _phase = PortalMotionPhase.Idle;
            }
        }
        else if (_phase == PortalMotionPhase.Selecting)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            if (elapsedMs >= VeilLiftStartMs + VeilLiftDurationMs + 30.0 && !_completionRaised)
            {
                _completionRaised = true;
                _isActive = false;
                StopTimer();
                TransitionCompleted?.Invoke(this, _chosenMode);
            }
        }
        else if (_phase == PortalMotionPhase.Dismissing)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            if (elapsedMs >= DismissLiftStartMs + DismissLiftDurationMs + 20.0 && !_completionRaised)
            {
                _completionRaised = true;
                _isActive = false;
                StopTimer();
                DismissCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        if (_isActive && !_hasRenderedFrame)
        {
            _hasRenderedFrame = true;
            _themeMix = IsLightTheme ? 1f : 0f;
            SnapThemeColors();
        }
        EnsureTimerRunningIfActive();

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
        float enterFog = 1f;
        float enterReveal = 1f;

        if (_phase == PortalMotionPhase.Entering)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            enterFog = (float)EaseInOutSine(Math.Clamp(elapsedMs / EnterFogDurationMs, 0.0, 1.0));
            enterReveal = elapsedMs > EnterRevealStartMs
                ? (float)EaseInOutSine(Math.Clamp((elapsedMs - EnterRevealStartMs) / EnterRevealDurationMs, 0.0, 1.0))
                : 0f;
        }
        else if (_phase == PortalMotionPhase.Dismissing)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            enterReveal = (float)(1.0 - EaseInOutSine(Math.Clamp(elapsedMs / DismissWashDurationMs, 0.0, 1.0)));
            enterFog = elapsedMs > DismissLiftStartMs
                ? (float)(1.0 - EaseInOutSine(Math.Clamp((elapsedMs - DismissLiftStartMs) / DismissLiftDurationMs, 0.0, 1.0)))
                : 1f;
        }
        else if (_phase == PortalMotionPhase.Selecting)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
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
            this,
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
            chosenSide, _originNormalized, awaken, unchosenWash, themeWash, veilLift,
            enterFog, enterReveal));
    }

    private void NotifyEntranceFrameCommitted(float enterFog, float enterReveal)
    {
        Volatile.Write(ref _committedEnterFog, enterFog);
        Volatile.Write(ref _committedEnterReveal, enterReveal);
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
            _peripatosDark = LoadSkImage("Portal/PeripatosDark.webp");
            _peripatosLight = LoadSkImage("Portal/PeripatosLight.webp");
            _ergasterionDark = LoadSkImage("Portal/ErgasterionDark.webp");
            _ergasterionLight = LoadSkImage("Portal/ErgasterionLight.webp");
            _ = ModePortalShaders.PortalEffect;
        }
    }

    private static SKImage? LoadSkImage(string relativeAsset)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Athena.UI/Assets/" + relativeAsset));
            using var bitmap = SKBitmap.Decode(stream);
            if (bitmap == null) return null;
            bitmap.SetImmutable();
            return SKImage.FromBitmap(bitmap);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ModePortalCanvas failed to decode asset {Asset}", relativeAsset);
            return null;
        }
    }

    private sealed class PortalDrawOperation(
        ModePortalCanvas owner,
        Rect bounds,
        SKImage? leftDark,
        SKImage? leftLight,
        SKImage? rightDark,
        SKImage? rightLight,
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
        Point origin,
        float awaken,
        float unchosenWash,
        float themeWash,
        float veilLift,
        float enterFog,
        float enterReveal) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (Math.Abs(chosenSide) > 0.5f && veilLift >= 0.998f) return;
            if (Math.Abs(chosenSide) < 0.5f && enterFog <= 0.002f) return;

            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null)
            {
                if (Math.Abs(chosenSide) < 0.5f)
                    owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
                return;
            }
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
                var alphaScalar = Math.Abs(chosenSide) > 0.5f ? (1f - veilLift) : enterFog;
                using var fallbackPaint = new SKPaint { Color = bg.WithAlpha((byte)(Math.Clamp(alphaScalar, 0f, 1f) * 255)) };
                canvas.DrawRect(0, 0, w, h, fallbackPaint);
                if (Math.Abs(chosenSide) < 0.5f)
                    owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
                return;
            }

            using var sLD = leftDark.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sLL = leftLight.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sRD = rightDark.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var sRL = rightLight.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);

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
                ["uOrigin"] = new[] { (float)origin.X, (float)origin.Y },
                ["uAwaken"] = awaken,
                ["uUnchosenWash"] = unchosenWash,
                ["uThemeWash"] = themeWash,
                ["uVeilLift"] = veilLift,
                ["uEnterFog"] = enterFog,
                ["uEnterReveal"] = enterReveal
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
            if (Math.Abs(chosenSide) < 0.5f)
                owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
        }
    }
}
