using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using Athena.UI.Styles;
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
/// 空对话页 Logo 一次性 5 秒入场动效控件：
/// - 惰性打开内置透明动态 WebP（由双底差分抠像预处理的灰度+Alpha 序列），按需逐帧解码，不常驻展开所有帧；
/// - 通过 SkSL（<see cref="SKRuntimeEffect"/>）在渲染时按当前主题强调色施加与 <see cref="EmptyConversationLogo"/>
///   完全一致的中间调染色（保留原有 Alpha 渐变与加权亮度，支持 18 套明暗主题实时切换，含 CPU 兜底）；
/// - 末段 6 帧在素材内平滑落定至与静态 <c>EmptyConversationLogo.png</c> 同源同比例的静止帧，5.0s 到点在单帧内
///   原子切换至静态 Logo 并释放解码器（避免双层交叉淡化导致的 75% 透明度凹陷或重影顿挫），常态零内存/零 CPU 占用。
/// </summary>
[SuppressMessage("Design", "CA1001",
    Justification = "Decoder, bitmap, and frame image are released immediately on playback completion, StopAndRelease, and OnDetachedFromVisualTree.")]
public sealed class EmptyConversationLogoEntranceControl : Control
{
    internal const string AssetUriString = "avares://Athena.Assets/Assets/EmptyConversationLogo_Entrance.webp";
    private const int DefaultFrameDurationMs = 50;

    /// <summary>
    /// 与 <see cref="EmptyConversationLogo"/> 同源的中间调染色 SkSL 着色器：
    /// 采样预乘 RGBA 帧 → 还原直通 RGB → 按加权亮度中间调权重偏移色相 → 乘以淡出系数并重新预乘输出。
    /// </summary>
    private const string MidtoneTintSksl = """
uniform shader uFrame;
uniform float4 uTintShift;
uniform float uOpacity;

half4 main(float2 coord) {
    half4 sample = uFrame.eval(coord);
    if (sample.a <= 0.0005) {
        return half4(0.0);
    }
    half3 rgb = clamp(sample.rgb / sample.a, 0.0, 1.0);
    half tone = dot(rgb, half3(0.2126, 0.7152, 0.0722));
    half weight = 4.0 * tone * (1.0 - tone);
    half3 tinted = clamp(rgb + half3(uTintShift.rgb) * weight, 0.0, 1.0);
    half outA = sample.a * half(uOpacity);
    return half4(tinted * outA, outA);
}
""";

    private static readonly Lazy<SKRuntimeEffect?> TintEffectLazy = new(CompileTintEffect);
    private static readonly SKSamplingOptions DownscaleSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKSamplingOptions UpscaleSampling = new(SKCubicResampler.CatmullRom);

    public static readonly StyledProperty<Color> TintAccentProperty =
        AvaloniaProperty.Register<EmptyConversationLogoEntranceControl, Color>(nameof(TintAccent), Colors.Transparent);

    public Color TintAccent
    {
        get => GetValue(TintAccentProperty);
        set => SetValue(TintAccentProperty, value);
    }

    /// <summary>
    /// 播放期间通知宿主静态 Logo 应呈现的不透明度：
    /// 播放中为 0，播完或中断时在同一 UI 帧内原子归 1，避免双层叠化造成的透明度凹陷。
    /// </summary>
    public event Action<double>? StaticLogoOpacityChanged;

    /// <summary>完整播完或被外部停止后触发（触发前解码器已释放）。</summary>
    public event EventHandler? PlaybackStopped;

    private SKData? _encodedData;
    private SKCodec? _codec;
    private SKCodecFrameInfo[] _frameInfos = Array.Empty<SKCodecFrameInfo>();
    private double[] _frameEndMs = Array.Empty<double>();
    private SKBitmap? _canvasBitmap;
    private SKBitmap? _restorePreviousBackup;
    private SKImage? _currentFrameImage;
    private int _decodedFrameIndex = -1;
    private int _currentFrameIndex = -1;
    private double _totalDurationMs;
    private double _animOpacity = 1.0;
    private double _staticLogoOpacity = 1.0;

    private DispatcherTimer? _timer;
    private long _playbackStartTimestamp;
    private bool _isPlaying;
    private bool _useManualTestClock;

