using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace Athena.UI.Services.ComputerUse;

internal sealed class BrowserComputerUseSession(EmbeddedBrowser browser, ChromeBrowserPage initialPage) : IComputerUseSession
{
    private const int TypingIntervalMilliseconds = 22;
    private const int TypingPauseBudgetMilliseconds = 450;
    private const int InterStepDelayMilliseconds = 40;
    private const int InterStrokeDelayMilliseconds = 12;
    private const int PostClickSettleMilliseconds = 90;
    private const int MaxScreenshotWidth = 1280;
    private const int JpegCompressionThresholdBytes = 180 * 1024;
    private const double HorizontalScrollFraction = 0.8;
    private const int MaxBatchSteps = BrowserUsePlanner.MaxBatchSteps;
    private static readonly TimeSpan ObserveTotalTimeout = TimeSpan.FromSeconds(12);

    private static readonly Lazy<string> PageScript = new(() =>
    {
        using var resource = typeof(BrowserComputerUseSession).Assembly
            .GetManifestResourceStream("Athena.UI.ComputerUse.BrowserPage.js")
            ?? throw new InvalidOperationException("The browser Computer Use page script is missing.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    });

    private int _context;
    private ChromeBrowserPage _page = initialPage;
    private readonly BrowserViewportSize _initialViewport = initialPage.ViewportSize ?? new(800, 720);
    private Viewport? _viewport;
    private int _viewportRevision;

    private ChromeDevTools DevTools => _page.Driver;

    internal void SetObservingCursor(string? statusText = null) =>
        _page.Cursor = ComputerUseCursor.Observe(_page.Cursor, statusText);

    internal void SetThinkingCursor(string? statusText = null) =>
        _page.Cursor = ComputerUseCursor.Think(_page.Cursor, statusText);

    internal void SetPausedCursor(string? statusText = null) =>
        _page.Cursor = ComputerUseCursor.Pause(_page.Cursor, statusText);

    public async Task<ComputerUseFrame> ObserveAsync(CancellationToken token)
    {
        if (_page.Cursor is null)
            _page.Cursor = ComputerUseCursor.Observe(null);

        var sw = Stopwatch.StartNew();
        for (var attempt = 0; attempt < 40 && sw.Elapsed < ObserveTotalTimeout; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var frame = await TryObserveAsync(token).ConfigureAwait(false);
                if (frame is not null)
                    return frame;
            }
            catch (ChromeDevToolsException exception) when (exception.IsNavigation)
            {
                _context = 0;
            }
            catch (TimeoutException) when (!token.IsCancellationRequested)
            {
                _context = 0;
                await TryStopLoadingBestEffortAsync(token).ConfigureAwait(false);
            }
            await Task.Delay(150, token).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Chrome did not produce a usable page observation within 12 seconds.");
    }

    private async Task<ComputerUseFrame?> TryObserveAsync(CancellationToken token)
    {
        SyncActiveTaskPage();
        if (_page.ViewportSize == null)
            await _page.InitializeViewportAsync(_initialViewport, token).ConfigureAwait(false);

        using var viewportLease = await _page.LockViewportAsync(token).ConfigureAwait(false);
        var readyDoc = await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
        if (readyDoc is null)
            return null;

        var state = await EvaluateAsync("athenaPage.observe()", token).ConfigureAwait(false);
        if (!state.GetProperty("ready").GetBoolean())
            return null;

        var viewport = ReadViewport(state);
        if (viewport.Width <= 0 || viewport.Height <= 0)
            return null;
        if (CefNativeBridge.IsHeadlessRuntime)
        {
            if (_page.ViewportSize is not { } expected
                || viewport.Width != expected.Width || viewport.Height != expected.Height
                || Math.Abs(viewport.Scale - expected.Scale) > 0.0001)
                return null;
        }
        if (!Uri.TryCreate(viewport.Url, UriKind.Absolute, out var document) || !EmbeddedBrowser.IsPageUri(document))
            throw new InvalidOperationException("Computer Use reached a tab outside HTTP and HTTPS webpages.");

        var capture = await DevTools.CallAsync("Page.captureScreenshot",
            new { format = "png", captureBeyondViewport = false }, token).ConfigureAwait(false);
        var rawImage = capture.GetProperty("data").GetBytesFromBase64();
        var rawWidth = BinaryPrimitives.ReadInt32BigEndian(rawImage.AsSpan(16, 4));
        var rawHeight = BinaryPrimitives.ReadInt32BigEndian(rawImage.AsSpan(20, 4));
        if (rawWidth <= 0 || rawHeight <= 0)
            throw new InvalidOperationException("Chrome returned an empty viewport image.");

        var expectedPixels = new BrowserViewportSize(viewport.Width, viewport.Height, viewport.Scale);
        // Recheck after capture so a live resize settle doesn't pair a screenshot with half-updated dimensions.
        if (!ReferenceEquals(_page, browser.TaskPage)
            || Math.Abs(rawWidth - expectedPixels.PixelWidth) > 2 || Math.Abs(rawHeight - expectedPixels.PixelHeight) > 2
            || viewport != ReadViewport(await EvaluateAsync("athenaPage.viewport()", token).ConfigureAwait(false)))
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            return null;
        }

        var (image, mimeType, width, height) = OptimizeScreenshot(rawImage, rawWidth, rawHeight);

        _viewport = viewport;
        _viewportRevision = _page.ViewportRevision;

        var text = new StringBuilder()
            .AppendLine(state.GetProperty("title").GetString())
            .AppendLine(document.AbsoluteUri);

        var taskTabs = browser.Tabs(true);
        if (taskTabs.Count > 1)
        {
            var tabSummary = string.Join(" | ", taskTabs.Select(t =>
                $"[id={t.Id}{(ReferenceEquals(t, _page) ? "*" : "")}] {(string.IsNullOrWhiteSpace(t.Title) ? t.Address.Host : t.Title)}"));
            text.AppendLine($"Open task tabs: {tabSummary}");
        }

        if (state.TryGetProperty("scrollInfo", out var scrollInfo) && scrollInfo.ValueKind == JsonValueKind.Object)
        {
            var curY = scrollInfo.GetProperty("scrollY").GetDouble();
            var maxY = scrollInfo.GetProperty("maxScrollY").GetDouble();
            var pctY = scrollInfo.GetProperty("percentY").GetInt32();
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Viewport: {viewport.Width}x{viewport.Height} CSS px | Scroll Y: {curY:F0}/{maxY:F0} ({pctY}%)");
        }

        var horizontal = state.GetProperty("horizontalPageDirections");
        if (horizontal.GetArrayLength() > 0)
            text.AppendLine($"Horizontal page scroll available: {string.Join(", ", horizontal.EnumerateArray().Select(direction => direction.GetString()))}.");

        if (state.TryGetProperty("innerHorizontalScrollHints", out var innerHints)
            && innerHints.ValueKind == JsonValueKind.Array
            && innerHints.GetArrayLength() > 0)
        {
            foreach (var h in innerHints.EnumerateArray())
            {
                var hx = h.GetProperty("x").GetDouble() * width / viewport.Width;
                var hy = h.GetProperty("y").GetDouble() * height / viewport.Height;
                var canL = h.TryGetProperty("canLeft", out var cl) && cl.ValueKind == JsonValueKind.True;
                var canR = h.TryGetProperty("canRight", out var cr) && cr.ValueKind == JsonValueKind.True;
                var remR = h.TryGetProperty("remainingRight", out var rr) ? rr.GetInt32() : 0;
                var remL = h.TryGetProperty("remainingLeft", out var rl) ? rl.GetInt32() : 0;
                var hasTbl = h.TryGetProperty("hasTable", out var ht) && ht.ValueKind == JsonValueKind.True;
                var dirs = new List<string>(2);
                if (canR) dirs.Add($"right (+{remR}px)");
                if (canL) dirs.Add($"left (+{remL}px)");
                if (dirs.Count > 0)
                {
                    var tableHint = hasTbl ? " or call extract(extract_kind=\"table\") to read all columns directly" : "";
                    text.AppendLine(CultureInfo.InvariantCulture,
                        $"Inner horizontal scroll container at ({hx:F0}, {hy:F0}) can scroll {string.Join(" / ", dirs)}{tableHint}.");
                }
            }
        }

        if (state.TryGetProperty("blockingGate", out var gateProp) && gateProp.ValueKind == JsonValueKind.Object)
        {
            var gateKind = gateProp.TryGetProperty("kind", out var gk) && gk.ValueKind == JsonValueKind.String ? gk.GetString() ?? "login" : "login";
            var hasClose = gateProp.TryGetProperty("hasCloseButton", out var hc) && hc.ValueKind == JsonValueKind.True;
            text.AppendLine(hasClose
                ? $"[OVERLAY DETECTED: {gateKind} modal covering viewport (dismiss/close control detected). Dismiss it in 1 click if appropriate; if dismissal fails, call browser_handoff immediately.]"
                : $"[BLOCKING GATE DETECTED: mandatory {gateKind} modal/wall covering viewport with NO visible close/dismiss button. Call browser_handoff IMMEDIATELY — do NOT reload, click the backdrop, or try alternate URLs.]");
        }

        var elements = new List<ComputerUseElement>();
        foreach (var control in state.GetProperty("controls").EnumerateArray())
        {
            var index = elements.Count + 1;
            var refId = control.TryGetProperty("ref", out var refProp) && refProp.ValueKind == JsonValueKind.String
                ? refProp.GetString() ?? $"e{index}"
                : $"e{index}";
            var label = control.GetProperty("label").GetString() ?? "";
            var role = control.GetProperty("role").GetString() ?? "";
            var val = control.TryGetProperty("value", out var valProp) && valProp.ValueKind == JsonValueKind.String
                ? valProp.GetString() ?? "" : "";
            var st = control.TryGetProperty("state", out var stProp) && stProp.ValueKind == JsonValueKind.String
                ? stProp.GetString() ?? "" : "";
            var x = control.GetProperty("x").GetDouble() * width / viewport.Width;
            var y = control.GetProperty("y").GetDouble() * height / viewport.Height;
            elements.Add(new(index, refId, role, label, x, y));

            var extras = new StringBuilder();
            if (val.Length > 0 && !string.Equals(val, label, StringComparison.Ordinal))
                extras.Append($" value=\"{val}\"");
            if (st.Length > 0)
                extras.Append($" [{st}]");
            text.AppendLine(CultureInfo.InvariantCulture, $"[{refId}] {role} {label}{extras} at ({x:F0}, {y:F0})");
        }
        text.AppendLine(state.GetProperty("visibleText").GetString());
        var visualFp = DesktopFrameAnalyzer.ComputeFingerprint(image, document.AbsoluteUri, width, height);
        return new(image, mimeType, width, height, text.ToString(), null, elements, BrowserUri: document)
        {
            VisualFingerprint = visualFp
        };
    }

    internal static (byte[] Bytes, string MimeType, int Width, int Height) OptimizeScreenshot(byte[] pngBytes, int width, int height)
    {
        if (width <= MaxScreenshotWidth && pngBytes.Length <= JpegCompressionThresholdBytes)
            return (pngBytes, "image/png", width, height);

        try
        {
            using var bitmap = SKBitmap.Decode(pngBytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return (pngBytes, "image/png", width, height);

            var targetW = width > MaxScreenshotWidth ? MaxScreenshotWidth : bitmap.Width;
            var targetH = width > MaxScreenshotWidth
                ? Math.Max(1, (int)Math.Round(bitmap.Height * (targetW / (double)bitmap.Width)))
                : bitmap.Height;

            SKBitmap? resized = null;
            try
            {
                var source = bitmap;
                if (targetW != bitmap.Width || targetH != bitmap.Height)
                {
                    resized = bitmap.Resize(new SKImageInfo(targetW, targetH, bitmap.ColorType, bitmap.AlphaType),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized is not null)
                        source = resized;
                }

                using var skImage = SKImage.FromBitmap(source);
                using var encoded = skImage.Encode(SKEncodedImageFormat.Jpeg, 84);
                if (encoded is not null && encoded.Size > 0 && encoded.Size < pngBytes.Length)
                    return (encoded.ToArray(), "image/jpeg", source.Width, source.Height);
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            // Keep original PNG if SkiaSharp encoding fails for any reason.
        }
        return (pngBytes, "image/png", width, height);
    }

    private void SyncActiveTaskPage()
    {
        var selected = browser.TaskPage ?? throw new InvalidOperationException("The browser task tab was closed.");
        if (!ReferenceEquals(selected, _page))
        {
            var prevCursor = _page.Cursor;
            _page.Cursor = null;
            _page = selected;
            _page.Cursor = ComputerUseCursor.Observe(prevCursor);
            _context = 0;
            _viewport = null;
        }
    }

    private async Task<Uri?> EnsureIsolatedWorldAsync(CancellationToken token)
    {
        var frames = await DevTools.CallAsync("Page.getFrameTree", new { }, token).ConfigureAwait(false);
        var main = frames.GetProperty("frameTree").GetProperty("frame");
        var url = main.GetProperty("url").GetString();
        if (url == "about:blank")
            return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var initialAddress) || !EmbeddedBrowser.IsPageUri(initialAddress))
            throw new InvalidOperationException("Computer Use reached a tab outside HTTP and HTTPS webpages.");

        var world = await DevTools.CallAsync("Page.createIsolatedWorld",
            new { frameId = main.GetProperty("id").GetString(), worldName = "Athena Computer Use" }, token).ConfigureAwait(false);
        _context = world.GetProperty("executionContextId").GetInt32();
        await EvaluateAsync(PageScript.Value + "\ntrue", token).ConfigureAwait(false);
        return initialAddress;
    }

    public async Task<string> NavigateAsync(Uri address, CancellationToken token)
    {
        if (!ReferenceEquals(_page, browser.TaskPage))
            return "The active browser tab changed. Observe the current tab first.";
        _page.Cursor = ComputerUseCursor.Wait(_page.Cursor, $"打开 {address.Host}");
        await _page.NavigateAsync(address, token).ConfigureAwait(false);
        _context = 0;
        return $"Chrome started navigation to {address.AbsoluteUri}. Check the next observation for the loaded page.";
    }

    public Task<string> ActAsync(ComputerUseFrame frame, ComputerUseAction action, double x, double y, CancellationToken token)
    {
        var step = BrowserStepAction.FromLegacyAction(action);
        return ExecuteSingleStepCoreAsync(frame, step, x, y, stepLabel: null, onPhase: null, token)
            .ContinueWith(t => t.GetAwaiter().GetResult().Message, token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal async Task<BrowserBatchExecutionResult> ExecuteBatchAsync(
        ComputerUseFrame frame,
        BrowserPlanDecision decision,
        Func<bool> isSuperseded,
        Action<ComputerUsePhase, string?>? onPhase,
        CancellationToken token)
    {
        var steps = decision.Steps.Take(MaxBatchSteps).ToArray();
        if (steps.Length == 0)
            return new(false, 0, 0, false, false, "No steps were provided in browser_act.");

        // If a newly opened tab (e.g. target="_blank") became active while the planner was thinking,
        // sync to it and immediately request a fresh observation instead of applying stale refs/coordinates.
        if (!ReferenceEquals(_page, browser.TaskPage))
        {
            SyncActiveTaskPage();
            return new(true, 0, steps.Length, StoppedForNavigation: true, StoppedForHuman: false,
                $"Active browser tab switched to {_page.Address.AbsoluteUri}; taking a fresh observation before acting.",
                HadAnyEffect: true);
        }

        var log = new StringBuilder();
        var extracted = new StringBuilder();
        List<ComputerUseRegionCrop>? inspectedRegions = null;
        var initialDocToken = _viewport?.DocToken ?? "";
        var executed = 0;
        var allSucceeded = true;
        var stoppedForNav = false;
        var stoppedForHuman = false;
        var hadAnyEffect = false;
        string? noOpTargetKey = null;
        var hitNonInteractive = false;

        try
        {
            for (var i = 0; i < steps.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (isSuperseded())
            {
                stoppedForHuman = true;
                log.AppendLine($"Step {i + 1}/{steps.Length} halted: user interacted or took over.");
                break;
            }

            var step = steps[i];
            var isStrokeAction = step.Action is "drag" or "drag_path";
            var prevWasStroke = i > 0 && steps[i - 1].Action is "drag" or "drag_path";
            var fastBatchStroke = isStrokeAction && steps.Length > 1;
            if (i > 0)
            {
                var stepNeedsPriorObservation = step.EffectiveRef is not null || step.UsesRawCoordinates;
                if (!ReferenceEquals(_page, browser.TaskPage))
                {
                    SyncActiveTaskPage();
                    if (stepNeedsPriorObservation)
                    {
                        stoppedForNav = true;
                        log.AppendLine($"Step {i + 1}/{steps.Length} ({step.Action}) skipped: a new tab became active; taking fresh observation.");
                        break;
                    }
                }
                else if (!(isStrokeAction && prevWasStroke))
                {
                    // Detect cross-document navigation from an earlier step before using stale observation refs or coordinates.
                    var navigated = await HasDocumentChangedAsync(initialDocToken, token).ConfigureAwait(false);
                    if (navigated && stepNeedsPriorObservation)
                    {
                        stoppedForNav = true;
                        log.AppendLine($"Step {i + 1}/{steps.Length} ({step.Action}) skipped: page navigated to a new document; taking fresh observation.");
                        break;
                    }
                }
            }

            var stepLabel = BuildStepStatusLabel(step, decision.Intention, i, steps.Length);
            double? rawX = step.X;
            double? rawY = step.Y;
            if (!step.HasSemanticTarget && step.Action is "click" or "hover" or "scroll")
            {
                if (rawX is null && rawY is null && step.Action == "scroll")
                {
                    rawX = frame.Width / 2.0;
                    rawY = frame.Height / 2.0;
                }
            }

            StepResult outcome;
            try
            {
                outcome = await ExecuteSingleStepCoreAsync(
                    frame, step, rawX ?? 0, rawY ?? 0, stepLabel, onPhase, token, fastBatchStroke).ConfigureAwait(false);
            }
            catch (ChromeDevToolsException ex) when (ex.IsNavigation)
            {
                _context = 0;
                stoppedForNav = true;
                hadAnyEffect = true;
                executed++;
                log.AppendLine($"Step {i + 1}/{steps.Length} ({step.Action}): triggered page navigation.");
                break;
            }
            catch (TimeoutException ex) when (!token.IsCancellationRequested)
            {
                if (step.Action is "navigate" or "tab")
                {
                    _context = 0;
                    await TryStopLoadingBestEffortAsync(token).ConfigureAwait(false);
                }
                outcome = new StepResult(false,
                    $"Step '{step.Action}' timed out ({ex.Message}). The page or host may be slow, rate-limiting, or blocked; observe the current state, try a different approach, or call browser_handoff.",
                    HadEffect: false);
            }
            catch (ChromeDevToolsException ex) when (!token.IsCancellationRequested)
            {
                outcome = new StepResult(false, $"Browser command failed during '{step.Action}': {ex.Message}", HadEffect: false);
            }

            executed++;
            if (outcome.HadEffect || outcome.Navigated || !string.IsNullOrEmpty(outcome.Extracted))
                hadAnyEffect = true;
            if (outcome.HitNonInteractive)
                hitNonInteractive = true;
            if (!outcome.HadEffect && !string.IsNullOrEmpty(outcome.TargetKey))
                noOpTargetKey = outcome.TargetKey;

            log.AppendLine($"Step {i + 1}/{steps.Length} ({step.Action}): {outcome.Message}");
            if (!string.IsNullOrEmpty(outcome.Extracted))
            {
                if (extracted.Length > 0) extracted.AppendLine();
                extracted.AppendLine($"[Extract step {i + 1}]:");
                extracted.AppendLine(outcome.Extracted);
            }
            if (outcome.RegionCrop is { } crop)
            {
                inspectedRegions ??= [];
                if (inspectedRegions.Count < 2)
                    inspectedRegions.Add(crop);
            }

            if (!outcome.Ok)
            {
                allSucceeded = false;
                if (outcome.Navigated) stoppedForNav = true;
                if (i + 1 < steps.Length)
                    log.AppendLine($"Stopped remaining {steps.Length - i - 1} step(s) after step {i + 1} failed.");
                break;
            }

            if (outcome.Navigated && i + 1 < steps.Length)
            {
                var next = steps[i + 1];
                if (next.EffectiveRef is not null || next.UsesRawCoordinates)
                {
                    stoppedForNav = true;
                    log.AppendLine($"Stopped remaining {steps.Length - i - 1} step(s) because page/tab changed; taking fresh observation.");
                    break;
                }
            }

                if (i + 1 < steps.Length)
                {
                    var nextIsStroke = steps[i + 1].Action is "drag" or "drag_path";
                    var delayMs = isStrokeAction && nextIsStroke ? InterStrokeDelayMilliseconds : InterStepDelayMilliseconds;
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (executed == 0 && log.Length == 0 && extracted.Length == 0)
                throw;
            log.AppendLine($"Interrupted by user after executing {executed}/{steps.Length} step(s).");
            return new BrowserBatchExecutionResult(
                AllSucceeded: false,
                executed,
                steps.Length,
                stoppedForNav,
                stoppedForHuman,
                log.ToString().TrimEnd(),
                extracted.Length > 0 ? extracted.ToString().TrimEnd() : null,
                HadAnyEffect: hadAnyEffect || executed > 0 || extracted.Length > 0);
        }

        PageFingerprint? finalFp = null;
        try
        {
            finalFp = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            log.AppendLine($"Interrupted by user after executing {executed}/{steps.Length} step(s).");
        }
        return new BrowserBatchExecutionResult(
            allSucceeded,
            executed,
            steps.Length,
            stoppedForNav,
            stoppedForHuman,
            log.ToString().TrimEnd(),
            extracted.Length > 0 ? extracted.ToString().TrimEnd() : null,
            HadAnyEffect: hadAnyEffect,
            NoOpTargetKey: hadAnyEffect ? null : noOpTargetKey,
            HitNonInteractiveElement: hitNonInteractive,
            FinalFingerprint: finalFp?.CompactKey,
            HasBlockingGate: finalFp?.HasBlockingGate ?? false,
            BlockingGateDismissible: finalFp?.BlockingGateDismissible ?? false,
            BlockingGateKind: finalFp?.BlockingGateKind,
            BlockingGateSummary: finalFp?.BlockingGateSummary,
            InspectedRegions: inspectedRegions);
    }

    private async Task<bool> HasDocumentChangedAsync(string initialDocToken, CancellationToken token)
    {
        if (string.IsNullOrEmpty(initialDocToken)) return false;
        try
        {
            if (_context == 0) return true;
            var current = ReadViewport(await EvaluateAsync("athenaPage.viewport()", token).ConfigureAwait(false));
            return !string.Equals(current.DocToken, initialDocToken, StringComparison.Ordinal);
        }
        catch (ChromeDevToolsException ex) when (ex.IsNavigation)
        {
            _context = 0;
            return true;
        }
    }

    private async Task<StepResult> ExecuteSingleStepCoreAsync(
        ComputerUseFrame frame,
        BrowserStepAction step,
        double legacyX,
        double legacyY,
        string? stepLabel,
        Action<ComputerUsePhase, string?>? onPhase,
        CancellationToken token,
        bool fastBatchStroke = false)
    {
        SyncActiveTaskPage();

        if (step.Action == "navigate")
        {
            if (!Uri.TryCreate(step.Url?.Trim(), UriKind.Absolute, out var address) || !EmbeddedBrowser.IsPageUri(address))
                return new(false, "No navigation occurred. Use a complete HTTP or HTTPS URL without embedded credentials.", HadEffect: false);
            onPhase?.Invoke(ComputerUsePhase.Navigating, stepLabel ?? address.Host);
            var msg = await NavigateAsync(address, token).ConfigureAwait(false);
            await WaitForNavigationStartAsync(token).ConfigureAwait(false);
            return new(true, msg, Navigated: true);
        }

        if (step.Action == "tab")
            return await ExecuteTabActionAsync(step, stepLabel, onPhase, token).ConfigureAwait(false);

        if (step.Action == "wait")
            return await ExecuteWaitActionAsync(step, stepLabel, onPhase, token).ConfigureAwait(false);

        if (step.Action == "extract")
            return await ExecuteExtractActionAsync(step, stepLabel, onPhase, token).ConfigureAwait(false);

        if (step.Action == "inspect_region")
        {
            if (step.X is not { } rx0 || step.Y is not { } ry0 || step.ToX is not { } rx1 || step.ToY is not { } ry1)
                return new(false, "inspect_region requires finite x, y, to_x, to_y screenshot coordinates.", HadEffect: false);
            var minX = Math.Min(rx0, rx1);
            var maxX = Math.Max(rx0, rx1);
            var minY = Math.Min(ry0, ry1);
            var maxY = Math.Max(ry0, ry1);
            var rendered = ComputerUseMediaLoader.RenderMagnifiedRegion(
                frame.Image, minX, minY, maxX, maxY, isPercentageBox: false, "canvas region");
            if (rendered is null)
                return new(false, "inspect_region box was too small or outside screenshot bounds.", HadEffect: false);
            onPhase?.Invoke(ComputerUsePhase.Extracting, stepLabel ?? "放大检视局部");
            var crop = new ComputerUseRegionCrop(
                rendered.Value.Description,
                rendered.Value.Bytes,
                rendered.Value.MimeType,
                X0: minX,
                Y0: minY,
                X1: maxX,
                Y1: maxY,
                SourceFrameBytes: frame.Image,
                RefBox: step.RefBox,
                SamplePoints: step.SamplePoints);
            return new(true, $"Prepared magnified inspection: {rendered.Value.Description}.", HadEffect: true, RegionCrop: crop);
        }

        if (step.Action == "select_option")
            return await ExecuteSelectOptionAsync(step, stepLabel, onPhase, token).ConfigureAwait(false);

        // Ensure isolated world is live (handles steps immediately following a navigate/wait inside the same batch).
        if (_context == 0)
            await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);

        using var viewportLease = await _page.LockViewportAsync(token).ConfigureAwait(false);
        if (!ReferenceEquals(_page, browser.TaskPage))
            return new(false, "The active browser tab changed. Observe the current tab first.");

        if (step.Action == "press_key")
        {
            if (string.IsNullOrWhiteSpace(step.Key))
                return new(false, "press_key requires a non-empty key.", HadEffect: false);
            _page.SetAgentInputActive(true);
            try
            {
                onPhase?.Invoke(ComputerUsePhase.OtherAction, stepLabel ?? $"按键 {step.Key}");
                await PressKeyAsync(DevTools, step.Key, token).ConfigureAwait(false);
                return new(true, $"Chrome received press_key ({step.Key}).");
            }
            finally { _page.SetAgentInputActive(false); }
        }

        // Two-tier resize contract:
        // Tier A (semantic ref / selector / text / center-scroll / focused type_text): resize-immune via live DOM resolution.
        // Tier B (pure raw pixel click/drag/drag_path/type/scroll): reject on viewport change to prevent blind mis-clicks.
        var isSemantic = step.HasSemanticTarget;
        var isCenterScroll = step.Action == "scroll" && !isSemantic && step.X is null && step.Y is null;
        var isFocusedType = step.Action == "type_text" && !isSemantic && step.X is null && step.Y is null;

        if (!isSemantic && !isCenterScroll && !isFocusedType)
        {
            if (_viewport is null)
                return new(false, "The active browser tab changed or has not been observed yet; taking a fresh observation.", Navigated: true, HadEffect: false);
            if (_viewportRevision != _page.ViewportRevision)
                return new(false, "The browser viewport changed. Observe it again and choose the target from the new screenshot.", HadEffect: false);
            if (!fastBatchStroke)
            {
                var expectedViewport = _viewport;
                var currentViewport = ReadViewport(await EvaluateAsync("athenaPage.viewport()", token).ConfigureAwait(false));
                if (expectedViewport != currentViewport)
                    return new(false, "The page moved before input. Observe it again and choose the target from the new screenshot.", HadEffect: false);
            }
        }

        if (step.Action is "drag" or "drag_path")
        {
            var vp = _viewport!;
            var dragVw = Math.Max(1, vp.Width);
            var dragVh = Math.Max(1, vp.Height);
            var rawPoints = step.Action == "drag_path"
                ? step.Points
                : (step.X is { } sx && step.Y is { } sy && step.ToX is { } tx && step.ToY is { } ty
                    ? new[] { new ComputerUsePoint(sx, sy), new ComputerUsePoint(tx, ty) }
                    : null);
            if (rawPoints is null || rawPoints.Count < 2)
                return new(false, $"{step.Action} requires at least 2 finite coordinates.", HadEffect: false);

            var cssPoints = new List<(double X, double Y)>(rawPoints.Count);
            foreach (var pt in rawPoints)
            {
                var cx = Math.Clamp(pt.X * vp.Width / Math.Max(1, frame.Width), 0, dragVw - 1);
                var cy = Math.Clamp(pt.Y * vp.Height / Math.Max(1, frame.Height), 0, dragVh - 1);
                cssPoints.Add((cx, cy));
            }

            _page.SetAgentInputActive(true);
            try
            {
                var status = stepLabel ?? (step.Action == "drag_path" ? $"绘制路径 ({cssPoints.Count}点)" : "拖拽");
                onPhase?.Invoke(ComputerUsePhase.OtherAction, status);
                await DragPathAsync(cssPoints, dragVw, dragVh, step.Button ?? "left", step.DurationMs, status, fastBatchStroke, token).ConfigureAwait(false);
                return new(true,
                    step.Action == "drag_path"
                        ? FormattableString.Invariant($"Chrome dragged path ({cssPoints.Count} pts: ({rawPoints[0].X:0},{rawPoints[0].Y:0})→({rawPoints[^1].X:0},{rawPoints[^1].Y:0})).")
                        : FormattableString.Invariant($"Chrome dragged ({rawPoints[0].X:0},{rawPoints[0].Y:0})→({rawPoints[^1].X:0},{rawPoints[^1].Y:0})."),
                    HadEffect: true);
            }
            finally
            {
                _page.SetAgentInputActive(false);
            }
        }

        if (isFocusedType)
        {
            if (string.IsNullOrEmpty(step.Text))
                return new(false, "type_text requires non-empty text.", HadEffect: false);
            _page.SetAgentInputActive(true);
            try
            {
                if (!(await EvaluateAsync("athenaPage.hasEditableFocus()", token).ConfigureAwait(false)).GetBoolean())
                    return new(false, "No editable field currently has keyboard focus. Provide ref, selector, or x,y to focus the field first.", HadEffect: false);
                var typeStatus = stepLabel ?? $"输入 {ClipLabel(step.Text, 14)}";
                onPhase?.Invoke(ComputerUsePhase.Typing, typeStatus);
                var curPos = _page.Cursor?.Position ?? (0.5, 0.5);
                if (step.Clear)
                    await ReplaceFocusedEditableAsync(step.Text, curPos.Item1, curPos.Item2, typeStatus, null, token).ConfigureAwait(false);
                else
                    await TypeAsync(step.Text, curPos.Item1, curPos.Item2, typeStatus, null, token).ConfigureAwait(false);
                if (step.PressEnter)
                    await PressKeyAsync(DevTools, "Return", token).ConfigureAwait(false);
                return new(true, $"Chrome typed into focused field{(step.PressEnter ? " and pressed Enter" : "")}.", HadEffect: true);
            }
            finally
            {
                _page.SetAgentInputActive(false);
            }
        }

        double cssX, cssY, vw, vh;
        NormalizedRect? highlight = null;
        string targetDescription;

        if (isSemantic)
        {
            var resolved = await ResolveLiveTargetAsync(step, scrollIfNeeded: true, token).ConfigureAwait(false);
            if (!resolved.Ok)
                return new(false, $"Target could not be located on the live page ({resolved.Reason}). Observe again before retrying.", HadEffect: false);
            cssX = resolved.X;
            cssY = resolved.Y;
            vw = resolved.ViewportWidth;
            vh = resolved.ViewportHeight;
            highlight = NormalizedRect.FromViewportRect(resolved.Left, resolved.Top, resolved.Width, resolved.Height, vw, vh);
            targetDescription = string.IsNullOrWhiteSpace(resolved.Label) ? (step.EffectiveRef ?? step.Selector ?? step.TargetText ?? "control") : resolved.Label;
        }
        else if (isCenterScroll)
        {
            var currentViewport = ReadViewport(await EvaluateAsync("athenaPage.viewport()", token).ConfigureAwait(false));
            vw = Math.Max(1, currentViewport.Width);
            vh = Math.Max(1, currentViewport.Height);
            cssX = vw / 2.0;
            cssY = vh / 2.0;
            targetDescription = "viewport center";
            var dirArg = JsonSerializer.Serialize(step.Direction ?? "down");
            var innerTarget = await EvaluateAsync($"athenaPage.findInnerScrollTarget({dirArg})", token).ConfigureAwait(false);
            if (innerTarget.ValueKind == JsonValueKind.Object
                && innerTarget.TryGetProperty("ok", out var innerOk)
                && innerOk.ValueKind == JsonValueKind.True)
            {
                cssX = innerTarget.GetProperty("x").GetDouble();
                cssY = innerTarget.GetProperty("y").GetDouble();
                targetDescription = "inner scrollable container";
            }
        }
        else
        {
            var vp = _viewport!;
            vw = Math.Max(1, vp.Width);
            vh = Math.Max(1, vp.Height);
            var pxX = step.X ?? legacyX;
            var pxY = step.Y ?? legacyY;
            cssX = pxX * vp.Width / Math.Max(1, frame.Width);
            cssY = pxY * vp.Height / Math.Max(1, frame.Height);
            targetDescription = "the selected point";
        }

        _page.SetAgentInputActive(true);
        try
        {
            var nx = cssX / vw;
            var ny = cssY / vh;

            if (step.Action == "scroll")
            {
                var beforeScroll = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
                var dir = step.Direction ?? "down";
                var status = stepLabel ?? $"滚动 ({dir})";
                onPhase?.Invoke(ComputerUsePhase.Scrolling, status);
                _page.Cursor = ComputerUseCursor.ScrollAt(_page.Cursor, nx, ny, dir, status, highlight);
                await Task.Delay(ComputerUseCursor.BrowserMoveMilliseconds, token).ConfigureAwait(false);
                await DevTools.CallAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = cssX, y = cssY }, token).ConfigureAwait(false);
                var (deltaX, deltaY) = await DispatchScrollAsync(cssX, cssY, dir, step.Amount, vh, token).ConfigureAwait(false);
                await Task.Delay(60, token).ConfigureAwait(false);
                var afterScroll = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
                var scrollDiff = DescribeEffect(beforeScroll, afterScroll);
                if (!scrollDiff.Changed)
                {
                    // On Linux offscreen CEF, mouseWheel deltaX (or nested overflow containers) can occasionally be ignored;
                    // apply a safe DOM scrollContainerBy fallback on the scrollable ancestor at (cssX, cssY).
                    var fallbackArgs = FormattableString.Invariant($"{cssX:F2},{cssY:F2},{deltaX:F2},{deltaY:F2}");
                    var fb = await EvaluateAsync($"athenaPage.scrollContainerBy({fallbackArgs})", token).ConfigureAwait(false);
                    if (fb.ValueKind == JsonValueKind.Object && fb.TryGetProperty("moved", out var moved) && moved.ValueKind == JsonValueKind.True)
                    {
                        await Task.Delay(40, token).ConfigureAwait(false);
                        afterScroll = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
                        scrollDiff = DescribeEffect(beforeScroll, afterScroll);
                        if (scrollDiff.Changed)
                            return new(true, $"Chrome scrolled {dir} at {targetDescription} ({scrollDiff.Summary}).", HadEffect: true);
                        return new(true, $"Chrome scrolled {dir} at {targetDescription} (inner container moved).", HadEffect: true);
                    }
                    return new(true, $"Chrome scrolled {dir} at {targetDescription}, but scroll position did not change (already at edge or non-scrollable area).",
                        HadEffect: false, TargetKey: $"scroll:{dir}");
                }
                return new(true, $"Chrome scrolled {dir} at {targetDescription} ({scrollDiff.Summary}).", HadEffect: true);
            }

            var moveStatus = stepLabel ?? (step.Action == "type_text" ? $"定位 {targetDescription}" : $"点击 {targetDescription}");
            onPhase?.Invoke(ComputerUsePhase.Moving, moveStatus);
            var moveCursor = ComputerUseCursor.MoveBrowser(_page.Cursor, nx, ny, moveStatus, highlight);
            _page.Cursor = moveCursor;
            if (moveCursor.MoveDurationMs > 1)
                await Task.Delay(moveCursor.MoveDurationMs, token).ConfigureAwait(false);

            // Re-verify right before dispatching the actual click/input:
            // - For semantic targets, re-resolve live DOM coordinates so even a mid-glide resize hits the new position!
            // - For raw pixel targets, reject if the viewport moved during the animation.
            if (isSemantic)
            {
                var live = await ResolveLiveTargetAsync(step, scrollIfNeeded: false, token).ConfigureAwait(false);
                if (!live.Ok)
                    return new(false, $"Target disappeared or moved offscreen during cursor movement ({live.Reason}).", HadEffect: false);
                cssX = live.X;
                cssY = live.Y;
                vw = live.ViewportWidth;
                vh = live.ViewportHeight;
                nx = cssX / vw;
                ny = cssY / vh;
                highlight = NormalizedRect.FromViewportRect(live.Left, live.Top, live.Width, live.Height, vw, vh);
            }
            else if (_viewportRevision != _page.ViewportRevision
                     || _viewport != ReadViewport(await EvaluateAsync("athenaPage.viewport()", token).ConfigureAwait(false)))
            {
                return new(false, "The target moved during the cursor animation. Observe again before sending input.", HadEffect: false);
            }

            await DevTools.CallAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = cssX, y = cssY }, token).ConfigureAwait(false);
            var targetKey = BuildTargetKey(step, cssX, cssY);

            switch (step.Action)
            {
                case "hover":
                    onPhase?.Invoke(ComputerUsePhase.Moving, stepLabel ?? $"悬停 {targetDescription}");
                    return new(true, $"Chrome hovered over {targetDescription}.", HadEffect: true);

                case "click":
                {
                    var beforeFp = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
                    var hitInfo = await TryInspectPointAsync(cssX, cssY, token).ConfigureAwait(false);
                    var clickStatus = stepLabel ?? $"点击 {targetDescription}";
                    onPhase?.Invoke(ComputerUsePhase.Clicking, clickStatus);
                    await ClickAsync(cssX, cssY, nx, ny, step.Button ?? "left", Math.Clamp(step.ClickCount, 1, 2), clickStatus, highlight, token).ConfigureAwait(false);
                    await Task.Delay(PostClickSettleMilliseconds, token).ConfigureAwait(false);
                    var afterFp = await TryCaptureFingerprintAsync(token).ConfigureAwait(false);
                    var diff = DescribeEffect(beforeFp, afterFp);
                    if (diff.Changed)
                        return new(true, $"Chrome clicked {targetDescription} ({diff.Summary}).", Navigated: diff.Navigated, HadEffect: true);

                    if (hitInfo is { HitTag: "canvas" })
                    {
                        return new(true, $"Chrome clicked <canvas> at ({cssX:0}, {cssY:0}).", HadEffect: true);
                    }

                    if (hitInfo is { IsInteractive: false })
                    {
                        var labelPart = string.IsNullOrWhiteSpace(hitInfo.HitLabel) ? "" : $" '{ClipLabel(hitInfo.HitLabel, 36)}'";
                        var mediaHint = hitInfo.IsMedia ? "non-interactive image/graphic" : "non-interactive static element";
                        var nearestHint = !string.IsNullOrWhiteSpace(hitInfo.NearestRef)
                            ? $" Nearest interactive control: [{hitInfo.NearestRef}] {hitInfo.NearestLabel}."
                            : " Pick one of the listed [eN] interactive controls instead.";
                        return new(true,
                            $"NO EFFECT / NON-INTERACTIVE: Clicked <{hitInfo.HitTag}>{labelPart} ({mediaHint}); URL, DOM, focus, and scroll did not change. Do NOT click this element again.{nearestHint}",
                            HadEffect: false, TargetKey: targetKey, HitNonInteractive: true);
                    }
                    return new(true,
                        $"NO EFFECT: Chrome clicked {targetDescription}, but URL, DOM, focus, and scroll did not change. Verify if this control is actionable or try another approach.",
                        HadEffect: false, TargetKey: targetKey);
                }

                case "type_text":
                    if (string.IsNullOrEmpty(step.Text))
                        return new(false, "type_text requires non-empty text.", HadEffect: false);
                    var typeStatus = stepLabel ?? $"输入 {ClipLabel(step.Text, 14)}";
                    await ClickAsync(cssX, cssY, nx, ny, "left", 1, typeStatus, highlight, token).ConfigureAwait(false);
                    await Task.Delay(25, token).ConfigureAwait(false);
                    if (!(await EvaluateAsync("athenaPage.hasEditableFocus()", token).ConfigureAwait(false)).GetBoolean())
                        return new(false, "The click did not focus an editable field. No text was entered.", HadEffect: false, TargetKey: targetKey);
                    onPhase?.Invoke(ComputerUsePhase.Typing, typeStatus);
                    if (step.Clear)
                        await ReplaceFocusedEditableAsync(step.Text, nx, ny, typeStatus, highlight, token).ConfigureAwait(false);
                    else
                        await TypeAsync(step.Text, nx, ny, typeStatus, highlight, token).ConfigureAwait(false);
                    if (step.PressEnter)
                        await PressKeyAsync(DevTools, "Return", token).ConfigureAwait(false);
                    return new(true, $"Chrome typed into {targetDescription}{(step.PressEnter ? " and pressed Enter" : "")}.", HadEffect: true);

                default:
                    return new(false, $"Unsupported browser action '{step.Action}'.", HadEffect: false);
            }
        }
        finally
        {
            _page.SetAgentInputActive(false);
        }
    }

    private async Task<StepResult> ExecuteTabActionAsync(
        BrowserStepAction step, string? stepLabel, Action<ComputerUsePhase, string?>? onPhase, CancellationToken token)
    {
        var op = (step.TabOp ?? "").Trim().ToLowerInvariant();
        switch (op)
        {
            case "new":
                if (!Uri.TryCreate(step.Url?.Trim(), UriKind.Absolute, out var uri) || !EmbeddedBrowser.IsPageUri(uri))
                    return new(false, "tab(new) requires a valid HTTP or HTTPS url.");
                onPhase?.Invoke(ComputerUsePhase.Navigating, stepLabel ?? $"新标签页 {uri.Host}");
                var created = await browser.OpenTaskTabAsync(uri, token).ConfigureAwait(false);
                _page.Cursor = null;
                _page = created;
                _page.Cursor = ComputerUseCursor.Wait(null, $"打开 {uri.Host}");
                _context = 0;
                _viewport = null;
                await WaitForNavigationStartAsync(token).ConfigureAwait(false);
                return new(true, $"Opened new task tab (id={created.Id}) at {uri.AbsoluteUri}.", Navigated: true);

            case "switch":
                if (string.IsNullOrWhiteSpace(step.TabId))
                    return new(false, "tab(switch) requires tabId.");
                var switched = browser.SwitchTaskTab(step.TabId.Trim());
                if (switched is null)
                    return new(false, $"Task tab '{step.TabId}' was not found.");
                SyncActiveTaskPage();
                onPhase?.Invoke(ComputerUsePhase.Navigating, stepLabel ?? $"切换标签页 {switched.Title}");
                return new(true, $"Switched to task tab id={switched.Id} ({switched.Address.AbsoluteUri}).", Navigated: true);

            case "close":
                var targetId = string.IsNullOrWhiteSpace(step.TabId) ? _page.Id : step.TabId.Trim();
                var closed = await browser.CloseTaskTabAsync(targetId, token).ConfigureAwait(false);
                if (!closed)
                    return new(false, "Could not close the tab (at least one task tab must remain open).");
                SyncActiveTaskPage();
                return new(true, $"Closed task tab id={targetId}; active tab is now id={_page.Id}.", Navigated: true);

            case "back":
                onPhase?.Invoke(ComputerUsePhase.Navigating, stepLabel ?? "返回上一页");
                await _page.GoAsync(-1, token).ConfigureAwait(false);
                _context = 0;
                await WaitForNavigationStartAsync(token).ConfigureAwait(false);
                return new(true, "Navigated back in tab history.", Navigated: true);

            case "forward":
                onPhase?.Invoke(ComputerUsePhase.Navigating, stepLabel ?? "前进下一页");
                await _page.GoAsync(1, token).ConfigureAwait(false);
                _context = 0;
                await WaitForNavigationStartAsync(token).ConfigureAwait(false);
                return new(true, "Navigated forward in tab history.", Navigated: true);

            default:
                return new(false, $"Unsupported tab operation '{step.TabOp}'. Use new, switch, close, back, or forward.");
        }
    }

    private async Task<StepResult> ExecuteWaitActionAsync(
        BrowserStepAction step, string? stepLabel, Action<ComputerUsePhase, string?>? onPhase, CancellationToken token)
    {
        var waitStatus = stepLabel ?? "等待页面更新";
        onPhase?.Invoke(ComputerUsePhase.Waiting, waitStatus);
        _page.Cursor = ComputerUseCursor.Wait(_page.Cursor, waitStatus);

        var hasCondition = !string.IsNullOrWhiteSpace(step.Selector) || !string.IsNullOrWhiteSpace(step.TargetText);
        if (!hasCondition)
        {
            var ms = Math.Clamp(step.WaitMs ?? 800, 100, 5000);
            await Task.Delay(ms, token).ConfigureAwait(false);
            return new(true, $"Waited {ms} ms.");
        }

        var timeoutMs = Math.Clamp(step.WaitMs ?? 5000, 200, 8000);
        var sw = Stopwatch.StartNew();
        var selectorJson = JsonSerializer.Serialize(step.Selector);
        var textJson = JsonSerializer.Serialize(step.TargetText);
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (_context == 0)
                    await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
                if (_context != 0)
                {
                    var check = await EvaluateAsync($"athenaPage.checkCondition({selectorJson},{textJson})", token).ConfigureAwait(false);
                    if (check.TryGetProperty("matched", out var matched) && matched.ValueKind == JsonValueKind.True)
                        return new(true, $"Wait condition matched in {sw.ElapsedMilliseconds} ms.");
                }
            }
            catch (ChromeDevToolsException ex) when (ex.IsNavigation)
            {
                _context = 0;
            }
            await Task.Delay(120, token).ConfigureAwait(false);
        }
        return new(true, $"Wait timed out after {timeoutMs} ms without matching condition; proceeding to observe.");
    }

    private async Task<StepResult> ExecuteExtractActionAsync(
        BrowserStepAction step, string? stepLabel, Action<ComputerUsePhase, string?>? onPhase, CancellationToken token)
    {
        if (_context == 0)
            await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
        var kind = string.IsNullOrWhiteSpace(step.ExtractKind) ? "text" : step.ExtractKind.Trim().ToLowerInvariant();
        var status = stepLabel ?? $"提取页面数据 ({kind})";
        onPhase?.Invoke(ComputerUsePhase.Extracting, status);
        _page.Cursor = ComputerUseCursor.Extract(_page.Cursor, status);

        var args = $"{JsonSerializer.Serialize(kind)},{JsonSerializer.Serialize(step.Selector)},{(step.MaxChars ?? 6000).ToString(CultureInfo.InvariantCulture)}";
        var res = await EvaluateAsync($"athenaPage.extract({args})", token).ConfigureAwait(false);
        if (!res.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
        {
            var reason = res.TryGetProperty("reason", out var r) ? r.GetString() : "extract_failed";
            return new(false, $"Extract failed ({reason}).");
        }

        if (res.TryGetProperty("highlight", out var hl) && hl.ValueKind == JsonValueKind.Object)
        {
            var rect = NormalizedRect.FromViewportRect(
                hl.GetProperty("left").GetDouble(), hl.GetProperty("top").GetDouble(),
                hl.GetProperty("width").GetDouble(), hl.GetProperty("height").GetDouble(),
                hl.GetProperty("viewportWidth").GetDouble(), hl.GetProperty("viewportHeight").GetDouble());
            if (rect is not null)
                _page.Cursor = ComputerUseCursor.Extract(_page.Cursor, status, rect);
        }

        var content = res.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        var count = res.TryGetProperty("count", out var cnt) && cnt.ValueKind == JsonValueKind.Number ? cnt.GetInt32() : 0;
        var truncated = res.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True;
        return new(true,
            $"Extracted {kind} ({count} items, {content.Length} chars{(truncated ? ", truncated" : "")}).",
            Extracted: content);
    }

    private async Task<StepResult> ExecuteSelectOptionAsync(
        BrowserStepAction step, string? stepLabel, Action<ComputerUsePhase, string?>? onPhase, CancellationToken token)
    {
        if (_context == 0)
            await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
        var queryJson = SerializeTargetQuery(step);
        var optionJson = JsonSerializer.Serialize(step.Text ?? "");
        var res = await EvaluateAsync($"athenaPage.selectOption({queryJson},{optionJson})", token).ConfigureAwait(false);
        if (!res.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
        {
            var reason = res.TryGetProperty("reason", out var r) ? r.GetString() : "select_failed";
            return new(false, $"select_option failed ({reason}).");
        }

        var vw = Math.Max(1, res.GetProperty("viewportWidth").GetDouble());
        var vh = Math.Max(1, res.GetProperty("viewportHeight").GetDouble());
        var nx = res.GetProperty("x").GetDouble() / vw;
        var ny = res.GetProperty("y").GetDouble() / vh;
        var highlight = NormalizedRect.FromViewportRect(
            res.GetProperty("left").GetDouble(), res.GetProperty("top").GetDouble(),
            res.GetProperty("width").GetDouble(), res.GetProperty("height").GetDouble(), vw, vh);
        var selectedText = res.TryGetProperty("selectedText", out var st) ? st.GetString() ?? "" : step.Text ?? "";
        var status = stepLabel ?? $"选择 {ClipLabel(selectedText, 14)}";
        onPhase?.Invoke(ComputerUsePhase.Clicking, status);
        _page.Cursor = ComputerUseCursor.ClickAt(_page.Cursor, nx, ny, status, highlight);
        return new(true, $"Selected option '{selectedText}'.");
    }

    private async Task<ResolvedTarget> ResolveLiveTargetAsync(BrowserStepAction step, bool scrollIfNeeded, CancellationToken token)
    {
        var queryJson = SerializeTargetQuery(step);
        var res = await EvaluateAsync(
            $"athenaPage.resolveTarget({queryJson},{(scrollIfNeeded ? "true" : "false")})", token).ConfigureAwait(false);
        var ok = res.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var reason = res.TryGetProperty("reason", out var r) ? r.GetString() ?? "not_found" : "not_found";
            return new(false, reason, 0, 0, 0, 0, 0, 0, 1, 1, "");
        }
        return new(
            true,
            "",
            res.GetProperty("x").GetDouble(),
            res.GetProperty("y").GetDouble(),
            res.GetProperty("left").GetDouble(),
            res.GetProperty("top").GetDouble(),
            res.GetProperty("width").GetDouble(),
            res.GetProperty("height").GetDouble(),
            Math.Max(1, res.GetProperty("viewportWidth").GetDouble()),
            Math.Max(1, res.GetProperty("viewportHeight").GetDouble()),
            res.TryGetProperty("label", out var lbl) ? lbl.GetString() ?? "" : "");
    }

    private static string SerializeTargetQuery(BrowserStepAction step) =>
        JsonSerializer.Serialize(new
        {
            @ref = step.EffectiveRef,
            index = step.Element,
            selector = step.Selector,
            text = step.TargetText,
            exact = step.ExactText
        });

    private async Task<(double DeltaX, double DeltaY)> DispatchScrollAsync(double cssX, double cssY, string direction, string? amount, double viewportHeight, CancellationToken token)
    {
        var deltaX = 0.0;
        var deltaY = 0.0;
        if (direction is "left" or "right")
        {
            var coordinates = FormattableString.Invariant($"{cssX},{cssY}");
            var width = await EvaluateAsync($"athenaPage.horizontalScrollWidth({coordinates})", token).ConfigureAwait(false);
            var span = Math.Max(1, width.GetDouble() * HorizontalScrollFraction);
            if (double.TryParse(amount, NumberStyles.Float, CultureInfo.InvariantCulture, out var customPx) && customPx > 0)
                span = Math.Clamp(customPx, 40, 4000);
            deltaX = span * (direction == "left" ? -1 : 1);
        }
        else
        {
            var magnitude = amount?.Trim().ToLowerInvariant() switch
            {
                "page" => Math.Max(300, viewportHeight * 0.82),
                "half" => Math.Max(200, viewportHeight * 0.45),
                { } raw when double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && px > 0 => Math.Clamp(px, 40, 4000),
                _ => 540d
            };
            deltaY = direction == "up" ? -magnitude : magnitude;
        }
        await DevTools.CallAsync("Input.dispatchMouseEvent",
            new { type = "mouseWheel", x = cssX, y = cssY, deltaX, deltaY }, token).ConfigureAwait(false);
        return (deltaX, deltaY);
    }

    private async Task WaitForNavigationStartAsync(CancellationToken token)
    {
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            try
            {
                var ready = await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
                if (ready is null) continue;
                var state = await EvaluateAsync("document.readyState !== 'loading'", token).ConfigureAwait(false);
                if (state.ValueKind == JsonValueKind.True) return;
            }
            catch (ChromeDevToolsException ex) when (ex.IsNavigation)
            {
                _context = 0;
            }
        }
    }

    /// <summary>
    /// Replaces the focused field's contents without passing through an empty intermediate state:
    /// regular text/search/contenteditable controls receive genuine sequential trusted key events
    /// (preserving keyup-driven autocomplete dropdowns such as station pickers) with an atomic fallback
    /// if a controlled widget clamps intermediate characters, while native numeric/color/date controls
    /// use direct atomic replacement.
    /// </summary>
    private async Task ReplaceFocusedEditableAsync(
        string text, double nx, double ny, string? statusText, NormalizedRect? highlight, CancellationToken token)
    {
        var before = await EvaluateAsync("athenaPage.focusedTextValue()", token).ConfigureAwait(false);
        var beforeOk = before.ValueKind == JsonValueKind.Object
            && before.TryGetProperty("ok", out var bok) && bok.ValueKind == JsonValueKind.True;
        var beforeIsInput = before.ValueKind == JsonValueKind.Object
            && before.TryGetProperty("isInput", out var bii) && bii.ValueKind == JsonValueKind.True;
        var beforeInputType = before.ValueKind == JsonValueKind.Object
            && before.TryGetProperty("inputType", out var bit) && bit.ValueKind == JsonValueKind.String
            ? bit.GetString() ?? "" : "";
        var beforeVal = before.ValueKind == JsonValueKind.Object
            && before.TryGetProperty("value", out var bv) && bv.ValueKind == JsonValueKind.String
            ? bv.GetString() ?? "" : "";

        var atomicOnlyInput = beforeIsInput && beforeInputType is
            "number" or "color" or "range" or "date" or "time" or "datetime-local" or "month" or "week";

        if (!atomicOnlyInput)
        {
            if (string.IsNullOrEmpty(text))
            {
                await ClearFocusedEditableAsync(token).ConfigureAwait(false);
                return;
            }
            if (beforeOk && beforeVal.Length > 0)
                await EvaluateAsync("athenaPage.selectFocusedAll()", token).ConfigureAwait(false);
            await TypeAsync(text, nx, ny, statusText, highlight, token).ConfigureAwait(false);
            if (!beforeOk)
                return;

            var typedCheck = await EvaluateAsync("athenaPage.focusedTextValue()", token).ConfigureAwait(false);
            var typedVal = typedCheck.ValueKind == JsonValueKind.Object
                && typedCheck.TryGetProperty("value", out var tv) && tv.ValueKind == JsonValueKind.String
                ? tv.GetString() ?? "" : "";
            if (string.Equals(typedVal.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
                return;
        }

        _page.Cursor = ComputerUseCursor.TypeAt(_page.Cursor, nx, ny, statusText, highlight);
        await EvaluateAsync("athenaPage.selectFocusedAll()", token).ConfigureAwait(false);
        await DevTools.CallAsync("Input.insertText", new { text }, token).ConfigureAwait(false);

        var check = await EvaluateAsync("athenaPage.focusedTextValue()", token).ConfigureAwait(false);
        var isInput = check.ValueKind == JsonValueKind.Object
            && check.TryGetProperty("isInput", out var ii) && ii.ValueKind == JsonValueKind.True;
        var actual = check.ValueKind == JsonValueKind.Object
            && check.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
        if (string.Equals(actual.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
            return;

        if (isInput)
        {
            var atomic = await EvaluateAsync($"athenaPage.setFocusedValueAtomic({JsonSerializer.Serialize(text)})", token).ConfigureAwait(false);
            var atomicVal = atomic.ValueKind == JsonValueKind.Object
                && atomic.TryGetProperty("value", out var av) && av.ValueKind == JsonValueKind.String
                ? av.GetString() ?? "" : "";
            if (string.Equals(atomicVal.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
                return;
        }

        // Fallback for custom contenteditable widgets that intercept insertText/setter.
        await ClearFocusedEditableAsync(token).ConfigureAwait(false);
        await TypeAsync(text, nx, ny, statusText, highlight, token).ConfigureAwait(false);
    }

    private async Task ClearFocusedEditableAsync(CancellationToken token)
    {
        var info = await EvaluateAsync("athenaPage.clearFocused()", token).ConfigureAwait(false);
        var isContentEditable = info.ValueKind == JsonValueKind.Object
            && info.TryGetProperty("isContentEditable", out var ce)
            && ce.ValueKind == JsonValueKind.True;

        if (!isContentEditable)
        {
            var inputRemaining = (await EvaluateAsync("athenaPage.focusedTextLength()", token).ConfigureAwait(false)).GetInt32();
            if (inputRemaining <= 0)
                return;
            // Controlled <input>/<textarea> rejected programmatic value='' — fall through to select-all + Backspace.
            await EvaluateAsync("athenaPage.selectFocusedAll()", token).ConfigureAwait(false);
        }

        // Custom contenteditable="plaintext-only" and controlled widgets (e.g. color pickers and line-width boxes)
        // sync state cleanly from genuine keyboard deletion. Never rely on Home/End (on macOS Chromium they do
        // not move text-field carets to start/end of line): use selectFocusedAll() + Backspace, then OS-agnostic
        // ArrowRight + Backspace / ArrowLeft + Delete fallback if anything remains.
        await PressKeyAsync(DevTools, "Backspace", token).ConfigureAwait(false);

        var remaining = (await EvaluateAsync("athenaPage.focusedTextLength()", token).ConfigureAwait(false)).GetInt32();
        if (remaining > 0)
        {
            var steps = Math.Clamp(remaining + 2, 4, 32);
            for (var k = 0; k < steps; k++)
                await PressKeyAsync(DevTools, "ArrowRight", token).ConfigureAwait(false);
            for (var k = 0; k < steps; k++)
                await PressKeyAsync(DevTools, "Backspace", token).ConfigureAwait(false);
        }

        remaining = (await EvaluateAsync("athenaPage.focusedTextLength()", token).ConfigureAwait(false)).GetInt32();
        if (remaining > 0)
        {
            var steps = Math.Clamp(remaining + 2, 4, 32);
            for (var k = 0; k < steps; k++)
                await PressKeyAsync(DevTools, "ArrowLeft", token).ConfigureAwait(false);
            for (var k = 0; k < steps; k++)
                await PressKeyAsync(DevTools, "Delete", token).ConfigureAwait(false);
        }
    }

    private async Task DragPathAsync(
        IReadOnlyList<(double X, double Y)> cssPoints,
        double vw,
        double vh,
        string button,
        int? durationMs,
        string? statusText,
        bool fastBatchStroke,
        CancellationToken token)
    {
        var btn = string.Equals(button, "right", StringComparison.OrdinalIgnoreCase) ? "right" : "left";
        var buttonsMask = btn == "right" ? 2 : 1;
        var start = cssPoints[0];
        var end = cssPoints[^1];

        if (!fastBatchStroke)
        {
            var moveCursor = ComputerUseCursor.MoveBrowser(_page.Cursor, start.X / vw, start.Y / vh, statusText);
            _page.Cursor = moveCursor;
            if (moveCursor.MoveDurationMs > 1)
                await Task.Delay(Math.Min(moveCursor.MoveDurationMs, 80), token).ConfigureAwait(false);
        }
        else
        {
            _page.Cursor = ComputerUseCursor.ClickAt(_page.Cursor, start.X / vw, start.Y / vh, statusText);
        }

        // Subdivide segments into dense pointer moves so HTML5 canvas apps render smooth continuous curves without gaps.
        var totalLen = 0.0;
        for (var i = 1; i < cssPoints.Count; i++)
        {
            var tdx = cssPoints[i].X - cssPoints[i - 1].X;
            var tdy = cssPoints[i].Y - cssPoints[i - 1].Y;
            totalLen += Math.Sqrt(tdx * tdx + tdy * tdy);
        }

        var interpolated = new List<(double X, double Y)>(Math.Min(200, Math.Max(cssPoints.Count * 2, (int)(totalLen / 6.0) + 4)));
        const int maxTotalMoves = 180;
        var targetSpacing = Math.Max(6.0, totalLen / maxTotalMoves);
        for (var i = 1; i < cssPoints.Count; i++)
        {
            var (x0, y0) = cssPoints[i - 1];
            var (x1, y1) = cssPoints[i];
            var sdx = x1 - x0;
            var sdy = y1 - y0;
            var segLen = Math.Sqrt(sdx * sdx + sdy * sdy);
            var subSteps = Math.Clamp((int)Math.Ceiling(segLen / targetSpacing), 2, 24);
            for (var s = 1; s <= subSteps; s++)
            {
                var t = s / (double)subSteps;
                interpolated.Add((x0 + (x1 - x0) * t, y0 + (y1 - y0) * t));
            }
        }
        if (interpolated.Count == 0)
            interpolated.Add((end.X + 1.0, end.Y));

        var effectiveDurationMs = durationMs is { } d
            ? Math.Clamp(d, 20, 2000)
            : (fastBatchStroke ? 0 : Math.Clamp((int)(totalLen * 0.25), 30, 180));
        var perMoveDelayMs = effectiveDurationMs > 0 && interpolated.Count > 0
            ? Math.Min(12, effectiveDurationMs / Math.Max(1, interpolated.Count))
            : 0;

        await DevTools.CallAsync("Input.dispatchMouseEvent",
            new { type = "mouseMoved", x = start.X, y = start.Y, buttons = 0 }, token).ConfigureAwait(false);
        await DevTools.CallAsync("Input.dispatchMouseEvent",
            new { type = "mousePressed", x = start.X, y = start.Y, button = btn, buttons = buttonsMask, clickCount = 1 }, token).ConfigureAwait(false);
        try
        {
            var cursorUpdateStride = Math.Max(1, interpolated.Count / 6);
            for (var idx = 0; idx < interpolated.Count; idx++)
            {
                var (ix, iy) = interpolated[idx];
                await DevTools.CallAsync("Input.dispatchMouseEvent",
                    new { type = "mouseMoved", x = ix, y = iy, button = btn, buttons = buttonsMask }, token).ConfigureAwait(false);
                if (idx % cursorUpdateStride == 0)
                    _page.Cursor = ComputerUseCursor.ClickAt(_page.Cursor, ix / vw, iy / vh, statusText);
                if (perMoveDelayMs > 0)
                    await Task.Delay(perMoveDelayMs, token).ConfigureAwait(false);
            }
        }
        finally
        {
            // Always release the pointer button even on cancellation so the webpage never stays stuck in drag state.
            try
            {
                await DevTools.CallAsync("Input.dispatchMouseEvent",
                    new { type = "mouseReleased", x = end.X, y = end.Y, button = btn, buttons = 0, clickCount = 1 },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort pointer release on disconnect/cancel.
            }
        }
        _page.Cursor = ComputerUseCursor.ClickAt(_page.Cursor, end.X / vw, end.Y / vh, statusText);
    }

    private async Task ClickAsync(double x, double y, double nx, double ny, string button, int clickCount,
        string? statusText, NormalizedRect? highlight, CancellationToken token)
    {
        var btn = string.Equals(button, "right", StringComparison.OrdinalIgnoreCase) ? "right" : "left";
        var buttonsMask = btn == "right" ? 2 : 1;
        _page.Cursor = ComputerUseCursor.ClickAt(_page.Cursor, nx, ny, statusText, highlight);
        for (var c = 1; c <= clickCount; c++)
        {
            await DevTools.CallAsync("Input.dispatchMouseEvent",
                new { type = "mousePressed", x, y, button = btn, buttons = buttonsMask, clickCount = c }, token).ConfigureAwait(false);
            await DevTools.CallAsync("Input.dispatchMouseEvent",
                new { type = "mouseReleased", x, y, button = btn, buttons = 0, clickCount = c }, token).ConfigureAwait(false);
        }
    }

    private async Task TypeAsync(string text, double nx, double ny, string? statusText, NormalizedRect? highlight, CancellationToken token)
    {
        _page.Cursor = ComputerUseCursor.TypeAt(_page.Cursor, nx, ny, statusText, highlight);
        var glyphs = StringInfo.ParseCombiningCharacters(text);
        var pause = Math.Min(TypingIntervalMilliseconds, TypingPauseBudgetMilliseconds / Math.Max(1, glyphs.Length));
        for (var index = 0; index < glyphs.Length; index++)
        {
            var end = index + 1 < glyphs.Length ? glyphs[index + 1] : text.Length;
            await TypeCharacterAsync(DevTools, text[glyphs[index]..end], token).ConfigureAwait(false);
            if (pause > 0)
                await Task.Delay(pause, token).ConfigureAwait(false);
        }
    }

    internal static async Task TypeCommittedTextAsync(ChromeDevTools driver, string text, CancellationToken token)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
            await TypeCharacterAsync(driver, elements.GetTextElement(), token).ConfigureAwait(false);
    }

    private static Task TypeCharacterAsync(ChromeDevTools driver, string text, CancellationToken token)
    {
        // Keep composed glyphs intact and insert control characters as text, without running key commands.
        if (!Rune.TryGetRuneAt(text, 0, out var character) || character.Utf16SequenceLength != text.Length || Rune.IsControl(character))
            return driver.CallAsync("Input.insertText", new { text }, token);

        var (code, virtualKey, modifiers) = text[0] switch
        {
            >= 'a' and <= 'z' => ($"Key{char.ToUpperInvariant(text[0])}", (int)char.ToUpperInvariant(text[0]), 0),
            >= 'A' and <= 'Z' => ($"Key{text}", (int)text[0], 8),
            >= '0' and <= '9' => ($"Digit{text}", (int)text[0], 0),
            ' ' => ("Space", 32, 0),
            _ => ("", 0, 0)
        };
        if (virtualKey == 0)
            return InsertTextWithKeyEventsAsync(driver, text, token);
        return DispatchKeyAsync(driver, text, code, virtualKey, text, token, modifiers);
    }

    private static async Task InsertTextWithKeyEventsAsync(ChromeDevTools driver, string text, CancellationToken token)
    {
        // Emit trusted keydown/keyup around Input.insertText so punctuation (e.g. '#' in contenteditable)
        // and non-ASCII/CJK characters reliably insert text while still triggering keyup-driven autocomplete.
        await driver.CallAsync("Input.dispatchKeyEvent",
            new { type = "rawKeyDown", key = text, code = "", windowsVirtualKeyCode = 0, modifiers = 0 }, token)
            .ConfigureAwait(false);
        await driver.CallAsync("Input.insertText", new { text }, token).ConfigureAwait(false);
        await driver.CallAsync("Input.dispatchKeyEvent",
            new { type = "keyUp", key = text, code = "", windowsVirtualKeyCode = 0, modifiers = 0 }, token)
            .ConfigureAwait(false);
    }

    internal static Task PressKeyAsync(ChromeDevTools driver, string key, CancellationToken token)
    {
        // Support modifier chords such as Ctrl+A, Cmd+A, Shift+Tab
        var parts = key.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var modifiers = 0;
        var mainKey = key;
        if (parts.Length > 1)
        {
            mainKey = parts[^1];
            for (var i = 0; i < parts.Length - 1; i++)
            {
                modifiers |= parts[i].ToLowerInvariant() switch
                {
                    "alt" or "option" => 1,
                    "ctrl" or "control" => 2,
                    "meta" or "cmd" or "command" or "super" => 4,
                    "shift" => 8,
                    _ => 0
                };
            }
        }

        var (name, code, virtualKey, text) = mainKey switch
        {
            "Return" or "Enter" => ("Enter", "Enter", 13, modifiers == 0 ? "\r" : ""),
            "Tab" => ("Tab", "Tab", 9, ""),
            "Escape" or "Esc" => ("Escape", "Escape", 27, ""),
            "Left" or "ArrowLeft" => ("ArrowLeft", "ArrowLeft", 37, ""),
            "Up" or "ArrowUp" => ("ArrowUp", "ArrowUp", 38, ""),
            "Right" or "ArrowRight" => ("ArrowRight", "ArrowRight", 39, ""),
            "Down" or "ArrowDown" => ("ArrowDown", "ArrowDown", 40, ""),
            "Home" => ("Home", "Home", 36, ""),
            "End" => ("End", "End", 35, ""),
            "Page_Up" or "PageUp" => ("PageUp", "PageUp", 33, ""),
            "Page_Down" or "PageDown" => ("PageDown", "PageDown", 34, ""),
            "BackSpace" or "Backspace" => ("Backspace", "Backspace", 8, ""),
            "Delete" => ("Delete", "Delete", 46, ""),
            "space" or "Space" or " " => (" ", "Space", 32, modifiers == 0 ? " " : ""),
            { Length: 1 } single when char.IsAsciiLetter(single[0]) =>
                (single, $"Key{char.ToUpperInvariant(single[0])}", (int)char.ToUpperInvariant(single[0]), ""),
            { Length: 1 } digit when char.IsAsciiDigit(digit[0]) =>
                (digit, $"Digit{digit}", (int)digit[0], ""),
            _ => throw new InvalidOperationException($"Unsupported Chrome key '{key}'.")
        };
        var commands = ResolveEditingCommands(mainKey, modifiers);
        return DispatchKeyAsync(driver, name, code, virtualKey, text, token, modifiers, commands);
    }

    private static string[]? ResolveEditingCommands(string mainKey, int modifiers)
    {
        // Offscreen CEF on macOS requires explicit Blink editing commands on Cmd/Ctrl shortcuts
        // so selectAll / undo / redo / cut / copy work reliably inside editable widgets.
        var hasPrimaryMod = (modifiers & (2 | 4)) != 0; // Ctrl or Meta/Cmd
        if (!hasPrimaryMod || mainKey.Length != 1)
            return null;
        var hasShift = (modifiers & 8) != 0;
        return char.ToLowerInvariant(mainKey[0]) switch
        {
            'a' when !hasShift => ["selectAll"],
            'z' when hasShift => ["redo"],
            'z' => ["undo"],
            'y' when !hasShift => ["redo"],
            'c' when !hasShift => ["copy"],
            'x' when !hasShift => ["cut"],
            _ => null
        };
    }

    private static async Task DispatchKeyAsync(ChromeDevTools driver, string key, string code, int virtualKey, string text,
        CancellationToken token, int modifiers = 0, string[]? commands = null)
    {
        if (commands is { Length: > 0 })
        {
            await driver.CallAsync("Input.dispatchKeyEvent",
                new { type = text.Length == 0 ? "rawKeyDown" : "keyDown", key, code, windowsVirtualKeyCode = virtualKey, text, modifiers, commands }, token)
                .ConfigureAwait(false);
        }
        else
        {
            await driver.CallAsync("Input.dispatchKeyEvent",
                new { type = text.Length == 0 ? "rawKeyDown" : "keyDown", key, code, windowsVirtualKeyCode = virtualKey, text, modifiers }, token)
                .ConfigureAwait(false);
        }
        await driver.CallAsync("Input.dispatchKeyEvent",
            new { type = "keyUp", key, code, windowsVirtualKeyCode = virtualKey, modifiers }, token).ConfigureAwait(false);
    }

    private async Task<JsonElement> EvaluateAsync(string expression, CancellationToken token)
    {
        var response = await DevTools.CallAsync("Runtime.evaluate",
            new { expression, contextId = _context, returnByValue = true, awaitPromise = true }, token).ConfigureAwait(false);
        if (response.TryGetProperty("exceptionDetails", out _))
            throw new InvalidOperationException("Chrome could not inspect the current webpage.");
        var result = response.GetProperty("result");
        return result.TryGetProperty("value", out var value) ? value : default;
    }

    public Task EndAsync(CancellationToken token)
    {
        foreach (var tab in browser.Tabs(true))
            tab.Cursor = null;
        _page.Cursor = null;
        return Task.CompletedTask;
    }

    private static string? BuildStepStatusLabel(BrowserStepAction step, string? intention, int index, int total)
    {
        var prefix = total > 1 ? $"[{index + 1}/{total}] " : "";
        var desc = step.Action switch
        {
            "navigate" when Uri.TryCreate(step.Url, UriKind.Absolute, out var u) => $"打开 {u.Host}",
            "click" => !string.IsNullOrWhiteSpace(step.TargetText) ? $"点击 {ClipLabel(step.TargetText, 12)}" : null,
            "drag" => "拖拽",
            "drag_path" => step.Points is { Count: >= 2 } ? $"绘制路径({step.Points.Count}点)" : "绘制路径",
            "type_text" when !string.IsNullOrWhiteSpace(step.Text) => $"输入 {ClipLabel(step.Text, 12)}",
            "select_option" when !string.IsNullOrWhiteSpace(step.Text) => $"选择 {ClipLabel(step.Text, 12)}",
            "scroll" => $"滚动 {step.Direction}",
            "wait" => !string.IsNullOrWhiteSpace(step.TargetText) ? $"等待 {ClipLabel(step.TargetText, 12)}" : "等待页面",
            "extract" => $"提取 {step.ExtractKind ?? "text"}",
            "inspect_region" => "放大检视局部",
            "tab" => $"标签页 {step.TabOp}",
            _ => null
        };
        if (desc is not null) return prefix + desc;
        return !string.IsNullOrWhiteSpace(intention) ? prefix + ClipLabel(intention, 18) : null;
    }

    private static string ClipLabel(string text, int max)
    {
        var t = text.Trim().Replace('\n', ' ').Replace('\r', ' ');
        return t.Length <= max ? t : t[..max] + "…";
    }

    private async Task TryStopLoadingBestEffortAsync(CancellationToken token)
    {
        try
        {
            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            stopCts.CancelAfter(TimeSpan.FromSeconds(2));
            await DevTools.CallAsync("Page.stopLoading", new { }, stopCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort abort of stalled navigation.
        }
    }

    private async Task<PageFingerprint?> TryCaptureFingerprintAsync(CancellationToken token)
    {
        try
        {
            if (_context == 0)
                await EnsureIsolatedWorldAsync(token).ConfigureAwait(false);
            if (_context == 0) return null;
            var fp = await EvaluateAsync("athenaPage.fingerprint()", token).ConfigureAwait(false);
            if (fp.ValueKind != JsonValueKind.Object) return null;
            return new PageFingerprint(
                fp.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                fp.TryGetProperty("docToken", out var dt) ? dt.GetString() ?? "" : "",
                fp.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                fp.TryGetProperty("activeSig", out var a) ? a.GetString() ?? "" : "",
                fp.TryGetProperty("scrollX", out var sx) && sx.ValueKind == JsonValueKind.Number ? sx.GetInt32() : 0,
                fp.TryGetProperty("scrollY", out var sy) && sy.ValueKind == JsonValueKind.Number ? sy.GetInt32() : 0,
                fp.TryGetProperty("modalCount", out var mc) && mc.ValueKind == JsonValueKind.Number ? mc.GetInt32() : 0,
                fp.TryGetProperty("controlCount", out var cc) && cc.ValueKind == JsonValueKind.Number ? cc.GetInt32() : 0,
                fp.TryGetProperty("textLen", out var tl) && tl.ValueKind == JsonValueKind.Number ? tl.GetInt32() : 0,
                fp.TryGetProperty("textHash", out var th) ? th.GetString() ?? "" : "",
                fp.TryGetProperty("inputHash", out var ih) ? ih.GetString() ?? "" : "",
                fp.TryGetProperty("hasBlockingGate", out var hbg) && hbg.ValueKind == JsonValueKind.True,
                fp.TryGetProperty("blockingGateDismissible", out var bgd) && bgd.ValueKind == JsonValueKind.True,
                fp.TryGetProperty("blockingGateKind", out var bgk) && bgk.ValueKind == JsonValueKind.String ? bgk.GetString() ?? "" : "",
                fp.TryGetProperty("blockingGateSummary", out var bgs) && bgs.ValueKind == JsonValueKind.String ? bgs.GetString() ?? "" : "",
                fp.TryGetProperty("innerScrollHash", out var ish) && ish.ValueKind == JsonValueKind.String ? ish.GetString() ?? "0" : "0",
                fp.TryGetProperty("visibleTextHash", out var vth) && vth.ValueKind == JsonValueKind.String ? vth.GetString() ?? "" : "");
        }
        catch (ChromeDevToolsException ex) when (ex.IsNavigation)
        {
            _context = 0;
            return PageFingerprint.NavigatedSentinel;
        }
        catch
        {
            return null;
        }
    }

    private async Task<PointInspection?> TryInspectPointAsync(double cssX, double cssY, CancellationToken token)
    {
        if (_context == 0) return null;
        try
        {
            var args = FormattableString.Invariant($"{cssX:F2},{cssY:F2}");
            var res = await EvaluateAsync($"athenaPage.inspectPoint({args})", token).ConfigureAwait(false);
            if (res.ValueKind != JsonValueKind.Object) return null;
            return new PointInspection(
                res.TryGetProperty("hitTag", out var ht) ? ht.GetString() ?? "" : "",
                res.TryGetProperty("hitLabel", out var hl) ? hl.GetString() ?? "" : "",
                res.TryGetProperty("isInteractive", out var ii) && ii.ValueKind == JsonValueKind.True,
                res.TryGetProperty("isMedia", out var im) && im.ValueKind == JsonValueKind.True,
                res.TryGetProperty("nearestRef", out var nr) ? nr.GetString() ?? "" : "",
                res.TryGetProperty("nearestLabel", out var nl) ? nl.GetString() ?? "" : "");
        }
        catch
        {
            return null;
        }
    }

    private static (bool Changed, bool Navigated, string Summary) DescribeEffect(PageFingerprint? before, PageFingerprint? after)
    {
        if (before is null || after is null)
            return (true, false, "state unverified");
        if (ReferenceEquals(after, PageFingerprint.NavigatedSentinel))
            return (true, true, "triggered page navigation");
        if (!string.Equals(before.DocToken, after.DocToken, StringComparison.Ordinal)
            || !string.Equals(before.Url, after.Url, StringComparison.Ordinal))
            return (true, true, $"navigated to {after.Url}");

        var parts = new List<string>(4);
        if (after.ModalCount != before.ModalCount)
            parts.Add(after.ModalCount > before.ModalCount ? "dialog opened" : "dialog closed");
        if (after.ControlCount != before.ControlCount)
            parts.Add(FormattableString.Invariant($"DOM controls {before.ControlCount}→{after.ControlCount}"));
        if (!string.Equals(before.TextHash, after.TextHash, StringComparison.Ordinal) || Math.Abs(after.TextLen - before.TextLen) > 4)
            parts.Add("page content updated");
        else if (!string.Equals(before.VisibleTextHash, after.VisibleTextHash, StringComparison.Ordinal))
            parts.Add("visible content updated");
        if (!string.Equals(before.InputHash, after.InputHash, StringComparison.Ordinal))
            parts.Add("input value updated");
        if (!string.Equals(before.ActiveSig, after.ActiveSig, StringComparison.Ordinal))
            parts.Add("focus changed");
        if (Math.Abs(after.ScrollX - before.ScrollX) >= 2 || Math.Abs(after.ScrollY - before.ScrollY) >= 2)
            parts.Add(FormattableString.Invariant($"scrolled Y {before.ScrollY}→{after.ScrollY}"));
        else if (!string.Equals(before.InnerScrollHash, after.InnerScrollHash, StringComparison.Ordinal))
            parts.Add("scrolled inner container");

        return parts.Count > 0
            ? (true, false, string.Join(", ", parts))
            : (false, false, "no page change");
    }

    private static string BuildTargetKey(BrowserStepAction step, double cssX, double cssY)
    {
        if (!string.IsNullOrWhiteSpace(step.EffectiveRef))
            return $"ref:{step.EffectiveRef}";
        if (!string.IsNullOrWhiteSpace(step.Selector) || !string.IsNullOrWhiteSpace(step.TargetText))
            return $"sel:{step.Selector ?? ""}|{step.TargetText ?? ""}";
        // Bucket raw coordinates into 24px cells so slightly jittered clicks on the same non-interactive banner match.
        var bx = (int)Math.Round(cssX / 24.0) * 24;
        var by = (int)Math.Round(cssY / 24.0) * 24;
        return FormattableString.Invariant($"xy:{bx},{by}");
    }

    private static Viewport ReadViewport(JsonElement state) => new(
        state.GetProperty("width").GetInt32(),
        state.GetProperty("height").GetInt32(),
        state.GetProperty("scale").GetDouble(),
        state.GetProperty("scrollX").GetDouble(),
        state.GetProperty("scrollY").GetDouble(),
        state.GetProperty("url").GetString() ?? "",
        state.TryGetProperty("docToken", out var dt) && dt.ValueKind == JsonValueKind.String ? dt.GetString() ?? "" : "");

    private sealed record Viewport(int Width, int Height, double Scale, double ScrollX, double ScrollY, string Url, string DocToken);
    private sealed record ResolvedTarget(bool Ok, string Reason, double X, double Y, double Left, double Top, double Width, double Height, double ViewportWidth, double ViewportHeight, string Label);
    private sealed record StepResult(bool Ok, string Message, bool Navigated = false, string? Extracted = null,
        bool HadEffect = true, string? TargetKey = null, bool HitNonInteractive = false, ComputerUseRegionCrop? RegionCrop = null);
    private sealed record PointInspection(string HitTag, string HitLabel, bool IsInteractive, bool IsMedia, string NearestRef, string NearestLabel);
    private sealed record PageFingerprint(
        string Url, string DocToken, string Title, string ActiveSig,
        int ScrollX, int ScrollY, int ModalCount, int ControlCount,
        int TextLen, string TextHash, string InputHash,
        bool HasBlockingGate = false, bool BlockingGateDismissible = false,
        string BlockingGateKind = "", string BlockingGateSummary = "",
        string InnerScrollHash = "0", string VisibleTextHash = "")
    {
        public static readonly PageFingerprint NavigatedSentinel = new("", "__nav__", "", "", 0, 0, 0, 0, 0, "", "");
        public string CompactKey => $"{Url}|{DocToken}|{ScrollX},{ScrollY}|{InnerScrollHash}|{ModalCount}|{ControlCount}|{TextLen}|{TextHash}|{VisibleTextHash}|{InputHash}|{ActiveSig}|{(HasBlockingGate ? BlockingGateKind : "")}";
    }
}
