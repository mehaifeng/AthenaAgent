using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// Glaux 活体猫头鹰 SkiaSharp 渲染控件：
/// - 惰性解码 9 组 512×512 全不透明 RGB 通道打包 2D 图集（R=线条、G=剪影、B=虹膜），逐帧切片消除帧间串色，
///   通过画布变换驱动三线性 Mipmap（缩小）与 Catmull-Rom 双三次滤波（放大），全尺寸下线条圆润细腻无锯齿；
/// - 完整支持 8 组 24fps 帧动画（初次飞入落地、久别醒来、3 组闲置微动作、3 组点按/双击/长按轻抚交互）、小憩呼吸，
///   以及鼠标围绕快速转圈触发的 60fps 矢量级「眩晕」动画（螺旋眼 + 失衡摇晃 + 头顶星环 + 甩头恢复）；
/// - 隐藏或卸载时自动停止计时器，零闲置 CPU 占用。
/// </summary>
public sealed class GlauxAvatarControl : Control
{
    public const int DefaultSpriteFrameSize = 512;
    private const double DizzyDurationMs = 2600.0;
    private const double DizzyRecoveryStartMs = 2050.0;
    private const double DizzyCooldownMs = 1200.0;
    private const double OrbitWindowMs = 1400.0;
    private const double OrbitResetGapMs = 280.0;
    private const double OrbitTriggerRadians = 2.25 * 2.0 * Math.PI;

    public static readonly StyledProperty<bool> IsLightThemeProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, bool>(nameof(IsLightTheme));

    public static readonly StyledProperty<Color> ThemeFillColorProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, Color>(nameof(ThemeFillColor), Color.Parse("#121214"));

    public static readonly StyledProperty<Color> ThemeLineColorProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, Color>(nameof(ThemeLineColor), Color.Parse("#F2F2F2"));

    public static readonly StyledProperty<Color> ThemeEyeColorProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, Color>(nameof(ThemeEyeColor), Color.Parse("#E0E0E0"));

    public static readonly StyledProperty<Color> ThemeEyeBackColorProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, Color>(nameof(ThemeEyeBackColor), Color.Parse("#121214"));

    public static readonly StyledProperty<bool> DrawFillProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, bool>(nameof(DrawFill), true);

    public static readonly StyledProperty<bool> EnableAutoIdleProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, bool>(nameof(EnableAutoIdle), true);

    public static readonly StyledProperty<bool> EnablePointerInteractionsProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, bool>(nameof(EnablePointerInteractions), true);

    public static readonly StyledProperty<bool> ReducedMotionProperty =
        AvaloniaProperty.Register<GlauxAvatarControl, bool>(nameof(ReducedMotion), false);

