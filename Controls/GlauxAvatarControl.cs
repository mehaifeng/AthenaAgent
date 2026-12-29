using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// Glaux 活体猫头鹰 SkiaSharp 渲染控件：
/// - 惰性解码 9 组未预乘 RGBA 通道打包精灵图（R=线条，B=虹膜，A=剪影），实时适配 9 套配色 × 明/暗主题；
/// - 完整支持 8 组 24fps 帧动画（初次飞入落地、久别醒来、3 组闲置微动作、3 组鼠标点按/连点/长按轻抚交互）与小憩呼吸；
/// - 常驻活体层：柔和呼吸缩放、随机单/双眨眼、跟随全局指针的虹膜与靠近微倾；
/// - 隐藏或卸载时自动停止动画计时器，保持零闲置 CPU 占用。
/// </summary>
public sealed class GlauxAvatarControl : Control
{
    public const int SpriteFrameSize = 256;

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
        Doze
    }

    internal readonly record struct EyeMetrics(float Cx, float Cy, float PupilRadius, float SocketRadius, float StrokeWidth);

    private sealed record SequenceDef(
        string Key,
        (int Frame, int Ticks)[] Exposure,
        int? HoldStart = null,
        int? HoldMid = null,
        int? HoldEnd = null);

    private sealed class PackedSprite
    {
        public required SKImage Image { get; init; }
        public required SKShader Shader { get; init; }
        public required int FrameCount { get; init; }
        public byte[]? RawUnpremulPixels { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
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

    private static readonly object AssetGate = new();
    private static readonly Dictionary<string, PackedSprite> LoadedSprites = new(StringComparer.Ordinal);
    private static IReadOnlyList<EyeMetrics>? _canonicalEyes;
    private static bool _idleAttempted;

    private readonly Random _rng = new();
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

    /// <summary>播放初次进入的 30 帧「飞入落地」入场动画。</summary>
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

    /// <summary>触发指定动作（tilt / preen / turn / poke / happy / pet / land / wake）。</summary>
    public void PlayReaction(string key, bool hold = false, Action? onCompleted = null)
    {
        CancelWakeDelay();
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

    /// <summary>由宿主在窗口级指针移动时传入相对窗口坐标，使猫头鹰在常驻态下自然跟随目光。</summary>
    public void UpdatePointerFromWindow(Visual referenceVisual, Point pointerInReference)
    {
        if (!IsVisible || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var mapped = referenceVisual.TranslatePoint(pointerInReference, this);
        if (mapped.HasValue)
        {
            _lastPointerInControl = mapped.Value;
            _hasPointerSample = true;
        }
    }

    public void ClearPointerTracking()
    {
        _hasPointerSample = false;
    }

    /// <summary>供测试显式推进动画时钟（无需真实等待计时器）。</summary>
    internal void AdvanceForTest(double elapsedMs)
    {
        StepAnimation(NowMs() + elapsedMs);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EnsureSpriteLoaded("idle");
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopAllTimers();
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
        _lastPointerInControl = pos;
        _hasPointerSample = true;

        if (!EnablePointerInteractions || ReducedMotion) return;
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
        var now = NowMs();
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

        var sprite = EnsureSpriteLoaded(_mode == PlaybackMode.Live ? "idle" : _activeKey)
                     ?? EnsureSpriteLoaded("idle");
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
            _canonicalEyes ?? Array.Empty<EyeMetrics>()));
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
        var wasPlaying = _mode == PlaybackMode.Play;
        _mode = PlaybackMode.Live;
        _activeKey = "idle";
        _currentFrame = 0;
        _liveStartMs = now;
        _nextBlinkMs = now + 1500 + _rng.NextDouble() * 2000;
        _nextIdleMs = now + 6500 + _rng.NextDouble() * 4500;
        var callback = _onCompletedOnce;
        _onCompletedOnce = null;
        callback?.Invoke();
        if (wasPlaying)
        {
            AnimationCompleted?.Invoke(this, completedKey);
        }
    }

    private void UpdateTimerState()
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
        if (!IsVisible)
        {
            _timer?.Stop();
            return;
        }
        StepAnimation(NowMs());
        InvalidateVisual();
    }

    private void StepAnimation(double now)
    {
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

            var loaded = DecodeUnpremultipliedSprite(key);
            if (loaded != null)
            {
                LoadedSprites[key] = loaded;
                if (key == "idle" && _canonicalEyes == null && loaded.RawUnpremulPixels != null)
                {
                    _canonicalEyes = AnalyzeCanonicalEyes(loaded.RawUnpremulPixels, SpriteFrameSize);
                }
            }
            return loaded;
        }
    }

    private static PackedSprite? DecodeUnpremultipliedSprite(string key)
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

            // 关键：使用 SKAlphaType.Unpremul 解码，严禁 Skia 用 A 通道预乘 R（线条）和 B（虹膜）。
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var bitmap = new SKBitmap(info);
            var decodeResult = codec.GetPixels(info, bitmap.GetPixels());
            if (decodeResult != SKCodecResult.Success && decodeResult != SKCodecResult.IncompleteInput)
            {
                Log.Warning("GlauxAvatarControl SKCodec.GetPixels returned {Result} for {Key}", decodeResult, key);
                return null;
            }

            byte[]? rawPixels = null;
            if (key == "idle" || GlauxAvatarShaders.TintEffect == null)
            {
                var byteLen = info.BytesSize;
                rawPixels = new byte[byteLen];
                Marshal.Copy(bitmap.GetPixels(), rawPixels, 0, byteLen);
            }

            bitmap.SetImmutable();
            var image = SKImage.FromBitmap(bitmap);
            if (image == null) return null;

            var shader = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            var frameCount = Math.Max(1, codec.Info.Width / SpriteFrameSize);
            return new PackedSprite
            {
                Image = image,
                Shader = shader,
                FrameCount = frameCount,
                RawUnpremulPixels = rawPixels,
                Width = codec.Info.Width,
                Height = codec.Info.Height
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "GlauxAvatarControl failed to decode sprite {Key}", key);
            return null;
        }
    }

    /// <summary>从 idle 基准帧的未预乘 RGBA 像素中解析双眼中心、瞳孔半径与眼眶内径。</summary>
    internal static IReadOnlyList<EyeMetrics> AnalyzeCanonicalEyes(byte[] rgba, int size)
    {
        var eyes = new List<EyeMetrics>(2);
        var dirs = new (int Dx, int Dy)[] { (1, 0), (-1, 0), (0, 1), (0, -1) };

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
                for (var r = pr; r < 60; r += 1f)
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

                for (var r = inner; r < 70 && inner > 0; r += 1f)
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
            var strokeW = rays.Count > 0 ? rays[rays.Count / 2].Stroke : 4f;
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
            if (size <= 1f) return;

            var clampedFrame = Math.Clamp(frameIndex, 0, Math.Max(0, sprite.FrameCount - 1));
            var effect = GlauxAvatarShaders.TintEffect;

            canvas.Save();
            canvas.Translate((float)drawRect.X, (float)drawRect.Y);

            if (mode != PlaybackMode.Live)
            {
                DrawSpritePass(canvas, effect, sprite, clampedFrame, size, drawFill, drawEye: true, drawLine: true);
                canvas.Restore();
                return;
            }

            // 常驻活体层：以脚底基准点 (size/2, size * 219/256) 为轴心做柔和呼吸与靠近微倾
            var pivotX = size * 0.5f;
            var pivotY = size * (219f / SpriteFrameSize);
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
            var k = size / SpriteFrameSize;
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
                        using (var smilePath = new SKPath())
                        {
                            smilePath.MoveTo(cx - r * 0.62f, cy);
                            smilePath.QuadTo(cx, cy + r * 0.42f, cx + r * 0.62f, cy);
                            canvas.DrawPath(smilePath, lidPaint);
                        }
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
            if (effect != null)
            {
                using var uniforms = new SKRuntimeEffectUniforms(effect)
                {
                    ["uFillColor"] = ToFloat4(fillColor),
                    ["uEyeColor"] = ToFloat4(eyeColor),
                    ["uLineColor"] = ToFloat4(lineColor),
                    ["uDrawFill"] = passFill ? 1f : 0f,
                    ["uDrawEye"] = drawEye ? 1f : 0f,
                    ["uDrawLine"] = drawLine ? 1f : 0f,
                    ["uFrameOffset"] = frame * (float)SpriteFrameSize,
                    ["uInvScale"] = SpriteFrameSize / size
                };
                using var children = new SKRuntimeEffectChildren(effect)
                {
                    ["uSprite"] = targetSprite.Shader
                };
                using var shader = effect.ToShader(uniforms, children);
                if (shader != null)
                {
                    using var paint = new SKPaint { Shader = shader, IsAntialias = true };
                    canvas.DrawRect(0, 0, size, size, paint);
                    return;
                }
            }

            // CPU 回退路径（仅当设备不支持 SkSL 时触发）
            DrawCpuFallback(canvas, targetSprite, frame, size, passFill, drawEye, drawLine);
        }

        private void DrawCpuFallback(
            SKCanvas canvas,
            PackedSprite targetSprite,
            int frame,
            float size,
            bool passFill,
            bool drawEye,
            bool drawLine)
        {
            if (targetSprite.RawUnpremulPixels == null) return;
            var info = new SKImageInfo(SpriteFrameSize, SpriteFrameSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var frameBmp = new SKBitmap(info);
            var outBytes = new byte[SpriteFrameSize * SpriteFrameSize * 4];
            var src = targetSprite.RawUnpremulPixels;
            var stride = targetSprite.Width * 4;
            var xBase = frame * SpriteFrameSize * 4;

            for (var y = 0; y < SpriteFrameSize; y++)
            {
                var rowStart = y * stride + xBase;
                var dstRow = y * SpriteFrameSize * 4;
                for (var x = 0; x < SpriteFrameSize; x++)
                {
                    var si = rowStart + x * 4;
                    var lineA = drawLine ? src[si] / 255f : 0f;
                    var eyeA = drawEye ? src[si + 2] / 255f : 0f;
                    var silA = passFill ? src[si + 3] / 255f : 0f;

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

                    var di = dstRow + x * 4;
                    outBytes[di] = (byte)Math.Clamp(r * 255f, 0f, 255f);
                    outBytes[di + 1] = (byte)Math.Clamp(g * 255f, 0f, 255f);
                    outBytes[di + 2] = (byte)Math.Clamp(b * 255f, 0f, 255f);
                    outBytes[di + 3] = (byte)Math.Clamp(a * 255f, 0f, 255f);
                }
            }

            Marshal.Copy(outBytes, 0, frameBmp.GetPixels(), outBytes.Length);
            using var img = SKImage.FromBitmap(frameBmp);
            if (img != null)
            {
                canvas.DrawImage(img, new SKRect(0, 0, size, size), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
        }

        private static float[] ToFloat4(Color c)
            => [c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f];

        private static SKColor ToSkColor(Color c)
            => new(c.R, c.G, c.B, c.A);
    }
}
