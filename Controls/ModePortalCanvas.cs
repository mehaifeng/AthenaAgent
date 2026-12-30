using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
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
/// 模式选择门廊原生 SkiaSharp 60fps 渲染控件：
/// - 默认双模式（ShowPolis = false）：Peripatos × Ergasterion 左右 50/50 羽化中缝拼接（悬停微移 ±2%，且不解码 Polis 资源）；
/// - 启用游戏模式时（ShowPolis = true）：Peripatos × Ergasterion × Polis 三栏手风琴（1/3 等宽，悬停展宽至 ~48%）；
/// - 实时通知 <see cref="SeamLayoutChanged"/> 使文字排版层与点击命中层与着色器边界逐帧完全同步；
/// - 漫游（Peripatos）与工坊（Ergasterion）使用内置无缝循环动态 WebP（SKCodec 错峰逐帧流式解码 + 引用计数帧租约），
///   隐藏或关闭门廊时立即停表并释放全部解码器与位图，零常驻内存与计时器开销。
/// </summary>
[SuppressMessage("Design", "CA1001",
    Justification = "Portal animated WebP tracks and timer are disposed in SetActive(false) and OnDetachedFromVisualTree.")]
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

    public static readonly StyledProperty<bool> ShowPolisProperty =
        AvaloniaProperty.Register<ModePortalCanvas, bool>(nameof(ShowPolis));

    public bool IsLightTheme { get => GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
    public Color ThemeCanvasColor { get => GetValue(ThemeCanvasColorProperty); set => SetValue(ThemeCanvasColorProperty, value); }
    public Color ThemeSurfaceColor { get => GetValue(ThemeSurfaceColorProperty); set => SetValue(ThemeSurfaceColorProperty, value); }
    public Color ThemeAccentColor { get => GetValue(ThemeAccentColorProperty); set => SetValue(ThemeAccentColorProperty, value); }
    public AppMode? HoveredMode { get => GetValue(HoveredModeProperty); set => SetValue(HoveredModeProperty, value); }
    public bool ShowPolis { get => GetValue(ShowPolisProperty); set => SetValue(ShowPolisProperty, value); }

    /// <summary>三栏动态手风琴比例变化时触发（参数为归一化左缝 seam1、右缝 seam2）。</summary>
    public event Action<double, double>? SeamLayoutChanged;

    public event EventHandler? EntranceChromeReady;
    public event EventHandler<AppMode>? TransitionStarted;
    public event EventHandler<AppMode>? TransitionCompleted;
    public event EventHandler? DismissCompleted;

    private PortalAssetTrack? _peripatosDark;
    private PortalAssetTrack? _peripatosLight;
    private PortalAssetTrack? _ergasterionDark;
    private PortalAssetTrack? _ergasterionLight;
    private PortalAssetTrack? _polisDark;
    private PortalAssetTrack? _polisLight;

    private DispatcherTimer? _timer;
    private bool _isActive;
    private bool _hasRenderedFrame;
    private PortalMotionPhase _phase = PortalMotionPhase.Idle;
    private AppMode _chosenMode;
    private long _phaseStartTimestamp;
    private long _playbackStartTimestamp;
    private bool _useManualPlaybackClock;
    private Point _originNormalized = new(0.5, 0.5);
    private bool _completionRaised;
    private bool _entranceChromeSignaled;
    private float _committedEnterFog;
    private float _committedEnterReveal;

    private const double ErgasterionDecodeStaggerMs = 40.0;

    internal bool IsActive => _isActive;
    internal bool HasActiveAnimatedDecoders =>
        (_peripatosDark?.IsAnimated == true) || (_peripatosLight?.IsAnimated == true)
        || (_ergasterionDark?.IsAnimated == true) || (_ergasterionLight?.IsAnimated == true);
    internal int ActivePeripatosFrameIndex => (IsLightTheme ? _peripatosLight : _peripatosDark)?.CurrentFrameIndex ?? -1;
    internal int ActiveErgasterionFrameIndex => (IsLightTheme ? _ergasterionLight : _ergasterionDark)?.CurrentFrameIndex ?? -1;

    /// <summary>当前手风琴左缝与右缝归一化位置（供测试与叠加层读取）。</summary>
    public double CurrentSeam1 => _seam1;
    public double CurrentSeam2 => _seam2;

    private float _themeMix;
    private float _canvasR = 0.031f, _canvasG = 0.031f, _canvasB = 0.039f;
    private float _surfaceR = 0.071f, _surfaceG = 0.071f, _surfaceB = 0.078f;
    private float _accentR = 0.878f, _accentG = 0.878f, _accentB = 0.878f;

    // Seam defaults: 2-mode (0.50 / 1.00) by default; 3-mode accordion (1/3 / 2/3) when ShowPolis == true
    private const float TwoModeIdleSeam1 = 0.50f;
    private const float TwoModeIdleSeam2 = 1.00f;
    private const float ThreeModeIdleSeam1 = 1f / 3f;
    private const float ThreeModeIdleSeam2 = 2f / 3f;
    private float _seam1 = TwoModeIdleSeam1;
    private float _seam2 = TwoModeIdleSeam2;
    private float _lastNotifiedSeam1 = TwoModeIdleSeam1;
    private float _lastNotifiedSeam2 = TwoModeIdleSeam2;

    // 3 panels: 0=Peripatos, 1=Ergasterion, 2=Polis
    private readonly float[] _spotX = { 0.17f, 0.50f, 0.83f };
    private readonly float[] _spotY = { 0.45f, 0.45f, 0.45f };
    private readonly float[] _targetSpotX = { 0.17f, 0.50f, 0.83f };
    private readonly float[] _targetSpotY = { 0.45f, 0.45f, 0.45f };
    private readonly float[] _radius = { 0f, 0f, 0f };
    private readonly float[] _targetRadius = { 0f, 0f, 0f };
    private readonly float[] _lit = { 0f, 0f, 0f };
    private readonly float[] _targetLit = { 0f, 0f, 0f };
    private readonly float[] _px = { 0f, 0f, 0f };
    private readonly float[] _py = { 0f, 0f, 0f };
    private readonly float[] _targetPx = { 0f, 0f, 0f };
    private readonly float[] _targetPy = { 0f, 0f, 0f };
    private readonly float[] _scale = { 1f, 1f, 1f };
    private readonly float[] _targetScale = { 1f, 1f, 1f };

    // Timelines (preserved exact timing harmony)
    private const double EnterFogDurationMs = 760.0;
    private const double EnterRevealStartMs = 460.0;
    private const double EnterRevealDurationMs = 1040.0;
    private const double EnterChromeReadyMs = 1220.0;
    private const double EnterTotalMs = 1560.0;

    private const double DismissWashDurationMs = 360.0;
    private const double DismissLiftStartMs = 220.0;
    private const double DismissLiftDurationMs = 460.0;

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
            HoveredModeProperty,
            ShowPolisProperty);
    }

    public ModePortalCanvas()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    public static int PanelIndexOf(AppMode mode) => mode switch
    {
        AppMode.Peripatos => 0,
        AppMode.Ergasterion => 1,
        AppMode.Polis => 2,
        _ => 1
    };

    public static AppMode ModeOfPanel(int index) => index switch
    {
        0 => AppMode.Peripatos,
        1 => AppMode.Ergasterion,
        _ => AppMode.Polis
    };

    public static (float Seam1, float Seam2) TargetSeamsFor(AppMode? hovered)
        => TargetSeamsFor(hovered, showPolis: true);

    public static (float Seam1, float Seam2) TargetSeamsFor(AppMode? hovered, bool showPolis)
    {
        if (!showPolis)
        {
            return hovered switch
            {
                AppMode.Peripatos => (0.52f, TwoModeIdleSeam2),
                AppMode.Ergasterion => (0.48f, TwoModeIdleSeam2),
                _ => (TwoModeIdleSeam1, TwoModeIdleSeam2)
            };
        }

        return hovered switch
        {
            AppMode.Peripatos => (0.48f, 0.74f),
            AppMode.Ergasterion => (0.26f, 0.74f),
            AppMode.Polis => (0.26f, 0.52f),
            _ => (ThreeModeIdleSeam1, ThreeModeIdleSeam2)
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowPolisProperty)
        {
            var showPolis = change.GetNewValue<bool>();
            if (!showPolis && HoveredMode == AppMode.Polis)
                HoveredMode = null;
            if (showPolis && _isActive)
                EnsureAssetsLoaded(includeDark: !IsLightTheme || _themeMix < 0.999f, includeLight: IsLightTheme || _themeMix > 0.001f, includePolis: true);
            var (s1, s2) = TargetSeamsFor(HoveredMode, showPolis);
            _seam1 = s1;
            _seam2 = s2;
            _lastNotifiedSeam1 = _seam1;
            _lastNotifiedSeam2 = _seam2;
            SeamLayoutChanged?.Invoke(_seam1, _seam2);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isActive)
        {
            EnsureAssetsLoaded(includeDark: !IsLightTheme, includeLight: IsLightTheme, includePolis: ShowPolis);
            if (!_completionRaised) StartTimer();
            InvalidateVisual();
            return;
        }
        if (IsEffectivelyVisible) SetActive(true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        ReleaseAllTracks();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetActive(bool active, bool playReverseEntrance = false, Point? entranceOriginNormalized = null)
    {
        if (!active)
        {
            _isActive = false;
            _hasRenderedFrame = false;
            _useManualPlaybackClock = false;
            StopTimer();
            ReleaseAllTracks();
            _phase = PortalMotionPhase.Idle;
            return;
        }

        _isActive = true;
        _hasRenderedFrame = false;
        _useManualPlaybackClock = false;
        _playbackStartTimestamp = Stopwatch.GetTimestamp();
        EnsureAssetsLoaded(includeDark: !IsLightTheme, includeLight: IsLightTheme, includePolis: ShowPolis);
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

    public void BeginSelection(AppMode mode, Point? pointerPoint = null)
    {
        if (!ShowPolis && mode == AppMode.Polis) return;
        if (_phase is PortalMotionPhase.Selecting or PortalMotionPhase.Dismissing) return;
        _isActive = true;
        _phase = PortalMotionPhase.Selecting;
        _chosenMode = mode;
        _completionRaised = false;
        _phaseStartTimestamp = Stopwatch.GetTimestamp();

        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        var defaultX = ShowPolis
            ? mode switch { AppMode.Peripatos => 0.24, AppMode.Ergasterion => 0.50, _ => 0.76 }
            : mode == AppMode.Peripatos ? 0.28 : 0.72;
        _originNormalized = pointerPoint is { } pt
            ? new Point(Math.Clamp(pt.X / w, 0.0, 1.0), Math.Clamp(pt.Y / h, 0.0, 1.0))
            : new Point(defaultX, 0.48);

        for (var i = 0; i < 3; i++)
        {
            _targetScale[i] = 1f;
            _targetPx[i] = 0f;
            _targetPy[i] = 0f;
        }

        HoveredMode = mode;
        TransitionStarted?.Invoke(this, mode);
        StartTimer();
        InvalidateVisual();
    }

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

    public void CompleteImmediately(AppMode mode)
    {
        if (!ShowPolis && mode == AppMode.Polis) return;
        _phase = PortalMotionPhase.Selecting;
        _chosenMode = mode;
        if (_completionRaised) return;
        _completionRaised = true;
        _isActive = false;
        StopTimer();
        ReleaseAllTracks();
        TransitionStarted?.Invoke(this, mode);
        TransitionCompleted?.Invoke(this, mode);
    }

    public AppMode ResolveModeAtNormalizedX(double nx)
        => !ShowPolis
            ? (nx < _seam1 ? AppMode.Peripatos : AppMode.Ergasterion)
            : (nx < _seam1 ? AppMode.Peripatos : nx < _seam2 ? AppMode.Ergasterion : AppMode.Polis);

    public void UpdatePointer(Point pos)
    {
        if (_phase != PortalMotionPhase.Idle) return;
        EnsureTimerRunningIfActive();
        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        var nx = (float)Math.Clamp(pos.X / w, 0.0, 1.0);
        var ny = (float)Math.Clamp(pos.Y / h, 0.0, 1.0);

        var mode = ResolveModeAtNormalizedX(nx);
        if (HoveredMode != mode)
        {
            SetHoverTargets(mode);
        }

        var idx = PanelIndexOf(mode);
        var centerX = idx switch
        {
            0 => _seam1 * 0.5f,
            1 => (_seam1 + _seam2) * 0.5f,
            _ => (_seam2 + 1f) * 0.5f
        };
        _targetSpotX[idx] = nx;
        _targetSpotY[idx] = ny;
        _targetPx[idx] = (centerX - nx) * 18f;
        _targetPy[idx] = (0.50f - ny) * 10f;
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
        if (!ShowPolis && mode == AppMode.Polis) mode = AppMode.Ergasterion;
        EnsureTimerRunningIfActive();
        SetHoverTargets(mode);
        if (mode is { } m)
        {
            var idx = PanelIndexOf(m);
            var (s1, s2) = TargetSeamsFor(m, ShowPolis);
            _targetSpotX[idx] = idx switch { 0 => s1 * 0.5f, 1 => (s1 + s2) * 0.5f, _ => (s2 + 1f) * 0.5f };
            _targetSpotY[idx] = 0.44f;
        }
    }

    private void EnsureTimerRunningIfActive()
    {
        if (_isActive && !_useManualPlaybackClock && _timer == null && !_completionRaised) StartTimer();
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
        var (idle1, idle2) = TargetSeamsFor(null, ShowPolis);
        _seam1 = idle1;
        _seam2 = idle2;
        _lastNotifiedSeam1 = _seam1;
        _lastNotifiedSeam2 = _seam2;
        SeamLayoutChanged?.Invoke(_seam1, _seam2);
        for (var i = 0; i < 3; i++)
        {
            _radius[i] = 0f; _lit[i] = 0f; _scale[i] = 1f; _px[i] = 0f; _py[i] = 0f;
        }
    }

    private void SetHoverTargets(AppMode? mode)
    {
        if (!ShowPolis && mode == AppMode.Polis) mode = null;
        HoveredMode = mode;
        var spotRadius = (float)Math.Clamp(Math.Max(Bounds.Width, 960) * 0.25, 250, 400);
        var activeIdx = mode is { } m ? PanelIndexOf(m) : -1;

        for (var i = 0; i < 3; i++)
        {
            if (i == activeIdx)
            {
                _targetRadius[i] = spotRadius;
                _targetLit[i] = 1f;
                _targetScale[i] = 1.012f;
            }
            else
            {
                _targetRadius[i] = 0f;
                _targetLit[i] = 0f;
                _targetScale[i] = activeIdx >= 0 ? 0.996f : 1f;
                _targetPx[i] = 0f;
                _targetPy[i] = 0f;
            }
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

        var accordionEase = _phase == PortalMotionPhase.Idle ? 0.13f : 0.06f;
        var (targetS1, targetS2) = _phase == PortalMotionPhase.Idle
            ? TargetSeamsFor(HoveredMode, ShowPolis)
            : _phase == PortalMotionPhase.Selecting
                ? TargetSeamsFor(_chosenMode, ShowPolis)
                : TargetSeamsFor(null, ShowPolis);
        _seam1 += (targetS1 - _seam1) * accordionEase;
        _seam2 += (targetS2 - _seam2) * accordionEase;

        if (Math.Abs(_seam1 - _lastNotifiedSeam1) > 0.0004f || Math.Abs(_seam2 - _lastNotifiedSeam2) > 0.0004f)
        {
            _lastNotifiedSeam1 = _seam1;
            _lastNotifiedSeam2 = _seam2;
            SeamLayoutChanged?.Invoke(_seam1, _seam2);
        }

        var relaxFactor = _phase == PortalMotionPhase.Idle ? 0.09f : 0.055f;
        for (var i = 0; i < 3; i++)
        {
            _spotX[i] += (_targetSpotX[i] - _spotX[i]) * 0.15f;
            _spotY[i] += (_targetSpotY[i] - _spotY[i]) * 0.15f;
            _radius[i] += (_targetRadius[i] - _radius[i]) * 0.11f;
            _lit[i] += (_targetLit[i] - _lit[i]) * 0.11f;
            _px[i] += (_targetPx[i] - _px[i]) * relaxFactor;
            _py[i] += (_targetPy[i] - _py[i]) * relaxFactor;
            _scale[i] += (_targetScale[i] - _scale[i]) * relaxFactor;
        }

        AdvanceAnimatedTracks();
        InvalidateVisual();
        AdvanceTimedPhase();
    }

    private void AdvanceAnimatedTracks()
    {
        if (_useManualPlaybackClock) return;
        // 纯薄雾入场前期不解码视频帧，保持首段过渡轻快。
        if (_phase == PortalMotionPhase.Entering)
        {
            var enterElapsed = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
            if (enterElapsed < EnterRevealStartMs) return;
        }

        var needDark = _themeMix < 0.999f;
        var needLight = _themeMix > 0.001f;
        EnsureAssetsLoaded(includeDark: needDark, includeLight: needLight, includePolis: ShowPolis);

        var elapsedMs = Stopwatch.GetElapsedTime(_playbackStartTimestamp).TotalMilliseconds;
        AdvanceTracksForElapsedMs(elapsedMs, needDark, needLight);
    }

    /// <summary>供无头测试确定性推进门廊动图时间轴（毫秒），冻结自动墙钟并暂停计时器以免软件 Skia 截帧陷入 16ms 抢占循环。</summary>
    internal void AdvanceAnimatedTracksForTesting(double elapsedMs)
    {
        _useManualPlaybackClock = true;
        StopTimer();
        var needDark = _themeMix < 0.999f || !IsLightTheme;
        var needLight = _themeMix > 0.001f || IsLightTheme;
        EnsureAssetsLoaded(includeDark: needDark, includeLight: needLight, includePolis: ShowPolis);
        AdvanceTracksForElapsedMs(elapsedMs, needDark, needLight);
        InvalidateVisual();
    }

    private void AdvanceTracksForElapsedMs(double elapsedMs, bool needDark, bool needLight)
    {
        // 漫游与工坊错峰 40ms 解码，确保任一 16ms UI 帧最多解码一张 540x720 帧。
        if (needDark)
        {
            _peripatosDark?.AdvanceToElapsedMs(elapsedMs);
            _ergasterionDark?.AdvanceToElapsedMs(elapsedMs + ErgasterionDecodeStaggerMs);
        }
        if (needLight)
        {
            _peripatosLight?.AdvanceToElapsedMs(elapsedMs);
            _ergasterionLight?.AdvanceToElapsedMs(elapsedMs + ErgasterionDecodeStaggerMs);
        }
    }

    private void AdvanceTimedPhase()
    {
        if (_phase == PortalMotionPhase.Entering)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_phaseStartTimestamp).TotalMilliseconds;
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
                ReleaseAllTracks();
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
                ReleaseAllTracks();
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
        var hoverIdx = HoveredMode is { } hm ? (float)PanelIndexOf(hm) : -1f;

        float chosenIdx = -1f;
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
            chosenIdx = PanelIndexOf(_chosenMode);
            awaken = (float)EaseOutSine(Math.Clamp(elapsedMs / AwakenDurationMs, 0.0, 1.0));
            unchosenWash = (float)EaseInOutSine(Math.Clamp(elapsedMs / UnchosenWashDurationMs, 0.0, 1.0));
            themeWash = elapsedMs > ThemeWashStartMs
                ? (float)EaseInOutSine(Math.Clamp((elapsedMs - ThemeWashStartMs) / ThemeWashDurationMs, 0.0, 1.0))
                : 0f;
            veilLift = elapsedMs > VeilLiftStartMs
                ? (float)EaseInOutSine(Math.Clamp((elapsedMs - VeilLiftStartMs) / VeilLiftDurationMs, 0.0, 1.0))
                : 0f;
        }

        var needDark = _themeMix < 0.999f;
        var needLight = _themeMix > 0.001f;
        EnsureAssetsLoaded(includeDark: needDark, includeLight: needLight, includePolis: ShowPolis);

        var leftDarkLease = needDark ? _peripatosDark?.AcquireCurrentFrame() : null;
        var leftLightLease = needLight ? _peripatosLight?.AcquireCurrentFrame() : null;
        var midDarkLease = needDark ? _ergasterionDark?.AcquireCurrentFrame() : null;
        var midLightLease = needLight ? _ergasterionLight?.AcquireCurrentFrame() : null;
        var rightDarkLease = needDark && ShowPolis ? _polisDark?.AcquireCurrentFrame() : null;
        var rightLightLease = needLight && ShowPolis ? _polisLight?.AcquireCurrentFrame() : null;

        context.Custom(new PortalDrawOperation(
            this,
            bounds,
            ShowPolis,
            leftDarkLease, leftLightLease,
            midDarkLease, midLightLease,
            rightDarkLease, rightLightLease,
            _themeMix,
            new[] { _canvasR, _canvasG, _canvasB },
            new[] { _surfaceR, _surfaceG, _surfaceB },
            new[] { _accentR, _accentG, _accentB },
            _seam1, _seam2, hoverIdx,
            new SKPoint(_spotX[0], _spotY[0]), _radius[0], _lit[0],
            new SKPoint(_spotX[1], _spotY[1]), _radius[1], _lit[1],
            new SKPoint(_spotX[2], _spotY[2]), _radius[2], _lit[2],
            new SKPoint(_px[0], _py[0]), new SKPoint(_px[1], _py[1]), new SKPoint(_px[2], _py[2]),
            _scale[0], _scale[1], _scale[2],
            chosenIdx, _originNormalized, awaken, unchosenWash, themeWash, veilLift,
            enterFog, enterReveal));
    }

    private void NotifyEntranceFrameCommitted(float enterFog, float enterReveal)
    {
        Volatile.Write(ref _committedEnterFog, enterFog);
        Volatile.Write(ref _committedEnterReveal, enterReveal);
    }

    private static double EaseOutSine(double t) => Math.Sin(t * Math.PI * 0.5);
    private static double EaseInOutSine(double t) => 0.5 - 0.5 * Math.Cos(Math.PI * t);

    private void EnsureAssetsLoaded(bool includeDark, bool includeLight, bool includePolis)
    {
        if (includeDark)
        {
            _peripatosDark ??= PortalAssetTrack.TryOpen("Portal/PeripatosDark.webp");
            _ergasterionDark ??= PortalAssetTrack.TryOpen("Portal/ErgasterionDark.webp");
            if (includePolis)
                _polisDark ??= PortalAssetTrack.TryOpen("Portal/PolisDark.webp");
        }
        if (includeLight)
        {
            _peripatosLight ??= PortalAssetTrack.TryOpen("Portal/PeripatosLight.webp");
            _ergasterionLight ??= PortalAssetTrack.TryOpen("Portal/ErgasterionLight.webp");
            if (includePolis)
                _polisLight ??= PortalAssetTrack.TryOpen("Portal/PolisLight.webp");
        }
        _ = ModePortalShaders.PortalEffect;
    }

    private void ReleaseAllTracks()
    {
        _peripatosDark?.Dispose(); _peripatosDark = null;
        _peripatosLight?.Dispose(); _peripatosLight = null;
        _ergasterionDark?.Dispose(); _ergasterionDark = null;
        _ergasterionLight?.Dispose(); _ergasterionLight = null;
        _polisDark?.Dispose(); _polisDark = null;
        _polisLight?.Dispose(); _polisLight = null;
    }

    /// <summary>供无头测试检查指定门廊资产的尺寸、帧数与循环时长。</summary>
    internal static (int Width, int Height, int FrameCount, double TotalDurationMs) InspectPortalAssetForTesting(string relativeAsset)
    {
        using var track = PortalAssetTrack.TryOpen(relativeAsset)
            ?? throw new InvalidOperationException($"Failed to open portal asset {relativeAsset}");
        using var frame = track.AcquireCurrentFrame()
            ?? throw new InvalidOperationException($"Portal asset {relativeAsset} has no decoded frame");
        return (frame.Width, frame.Height, track.FrameCount, track.TotalDurationMs);
    }

    private sealed class FrameLease(SKImage image, SKShader shader) : IDisposable
    {
        private int _refCount = 1;

        public SKImage Image => image;
        public SKShader Shader => shader;
        public int Width => image.Width;
        public int Height => image.Height;

        public FrameLease? TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0) return null;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return this;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                shader.Dispose();
                image.Dispose();
            }
        }
    }

    private sealed class PortalAssetTrack : IDisposable
    {
        private const int DefaultFrameDurationMs = 80;
        private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

        private SKData? _encodedData;
        private SKCodec? _codec;
        private SKCodecFrameInfo[] _frameInfos = Array.Empty<SKCodecFrameInfo>();
        private double[] _frameEndMs = Array.Empty<double>();
        private SKBitmap? _canvasBitmap;
        private SKBitmap? _restorePreviousBackup;
        private FrameLease? _currentLease;
        private int _decodedFrameIndex = -1;
        private int _currentFrameIndex = -1;
        private double _totalDurationMs;

        public bool IsAnimated => _codec != null && _frameInfos.Length > 1;
        public int FrameCount => _frameInfos.Length;
        public int CurrentFrameIndex => _currentFrameIndex;
        public double TotalDurationMs => _totalDurationMs;

        public static PortalAssetTrack? TryOpen(string relativeAsset)
        {
            var track = new PortalAssetTrack();
            if (track.Open(relativeAsset)) return track;
            track.Dispose();
            return null;
        }

        private bool Open(string relativeAsset)
        {
            try
            {
                var uri = new Uri("avares://Athena.Assets/Assets/" + relativeAsset);
                if (!AssetLoader.Exists(uri))
                {
                    Log.Warning("ModePortalCanvas asset missing: {Asset}", relativeAsset);
                    return false;
                }

                using var stream = AssetLoader.Open(uri);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);

                _encodedData = SKData.CreateCopy(ms.ToArray());
                _codec = SKCodec.Create(_encodedData);
                if (_codec == null)
                {
                    Log.Warning("ModePortalCanvas failed to create SKCodec for {Asset}", relativeAsset);
                    return false;
                }

                var infos = _codec.FrameInfo;
                if (infos == null || infos.Length <= 1)
                {
                    // Static WebP (e.g. PolisDark / PolisLight): decode once and immediately free codec & encoded buffer.
                    var staticInfo = new SKImageInfo(_codec.Info.Width, _codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
                    using var bmp = new SKBitmap(staticInfo);
                    var res = _codec.GetPixels(staticInfo, bmp.GetPixels());
                    if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
                        return false;
                    bmp.SetImmutable();
                    var img = SKImage.FromBitmap(bmp);
                    if (img == null) return false;
                    var shader = img.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling);
                    _currentLease = new FrameLease(img, shader);
                    _frameInfos = [new SKCodecFrameInfo { Duration = 0, RequiredFrame = -1 }];
                    _currentFrameIndex = 0;
                    _decodedFrameIndex = 0;
                    _codec.Dispose(); _codec = null;
                    _encodedData.Dispose(); _encodedData = null;
                    return true;
                }

                _frameInfos = infos;
                _frameEndMs = new double[infos.Length];
                double cumulative = 0;
                for (var i = 0; i < infos.Length; i++)
                {
                    var dur = infos[i].Duration > 0 ? infos[i].Duration : DefaultFrameDurationMs;
                    cumulative += dur;
                    _frameEndMs[i] = cumulative;
                }
                _totalDurationMs = cumulative;

                var info = new SKImageInfo(_codec.Info.Width, _codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                _canvasBitmap = new SKBitmap(info);
                return AdvanceToFrame(0);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "ModePortalCanvas failed to decode asset {Asset}", relativeAsset);
                return false;
            }
        }

        public FrameLease? AcquireCurrentFrame() => _currentLease?.TryAddRef();

        public bool AdvanceToElapsedMs(double elapsedMs)
        {
            if (_codec == null || _frameInfos.Length <= 1 || _totalDurationMs <= 0.0) return false;
            var wrapped = elapsedMs % _totalDurationMs;
            if (wrapped < 0) wrapped += _totalDurationMs;
            var idx = Array.BinarySearch(_frameEndMs, wrapped);
            if (idx < 0) idx = ~idx;
            else idx++;
            var target = Math.Clamp(idx, 0, _frameInfos.Length - 1);
            if (target == _currentFrameIndex) return false;
            return AdvanceToFrame(target);
        }

        private bool AdvanceToFrame(int targetFrame)
        {
            if (_codec == null || _canvasBitmap == null) return false;
            targetFrame = Math.Clamp(targetFrame, 0, _frameInfos.Length - 1);

            // Find the nearest independent keyframe (RequiredFrame < 0) at or before targetFrame
            // so seeks and loop wraps decode in O(1) without replaying intermediate frames.
            var startFrame = _decodedFrameIndex + 1;
            if (targetFrame < _decodedFrameIndex)
            {
                _decodedFrameIndex = -1;
                _restorePreviousBackup?.Dispose();
                _restorePreviousBackup = null;
                startFrame = 0;
            }
            for (var k = targetFrame; k >= startFrame; k--)
            {
                if (_frameInfos[k].RequiredFrame < 0)
                {
                    startFrame = k;
                    break;
                }
            }

            for (var i = startFrame; i <= targetFrame; i++)
            {
                var info = _frameInfos[i];
                var required = info.RequiredFrame;
                if (_decodedFrameIndex >= 0 && required != _decodedFrameIndex)
                {
                    var prevDisposal = _frameInfos[_decodedFrameIndex].DisposalMethod;
                    if (prevDisposal == SKCodecAnimationDisposalMethod.RestorePrevious && _restorePreviousBackup != null)
                        _restorePreviousBackup.CopyTo(_canvasBitmap);
                }
                if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
                {
                    _restorePreviousBackup ??= new SKBitmap(_canvasBitmap.Info);
                    _canvasBitmap.CopyTo(_restorePreviousBackup);
                }
                var prior = required >= 0 && required == _decodedFrameIndex ? required : -1;
                var res = _codec.GetPixels(_canvasBitmap.Info, _canvasBitmap.GetPixels(), new SKCodecOptions(i, prior));
                if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
                    return false;
                _decodedFrameIndex = i;
            }

            // _canvasBitmap is mutable so SKImage.FromBitmap makes an independent snapshot for thread-safe GPU rendering.
            var img = SKImage.FromBitmap(_canvasBitmap);
            if (img == null) return false;
            var shader = img.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling);
            var nextLease = new FrameLease(img, shader);
            var oldLease = Interlocked.Exchange(ref _currentLease, nextLease);
            oldLease?.Dispose();
            _currentFrameIndex = targetFrame;
            return true;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _currentLease, null)?.Dispose();
            _restorePreviousBackup?.Dispose(); _restorePreviousBackup = null;
            _canvasBitmap?.Dispose(); _canvasBitmap = null;
            _codec?.Dispose(); _codec = null;
            _encodedData?.Dispose(); _encodedData = null;
            _frameInfos = Array.Empty<SKCodecFrameInfo>();
            _frameEndMs = Array.Empty<double>();
        }
    }

    private sealed class PortalDrawOperation(
        ModePortalCanvas owner,
        Rect bounds,
        bool showPolis,
        FrameLease? leftDark, FrameLease? leftLight,
        FrameLease? midDark, FrameLease? midLight,
        FrameLease? rightDark, FrameLease? rightLight,
        float themeMix,
        float[] themeCanvas, float[] themeSurface, float[] themeAccent,
        float seam1, float seam2, float hoverIdx,
        SKPoint spot0, float radius0, float lit0,
        SKPoint spot1, float radius1, float lit1,
        SKPoint spot2, float radius2, float lit2,
        SKPoint px0, SKPoint px1, SKPoint px2,
        float scale0, float scale1, float scale2,
        float chosenIdx, Point origin,
        float awaken, float unchosenWash, float themeWash, float veilLift,
        float enterFog, float enterReveal) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
            leftDark?.Dispose();
            leftLight?.Dispose();
            midDark?.Dispose();
            midLight?.Dispose();
            rightDark?.Dispose();
            rightLight?.Dispose();
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (chosenIdx >= -0.5f && veilLift >= 0.998f) return;
            if (chosenIdx < -0.5f && enterFog <= 0.002f) return;

            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null)
            {
                if (chosenIdx < -0.5f) owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
                return;
            }
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var w = (float)bounds.Width;
            var h = (float)bounds.Height;

            // 纯薄雾入场前期 / 退场末期：走零纹理轻量着色器，避免软件 Skia 在 6 纹理大图着色器上卡顿。
            if (chosenIdx < -0.5f && enterReveal <= 0.001f && ModePortalShaders.MistEffect is { } mistEffect)
            {
                using var mistUniforms = new SKRuntimeEffectUniforms(mistEffect)
                {
                    ["uRes"] = new[] { w, h },
                    ["uThemeMix"] = themeMix,
                    ["uThemeCanvas"] = themeCanvas,
                    ["uThemeSurface"] = themeSurface,
                    ["uThemeAccent"] = themeAccent,
                    ["uOrigin"] = new[] { (float)origin.X, (float)origin.Y },
                    ["uEnterFog"] = enterFog
                };
                using var mistShader = mistEffect.ToShader(mistUniforms);
                using var mistPaint = new SKPaint { Shader = mistShader, IsAntialias = true };
                canvas.DrawRect(0, 0, w, h, mistPaint);
                owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
                return;
            }

            var showPolisFlag = showPolis ? 1f : 0f;

            // 单主题快速路径（99%+ 渲染帧）：仅绑定当前主题图像采样器与单一调色管线。
            SKRuntimeEffect? singleEffect = themeMix <= 0.001f
                ? ModePortalShaders.DarkPortalEffect
                : themeMix >= 0.999f
                    ? ModePortalShaders.LightPortalEffect
                    : null;
            if (singleEffect != null)
            {
                var useLight = themeMix >= 0.999f;
                var activeLeft = useLight ? leftLight : leftDark;
                var activeMid = useLight ? midLight : midDark;
                var activeRight = showPolis ? (useLight ? rightLight : rightDark) : activeMid;
                if (activeLeft == null || activeMid == null || activeRight == null)
                {
                    RenderFallbackFill(canvas, w, h);
                    return;
                }

                using var singleUniforms = new SKRuntimeEffectUniforms(singleEffect)
                {
                    ["uRes"] = new[] { w, h },
                    ["uLeftRes"] = new[] { (float)activeLeft.Width, (float)activeLeft.Height },
                    ["uMidRes"] = new[] { (float)activeMid.Width, (float)activeMid.Height },
                    ["uRightRes"] = new[] { (float)activeRight.Width, (float)activeRight.Height },
                    ["uThemeCanvas"] = themeCanvas,
                    ["uThemeSurface"] = themeSurface,
                    ["uThemeAccent"] = themeAccent,
                    ["uShowPolis"] = showPolisFlag,
                    ["uSeam1"] = seam1,
                    ["uSeam2"] = seam2,
                    ["uHoverIdx"] = hoverIdx,
                    ["uSpot0"] = new[] { spot0.X, spot0.Y },
                    ["uRadius0"] = radius0,
                    ["uLit0"] = lit0,
                    ["uSpot1"] = new[] { spot1.X, spot1.Y },
                    ["uRadius1"] = radius1,
                    ["uLit1"] = lit1,
                    ["uSpot2"] = new[] { spot2.X, spot2.Y },
                    ["uRadius2"] = radius2,
                    ["uLit2"] = lit2,
                    ["uParallax0"] = new[] { px0.X, px0.Y },
                    ["uParallax1"] = new[] { px1.X, px1.Y },
                    ["uParallax2"] = new[] { px2.X, px2.Y },
                    ["uScale0"] = scale0,
                    ["uScale1"] = scale1,
                    ["uScale2"] = scale2,
                    ["uChosenIdx"] = chosenIdx,
                    ["uOrigin"] = new[] { (float)origin.X, (float)origin.Y },
                    ["uAwaken"] = awaken,
                    ["uUnchosenWash"] = unchosenWash,
                    ["uThemeWash"] = themeWash,
                    ["uVeilLift"] = veilLift,
                    ["uEnterFog"] = enterFog,
                    ["uEnterReveal"] = enterReveal
                };
                using var singleChildren = new SKRuntimeEffectChildren(singleEffect)
                {
                    ["uLeft"] = activeLeft.Shader,
                    ["uMid"] = activeMid.Shader,
                    ["uRight"] = activeRight.Shader
                };
                using var singleShader = singleEffect.ToShader(singleUniforms, singleChildren);
                using var singlePaint = new SKPaint { Shader = singleShader, IsAntialias = true };
                canvas.DrawRect(0, 0, w, h, singlePaint);
                if (chosenIdx < -0.5f) owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
                return;
            }

            var effect = ModePortalShaders.PortalEffect;
            var boundRightDark = showPolis ? rightDark : midDark;
            var boundRightLight = showPolis ? rightLight : midLight;
            if (effect == null || leftDark == null || leftLight == null
                || midDark == null || midLight == null
                || boundRightDark == null || boundRightLight == null)
            {
                RenderFallbackFill(canvas, w, h);
                return;
            }

            using var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["uRes"] = new[] { w, h },
                ["uLeftRes"] = new[] { (float)leftDark.Width, (float)leftDark.Height },
                ["uMidRes"] = new[] { (float)midDark.Width, (float)midDark.Height },
                ["uRightRes"] = new[] { (float)boundRightDark.Width, (float)boundRightDark.Height },
                ["uThemeMix"] = themeMix,
                ["uThemeCanvas"] = themeCanvas,
                ["uThemeSurface"] = themeSurface,
                ["uThemeAccent"] = themeAccent,
                ["uShowPolis"] = showPolisFlag,
                ["uSeam1"] = seam1,
                ["uSeam2"] = seam2,
                ["uHoverIdx"] = hoverIdx,
                ["uSpot0"] = new[] { spot0.X, spot0.Y },
                ["uRadius0"] = radius0,
                ["uLit0"] = lit0,
                ["uSpot1"] = new[] { spot1.X, spot1.Y },
                ["uRadius1"] = radius1,
                ["uLit1"] = lit1,
                ["uSpot2"] = new[] { spot2.X, spot2.Y },
                ["uRadius2"] = radius2,
                ["uLit2"] = lit2,
                ["uParallax0"] = new[] { px0.X, px0.Y },
                ["uParallax1"] = new[] { px1.X, px1.Y },
                ["uParallax2"] = new[] { px2.X, px2.Y },
                ["uScale0"] = scale0,
                ["uScale1"] = scale1,
                ["uScale2"] = scale2,
                ["uChosenIdx"] = chosenIdx,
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
                ["uLeftDark"] = leftDark.Shader,
                ["uLeftLight"] = leftLight.Shader,
                ["uMidDark"] = midDark.Shader,
                ["uMidLight"] = midLight.Shader,
                ["uRightDark"] = boundRightDark.Shader,
                ["uRightLight"] = boundRightLight.Shader
            };

            using var shader = effect.ToShader(uniforms, children);
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawRect(0, 0, w, h, paint);
            if (chosenIdx < -0.5f) owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
        }

        private void RenderFallbackFill(SKCanvas canvas, float w, float h)
        {
            var bg = new SKColor(
                (byte)Math.Clamp(Math.Round(themeCanvas[0] * 255f), 0, 255),
                (byte)Math.Clamp(Math.Round(themeCanvas[1] * 255f), 0, 255),
                (byte)Math.Clamp(Math.Round(themeCanvas[2] * 255f), 0, 255));
            var alphaScalar = chosenIdx >= -0.5f ? (1f - veilLift) : enterFog;
            using var fallbackPaint = new SKPaint { Color = bg.WithAlpha((byte)(Math.Clamp(alphaScalar, 0f, 1f) * 255)) };
            canvas.DrawRect(0, 0, w, h, fallbackPaint);
            if (chosenIdx < -0.5f) owner.NotifyEntranceFrameCommitted(enterFog, enterReveal);
        }
    }
}