    public bool IsLightTheme { get => GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
    public Color ThemeFillColor { get => GetValue(ThemeFillColorProperty); set => SetValue(ThemeFillColorProperty, value); }
    public Color ThemeLineColor { get => GetValue(ThemeLineColorProperty); set => SetValue(ThemeLineColorProperty, value); }
    public Color ThemeEyeColor { get => GetValue(ThemeEyeColorProperty); set => SetValue(ThemeEyeColorProperty, value); }
    public Color ThemeEyeBackColor { get => GetValue(ThemeEyeBackColorProperty); set => SetValue(ThemeEyeBackColorProperty, value); }
    public bool DrawFill { get => GetValue(DrawFillProperty); set => SetValue(DrawFillProperty, value); }
    public bool EnableAutoIdle { get => GetValue(EnableAutoIdleProperty); set => SetValue(EnableAutoIdleProperty, value); }
    public bool EnablePointerInteractions { get => GetValue(EnablePointerInteractionsProperty); set => SetValue(EnablePointerInteractionsProperty, value); }
    public bool ReducedMotion { get => GetValue(ReducedMotionProperty); set => SetValue(ReducedMotionProperty, value); }

    public event EventHandler<string>? AnimationCompleted;
    public event EventHandler<string>? ReactionTriggered;

    internal enum PlaybackMode
    {
        Live,
        Play,
        Doze,
        Dizzy
    }

    internal readonly record struct EyeMetrics(float Cx, float Cy, float PupilRadius, float SocketRadius, float StrokeWidth);

    private readonly record struct ManifestEntry(int Frames, int Size, int Cols, int Rows);

    private sealed record SequenceDef(
        string Key,
        (int Frame, int Ticks)[] Exposure,
        int? HoldStart = null,
        int? HoldMid = null,
        int? HoldEnd = null);

    private sealed class FrameSlice
    {
        public required SKImage Image { get; init; }
        public required SKShader DownscaleShader { get; init; }
        public required SKShader UpscaleShader { get; init; }
        public byte[]? RawRgbaPixels { get; init; }
    }

    private sealed class PackedSprite
    {
        public required FrameSlice[] Frames { get; init; }
        public required int FrameSize { get; init; }
        public int FrameCount => Frames.Length;
    }

    private struct OrbitSample
    {
        public double TimestampMs;
        public double DeltaRad;
    }

    private static readonly Dictionary<string, SequenceDef> Sequences = new(StringComparer.Ordinal)
    {
        ["land"] = new("land",
            [(0,2),(1,2),(2,2),(3,2),(4,2),(5,2),(6,2),(7,3),(8,2),(9,2),(10,3),(11,2),(12,2),(13,2),(14,2),(15,2),(16,2),(17,2),(18,2),(19,2),(20,2),(21,3),(22,3),(23,5),(24,2),(25,2),(26,2),(27,2),(28,2),(29,0)]),
        ["wake"] = new("wake",
            [(1,4),(2,4),(1,3),(4,4),(5,4),(6,4),(7,3),(8,3),(9,3),(10,2),(11,3),(12,5),(13,3),(14,2),(15,2),(16,3),(17,3),(18,2),(19,2),(20,2),(21,2),(22,3),(23,5),(24,2),(25,2),(26,2),(27,2),(28,2),(29,0)]),
        ["tilt"] = new("tilt",
            [(0,2),(1,2),(2,2),(3,4),(4,4),(5,2),(6,2),(7,2),(8,2),(9,4),(10,3),(11,3),(12,2),(13,2),(14,2),(15,2),(16,2),(17,2),(18,0)]),
        ["preen"] = new("preen",
            [(0,2),(1,2),(2,2),(3,3),(4,3),(5,2),(6,3),(7,4),(8,2),(9,2),(10,2),(11,3),(12,2),(13,2),(14,2),(15,0)]),
        ["turn"] = new("turn",
            [(0,3),(1,2),(2,2),(3,2),(4,4),(5,6),(6,3),(7,1),(8,2),(9,4),(10,4),(11,3),(12,2),(13,2),(14,2),(15,0)]),
        ["poke"] = new("poke",
            [(0,1),(1,2),(2,2),(3,3),(4,2),(5,2),(6,2),(7,2),(8,2),(9,3),(10,4),(11,2),(12,2),(13,2),(14,2),(15,0)]),
        ["happy"] = new("happy",
            [(0,1),(1,2),(2,2),(3,3),(4,2),(5,2),(6,2),(7,3),(8,2),(9,2),(10,2),(11,2),(12,3),(13,2),(14,2),(15,0)]),
        ["pet"] = new("pet",
            [(0,2),(1,2),(2,2),(3,2),(4,3),(5,3),(6,4),(7,3),(8,3),(9,3),(10,4),(11,3),(12,3),(13,2),(14,2),(15,2),(16,2),(17,0)],
            HoldStart: 5, HoldMid: 8, HoldEnd: 12),
    };

    private static readonly (int Frame, int Ticks)[] DozeExposure =
        [(1, 11), (2, 11), (1, 10), (0, 11)];

    private static readonly string[] IdleMicroPool = ["tilt", "preen", "turn"];

    private static readonly SKSamplingOptions DownscaleSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKSamplingOptions UpscaleSampling = new(SKCubicResampler.CatmullRom);

    private static readonly object AssetGate = new();
    private static Dictionary<string, ManifestEntry>? _manifest;
    private static readonly Dictionary<string, PackedSprite> LoadedSprites = new(StringComparer.Ordinal);
    private static IReadOnlyList<EyeMetrics>? _canonicalEyes;
    private static bool _idleAttempted;

    private readonly Random _rng = new();
    private readonly List<Visual> _observedAncestors = new();
    private DispatcherTimer? _timer;
    private DispatcherTimer? _holdTimer;
    private DispatcherTimer? _rubReleaseTimer;
    private DispatcherTimer? _wakeDelayTimer;

    private PlaybackMode _mode = PlaybackMode.Live;
    private string _activeKey = "idle";
    private int _exposureIndex;
    private int _currentFrame;
    private bool _holding;
    private bool _earlyExit;
    private Action? _onCompletedOnce;

    private double _stepStartMs;
    private double _liveStartMs;
    private double _nextBlinkMs;
    private double _blinkStartMs = -1;
    private bool _doubleBlink;
    private double _nextIdleMs;
    private string _lastIdleKey = string.Empty;

    // 眩晕动画状态
    private double _dizzyStartMs;
    private double _dizzyElapsedMs;
    private double _dizzyCooldownUntilMs;
    private float _dizzyDirection = 1f;

    // 鼠标绕圈检测环形缓冲（零堆分配）
    private readonly OrbitSample[] _orbitRing = new OrbitSample[96];
    private int _orbitWriteIdx;
    private int _orbitCount;
    private bool _hasOrbitPrev;
    private Point _lastOrbitPoint;
    private double _lastOrbitAngle;
    private double _lastOrbitSampleMs;

    private float _eyeX;
    private float _eyeY;
    private float _tiltRad;
    private bool _hasPointerSample;
    private Point _lastPointerInControl;

    // 鼠标点按 / 长按 / 头顶轻抚状态
    private bool _isPointerHolding;
    private double _lastTapMs;
    private int _rubDir;
    private int _rubCount;
    private double _rubLastX;
    private double _rubLastMs;

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();

    internal PlaybackMode CurrentMode => _mode;
    internal string CurrentAnimationKey => _activeKey;
    internal int CurrentFrameIndex => _currentFrame;
    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    internal static bool HasIdleAsset => EnsureSpriteLoaded("idle") != null;
    internal static int LoadedIdleFrameSize => EnsureSpriteLoaded("idle")?.FrameSize ?? DefaultSpriteFrameSize;
    internal static IReadOnlyList<EyeMetrics> CanonicalEyes
    {
        get
        {
            EnsureSpriteLoaded("idle");
            return _canonicalEyes ?? Array.Empty<EyeMetrics>();
        }
    }

    static GlauxAvatarControl()
    {
        AffectsRender<GlauxAvatarControl>(
            IsLightThemeProperty,
            ThemeFillColorProperty,
            ThemeLineColorProperty,
            ThemeEyeColorProperty,
            ThemeEyeBackColorProperty,
            DrawFillProperty,
            ReducedMotionProperty);
    }

    public GlauxAvatarControl()
    {
        ClipToBounds = false;
        var now = NowMs();
        _liveStartMs = now;
        _nextBlinkMs = now + 1800;
        _nextIdleMs = now + 6500 + _rng.NextDouble() * 4000;
    }

    /// <summary>同步来自宿主窗口或局部主题资源的配色（与 9 套调色盘和浅/深色自动对齐）。</summary>
    public void SyncThemeColors(bool isLight, Color surface, Color raised, Color text, Color accent)
    {
        IsLightTheme = isLight;
        ThemeFillColor = surface;
        ThemeLineColor = text;
        ThemeEyeColor = accent;
        ThemeEyeBackColor = DrawFill ? surface : raised;
    }

    /// <summary>播放初次进入或标题栏登场的 30 帧「飞入落地」入场动画。</summary>
    public void PlayEntrance(Action? onCompleted = null)
    {
        CancelWakeDelay();
        if (ReducedMotion)
        {
            EnterLive(NowMs());
            onCompleted?.Invoke();
            AnimationCompleted?.Invoke(this, "land");
            return;
        }
        Play("land", hold: false, onCompleted: onCompleted);
    }

    /// <summary>播放久别重开的小憩停顿 → 30 帧「醒来」动画。</summary>
    public void PlayWakeUp(Action? onCompleted = null, int dozeDelayMs = 600)
    {
        CancelWakeDelay();
        if (ReducedMotion)
        {
            EnterLive(NowMs());
            onCompleted?.Invoke();
            AnimationCompleted?.Invoke(this, "wake");
            return;
        }

        if (dozeDelayMs <= 0)
        {
            Play("wake", hold: false, onCompleted: onCompleted);
            return;
        }

        EnterDoze();
        _wakeDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(dozeDelayMs) };
        _wakeDelayTimer.Tick += (_, _) =>
        {
            CancelWakeDelay();
            Play("wake", hold: false, onCompleted: onCompleted);
        };
        _wakeDelayTimer.Start();
    }

    /// <summary>静默取消当前播放中的过渡动画并回到 Live 待机态（不触发 AnimationCompleted）。</summary>
    public void ResetToLiveSilent()
    {
        CancelWakeDelay();
        StopHoldTimer();
        StopRubTimer();
        _holding = false;
        _earlyExit = false;
        _isPointerHolding = false;
        _rubCount = 0;
        _onCompletedOnce = null;
        _mode = PlaybackMode.Live;
        _activeKey = "idle";
        _currentFrame = 0;
        _dizzyElapsedMs = 0;
        _liveStartMs = NowMs();
        InvalidateVisual();
    }

    /// <summary>进入柔和呼吸小憩循环。</summary>
    public void EnterDoze()
    {
        CancelWakeDelay();
        EnsureSpriteLoaded("wake");
        _activeKey = "wake";
        _mode = PlaybackMode.Doze;
        _exposureIndex = 0;
        _currentFrame = DozeExposure[0].Frame;
        _stepStartMs = NowMs();
        InvalidateVisual();
    }

