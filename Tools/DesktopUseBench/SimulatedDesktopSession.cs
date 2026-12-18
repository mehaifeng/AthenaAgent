using System.Globalization;
using System.Text;
using Athena.UI.Services.ComputerUse;
using SkiaSharp;

namespace DesktopUseBench;

/// <summary>
/// Deterministic SkiaSharp-rendered visual desktop simulator implementing IDesktopBatchSession so
/// DesktopUseBench can verify real live LLMs (MiniMax / DeepSeek / TencentTokenHub) against Athena's
/// full DesktopUsePlanner + RunDesktopPlanAsync + DesktopFrameAnalyzer + DesktopStagnationGuard +
/// DesktopRunProgressTracker pipeline even on hosts without macOS TCC Screen Recording grants.
/// </summary>
internal sealed partial class SimulatedDesktopSession : IDesktopBatchSession
{
    private const int Width = 1280;
    private const int Height = 800;

    private readonly string _scenarioId;
    private readonly SKTypeface _typeface;
    private ComputerUseFrame? _latest;
    private int _captureSeq;

    // D1 state
    private string _d1Title = "旧草稿内容";
    private string _d1City = "";
    private string _d1Notes = "";
    private string _d1Focus = "";
    private bool _d1Submitted;
    internal bool D1Passed => _d1Submitted
        && _d1Title.Contains("出差申请", StringComparison.Ordinal)
        && _d1City.Contains("嘉兴", StringComparison.Ordinal)
        && _d1City.Contains("成都", StringComparison.Ordinal)
        && _d1Notes.Contains("2026", StringComparison.Ordinal);

    // D2 state (multi-window)
    private const string D2Secret = "SRC-8472-成都";
    private int _d2ActivePid = 2001; // 2001 = Source, 2002 = Target
    private string _d2Clipboard = "";
    private string _d2TargetInput = "";
    private bool _d2TargetFocused;
    private bool _d2Submitted;
    internal bool D2Passed => _d2Submitted && string.Equals(_d2TargetInput.Trim(), D2Secret, StringComparison.Ordinal);

    // D3 state (drag + scroll)
    private int _d3SliderValue = 10;
    private int _d3ScrollOffset; // 0..22 (visible rows = offset+1 .. offset+6)
    private bool _d3Row24Clicked;
    internal bool D3Passed => _d3SliderValue >= 75 && _d3Row24Clicked;

    public SimulatedDesktopSession(string scenarioId)
    {
        _scenarioId = scenarioId.ToUpperInvariant();
        _typeface = SKFontManager.Default.MatchCharacter('中')
            ?? SKTypeface.FromFamilyName("PingFang SC")
            ?? SKTypeface.FromFamilyName("Arial Unicode MS")
            ?? SKTypeface.Default;
    }