    internal bool IsPlaying => _isPlaying;
    internal bool HasActiveDecoder => _codec != null || _encodedData != null || _canvasBitmap != null || _currentFrameImage != null;
    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    internal int CurrentFrameIndex => _currentFrameIndex;
    internal int FrameCount => _frameInfos.Length;
    internal double TotalDurationMs => _totalDurationMs;
    internal double StaticLogoOpacity => _staticLogoOpacity;
    internal double AnimationOpacity => _animOpacity;

    static EmptyConversationLogoEntranceControl()
    {
        AffectsRender<EmptyConversationLogoEntranceControl>(TintAccentProperty);
    }

    public EmptyConversationLogoEntranceControl()
    {
        IsHitTestVisible = false;
        IsVisible = false;
    }

    /// <summary>启动一次 5 秒入场播放；若资产缺失或解码失败则返回 false 并保持静态回退。</summary>
    public bool StartPlayback()
    {
        StopAndRelease(notifyStopped: false);

        if (!TryOpenDecoder())
        {
            SetStaticLogoOpacity(1.0);
            IsVisible = false;
            return false;
        }

        _isPlaying = true;
        _useManualTestClock = false;
        _animOpacity = 1.0;
        _playbackStartTimestamp = Stopwatch.GetTimestamp();

        if (!AdvanceToFrame(0))
        {
            StopAndRelease(notifyStopped: false);
            return false;
        }

        IsVisible = true;
        SetStaticLogoOpacity(0.0);
        InvalidateVisual();

        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnTick);
        _timer.Start();
        return true;
    }

    /// <summary>立即停止播放、恢复静态 Logo 不透明度并释放全部解码器与位图内存。</summary>
    public void StopAndRelease(bool notifyStopped = true)
    {
        var wasActive = _isPlaying || HasActiveDecoder || IsVisible;
        _isPlaying = false;
        _useManualTestClock = false;
        _timer?.Stop();
        ReleaseDecoderResources();
        _animOpacity = 1.0;
        IsVisible = false;
        SetStaticLogoOpacity(1.0);
        if (wasActive)
        {
            InvalidateVisual();
            if (notifyStopped)
            {
                PlaybackStopped?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopAndRelease(notifyStopped: false);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_isPlaying)
        {
            _timer?.Stop();
            return;
        }
        if (_useManualTestClock) return;

        var elapsedMs = Stopwatch.GetElapsedTime(_playbackStartTimestamp).TotalMilliseconds;
        AdvanceToElapsedMsCore(elapsedMs);
    }

    /// <summary>供测试确定性推进播放时间轴（毫秒），冻结自动墙钟以免 RunJobs 回调回写帧号。</summary>
    internal void AdvanceForElapsedMs(double elapsedMs)
    {
        _useManualTestClock = true;
        AdvanceToElapsedMsCore(elapsedMs);
    }

    private void AdvanceToElapsedMsCore(double elapsedMs)
    {
        if (!_isPlaying || _codec == null || _frameInfos.Length == 0) return;

        if (elapsedMs >= _totalDurationMs)
        {
            StopAndRelease(notifyStopped: true);
            return;
        }

        var targetFrame = ResolveFrameIndexForTime(elapsedMs);
        if (targetFrame != _currentFrameIndex)
        {
            if (!AdvanceToFrame(targetFrame))
            {
                StopAndRelease(notifyStopped: true);
                return;
            }
            InvalidateVisual();
        }
    }

    private int ResolveFrameIndexForTime(double elapsedMs)
    {
        if (elapsedMs <= 0 || _frameEndMs.Length == 0) return 0;
        var idx = Array.BinarySearch(_frameEndMs, elapsedMs);
        if (idx < 0) idx = ~idx;
        else idx++;
        return Math.Clamp(idx, 0, _frameEndMs.Length - 1);
    }

    private void SetStaticLogoOpacity(double value)
    {
        var clamped = Math.Clamp(value, 0.0, 1.0);
        if (Math.Abs(_staticLogoOpacity - clamped) < 0.001) return;
        _staticLogoOpacity = clamped;
        StaticLogoOpacityChanged?.Invoke(clamped);
    }

    private bool TryOpenDecoder()
    {
        try
        {
            var uri = new Uri(AssetUriString);
            if (!AssetLoader.Exists(uri))
            {
                Log.Warning("EmptyConversationLogoEntranceControl asset missing: {Uri}", uri);
                return false;
            }

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();

            _encodedData = SKData.CreateCopy(bytes);
            _codec = SKCodec.Create(_encodedData);
            if (_codec == null)
            {
                Log.Warning("EmptyConversationLogoEntranceControl failed to create SKCodec for {Uri}", uri);
                ReleaseDecoderResources();
                return false;
            }

            var frameInfos = _codec.FrameInfo;
            if (frameInfos == null || frameInfos.Length == 0)
            {
                // Single-frame fallback
                frameInfos = [new SKCodecFrameInfo { Duration = DefaultFrameDurationMs, RequiredFrame = -1 }];
            }

            _frameInfos = frameInfos;
            _frameEndMs = new double[frameInfos.Length];
            double cumulative = 0;
            for (var i = 0; i < frameInfos.Length; i++)
            {
                var dur = frameInfos[i].Duration > 0 ? frameInfos[i].Duration : DefaultFrameDurationMs;
                cumulative += dur;
                _frameEndMs[i] = cumulative;
            }

            _totalDurationMs = cumulative;
            var info = new SKImageInfo(_codec.Info.Width, _codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            _canvasBitmap = new SKBitmap(info);
            _decodedFrameIndex = -1;
            _currentFrameIndex = -1;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "EmptyConversationLogoEntranceControl failed to open entrance WebP");
            ReleaseDecoderResources();
            return false;
        }
    }

    private bool AdvanceToFrame(int targetFrame)
    {
        if (_codec == null || _canvasBitmap == null || _frameInfos.Length == 0) return false;
        targetFrame = Math.Clamp(targetFrame, 0, _frameInfos.Length - 1);
        if (targetFrame == _currentFrameIndex && _currentFrameImage != null) return true;

        // If seeking backwards, restart from frame 0
        if (targetFrame < _decodedFrameIndex)
        {
            _decodedFrameIndex = -1;
            _canvasBitmap.Erase(SKColors.Transparent);
            _restorePreviousBackup?.Dispose();
            _restorePreviousBackup = null;
        }

        // Decode sequentially through any skipped frames so delta-encoded WebP frames stay intact.
        var start = _decodedFrameIndex + 1;
        for (var i = start; i <= targetFrame; i++)
        {
            if (!DecodeNextSequentialFrame(i))
            {
                return false;
            }
        }

        _currentFrameImage?.Dispose();
        _currentFrameImage = SKImage.FromBitmap(_canvasBitmap);
        _currentFrameIndex = targetFrame;
        return _currentFrameImage != null;
    }

    private bool DecodeNextSequentialFrame(int index)
    {
        if (_codec == null || _canvasBitmap == null) return false;

        var info = _frameInfos[index];
        var requiredFrame = info.RequiredFrame;

        // Apply disposal of the previous frame when needed.
        if (_decodedFrameIndex >= 0 && requiredFrame != _decodedFrameIndex)
        {
            var prevDisposal = _frameInfos[_decodedFrameIndex].DisposalMethod;
            if (prevDisposal == SKCodecAnimationDisposalMethod.RestorePrevious && _restorePreviousBackup != null)
            {
                _restorePreviousBackup.CopyTo(_canvasBitmap);
            }
            else if (requiredFrame < 0 || prevDisposal == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
            {
                _canvasBitmap.Erase(SKColors.Transparent);
            }
        }
        else if (requiredFrame < 0)
        {
            _canvasBitmap.Erase(SKColors.Transparent);
        }

        if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
        {
            _restorePreviousBackup ??= new SKBitmap(_canvasBitmap.Info);
            _canvasBitmap.CopyTo(_restorePreviousBackup);
        }

        var prior = requiredFrame >= 0 && requiredFrame == _decodedFrameIndex ? requiredFrame : -1;
        var options = new SKCodecOptions(index, prior);
        var result = _codec.GetPixels(_canvasBitmap.Info, _canvasBitmap.GetPixels(), options);
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            Log.Warning("EmptyConversationLogoEntranceControl SKCodec.GetPixels returned {Result} on frame {Frame}", result, index);
            return false;
        }

        _decodedFrameIndex = index;
        return true;
    }

    private void ReleaseDecoderResources()
    {
        _currentFrameImage?.Dispose();
        _currentFrameImage = null;
        _restorePreviousBackup?.Dispose();
        _restorePreviousBackup = null;
        _canvasBitmap?.Dispose();
        _canvasBitmap = null;
        _codec?.Dispose();
        _codec = null;
        _encodedData?.Dispose();
        _encodedData = null;
        _frameInfos = Array.Empty<SKCodecFrameInfo>();
        _frameEndMs = Array.Empty<double>();
        _decodedFrameIndex = -1;
        _currentFrameIndex = -1;
        _totalDurationMs = 0;
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Avalonia compositor takes ownership of ICustomDrawOperation passed to DrawingContext.Custom.")]
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_isPlaying || _currentFrameImage == null || _animOpacity <= 0.001) return;

        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        var side = Math.Min(bounds.Width, bounds.Height);
        var drawRect = new Rect(
            (bounds.Width - side) * 0.5,
            (bounds.Height - side) * 0.5,
            side,
            side);

        // Copy pixels into an owned SKImage so disposal on the UI thread can never race compositor rendering.
        using var pixmap = _currentFrameImage.PeekPixels();
        SKImage? frameRef = pixmap != null ? SKImage.FromPixelCopy(pixmap) : null;
        if (frameRef == null)
        {
            using var tmp = SKBitmap.FromImage(_currentFrameImage);
            frameRef = tmp != null ? SKImage.FromBitmap(tmp) : null;
        }
        if (frameRef == null) return;

        context.Custom(new EntranceDrawOperation(
            bounds,
            drawRect,
            frameRef,
            TintAccent,
            (float)_animOpacity));
    }

    /// <summary>
    /// 供无头测试检验指定帧在指定主题色下的解码与染色像素（直通 RGBA8888），验证透明通道与亮度守恒。
    /// </summary>
    internal static (int Width, int Height, int FrameCount, double TotalDurationMs, byte[] UnpremulRgba) DecodeAndTintFrameForTesting(
        int frameIndex, Color? accent)
    {
        using var stream = AssetLoader.Open(new Uri(AssetUriString));
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        using var data = SKData.CreateCopy(ms.ToArray());
        using var codec = SKCodec.Create(data) ?? throw new InvalidOperationException("Failed to create SKCodec for entrance WebP.");
        var infos = codec.FrameInfo;
        var count = infos.Length;
        double totalMs = 0;
        foreach (var fi in infos) totalMs += fi.Duration > 0 ? fi.Duration : DefaultFrameDurationMs;

        var target = Math.Clamp(frameIndex, 0, count - 1);
        var imgInfo = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(imgInfo);
        bmp.Erase(SKColors.Transparent);
        var decoded = -1;
        for (var i = 0; i <= target; i++)
        {
            var req = infos[i].RequiredFrame;
            if (req < 0) bmp.Erase(SKColors.Transparent);
            var prior = req >= 0 && req == decoded ? req : -1;
            var res = codec.GetPixels(imgInfo, bmp.GetPixels(), new SKCodecOptions(i, prior));
            if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
                throw new InvalidOperationException($"SKCodec.GetPixels failed at frame {i}: {res}");
            decoded = i;
        }

        using var frameImage = SKImage.FromBitmap(bmp);
        using var surface = SKSurface.Create(new SKImageInfo(imgInfo.Width, imgInfo.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        RenderFrameOnCanvas(surface.Canvas, frameImage, imgInfo.Width, accent ?? Colors.Transparent, 1.0f);

        using var rendered = surface.Snapshot();
        var unpremulInfo = new SKImageInfo(imgInfo.Width, imgInfo.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var pixels = new byte[imgInfo.Width * imgInfo.Height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            if (!rendered.ReadPixels(unpremulInfo, handle.AddrOfPinnedObject(), imgInfo.Width * 4, 0, 0))
                throw new InvalidOperationException("Failed to read back rendered entrance frame pixels.");
        }
        finally
        {
            handle.Free();
        }
        return (imgInfo.Width, imgInfo.Height, count, totalMs, pixels);
    }

    private static void RenderFrameOnCanvas(SKCanvas canvas, SKImage frameImage, float drawSize, Color tintAccent, float opacity)
    {
        var scale = drawSize / frameImage.Width;
        var sampling = scale < 0.999f ? DownscaleSampling : UpscaleSampling;
        var hasTint = tintAccent.A > 0;

        canvas.Save();
        canvas.Scale(scale, scale);

        var effect = hasTint ? TintEffectLazy.Value : null;
        if (effect != null)
        {
            var (red, green, blue) = EmptyConversationLogo.ComputeTintShift(tintAccent);
            using var frameShader = frameImage.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling);
            using var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["uTintShift"] = new[] { (float)(red / 255.0), (float)(green / 255.0), (float)(blue / 255.0), 0f },
                ["uOpacity"] = opacity
            };
            using var children = new SKRuntimeEffectChildren(effect)
            {
                ["uFrame"] = frameShader
            };
            using var shader = effect.ToShader(uniforms, children);
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawRect(0, 0, frameImage.Width, frameImage.Height, paint);
        }
        else if (hasTint)
        {
            // CPU fallback if SkSL compilation is unavailable
            using var tinted = CreateCpuTintedImage(frameImage, tintAccent);
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Clamp(Math.Round(opacity * 255f), 0, 255)), IsAntialias = true };
            canvas.DrawImage(tinted ?? frameImage, 0, 0, sampling, paint);
        }
        else
        {
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Clamp(Math.Round(opacity * 255f), 0, 255)), IsAntialias = true };
            canvas.DrawImage(frameImage, 0, 0, sampling, paint);
        }

        canvas.Restore();
    }

    private static SKImage? CreateCpuTintedImage(SKImage source, Color accent)
    {
        var unpremulInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var unpremulBmp = new SKBitmap(unpremulInfo);
        if (!source.ReadPixels(unpremulInfo, unpremulBmp.GetPixels(), unpremulBmp.RowBytes, 0, 0))
            return null;

        var (red, green, blue) = EmptyConversationLogo.ComputeTintShift(accent);
        var rowLen = unpremulInfo.Width * 4;
        var row = new byte[rowLen];
        var basePtr = unpremulBmp.GetPixels();
        for (var y = 0; y < unpremulInfo.Height; y++)
        {
            var addr = IntPtr.Add(basePtr, y * unpremulBmp.RowBytes);
            Marshal.Copy(addr, row, 0, rowLen);
            for (var i = 0; i < rowLen; i += 4)
            {
                var a = row[i + 3];
                if (a == 0) continue;
                var tone = (0.2126 * row[i] + 0.7152 * row[i + 1] + 0.0722 * row[i + 2]) / 255.0;
                var weight = 4.0 * tone * (1.0 - tone);
                row[i] = (byte)Math.Clamp(Math.Round(row[i] + red * weight), 0, 255);
                row[i + 1] = (byte)Math.Clamp(Math.Round(row[i + 1] + green * weight), 0, 255);
                row[i + 2] = (byte)Math.Clamp(Math.Round(row[i + 2] + blue * weight), 0, 255);
            }
            Marshal.Copy(row, 0, addr, rowLen);
        }

        var premulInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var premulBmp = new SKBitmap(premulInfo);
        using (var c = new SKCanvas(premulBmp))
        {
            c.Clear(SKColors.Transparent);
            c.DrawBitmap(unpremulBmp, 0, 0);
        }
        premulBmp.SetImmutable();
        return SKImage.FromBitmap(premulBmp);
    }

    private static SKRuntimeEffect? CompileTintEffect()
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(MidtoneTintSksl, out var error);
            if (effect == null)
            {
                Log.Warning("EmptyConversationLogoEntranceControl failed to compile SkSL tint shader: {Error}", error);
            }
            return effect;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "EmptyConversationLogoEntranceControl encountered an exception while compiling SkSL shader");
            return null;
        }
    }

    private sealed class EntranceDrawOperation(
        Rect bounds,
        Rect drawRect,
        SKImage frameImage,
        Color tintAccent,
        float opacity) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose() => frameImage.Dispose();

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var size = (float)drawRect.Width;
            if (size <= 1f || opacity <= 0.001f) return;

            canvas.Save();
            canvas.Translate((float)drawRect.X, (float)drawRect.Y);
            RenderFrameOnCanvas(canvas, frameImage, size, tintAccent, opacity);
            canvas.Restore();
        }
    }
}