    /// <summary>触发指定动作（tilt / preen / turn / poke / happy / pet / land / wake / dizzy）。</summary>
    public void PlayReaction(string key, bool hold = false, Action? onCompleted = null)
    {
        CancelWakeDelay();
        if (string.Equals(key, "dizzy", StringComparison.Ordinal))
        {
            if (ReducedMotion)
            {
                EnterLive(NowMs());
                onCompleted?.Invoke();
                AnimationCompleted?.Invoke(this, "dizzy");
                return;
            }
            EnterDizzy(direction: 1f, now: NowMs(), onCompleted: onCompleted);
            return;
        }

        if (!Sequences.ContainsKey(key)) return;
        if (ReducedMotion)
        {
            EnterLive(NowMs());
            onCompleted?.Invoke();
            AnimationCompleted?.Invoke(this, key);
            return;
        }
        Play(key, hold, onCompleted);
    }

    /// <summary>由宿主在窗口级指针移动时传入相对窗口坐标，驱动目光跟随与围绕转圈眩晕检测。</summary>
    public void UpdatePointerFromWindow(Visual referenceVisual, Point pointerInReference)
    {
        if (!IsVisible || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var mapped = referenceVisual.TranslatePoint(pointerInReference, this);
        if (mapped.HasValue)
        {
            _lastPointerInControl = mapped.Value;
            _hasPointerSample = true;
            TrackOrbitGesture(mapped.Value, NowMs());
        }
    }

    public void ClearPointerTracking()
    {
        _hasPointerSample = false;
        ResetOrbitAccumulator();
    }

    /// <summary>供测试显式推进动画时钟（无需真实等待计时器）。</summary>
    internal void AdvanceForTest(double elapsedMs) => StepAnimation(NowMs() + elapsedMs);

    /// <summary>供测试在确定性绝对时钟刻下推进动画状态。</summary>
    internal void StepAtForTest(double timestampMs) => StepAnimation(timestampMs);

    internal static double CurrentClockMs => NowMs();

    /// <summary>供无头测试以确定性时间戳喂入指针轨迹，验证围绕转圈触发与抗误触逻辑。</summary>
    internal void FeedOrbitSampleForTest(Point localPoint, double timestampMs)
    {
        _lastPointerInControl = localPoint;
        _hasPointerSample = true;
        TrackOrbitGesture(localPoint, timestampMs);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachAncestorVisibilityListeners();
        EnsureSpriteLoaded("idle");
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachAncestorVisibilityListeners();
        StopAllTimers();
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
            UpdateTimerState();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == ReducedMotionProperty)
        {
            UpdateTimerState();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!EnablePointerInteractions) return;
        if (IsProtectedTransitionSequence()) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        _isPointerHolding = false;
        StopHoldTimer();
        _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _holdTimer.Tick += (_, _) =>
        {
            StopHoldTimer();
            _isPointerHolding = true;
            Play("pet", hold: true);
            ReactionTriggered?.Invoke(this, "pet");
        };
        _holdTimer.Start();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!EnablePointerInteractions) return;
        if (IsProtectedTransitionSequence()) return;
        StopHoldTimer();
        if (_isPointerHolding)
        {
            _isPointerHolding = false;
            ReleaseHold();
            return;
        }