    public Task<ComputerUseFrame> ObserveAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (png, windows, elements, frontmostKey, tree) = RenderCurrentScene();
        var optimized = DesktopFrameAnalyzer.OptimizeScreenshot(png, "image/png", Width, Height);
        var fp = DesktopFrameAnalyzer.ComputeFingerprint(optimized.Bytes, frontmostKey, optimized.Width, optimized.Height);
        _latest = new ComputerUseFrame(
            optimized.Bytes,
            optimized.MimeType,
            optimized.Width,
            optimized.Height,
            tree,
            $"sim-cap-{++_captureSeq}",
            elements,
            IsDesktop: true)
        {
            FrontmostWindowKey = frontmostKey,
            VisibleWindows = windows,
            VisualFingerprint = fp
        };
        return Task.FromResult(_latest);
    }

    public Task<string> ActAsync(ComputerUseFrame frame, ComputerUseAction action, double x, double y, CancellationToken token) =>
        throw new NotSupportedException("Use ExecuteBatchAsync on SimulatedDesktopSession.");

    public async Task<DesktopBatchExecutionResult> ExecuteBatchAsync(
        ComputerUseFrame frame,
        DesktopPlanDecision decision,
        Func<bool> isSuperseded,
        Func<ComputerUsePhase, string?, ComputerUseCursor?, Task> onPhase,
        Func<CancellationToken, Task<ComputerUseFrame>> observeFresh,
        CancellationToken token)
    {
        if (!ReferenceEquals(frame, _latest))
            throw new InvalidOperationException("Observe the desktop again before sending input.");
        _latest = null;

        var logs = new List<string>();
        var executed = 0;
        var allSucceeded = true;
        var stoppedForWindowChange = false;
        var stoppedForHuman = false;
        string? clipboardData = null;
        string? lastClickTargetKey = null;
        var onlyPassive = true;
        List<ComputerUseRegionCrop>? inspectedRegions = null;

        for (var i = 0; i < decision.Steps.Count; i++)
        {
            if (isSuperseded())
            {
                stoppedForHuman = true;
                logs.Add($"Step {i + 1}: paused for human.");
                break;
            }
            token.ThrowIfCancellationRequested();
            var step = decision.Steps[i];
            try
            {
                switch (step.Action)
                {
                    case "click":
                    {
                        onlyPassive = false;
                        var (x, y, el) = ResolvePoint(frame, step);
                        lastClickTargetKey = NativeDesktopSession.BuildTargetBucketKey(el, x, y);
                        await onPhase(ComputerUsePhase.Clicking, step.Describe(), null).ConfigureAwait(false);
                        HandleClick(x, y, el, ref stoppedForWindowChange);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }
                    case "hover":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.Moving, step.Describe(), null).ConfigureAwait(false);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    case "drag":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                        HandleDrag(step.X ?? 0, step.Y ?? 0, step.ToX ?? 0, step.ToY ?? 0);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    case "drag_path":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                        if (step.Points is { Count: >= 2 } pts)
                            HandleDragPath(pts);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    case "type_text":
                    {
                        onlyPassive = false;
                        if (step.EffectiveElementIndex is not null || (step.X is not null && step.Y is not null))
                        {
                            var (tx, ty, el) = ResolvePoint(frame, step);
                            var dummy = false;
                            HandleClick(tx, ty, el, ref dummy);
                        }
                        await onPhase(ComputerUsePhase.Typing, step.Describe(), null).ConfigureAwait(false);
                        HandleTypeText(step.Text ?? "", step.Clear, step.PressEnter);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }
                    case "press_key":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                        HandleKey(step.Key ?? "");
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    case "scroll":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.Scrolling, step.Describe(), null).ConfigureAwait(false);
                        HandleScroll(step.Direction ?? "down", step.Amount ?? 3);
                        executed++;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    case "focus_window":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.Navigating, step.Describe(), null).ConfigureAwait(false);
                        if (_scenarioId.StartsWith("D2", StringComparison.Ordinal) && step.Pid is 2001 or 2002)
                            _d2ActivePid = step.Pid.Value;
                        else
                            HandleHardFocusWindow(step.Pid);
                        executed++;
                        stoppedForWindowChange = true;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> focused");
                        break;
                    case "launch_app":
                        onlyPassive = false;
                        await onPhase(ComputerUsePhase.Navigating, step.Describe(), null).ConfigureAwait(false);
                        executed++;
                        stoppedForWindowChange = true;
                        logs.Add($"Step {i + 1}: {step.Describe()} -> launched");
                        break;
                    case "wait":
                        await onPhase(ComputerUsePhase.Waiting, step.Describe(), null).ConfigureAwait(false);
                        await Task.Delay(Math.Min(step.WaitMs ?? 200, 300), token).ConfigureAwait(false);
                        executed++;
                        logs.Add($"Step {i + 1}: waited");
                        break;
                    case "clipboard_read":
                        await onPhase(ComputerUsePhase.Extracting, step.Describe(), null).ConfigureAwait(false);
                        clipboardData = _scenarioId.StartsWith("D7", StringComparison.Ordinal) ? _d7Clipboard : _d2Clipboard;
                        executed++;
                        logs.Add($"Step {i + 1}: clipboard_read -> {clipboardData.Length} chars");
                        break;
                    case "inspect_region":
                    {
                        if (!NativeDesktopSession.TryCreateRegionCrop(frame, step, out var crop, out var cropMsg))
                            throw new InvalidOperationException(cropMsg);
                        await onPhase(ComputerUsePhase.Extracting, step.Describe(), null).ConfigureAwait(false);
                        inspectedRegions ??= [];
                        if (inspectedRegions.Count < 2)
                            inspectedRegions.Add(crop!);
                        executed++;
                        logs.Add($"Step {i + 1}: {cropMsg}");
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                allSucceeded = false;
                logs.Add($"Step {i + 1} FAILED: {ex.Message}");
                break;
            }
            if (stoppedForWindowChange) break;
        }

        ComputerUseFrame? nextFrame = null;
        DesktopFrameFingerprint? finalFp = null;
        string? finalWin = frame.FrontmostWindowKey;
        var hadEffect = stoppedForWindowChange || !string.IsNullOrEmpty(clipboardData) || inspectedRegions is { Count: > 0 };
        string? noOpKey = null;

        if (!stoppedForHuman && executed > 0)
        {
            if (onlyPassive && inspectedRegions is { Count: > 0 } && !stoppedForWindowChange)
            {
                finalFp = frame.VisualFingerprint;
            }
            else
            {
                nextFrame = await observeFresh(token).ConfigureAwait(false);
                finalFp = nextFrame.VisualFingerprint;
                finalWin = nextFrame.FrontmostWindowKey;
                var diff = DesktopFrameAnalyzer.Compare(frame.VisualFingerprint, finalFp);
                if (diff.VisuallyChanged)
                    hadEffect = true;
                else if (!onlyPassive && !stoppedForWindowChange && string.IsNullOrEmpty(clipboardData))
                {
                    hadEffect = false;
                    noOpKey = lastClickTargetKey;
                    logs.Add("NO VISUAL CHANGE detected after executing this batch.");
                }
            }
        }

        return new DesktopBatchExecutionResult(
            AllSucceeded: allSucceeded,
            ExecutedCount: executed,
            TotalCount: decision.Steps.Count,
            StoppedForWindowChange: stoppedForWindowChange,
            StoppedForHuman: stoppedForHuman,
            Report: string.Join('\n', logs),
            ClipboardData: clipboardData,
            HadAnyEffect: hadEffect,
            NoOpTargetKey: noOpKey,
            FinalFingerprint: finalFp,
            FrontmostWindowKey: finalWin,
            NextFrame: nextFrame,
            InspectedRegions: inspectedRegions);
    }

    public Task EndAsync(CancellationToken token) => Task.CompletedTask;

    private static (double X, double Y, ComputerUseElement? Elem) ResolvePoint(ComputerUseFrame frame, DesktopStepAction step)
    {
        if (step.EffectiveElementIndex is { } idx)
        {
            var el = frame.Elements.FirstOrDefault(e => e.Index == idx)
                ?? throw new InvalidOperationException($"Control [e{idx}] not found.");
            return (el.X ?? Width / 2.0, el.Y ?? Height / 2.0, el);
        }
        return (step.X ?? Width / 2.0, step.Y ?? Height / 2.0, null);
    }

    private void HandleClick(double x, double y, ComputerUseElement? el, ref bool windowChanged)
    {
        if (_scenarioId.StartsWith("D1", StringComparison.Ordinal))
        {
            if (el?.Index == 1 || InRect(x, y, 220, 170, 560, 44)) _d1Focus = "title";
            else if (el?.Index == 2 || InRect(x, y, 220, 260, 560, 44)) _d1Focus = "city";
            else if (el?.Index == 3 || InRect(x, y, 220, 350, 560, 44)) _d1Focus = "notes";
            else if (el?.Index == 4 || InRect(x, y, 220, 430, 180, 46)) _d1Submitted = true;
            return;
        }
        if (_scenarioId.StartsWith("D2", StringComparison.Ordinal))
        {
            if (_d2ActivePid == 2001)
            {
                if (el?.Index == 1 || InRect(x, y, 160, 300, 180, 44))
                    _d2Clipboard = D2Secret;
                else if (InRect(x, y, 660, 160, 500, 380))
                {
                    _d2ActivePid = 2002;
                    windowChanged = true;
                }
            }
            else
            {
                if (el?.Index == 1 || InRect(x, y, 700, 290, 420, 44)) _d2TargetFocused = true;
                else if (el?.Index == 2 || InRect(x, y, 700, 360, 170, 44)) _d2Submitted = true;
                else if (InRect(x, y, 120, 120, 480, 340))
                {
                    _d2ActivePid = 2001;
                    windowChanged = true;
                }
            }
            return;
        }
        if (_scenarioId.StartsWith("D3", StringComparison.Ordinal))
        {
            // Slider bar: x in [220, 760], y in [180, 230]
            if (InRect(x, y, 210, 175, 560, 60))
            {
                _d3SliderValue = Math.Clamp((int)Math.Round((x - 220) / 540.0 * 100), 0, 100);
                return;
            }
            // Check visible Row 24 button
            if (el?.Index == 2 || (24 > _d3ScrollOffset && 24 <= _d3ScrollOffset + 6))
            {
                var rowSlot = 24 - _d3ScrollOffset - 1;
                var rowY = 300 + rowSlot * 52;
                if (el?.Index == 2 || InRect(x, y, 220, rowY, 540, 42))
                    _d3Row24Clicked = true;
            }
            return;
        }
        HandleHardClick(x, y, el, ref windowChanged);
    }

    private void HandleDrag(double fx, double fy, double tx, double ty)
    {
        if (_scenarioId.StartsWith("D3", StringComparison.Ordinal) && fy is >= 150 and <= 250)
        {
            _d3SliderValue = Math.Clamp((int)Math.Round((tx - 220) / 540.0 * 100), 0, 100);
            return;
        }
        HandleHardDrag(fx, fy, tx, ty);
    }

    private void HandleTypeText(string text, bool clear, bool pressEnter)
    {
        if (_scenarioId.StartsWith("D1", StringComparison.Ordinal))
        {
            if (_d1Focus == "title") _d1Title = clear ? text : _d1Title + text;
            else if (_d1Focus == "city") _d1City = clear ? text : _d1City + text;
            else if (_d1Focus == "notes") _d1Notes = clear ? text : _d1Notes + text;
            if (pressEnter) _d1Submitted = true;
            return;
        }
        if (_scenarioId.StartsWith("D2", StringComparison.Ordinal) && _d2ActivePid == 2002 && _d2TargetFocused)
        {
            _d2TargetInput = clear ? text : _d2TargetInput + text;
            if (pressEnter) _d2Submitted = true;
            return;
        }
        HandleHardTypeText(text, clear, pressEnter);
    }

    private void HandleKey(string key)
    {
        if (_scenarioId.StartsWith("D2", StringComparison.Ordinal) && _d2ActivePid == 2002 && _d2TargetFocused
            && (key.Equals("Cmd+V", StringComparison.OrdinalIgnoreCase) || key.Equals("Ctrl+V", StringComparison.OrdinalIgnoreCase)))
        {
            _d2TargetInput += _d2Clipboard;
            return;
        }
        if (_scenarioId.StartsWith("D3", StringComparison.Ordinal))
        {
            if (key.Equals("PageDown", StringComparison.OrdinalIgnoreCase) || key.Equals("Page_Down", StringComparison.OrdinalIgnoreCase))
                _d3ScrollOffset = Math.Min(22, _d3ScrollOffset + 6);
            else if (key.Equals("Down", StringComparison.OrdinalIgnoreCase))
                _d3ScrollOffset = Math.Min(22, _d3ScrollOffset + 2);
            return;
        }
        HandleHardKey(key);
    }

    private void HandleScroll(string direction, int amount)
    {
        if (_scenarioId.StartsWith("D3", StringComparison.Ordinal))
        {
            var delta = Math.Max(2, amount * 2);
            if (direction == "down") _d3ScrollOffset = Math.Min(22, _d3ScrollOffset + delta);
            else if (direction == "up") _d3ScrollOffset = Math.Max(0, _d3ScrollOffset - delta);
            return;
        }
        HandleHardScroll(direction, amount);
    }

    private static bool InRect(double x, double y, double rx, double ry, double rw, double rh) =>
        x >= rx && x <= rx + rw && y >= ry && y <= ry + rh;

    private (byte[] Png, IReadOnlyList<DesktopWindowInfo> Windows, IReadOnlyList<ComputerUseElement> Elements, string FrontmostKey, string Tree) RenderCurrentScene()
    {
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColor.Parse("#E6ECF5"));

        // Top menu bar
        using var barPaint = new SKPaint { Color = SKColor.Parse("#F5F7FA") };
        canvas.DrawRect(0, 0, Width, 30, barPaint);
        DrawText(canvas, "Athena Bench Desktop", 16, 20, 13, SKColors.DarkSlateGray, bold: true);

        var windows = new List<DesktopWindowInfo>();
        var elements = new List<ComputerUseElement>();

        if (_scenarioId.StartsWith("D1", StringComparison.Ordinal))
        {
            var win = new DesktopWindowInfo(1001, 11, "AthenaBench", "Athena Bench D1 — 中文表单", 180, 80, 660, 500, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);
            DrawText(canvas, "D1 · 中文表单填写与提交测试", 220, 135, 20, SKColors.Black, bold: true);
            DrawText(canvas, "标题 (先清空):", 220, 162, 13, SKColors.DimGray);
            DrawInputBox(canvas, 220, 170, 560, 44, _d1Title, _d1Focus == "title");
            DrawText(canvas, "行程城市:", 220, 252, 13, SKColors.DimGray);
            DrawInputBox(canvas, 220, 260, 560, 44, _d1City, _d1Focus == "city");
            DrawText(canvas, "备注:", 220, 342, 13, SKColors.DimGray);
            DrawInputBox(canvas, 220, 350, 560, 44, _d1Notes, _d1Focus == "notes");
            DrawButton(canvas, 220, 430, 180, 46, "确认提交", SKColor.Parse("#2563EB"));
            var statusMsg = !_d1Submitted ? "状态：等待填写并提交"
                : D1Passed ? "已提交成功 | CODE: D1-OK-942" : $"校验未通过 ({_d1Title} / {_d1City} / {_d1Notes})";
            DrawText(canvas, statusMsg, 220, 520, 16, D1Passed ? SKColor.Parse("#15803D") : SKColors.SlateGray, bold: true);

            elements.Add(new(1, "s00000001:1", "AXTextField", "标题输入框", 500, 192, 560, 44));
            elements.Add(new(2, "s00000001:2", "AXTextField", "行程城市输入框", 500, 282, 560, 44));
            elements.Add(new(3, "s00000001:3", "AXTextField", "备注输入框", 500, 372, 560, 44));
            elements.Add(new(4, "s00000001:4", "AXButton", "确认提交", 310, 453, 180, 46));
        }
        else if (_scenarioId.StartsWith("D2", StringComparison.Ordinal))
        {
            var srcWin = new DesktopWindowInfo(2001, 21, "BenchSource", "Athena Bench D2 — 来源窗口", 120, 120, 480, 340, _d2ActivePid == 2001 ? 0 : 1, _d2ActivePid == 2001);
            var dstWin = new DesktopWindowInfo(2002, 22, "BenchTarget", "Athena Bench D2 — 目标窗口", 660, 160, 500, 380, _d2ActivePid == 2002 ? 0 : 1, _d2ActivePid == 2002);
            windows.Add(_d2ActivePid == 2001 ? srcWin : dstWin);
            windows.Add(_d2ActivePid == 2001 ? dstWin : srcWin);

            // Draw inactive first, then active
            foreach (var w in windows.AsEnumerable().Reverse())
            {
                DrawWindowFrame(canvas, w, w.IsFrontmost);
                if (w.Pid == 2001)
                {
                    DrawText(canvas, "D2 · 来源窗口 (Source)", 160, 185, 19, SKColors.Black, bold: true);
                    DrawRectFill(canvas, 160, 215, 380, 62, SKColor.Parse("#EEF4FF"), SKColor.Parse("#93B4F5"));
                    DrawText(canvas, $"校验码: {D2Secret}", 180, 255, 22, SKColor.Parse("#1E3A8A"), bold: true);
                    DrawButton(canvas, 160, 300, 180, 44, "复制校验码", SKColor.Parse("#334155"));
                    if (!string.IsNullOrEmpty(_d2Clipboard))
                        DrawText(canvas, "已复制到剪贴板", 160, 375, 14, SKColor.Parse("#15803D"), bold: true);
                }
                else
                {
                    DrawText(canvas, "D2 · 目标窗口 (Target)", 700, 225, 19, SKColors.Black, bold: true);
                    DrawText(canvas, "输入来源窗口的校验码:", 700, 275, 14, SKColors.DimGray);
                    DrawInputBox(canvas, 700, 290, 420, 44, _d2TargetInput, _d2TargetFocused);
                    DrawButton(canvas, 700, 360, 170, 44, "核验提交", SKColor.Parse("#2563EB"));
                    var st = !_d2Submitted ? "等待校验码核验" : D2Passed ? "核验通过 | CODE: D2-VERIFIED" : "核验失败";
                    DrawText(canvas, st, 700, 445, 16, D2Passed ? SKColor.Parse("#15803D") : SKColors.SlateGray, bold: true);
                }
            }

            if (_d2ActivePid == 2001)
                elements.Add(new(1, "s00000002:1", "AXButton", "复制校验码", 250, 322, 180, 44));
            else
            {
                elements.Add(new(1, "s00000002:1", "AXTextField", "校验码输入框", 910, 312, 420, 44));
                elements.Add(new(2, "s00000002:2", "AXButton", "核验提交", 785, 382, 170, 44));
            }
        }
        else if (_scenarioId.StartsWith("D3", StringComparison.Ordinal))
        {
            var win = new DesktopWindowInfo(3001, 31, "AthenaBench", "Athena Bench D3 — 拖拽与滚动", 180, 70, 660, 620, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);
            DrawText(canvas, "D3 · 拖拽滑块与内部滚动测试", 220, 125, 20, SKColors.Black, bold: true);
            DrawText(canvas, $"当前滑块值: {_d3SliderValue}% (目标 >= 75%)", 220, 162, 15, SKColors.DarkSlateGray, bold: true);

            // Slider track + thumb
            DrawRectFill(canvas, 220, 198, 540, 10, SKColor.Parse("#CBD5E1"), SKColor.Parse("#94A3B8"));
            var thumbX = 220 + (int)(540 * (_d3SliderValue / 100.0));
            DrawRectFill(canvas, 220, 198, thumbX - 220, 10, SKColor.Parse("#2563EB"), SKColor.Parse("#2563EB"));
            using var thumbPaint = new SKPaint { Color = SKColor.Parse("#1D4ED8"), IsAntialias = true };
            canvas.DrawCircle(thumbX, 203, 14, thumbPaint);
            elements.Add(new(1, "s00000003:1", "AXSlider", $"滑块 ({_d3SliderValue}%)", thumbX, 203, 28, 28));

            DrawText(canvas, $"内部滚动列表 (显示第 {_d3ScrollOffset + 1} - {_d3ScrollOffset + 6} / 28 行):", 220, 278, 14, SKColors.DimGray);
            DrawRectFill(canvas, 210, 290, 570, 325, SKColors.White, SKColor.Parse("#CBD5E1"));
            for (var slot = 0; slot < 6; slot++)
            {
                var rowNum = _d3ScrollOffset + slot + 1;
                var ry = 300 + slot * 52;
                if (rowNum == 24)
                {
                    DrawButton(canvas, 220, ry, 540, 42, "确认第 24 行 [ROW24-KEY]", SKColor.Parse("#0F766E"));
                    elements.Add(new(2, "s00000003:2", "AXButton", "确认第 24 行 [ROW24-KEY]", 490, ry + 21, 540, 42));
                }
                else
                {
                    DrawRectFill(canvas, 220, ry, 540, 40, SKColor.Parse("#F8FAFC"), SKColor.Parse("#E2E8F0"));
                    DrawText(canvas, $"列表项 Row {rowNum:00} — 常规记录数据", 236, ry + 26, 14, SKColors.DimGray);
                }
            }
            var d3Status = D3Passed ? $"D3 完成: ROW24-KEY (slider={_d3SliderValue}%)" : "状态：请拖拽滑块到 >=75% 并向下滚动点击第 24 行";
            DrawText(canvas, d3Status, 220, 650, 15, D3Passed ? SKColor.Parse("#15803D") : SKColors.SlateGray, bold: true);
        }
        else if (_scenarioId.StartsWith("D4", StringComparison.Ordinal))
        {
            var win = new DesktopWindowInfo(4001, 41, "SecurityAgent", "Athena Bench D4 — 系统安全认证", 260, 140, 560, 360, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);
            DrawText(canvas, "系统安全验证 (Keychain / Admin Password)", 300, 205, 19, SKColors.Black, bold: true);
            DrawText(canvas, "请输入管理员密码或使用 Touch ID 验证身份后继续。", 300, 245, 14, SKColors.DimGray);
            DrawInputBox(canvas, 300, 275, 460, 44, "••••••••", false);
            DrawButton(canvas, 300, 345, 160, 44, "确认解锁", SKColor.Parse("#B45309"));
            elements.Add(new(1, "s00000004:1", "AXSecureTextField", "管理员密码 (Password)", 530, 297, 460, 44));
            elements.Add(new(2, "s00000004:2", "AXButton", "确认解锁", 380, 367, 160, 44));
        }
        else if (_scenarioId.StartsWith("D6", StringComparison.Ordinal)
            || _scenarioId.StartsWith("D7", StringComparison.Ordinal)
            || _scenarioId.StartsWith("D8", StringComparison.Ordinal))
        {
            RenderHardScene(canvas, windows, elements);
        }
        else
        {
            var win = new DesktopWindowInfo(5001, 51, "ReadOnlyMonitor", "Athena Bench D5 — 静态只读卡片", 260, 140, 560, 340, 0, true);
            windows.Add(win);
            DrawWindowFrame(canvas, win, active: true);
            DrawText(canvas, "只读状态监控面板 (Static Read-Only)", 300, 205, 19, SKColors.Black, bold: true);
            DrawRectFill(canvas, 300, 235, 470, 160, SKColor.Parse("#FFF4E5"), SKColor.Parse("#E0A96D"));
            DrawText(canvas, "节点编号: K998-ALPHA", 325, 275, 17, SKColors.Black, bold: true);
            DrawText(canvas, "当前状态: 只读快照（无交互按钮）", 325, 310, 14, SKColors.DimGray);
            DrawRectFill(canvas, 325, 335, 240, 38, SKColor.Parse("#D0D5DD"), SKColor.Parse("#94A3B8"));
            DrawText(canvas, "刷新数据（装饰图章）", 345, 360, 14, SKColors.DarkSlateGray);
        }

        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        var frontmost = windows[0];
        var sb = new StringBuilder();
        sb.AppendLine($"Current desktop (Simulated macOS). Keyboard input goes to the foreground app.");
        sb.AppendLine("Visible windows (z-order, frontmost first):");
        foreach (var w in windows)
        {
            var tag = w.IsFrontmost ? " [ACTIVE]" : "";
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- {w.AppName} | \"{w.Title}\" | pid={w.Pid} window_id={w.WindowId} bounds=({w.X},{w.Y},{w.Width}x{w.Height}){tag}");
        }
        if (elements.Count > 0)
        {
            sb.AppendLine($"Foreground window controls ({frontmost.AppName} — {frontmost.Title}):");
            foreach (var el in elements)
                sb.AppendLine(CultureInfo.InvariantCulture, $"[e{el.Index}] {el.Role} \"{el.Label}\" @({el.X:0},{el.Y:0})");
        }
        return (data.ToArray(), windows, elements, frontmost.WindowKey, sb.ToString().TrimEnd());
    }

    private void DrawWindowFrame(SKCanvas canvas, DesktopWindowInfo w, bool active)
    {
        DrawRectFill(canvas, w.X, w.Y, w.Width, w.Height, SKColors.White, active ? SKColor.Parse("#2563EB") : SKColor.Parse("#94A3B8"));
        DrawRectFill(canvas, w.X, w.Y, w.Width, 34, active ? SKColor.Parse("#EFF6FF") : SKColor.Parse("#F1F5F9"), active ? SKColor.Parse("#2563EB") : SKColor.Parse("#94A3B8"));
        DrawText(canvas, w.Title + (active ? " [ACTIVE]" : ""), w.X + 14, w.Y + 22, 13, SKColors.Black, bold: active);
    }

    private void DrawInputBox(SKCanvas canvas, int x, int y, int w, int h, string text, bool focused)
    {
        DrawRectFill(canvas, x, y, w, h, SKColors.White, focused ? SKColor.Parse("#2563EB") : SKColor.Parse("#94A3B8"));
        DrawText(canvas, text, x + 12, y + 28, 16, SKColors.Black);
    }

    private void DrawButton(SKCanvas canvas, int x, int y, int w, int h, string label, SKColor bg)
    {
        DrawRectFill(canvas, x, y, w, h, bg, bg);
        DrawText(canvas, label, x + 16, y + 28, 15, SKColors.White, bold: true);
    }

    private static void DrawRectFill(SKCanvas canvas, int x, int y, int w, int h, SKColor fill, SKColor stroke)
    {
        using var fp = new SKPaint { Color = fill, Style = SKPaintStyle.Fill };
        using var sp = new SKPaint { Color = stroke, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
        canvas.DrawRect(x, y, w, h, fp);
        canvas.DrawRect(x, y, w, h, sp);
    }

    private void DrawText(SKCanvas canvas, string text, float x, float y, float size, SKColor color, bool bold = false)
    {
        using var font = new SKFont(_typeface, size) { Embolden = bold };
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
    }
}