        var now = NowMs();
        if (now - _lastTapMs < 380)
        {
            _lastTapMs = 0;
            Play("happy");
            ReactionTriggered?.Invoke(this, "happy");
        }
        else
        {
            _lastTapMs = now;
            Play("poke");
            ReactionTriggered?.Invoke(this, "poke");
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        StopHoldTimer();
        if (_isPointerHolding)
        {
            _isPointerHolding = false;
            ReleaseHold();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        StopHoldTimer();
        if (_isPointerHolding)
        {
            _isPointerHolding = false;
            ReleaseHold();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var now = NowMs();
        _lastPointerInControl = pos;
        _hasPointerSample = true;

        if (!EnablePointerInteractions || ReducedMotion) return;

        TrackOrbitGesture(pos, now);
        if (_mode == PlaybackMode.Dizzy || IsProtectedTransitionSequence()) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        // 头顶区域来回轻抚触发眯眼享受
        if (pos.Y > h * 0.52 || pos.X < w * 0.16 || pos.X > w * 0.84) return;
        var dx = pos.X - _rubLastX;
        if (Math.Abs(dx) < 6) return;
        _rubLastX = pos.X;

        var dir = dx > 0 ? 1 : -1;
        if (now - _rubLastMs > 900) _rubCount = 0;
        if (dir != _rubDir)
        {
            _rubDir = dir;
            _rubCount++;
            _rubLastMs = now;
        }

        if (_rubCount >= 3)
        {
            if (!(_mode == PlaybackMode.Play && _activeKey == "pet" && _holding))
            {
                Play("pet", hold: true);
                ReactionTriggered?.Invoke(this, "pet");
            }

            StopRubTimer();
            _rubReleaseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _rubReleaseTimer.Tick += (_, _) =>
            {
                StopRubTimer();
                ReleaseHold();
                _rubCount = 0;
            };
            _rubReleaseTimer.Start();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = (float)Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 1f) return;

        var spriteKey = _mode is PlaybackMode.Live or PlaybackMode.Dizzy ? "idle" : _activeKey;
        var sprite = EnsureSpriteLoaded(spriteKey) ?? EnsureSpriteLoaded("idle");
        if (sprite == null) return;

        var now = NowMs();
        var drawX = (float)((Bounds.Width - size) * 0.5);
        var drawY = (float)((Bounds.Height - size) * 0.5);

        var breathe = _mode == PlaybackMode.Live && !ReducedMotion
            ? MathF.Sin((float)((now - _liveStartMs) / 1000.0 * 2.0 * Math.PI / 4.4)) * 0.011f
            : 0f;

        var lid = _mode == PlaybackMode.Live && !ReducedMotion ? ComputeEyelidClosure(now) : 0f;

        context.Custom(new AvatarDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            new Rect(drawX, drawY, size, size),
            sprite,
            _mode,
            _currentFrame,
            DrawFill,
            ThemeFillColor,
            ThemeEyeColor,
            ThemeLineColor,
            ThemeEyeBackColor,
            breathe,
            _tiltRad,
            _eyeX,
            _eyeY,
            lid,
            (float)_dizzyElapsedMs,
            _dizzyDirection,
            _canonicalEyes ?? Array.Empty<EyeMetrics>()));
    }

    private bool IsProtectedTransitionSequence()
        => _mode == PlaybackMode.Play && (_activeKey == "land" || _activeKey == "wake");

    private void TrackOrbitGesture(Point pos, double now)
    {
        if (!EnablePointerInteractions || ReducedMotion) return;
        if (_mode == PlaybackMode.Dizzy || now < _dizzyCooldownUntilMs) return;
        if (IsProtectedTransitionSequence()) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        var size = Math.Min(w, h);
        if (size <= 1) return;

        // 过滤由窗口与控件两层重复送入的同坐标微距点，防止重复计角
        if (_hasOrbitPrev)
        {
            var moveDx = pos.X - _lastOrbitPoint.X;
            var moveDy = pos.Y - _lastOrbitPoint.Y;
            if (moveDx * moveDx + moveDy * moveDy < 6.25) return;
        }

        var cx = w * 0.5;
        var cy = h * 0.45;
        var rx = pos.X - cx;
        var ry = pos.Y - cy;
        var dist = Math.Sqrt(rx * rx + ry * ry);
        var rMin = Math.Max(8.0, size * 0.14);
        var rMax = Math.Max(size * 2.2, 145.0);

        if (dist < rMin || dist > rMax)
        {
            _hasOrbitPrev = false;
            return;
        }

        var angle = Math.Atan2(ry, rx);
        if (!_hasOrbitPrev || (now - _lastOrbitSampleMs) > OrbitResetGapMs)
        {
            _hasOrbitPrev = true;
            _lastOrbitPoint = pos;
            _lastOrbitAngle = angle;
            _lastOrbitSampleMs = now;
            return;
        }

        var dTheta = WrapPi(angle - _lastOrbitAngle);
        _lastOrbitPoint = pos;
        _lastOrbitAngle = angle;
        _lastOrbitSampleMs = now;

        if (Math.Abs(dTheta) < 0.025) return;

        _orbitRing[_orbitWriteIdx] = new OrbitSample { TimestampMs = now, DeltaRad = dTheta };
        _orbitWriteIdx = (_orbitWriteIdx + 1) % _orbitRing.Length;
        if (_orbitCount < _orbitRing.Length) _orbitCount++;

        var cutoff = now - OrbitWindowMs;
        double netAngle = 0;
        for (var i = 0; i < _orbitCount; i++)
        {
            var s = _orbitRing[i];
            if (s.TimestampMs >= cutoff && s.TimestampMs <= now)
            {
                netAngle += s.DeltaRad;
            }
        }

        if (Math.Abs(netAngle) >= OrbitTriggerRadians)
        {
            var direction = netAngle >= 0 ? 1f : -1f;
            ResetOrbitAccumulator();
            EnterDizzy(direction, now);
            ReactionTriggered?.Invoke(this, "dizzy");
        }
    }

    private void ResetOrbitAccumulator()
    {
        _orbitWriteIdx = 0;
        _orbitCount = 0;
        _hasOrbitPrev = false;
    }

    private static double WrapPi(double rad)
    {
        while (rad > Math.PI) rad -= 2.0 * Math.PI;
        while (rad < -Math.PI) rad += 2.0 * Math.PI;
        return rad;
    }

    private void EnterDizzy(float direction, double now, Action? onCompleted = null)
    {
        CancelWakeDelay();
        StopHoldTimer();
        StopRubTimer();
        _holding = false;
        _earlyExit = false;
        _isPointerHolding = false;
        _rubCount = 0;
        EnsureSpriteLoaded("idle");
        _activeKey = "dizzy";
        _mode = PlaybackMode.Dizzy;
        _currentFrame = 0;
        _dizzyStartMs = now;
        _dizzyElapsedMs = 0;
        _dizzyDirection = direction >= 0 ? 1f : -1f;
        _onCompletedOnce = onCompleted;
        InvalidateVisual();
    }

    private void Play(string key, bool hold = false, Action? onCompleted = null)
    {
        if (!Sequences.TryGetValue(key, out var seq)) return;
        EnsureSpriteLoaded(key);
        _activeKey = key;
        _mode = PlaybackMode.Play;
        _holding = hold;
        _earlyExit = false;
        _onCompletedOnce = onCompleted;
        _exposureIndex = 0;
        _currentFrame = seq.Exposure[0].Frame;
        _stepStartMs = NowMs();
        UpdateTimerState();
        InvalidateVisual();
    }

    private void ReleaseHold()
    {
        if (_holding)
        {
            _holding = false;
            _earlyExit = true;
        }
    }

    private void EnterLive(double now)
    {
        var completedKey = _activeKey;
        var wasPlayingOrDizzy = _mode is PlaybackMode.Play or PlaybackMode.Dizzy;
        if (_mode == PlaybackMode.Dizzy)
        {
            _dizzyCooldownUntilMs = now + DizzyCooldownMs;
        }
        _mode = PlaybackMode.Live;
        _activeKey = "idle";
        _currentFrame = 0;
        _dizzyElapsedMs = 0;
        _liveStartMs = now;
        _nextBlinkMs = now + 1500 + _rng.NextDouble() * 2000;
        _nextIdleMs = now + 6500 + _rng.NextDouble() * 4500;
        var callback = _onCompletedOnce;
        _onCompletedOnce = null;
        callback?.Invoke();
        if (wasPlayingOrDizzy)
        {
            AnimationCompleted?.Invoke(this, completedKey);
        }
    }

    private TimeSpan DesiredTimerInterval()
    {
        // 动作播放/眩晕/指针跟随保持高帧率；静默呼吸与打盹态降至 20fps 以避免空转吃满 CPU。
        if (_mode is PlaybackMode.Play or PlaybackMode.Dizzy || _hasPointerSample || _isPointerHolding)
            return TimeSpan.FromMilliseconds(16);
        return TimeSpan.FromMilliseconds(50);
    }

    private void UpdateTimerState()
    {
        var shouldRun = VisualRoot != null && IsEffectivelyVisible && !ReducedMotion;
        if (shouldRun)
        {
            var interval = DesiredTimerInterval();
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
                _timer.Start();
            }
        }
        else
        {
            _timer?.Stop();
        }
    }

    private void StopAllTimers()
    {
        _timer?.Stop();
        StopHoldTimer();
        StopRubTimer();
        CancelWakeDelay();
    }

    private void StopHoldTimer()
    {
        _holdTimer?.Stop();
        _holdTimer = null;
    }

    private void StopRubTimer()
    {
        _rubReleaseTimer?.Stop();
        _rubReleaseTimer = null;
    }

    private void CancelWakeDelay()
    {
        _wakeDelayTimer?.Stop();
        _wakeDelayTimer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible || VisualRoot == null)
        {
            _timer?.Stop();
            return;
        }
        StepAnimation(NowMs());
        var desired = DesiredTimerInterval();
        if (_timer != null && _timer.Interval != desired)
            _timer.Interval = desired;
        InvalidateVisual();
    }

    private void StepAnimation(double now)
    {
        if (_mode == PlaybackMode.Dizzy)
        {
            _dizzyElapsedMs = Math.Max(0.0, now - _dizzyStartMs);
            if (_dizzyElapsedMs >= DizzyDurationMs)
            {
                EnterLive(now);
            }
            return;
        }

        if (_mode == PlaybackMode.Doze)
        {
            var (_, ticks) = DozeExposure[_exposureIndex];
            if ((now - _stepStartMs) / 1000.0 * 24.0 >= ticks)
            {
                _exposureIndex = (_exposureIndex + 1) % DozeExposure.Length;
                _stepStartMs = now;
            }
            _currentFrame = DozeExposure[_exposureIndex].Frame;
            return;
        }

        if (_mode == PlaybackMode.Play)
        {
            if (!Sequences.TryGetValue(_activeKey, out var seq))
            {
                EnterLive(now);
                return;
            }

            var ex = seq.Exposure;
            var (frame, ticks) = ex[_exposureIndex];
            if (ticks <= 0)
            {
                _currentFrame = frame;
                EnterLive(now);
                return;
            }

            if ((now - _stepStartMs) / 1000.0 * 24.0 >= ticks)
            {
                _stepStartMs = now;
                if (_holding && seq.HoldEnd.HasValue && seq.HoldStart.HasValue && _exposureIndex == seq.HoldEnd.Value)
                {
                    _exposureIndex = seq.HoldStart.Value;
                }
                else if (!_holding && _earlyExit && seq.HoldMid.HasValue && seq.HoldStart.HasValue && seq.HoldEnd.HasValue
                         && (_exposureIndex == seq.HoldMid.Value || _exposureIndex == seq.HoldStart.Value - 1))
                {
                    _earlyExit = false;
                    _exposureIndex = seq.HoldEnd.Value + 1;
                }
                else
                {
                    _exposureIndex++;
                }

                if (_exposureIndex >= ex.Length || ex[_exposureIndex].Ticks <= 0)
                {
                    _currentFrame = ex[Math.Min(_exposureIndex, ex.Length - 1)].Frame;
                    EnterLive(now);
                    return;
                }
            }

            _currentFrame = ex[_exposureIndex].Frame;
            return;
        }

        // Live 常驻层：自动调度闲置小动作 + 平滑目光追踪与靠近微倾
        if (EnableAutoIdle && !ReducedMotion && now > _nextIdleMs)
        {
            var candidates = Array.FindAll(IdleMicroPool, k => !string.Equals(k, _lastIdleKey, StringComparison.Ordinal));
            var pick = candidates[_rng.Next(candidates.Length)];
            _lastIdleKey = pick;
            Play(pick);
            return;
        }

        var disp = (float)Math.Max(1.0, Math.Min(Bounds.Width, Bounds.Height));
        float targetEx = 0f, targetEy = 0f, targetTilt = 0f;
        if (_hasPointerSample)
        {
            var dx = (float)(_lastPointerInControl.X - Bounds.Width * 0.5);
            var dy = (float)(_lastPointerInControl.Y - Bounds.Height * 0.42);
            var dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < 1f) dist = 1f;
            var near = MathF.Min(dist / 160f, 1f);
            targetEx = dx / dist * near;
            targetEy = dy / dist * near;
            if (EnablePointerInteractions && dist < disp * 1.15f)
            {
                targetTilt = Math.Clamp(dx / (disp * 0.9f), -1f, 1f) * 0.045f;
            }
        }

        _eyeX += (targetEx - _eyeX) * 0.16f;
        _eyeY += (targetEy - _eyeY) * 0.16f;
        _tiltRad += (targetTilt - _tiltRad) * 0.08f;

        if (now > _nextBlinkMs && _blinkStartMs < 0)
        {
            _blinkStartMs = now;
            _doubleBlink = _rng.NextDouble() < 0.24;
        }
    }

    private float ComputeEyelidClosure(double now)
    {
        if (_blinkStartMs < 0) return 0f;
        if (_blinkStartMs > now) return 0f;
        const double duration = 165.0;
        var elapsed = now - _blinkStartMs;
        if (elapsed >= duration)
        {
            if (_doubleBlink)
            {
                _doubleBlink = false;
                _blinkStartMs = now + 85.0;
            }
            else
            {
                _blinkStartMs = -1;
                _nextBlinkMs = now + 2000.0 + _rng.NextDouble() * 3800.0;
            }
            return 0f;
        }
        return MathF.Sin((float)(elapsed / duration * Math.PI));
    }

    private static double NowMs()
        => (Stopwatch.GetTimestamp() - ClockOrigin) * 1000.0 / Stopwatch.Frequency;

    private static Dictionary<string, ManifestEntry> EnsureManifestLoaded()
    {
        if (_manifest != null) return _manifest;
        var dict = new Dictionary<string, ManifestEntry>(StringComparer.Ordinal);
        try
        {
            var uri = new Uri("avares://Athena.Assets/Assets/Glaux/Frames/manifest.json");
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var el = prop.Value;
                        var frames = el.TryGetProperty("frames", out var fEl) ? fEl.GetInt32() : 1;
                        var size = el.TryGetProperty("size", out var sEl) ? sEl.GetInt32() : DefaultSpriteFrameSize;
                        var cols = el.TryGetProperty("cols", out var cEl) ? cEl.GetInt32() : frames;
                        var rows = el.TryGetProperty("rows", out var rEl) ? rEl.GetInt32() : 1;
                        dict[prop.Name] = new ManifestEntry(
                            Math.Max(1, frames),
                            Math.Max(64, size),
                            Math.Max(1, cols),
                            Math.Max(1, rows));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "GlauxAvatarControl failed to parse manifest.json");
        }
        _manifest = dict;
        return dict;
    }

    private static PackedSprite? EnsureSpriteLoaded(string key)
    {
        lock (AssetGate)
        {
            if (LoadedSprites.TryGetValue(key, out var existing))
            {
                return existing;
            }

            if (key == "idle" && _idleAttempted)
            {
                return null;
            }

            if (key == "idle")
            {
                _idleAttempted = true;
            }

            var loaded = DecodeOpaqueAtlasSprite(key);
            if (loaded != null)
            {
                LoadedSprites[key] = loaded;
                if (key == "idle" && _canonicalEyes == null && loaded.Frames.Length > 0 && loaded.Frames[0].RawRgbaPixels != null)
                {
                    _canonicalEyes = AnalyzeCanonicalEyes(loaded.Frames[0].RawRgbaPixels!, loaded.FrameSize);
                }
            }
            return loaded;
        }
    }

    private static PackedSprite? DecodeOpaqueAtlasSprite(string key)
    {
        try
        {
            var uri = new Uri($"avares://Athena.Assets/Assets/Glaux/Frames/{key}.png");
            if (!AssetLoader.Exists(uri))
            {
                Log.Warning("GlauxAvatarControl asset missing: {Uri}", uri);
                return null;
            }

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            using var codec = SKCodec.Create(ms);
            if (codec == null)
            {
                Log.Warning("GlauxAvatarControl failed to create SKCodec for {Key}", key);
                return null;
            }

            // R=线条、G=剪影、B=虹膜、A=255 全不透明解码，彻底杜绝预乘与 Mipmap 串色
            var atlasInfo = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var atlasBitmap = new SKBitmap(atlasInfo);
            var decodeResult = codec.GetPixels(atlasInfo, atlasBitmap.GetPixels());
            if (decodeResult != SKCodecResult.Success && decodeResult != SKCodecResult.IncompleteInput)
            {
                Log.Warning("GlauxAvatarControl SKCodec.GetPixels returned {Result} for {Key}", decodeResult, key);
                return null;
            }

            var manifest = EnsureManifestLoaded();
            int frameSize, frameCount, cols;
            if (manifest.TryGetValue(key, out var entry))
            {
                frameSize = entry.Size;
                frameCount = entry.Frames;
                cols = entry.Cols;
            }
            else
            {
                frameSize = Math.Min(codec.Info.Width, codec.Info.Height);
                cols = Math.Max(1, codec.Info.Width / frameSize);
                var rows = Math.Max(1, codec.Info.Height / frameSize);
                frameCount = cols * rows;
            }

            var needRawPixels = key == "idle" || GlauxAvatarShaders.TintEffect == null;
            var slices = new FrameSlice[frameCount];
            var atlasPtr = atlasBitmap.GetPixels();
            var atlasStride = atlasBitmap.RowBytes;
            var frameRowBytes = frameSize * 4;

            for (var i = 0; i < frameCount; i++)
            {
                var col = i % cols;
                var row = i / cols;
                var srcX = col * frameSize;
                var srcY = row * frameSize;

                var frameInfo = new SKImageInfo(frameSize, frameSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
                using var frameBmp = new SKBitmap(frameInfo);
                var dstPtr = frameBmp.GetPixels();
                var dstStride = frameBmp.RowBytes;

                byte[]? rawBytes = needRawPixels ? new byte[frameSize * frameRowBytes] : null;
                var copyRow = new byte[frameRowBytes];

                for (var y = 0; y < frameSize; y++)
                {
                    var srcOffset = (srcY + y) * atlasStride + srcX * 4;
                    Marshal.Copy(IntPtr.Add(atlasPtr, srcOffset), copyRow, 0, frameRowBytes);
                    Marshal.Copy(copyRow, 0, IntPtr.Add(dstPtr, y * dstStride), frameRowBytes);
                    if (rawBytes != null)
                    {
                        Buffer.BlockCopy(copyRow, 0, rawBytes, y * frameRowBytes, frameRowBytes);
                    }
                }

                frameBmp.SetImmutable();
                var frameImage = SKImage.FromBitmap(frameBmp);
                if (frameImage == null) return null;

                slices[i] = new FrameSlice
                {
                    Image = frameImage,
                    DownscaleShader = frameImage.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, DownscaleSampling),
                    UpscaleShader = frameImage.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, UpscaleSampling),
                    RawRgbaPixels = rawBytes
                };
            }

            return new PackedSprite
            {
                Frames = slices,
                FrameSize = frameSize
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "GlauxAvatarControl failed to decode sprite {Key}", key);
            return null;
        }
    }

    /// <summary>从 idle 基准帧的 RGB 像素（R=线条、B=虹膜）解析双眼圆心、瞳孔半径与眼眶内径。</summary>
    internal static IReadOnlyList<EyeMetrics> AnalyzeCanonicalEyes(byte[] rgba, int size)
    {
        var eyes = new List<EyeMetrics>(2);
        var dirs = new (int Dx, int Dy)[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
        var maxInner = size * 0.24f;
        var maxOuter = size * 0.28f;

        for (var side = 0; side < 2; side++)
        {
            double sx = 0, sy = 0;
            var count = 0;
            var xStart = side == 0 ? 0 : size / 2;
            var xEnd = side == 0 ? size / 2 : size;
            for (var y = 0; y < size; y++)
            {
                for (var x = xStart; x < xEnd; x++)
                {
                    var eyeB = rgba[(y * size + x) * 4 + 2];
                    if (eyeB > 128)
                    {
                        sx += x;
                        sy += y;
                        count++;
                    }
                }
            }

            if (count == 0) continue;
            var cx = (float)(sx / count);
            var cy = (float)(sy / count);
            var pr = MathF.Sqrt(count / MathF.PI);

            var rays = new List<(float Inner, float Stroke)>(4);
            foreach (var (dx, dy) in dirs)
            {
                float inner = 0, outer = 0;
                for (var r = pr; r < maxInner; r += 1f)
                {
                    var px = (int)MathF.Round(cx + dx * r);
                    var py = (int)MathF.Round(cy + dy * r);
                    if (px < 0 || py < 0 || px >= size || py >= size) break;
                    var lineR = rgba[(py * size + px) * 4];
                    if (lineR > 120)
                    {
                        inner = r;
                        break;
                    }
                }

                for (var r = inner; r < maxOuter && inner > 0; r += 1f)
                {
                    var px = (int)MathF.Round(cx + dx * r);
                    var py = (int)MathF.Round(cy + dy * r);
                    if (px < 0 || py < 0 || px >= size || py >= size) break;
                    var lineR = rgba[(py * size + px) * 4];
                    if (lineR < 120)
                    {
                        outer = r;
                        break;
                    }
                }

                if (inner > 0)
                {
                    rays.Add((inner, MathF.Max(2f, outer - inner)));
                }
            }

            rays.Sort((a, b) => a.Inner.CompareTo(b.Inner));
            var socketR = rays.Count > 0 ? rays[rays.Count / 2].Inner : pr * 2f;
            var strokeW = rays.Count > 0 ? rays[rays.Count / 2].Stroke : size * 0.016f;
            eyes.Add(new EyeMetrics(cx, cy, pr, socketR, strokeW));
        }

        return eyes;
    }

    private sealed class AvatarDrawOperation(
        Rect bounds,
        Rect drawRect,
        PackedSprite sprite,
        PlaybackMode mode,
        int frameIndex,
        bool drawFill,
        Color fillColor,
        Color eyeColor,
        Color lineColor,
        Color eyeBackColor,
        float breathe,
        float tiltRad,
        float eyeX,
        float eyeY,
        float lid,
        float dizzyElapsedMs,
        float dizzyDirection,
        IReadOnlyList<EyeMetrics> eyes) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var size = (float)drawRect.Width;
            if (size <= 1f || sprite.FrameCount == 0) return;

            var clampedFrame = Math.Clamp(frameIndex, 0, sprite.FrameCount - 1);
            var effect = GlauxAvatarShaders.TintEffect;

            canvas.Save();
            canvas.Translate((float)drawRect.X, (float)drawRect.Y);

            if (mode == PlaybackMode.Dizzy)
            {
                RenderDizzy(canvas, effect, size);
                canvas.Restore();
                return;
            }

            if (mode != PlaybackMode.Live)
            {
                DrawSpritePass(canvas, effect, sprite, clampedFrame, size, drawFill, drawEye: true, drawLine: true);
                canvas.Restore();
                return;
            }

            // 常驻活体层：以脚底基准点 (size/2, size * 219/256) 为轴心做柔和呼吸与靠近微倾
            var pivotX = size * 0.5f;
            var pivotY = size * (219f / 256f);
            canvas.Translate(pivotX, pivotY);
            if (MathF.Abs(tiltRad) > 0.0001f)
            {
                canvas.RotateRadians(tiltRad);
            }
            if (MathF.Abs(breathe) > 0.0001f)
            {
                canvas.Scale(1f - breathe * 0.35f, 1f + breathe);
            }
            canvas.Translate(-pivotX, -pivotY);

            // 1. 身体剪影 + 轮廓线条（不画静态眼睛）
            DrawSpritePass(canvas, effect, sprite, 0, size, drawFill, drawEye: false, drawLine: true);

            // 2. 独立双眼（随指针平滑偏移的虹膜 + 眨眼眼睑）
            var k = size / sprite.FrameSize;
            var skEyeBack = ToSkColor(eyeBackColor);
            var skLine = ToSkColor(lineColor);
            using var bgPaint = new SKPaint { Color = skEyeBack, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var lidPaint = new SKPaint { Color = skLine, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, IsAntialias = true };

            foreach (var eye in eyes)
            {
                var cx = eye.Cx * k;
                var cy = eye.Cy * k;
                var r = eye.SocketRadius * k;
                var pr = eye.PupilRadius * k;
                var sw = eye.StrokeWidth * k;
                var room = MathF.Max(0f, r - pr - sw * 0.22f);

                canvas.Save();
                using (var clipPath = new SKPath())
                {
                    clipPath.AddCircle(cx, cy, MathF.Max(1f, r - 0.3f));
                    canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);
                }
                canvas.DrawRect(cx - r, cy - r, r * 2f, r * 2f, bgPaint);

                if (lid < 0.85f)
                {
                    var ox = eyeX * room;
                    var oy = eyeY * room;
                    canvas.Save();
                    canvas.Translate(ox, oy);
                    DrawSpritePass(canvas, effect, sprite, 0, size, passFill: false, drawEye: true, drawLine: false);
                    canvas.Restore();
                }

                if (lid > 0.05f)
                {
                    var lidY = cy - r + r * 2f * MathF.Min(1f, lid * 1.05f);
                    canvas.DrawRect(cx - r, cy - r, r * 2f, lidY - (cy - r), bgPaint);
                    if (lid > 0.85f)
                    {
                        lidPaint.StrokeWidth = MathF.Max(1f, sw * 0.9f);
                        using var smilePath = new SKPath();
                        smilePath.MoveTo(cx - r * 0.62f, cy);
                        smilePath.QuadTo(cx, cy + r * 0.42f, cx + r * 0.62f, cy);
                        canvas.DrawPath(smilePath, lidPaint);
                    }
                    else
                    {
                        lidPaint.StrokeWidth = MathF.Max(1f, sw * 0.82f);
                        canvas.DrawLine(cx - r, lidY, cx + r, lidY, lidPaint);
                    }
                }

                canvas.Restore();
            }

            canvas.Restore();
        }

        private void RenderDizzy(SKCanvas canvas, SKRuntimeEffect? effect, float size)
        {
            var elapsedSec = dizzyElapsedMs / 1000f;
            var p = Math.Clamp(dizzyElapsedMs / (float)DizzyDurationMs, 0f, 1f);
            var recoveryStartP = (float)(DizzyRecoveryStartMs / DizzyDurationMs);

            var mainEnv = SmoothStep(0f, 0.08f, p) * (1f - SmoothStep(recoveryStartP - 0.05f, recoveryStartP + 0.07f, p));
            var inRecovery = p >= recoveryStartP;
            var recT = inRecovery ? Math.Clamp((p - recoveryStartP) / (1f - recoveryStartP), 0f, 1f) : 0f;

            // 1. 身体摇晃与甩头恢复姿态
            float bodyTilt;
            float swayX = 0f;
            float swayY = 0f;
            if (!inRecovery)
            {
                bodyTilt = MathF.Sin(elapsedSec * 7.6f) * 0.125f * mainEnv;
                swayX = MathF.Sin(elapsedSec * 5.0f) * size * 0.022f * mainEnv;
                swayY = MathF.Abs(MathF.Cos(elapsedSec * 5.0f)) * size * 0.011f * mainEnv;
            }
            else
            {
                // 干脆的甩头清醒微震荡
                bodyTilt = MathF.Sin(recT * 4.5f * MathF.PI) * (1f - recT) * 0.11f;
            }

            var pivotX = size * 0.5f;
            var pivotY = size * (219f / 256f);

            canvas.Save();
            canvas.Translate(swayX, swayY);
            canvas.Translate(pivotX, pivotY);
            canvas.RotateRadians(bodyTilt);
            var squash = MathF.Sin(elapsedSec * 5.0f) * 0.014f * mainEnv;
            canvas.Scale(1f - squash, 1f + squash);
            canvas.Translate(-pivotX, -pivotY);

            // 身体剪影 + 精细轮廓（隐藏静态眼球，改画旋转螺旋眼）
            DrawSpritePass(canvas, effect, sprite, 0, size, drawFill, drawEye: false, drawLine: true);

            // 2. 双眼矢量阿基米德螺旋（与甩头清醒双眨眼衔接）
            var k = size / sprite.FrameSize;
            var skEyeBack = ToSkColor(eyeBackColor);
            var skLine = ToSkColor(lineColor);
            var spiralRgb = MixColor(eyeColor, lineColor, 0.28f);
            using var bgPaint = new SKPaint { Color = skEyeBack, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var lidPaint = new SKPaint { Color = skLine, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, IsAntialias = true };

            var spiralAlpha = mainEnv;
            var recoveryLid = inRecovery ? MathF.Max(0f, MathF.Sin(recT * 2.0f * MathF.PI)) : 0f;

            for (var idx = 0; idx < eyes.Count; idx++)
            {
                var eye = eyes[idx];
                var cx = eye.Cx * k;
                var cy = eye.Cy * k;
                var r = eye.SocketRadius * k;
                var sw = eye.StrokeWidth * k;

                canvas.Save();
                using (var clipPath = new SKPath())
                {
                    clipPath.AddCircle(cx, cy, MathF.Max(1f, r - 0.3f));
                    canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);
                }
                canvas.DrawRect(cx - r, cy - r, r * 2f, r * 2f, bgPaint);

                if (spiralAlpha > 0.04f)
                {
                    using var spiralPaint = new SKPaint
                    {
                        Color = new SKColor(spiralRgb.R, spiralRgb.G, spiralRgb.B, (byte)Math.Clamp(spiralAlpha * 255f, 0, 255)),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = MathF.Max(1.3f, sw * 0.56f),
                        StrokeCap = SKStrokeCap.Round,
                        StrokeJoin = SKStrokeJoin.Round,
                        IsAntialias = true
                    };

                    var eyeDir = idx == 0 ? dizzyDirection : -dizzyDirection;
                    var baseAngle = elapsedSec * 9.5f * eyeDir + idx * 1.05f;
                    var maxR = r * 0.76f;
                    const float turns = 2.15f;
                    const int steps = 42;

                    using var spiralPath = new SKPath();
                    for (var s = 0; s <= steps; s++)
                    {
                        var t = s / (float)steps;
                        var theta = baseAngle + t * turns * 2f * MathF.PI * eyeDir;
                        var rad = t * maxR;
                        var px = cx + MathF.Cos(theta) * rad;
                        var py = cy + MathF.Sin(theta) * rad;
                        if (s == 0) spiralPath.MoveTo(px, py);
                        else spiralPath.LineTo(px, py);
                    }
                    canvas.DrawPath(spiralPath, spiralPaint);
                }

                // 清醒阶段：螺旋淡去、正常虹膜回归并快速眨眼
                if (inRecovery && recoveryLid < 0.85f)
                {
                    DrawSpritePass(canvas, effect, sprite, 0, size, passFill: false, drawEye: true, drawLine: false);
                }

                if (recoveryLid > 0.05f)
                {
                    var lidY = cy - r + r * 2f * MathF.Min(1f, recoveryLid * 1.05f);
                    canvas.DrawRect(cx - r, cy - r, r * 2f, lidY - (cy - r), bgPaint);
                    lidPaint.StrokeWidth = MathF.Max(1f, sw * 0.84f);
                    canvas.DrawLine(cx - r, lidY, cx + r, lidY, lidPaint);
                }

                canvas.Restore();
            }

            canvas.Restore();

            // 3. 头顶倾斜 3D 透视旋转星环（耳尖上方，紧凑不裁切）
            if (mainEnv > 0.03f)
            {
                var ringCx = size * 0.5f + swayX * 0.65f;
                var ringCy = size * 0.145f + swayY * 0.45f;
                var rx = size * 0.30f;
                var ry = size * 0.072f;
                var orbitAngleBase = elapsedSec * 4.6f * dizzyDirection;

                // 淡雅虚光轨道环
                using (var ringPaint = new SKPaint
                {
                    Color = new SKColor(eyeColor.R, eyeColor.G, eyeColor.B, (byte)Math.Clamp(mainEnv * 85f, 0, 255)),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = MathF.Max(1f, size * 0.011f),
                    IsAntialias = true
                })
                {
                    canvas.DrawOval(ringCx, ringCy, rx, ry, ringPaint);
                }

                // 3 颗绕轨飞旋的四芒晕星（前景略大偏亮，背景略小柔和）
                var starColor = MixColor(eyeColor, lineColor, 0.35f);
                for (var s = 0; s < 3; s++)
                {
                    var ang = orbitAngleBase + s * (2f * MathF.PI / 3f);
                    var sx = ringCx + MathF.Cos(ang) * rx;
                    var sy = ringCy + MathF.Sin(ang) * ry;
                    var depth = 0.5f + 0.5f * MathF.Sin(ang); // 0=后方, 1=前方
                    var starR = MathF.Max(2.2f, size * (0.030f + 0.014f * depth));
                    var starAlpha = (byte)Math.Clamp(mainEnv * (0.52f + 0.48f * depth) * 255f, 0, 255);
                    DrawSparkleStar(canvas, sx, sy, starR, ang * 1.4f, new SKColor(starColor.R, starColor.G, starColor.B, starAlpha));
                }
            }
        }

        private static void DrawSparkleStar(SKCanvas canvas, float cx, float cy, float radius, float rotationRad, SKColor color)
        {
            using var path = new SKPath();
            var inner = radius * 0.34f;
            for (var i = 0; i < 8; i++)
            {
                var r = (i % 2 == 0) ? radius : inner;
                var a = rotationRad + i * (MathF.PI / 4f);
                var x = cx + MathF.Cos(a) * r;
                var y = cy + MathF.Sin(a) * r;
                if (i == 0) path.MoveTo(x, y);
                else path.LineTo(x, y);
            }
            path.Close();

            using var paint = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawPath(path, paint);
        }

        private void DrawSpritePass(
            SKCanvas canvas,
            SKRuntimeEffect? effect,
            PackedSprite targetSprite,
            int frame,
            float size,
            bool passFill,
            bool drawEye,
            bool drawLine)
        {
            var slice = targetSprite.Frames[frame];
            var frameSize = targetSprite.FrameSize;

            if (effect != null)
            {
                // 通过画布缩放传递真实目标尺度，确保 Skia 三线性 Mipmap 精准选取最佳层级
                var scale = size / frameSize;
                var samplingShader = size < frameSize ? slice.DownscaleShader : slice.UpscaleShader;

                using var uniforms = new SKRuntimeEffectUniforms(effect)
                {
                    ["uFillColor"] = ToFloat4(fillColor),
                    ["uEyeColor"] = ToFloat4(eyeColor),
                    ["uLineColor"] = ToFloat4(lineColor),
                    ["uDrawFill"] = passFill ? 1f : 0f,
                    ["uDrawEye"] = drawEye ? 1f : 0f,
                    ["uDrawLine"] = drawLine ? 1f : 0f
                };
                using var children = new SKRuntimeEffectChildren(effect)
                {
                    ["uSprite"] = samplingShader
                };
                using var shader = effect.ToShader(uniforms, children);
                if (shader != null)
                {
                    canvas.Save();
                    canvas.Scale(scale, scale);
                    using var paint = new SKPaint { Shader = shader, IsAntialias = true };
                    canvas.DrawRect(0, 0, frameSize, frameSize, paint);
                    canvas.Restore();
                    return;
                }
            }

            // CPU 回退路径（仅当设备不支持 SkSL 时触发）
            DrawCpuFallback(canvas, slice, frameSize, size, passFill, drawEye, drawLine);
        }

        private void DrawCpuFallback(
            SKCanvas canvas,
            FrameSlice slice,
            int frameSize,
            float size,
            bool passFill,
            bool drawEye,
            bool drawLine)
        {
            if (slice.RawRgbaPixels == null) return;
            var info = new SKImageInfo(frameSize, frameSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var frameBmp = new SKBitmap(info);
            var outBytes = new byte[frameSize * frameSize * 4];
            var src = slice.RawRgbaPixels;

            for (var i = 0; i < outBytes.Length; i += 4)
            {
                var lineA = drawLine ? src[i] / 255f : 0f;
                var silA = passFill ? src[i + 1] / 255f : 0f;
                var eyeA = drawEye ? src[i + 2] / 255f : 0f;

                var r = (fillColor.R / 255f) * silA;
                var g = (fillColor.G / 255f) * silA;
                var b = (fillColor.B / 255f) * silA;
                var a = silA;

                r = (eyeColor.R / 255f) * eyeA + r * (1f - eyeA);
                g = (eyeColor.G / 255f) * eyeA + g * (1f - eyeA);
                b = (eyeColor.B / 255f) * eyeA + b * (1f - eyeA);
                a = eyeA + a * (1f - eyeA);

                r = (lineColor.R / 255f) * lineA + r * (1f - lineA);
                g = (lineColor.G / 255f) * lineA + g * (1f - lineA);
                b = (lineColor.B / 255f) * lineA + b * (1f - lineA);
                a = lineA + a * (1f - lineA);

                outBytes[i] = (byte)Math.Clamp(r * 255f, 0f, 255f);
                outBytes[i + 1] = (byte)Math.Clamp(g * 255f, 0f, 255f);
                outBytes[i + 2] = (byte)Math.Clamp(b * 255f, 0f, 255f);
                outBytes[i + 3] = (byte)Math.Clamp(a * 255f, 0f, 255f);
            }

            Marshal.Copy(outBytes, 0, frameBmp.GetPixels(), outBytes.Length);
            using var img = SKImage.FromBitmap(frameBmp);
            if (img != null)
            {
                var sampling = size < frameSize ? DownscaleSampling : UpscaleSampling;
                canvas.DrawImage(img, new SKRect(0, 0, size, size), sampling);
            }
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            if (edge1 <= edge0) return x >= edge1 ? 1f : 0f;
            var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static Color MixColor(Color a, Color b, float t) => Color.FromArgb(
            255,
            (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255),
            (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255),
            (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255));

        private static float[] ToFloat4(Color c)
            => [c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f];

        private static SKColor ToSkColor(Color c)
            => new(c.R, c.G, c.B, c.A);
    }
}
