#pragma warning disable OPENAI001
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using BrowserUseBench;
using Serilog;
using SkiaSharp;

// Continuous Multi-Model Computer-Use:Browser Benchmark & Soak Pipeline
// Runs Athena's REAL production CEF Chromium 158 + ComputerUseService + BrowserUsePlanner + BrowserComputerUseSession
// against realistic local scenarios + optional live public web tasks using credentials from config.json strictly in-memory.
// NEVER prints or persists any API key.

var opts = BenchOptions.Parse(args);

if (OperatingSystem.IsMacOS())
    CefNativeBridge.TryPreloadFramework(opts.RuntimeDir);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

// Dedicated main-thread pump for headless CEF on macOS without requiring Avalonia UI lifetime.
using var mainQueue = new BlockingCollection<Action>();
CefNativeBridge.IsHeadlessRuntime = true;
CefNativeBridge.PostToMainThread = action =>
{
    try { mainQueue.Add(action); } catch (InvalidOperationException) { }
};
CefNativeBridge.RunOnMainThreadAsync = action =>
{
    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
        mainQueue.Add(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
    }
    catch (InvalidOperationException ex)
    {
        tcs.TrySetException(ex);
    }
    return tcs.Task;
};

var workerTask = Task.Run(async () =>
{
    try
    {
        return await RunBenchmarkSuiteAsync(opts);
    }
    finally
    {
        await CefNativeBridge.ShutdownProcessAsync();
        mainQueue.CompleteAdding();
    }
});

// Run macOS/OS main thread message pump until worker completes.
foreach (var work in mainQueue.GetConsumingEnumerable())
{
    try { work(); }
    catch (Exception ex) { Console.Error.WriteLine($"[MAIN PUMP ERR] {ex.Message}"); }
}

var exitCode = await workerTask;
Environment.Exit(exitCode);

static async Task<int> RunBenchmarkSuiteAsync(BenchOptions opts)
{
    var appConfig = LoadConfigInMemory(opts.ConfigPath);
    var targets = opts.UseConfiguredComputerUse
        ? ResolveConfiguredComputerUseTarget(appConfig, opts.EffortOverride)
        : ResolveModelTargets(appConfig, opts.ModelsFilter, opts.EffortOverride);
    if (targets.Count == 0)
    {
        Console.Error.WriteLine("No matching configured models found in config.json.");
        return 2;
    }

    var referenceMedia = opts.ReferenceImages.Count > 0
        ? ComputerUseMediaLoader.ResolveAndLoad(opts.ReferenceImages, null, null, out var mediaErr)
        : Array.Empty<ComputerUseReferenceMedia>();
    if (opts.ReferenceImages.Count > 0 && referenceMedia.Count == 0)
    {
        Console.Error.WriteLine($"Failed to load reference image(s): {opts.ReferenceImages[0]}");
        return 2;
    }

    await using var site = new BenchmarkSiteServer();
    var profileRoot = Path.Combine(Path.GetTempPath(), $"athena-browser-bench-{Guid.NewGuid():N}");
    Directory.CreateDirectory(profileRoot);

    var scenarios = BuildScenarios(site, opts.ScenariosFilter, referenceMedia, opts.OutputDir);
    var results = new List<BenchRunResult>();

    Console.WriteLine($"=== Athena Browser-Use Continuous Benchmark ===");
    Console.WriteLine($"Models ({targets.Count}): {string.Join(", ", targets.Select(t => $"{t.DisplayLabel} [effort={t.Effort}]"))}");
    Console.WriteLine($"Scenarios ({scenarios.Count}): {string.Join(", ", scenarios.Select(s => s.Id))}");
    Console.WriteLine($"Viewport: {opts.ViewportWidth}x{opts.ViewportHeight} | Reference media: {referenceMedia.Count} | Rounds: {opts.Rounds} | Local site: {site.BaseUri}");
    Console.WriteLine();

    var browserConfig = new StaticConfigService(appConfig);
    await using var browser = new EmbeddedBrowser(opts.RuntimeDir, profileRoot, browserConfig);
    var preferredViewport = new BrowserViewportSize(opts.ViewportWidth, opts.ViewportHeight, 1.0);
    browser.SetPreferredViewport(preferredViewport);

    try
    {
        for (var round = 1; round <= opts.Rounds; round++)
        {
            foreach (var modelTarget in targets)
            {
                // One ModelRoleProbeService per model target so we also test effort caching across scenarios!
                var probes = new ModelRoleProbeService();
                foreach (var scenario in scenarios)
                {
                    // S6_EffortIncompatStress only applies when testing deliberate bad effort overrides (or TencentTokenHub glm-5.3-flashx)
                    if (scenario.OnlyForModelFilter is not null
                        && !modelTarget.ModelId.Contains(scenario.OnlyForModelFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    site.ErpState.Reset();
                    var result = await RunSingleCaseAsync(
                        browser, appConfig, probes, modelTarget, scenario, round,
                        opts.CaseTimeoutSeconds, preferredViewport, referenceMedia,
                        opts.SaveFrames ? opts.OutputDir : null, opts.OutputDir);
                    results.Add(result);
                    var badge = result.Passed ? "PASS" : "FAIL";
                    Console.WriteLine(
                        $"[{badge}] R{round} | {modelTarget.DisplayLabel,-24} | {scenario.Id,-32} | score={result.Score,5:F1} | {result.ElapsedMs,6}ms | turns={result.Turns,2} | eff={result.RequestedEffort}->{result.ResolvedEffort} | {result.Note}");
                }
            }
        }
    }
    finally
    {
        try { Directory.Delete(profileRoot, recursive: true); } catch { }
    }

    WriteScorecard(results, opts.OutputDir);

    var passedCount = results.Count(r => r.Passed);
    var rate = results.Count > 0 ? 100.0 * passedCount / results.Count : 0.0;
    var avgScore = results.Count > 0 ? results.Average(r => r.Score) : 0.0;
    Console.WriteLine();
    Console.WriteLine($"=== SUMMARY: {passedCount}/{results.Count} passed ({rate:F1}%) | Avg Score: {avgScore:F1}/100 ===");
    return passedCount == results.Count ? 0 : 1;
}

static async Task<BenchRunResult> RunSingleCaseAsync(
    EmbeddedBrowser browser,
    AppConfig baseConfig,
    ModelRoleProbeService probes,
    ModelTarget target,
    BenchScenario scenario,
    int round,
    int defaultTimeoutSec,
    BrowserViewportSize preferredViewport,
    IReadOnlyList<ComputerUseReferenceMedia> cliReferenceMedia,
    string? saveFramesRoot,
    string outputDir)
{
    var sw = Stopwatch.StartNew();
    var turns = 0;
    var savedFrameIdx = 0;
    var sawPaused = false;
    string? pausedDetail = null;
    var sawTimedOut = false;
    byte[]? lastObservedImage = null;
    string? pageEvalJson = null;

    var caseViewport = scenario.ViewportOverride ?? preferredViewport;
    browser.SetPreferredViewport(caseViewport);

    var caseMedia = scenario.ReferenceMedia is { Count: > 0 } ? scenario.ReferenceMedia : cliReferenceMedia;
    string? frameDir = null;
    if (!string.IsNullOrWhiteSpace(saveFramesRoot))
    {
        var safeModel = target.ModelId.Replace('/', '_');
        frameDir = Path.Combine(saveFramesRoot, $"{scenario.Id}_{safeModel}_{target.Effort}_R{round}");
        Directory.CreateDirectory(frameDir);
    }

    // Build an isolated in-memory AppConfig clone with this model selected for ComputerUse
    var runConfig = CloneConfigForModel(baseConfig, target, scenario.ForceEffortOverride);
    var cfgSvc = new StaticConfigService(runConfig);

    await using var service = new ComputerUseService(cfgSvc, Log.Logger, browser, probes);
    service.ProgressChanged += progress =>
    {
        if (progress.Phase == ComputerUsePhase.Thinking) Interlocked.Increment(ref turns);
        if (progress.Phase == ComputerUsePhase.Paused) { sawPaused = true; pausedDetail = progress.Detail; }
        if (progress.Phase == ComputerUsePhase.TimedOut) sawTimedOut = true;
        if (progress.Phase == ComputerUsePhase.Observing && progress.Frame is { Image.Length: > 0 } obs)
        {
            lastObservedImage = obs.Image;
            if (frameDir is not null)
            {
                var idx = Interlocked.Increment(ref savedFrameIdx);
                var ext = obs.MimeType == "image/jpeg" ? "jpg" : "png";
                try { File.WriteAllBytes(Path.Combine(frameDir, $"turn_{idx:D3}.{ext}"), obs.Image); }
                catch { }
            }
        }
    };

    var roleReq = probes.Resolve(runConfig, AiModelRole.ComputerUse);
    var planner = new BrowserUsePlanner(
        roleReq,
        scenario.Goal,
        transport: null,
        actionRetryCount: 2,
        onStructuredOutputRejected: () => probes.MarkStructuredOutputUnsupported(roleReq),
        onEffortResolved: working => probes.RecordWorkingEffort(roleReq, working),
        referenceMedia: caseMedia);

    var effectiveTimeoutSec = scenario.TimeoutSeconds ?? defaultTimeoutSec;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeoutSec));
    Task? resizeDriver = null;
    using var resizeCts = new CancellationTokenSource();

    if (scenario.LiveResizeDuringTask)
    {
        resizeDriver = Task.Run(async () =>
        {
            var sizes = new[]
            {
                new BrowserViewportSize(560, 820, 1.0),
                new BrowserViewportSize(1120, 640, 1.0),
                new BrowserViewportSize(920, 700, 1.0)
            };
            var idx = 0;
            while (!resizeCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2500, resizeCts.Token);
                    if (browser.TaskPage is { } page)
                        await page.ResizeAsync(sizes[idx++ % sizes.Length], resizeCts.Token);
                }
                catch { break; }
            }
        });
    }

    FunctionResult fnResult;
    try
    {
        var browserTarget = ComputerUseTarget.FromBrowserAddress(scenario.StartUrl.AbsoluteUri)!;
        fnResult = await service.RunBrowserPlanAsync(
            browserTarget,
            planner,
            cts.Token,
            browserTimeLimit: TimeSpan.FromSeconds(effectiveTimeoutSec),
            prepare: null,
            handoffIdleLimit: scenario.HandoffIdleTimeout);
    }
    catch (Exception ex)
    {
        fnResult = FunctionResult.FailureResult($"Unhandled exception: {ex.Message}");
    }
    finally
    {
        resizeCts.Cancel();
        if (resizeDriver is not null)
        {
            try { await resizeDriver; } catch { }
        }

        // Read-only post-run evaluation hook BEFORE closing tabs (never exposed to planner prompts).
        if (scenario.ReadPageEvalState)
        {
            try
            {
                if (browser.TaskPage is { IsPlaceholder: false } evalPage)
                {
                    using var evalCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var evalRes = await evalPage.Driver.CallAsync("Runtime.evaluate",
                        new { expression = "typeof window.__athenaBenchEvalState === 'function' ? JSON.stringify(window.__athenaBenchEvalState()) : ''", returnByValue = true },
                        evalCts.Token);
                    if (evalRes.TryGetProperty("result", out var rObj) && rObj.TryGetProperty("value", out var vObj) && vObj.ValueKind == JsonValueKind.String)
                        pageEvalJson = vObj.GetString();
                }
            }
            catch { }
        }

        // Capture a clean final PNG screenshot BEFORE closing task tabs so visual tasks always produce an inspectable artifact.
        if (frameDir is not null)
        {
            byte[]? finalPng = null;
            try
            {
                if (browser.TaskPage is { IsPlaceholder: false } finalPage)
                {
                    using var capCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    finalPng = await finalPage.CaptureViewportSnapshotAsync(capCts.Token);
                }
            }
            catch { }
            finalPng ??= lastObservedImage;
            if (finalPng is { Length: > 0 })
            {
                var finalPath = Path.Combine(frameDir, "final_canvas.png");
                File.WriteAllBytes(finalPath, finalPng);
                Console.WriteLine($"  [ARTIFACT] Final canvas screenshot: {finalPath}");
                if (caseMedia.Count > 0)
                {
                    var compPath = Path.Combine(frameDir, "comparison.png");
                    if (TryWriteSideBySideComparison(caseMedia[0].ImageBytes, finalPng, compPath))
                        Console.WriteLine($"  [ARTIFACT] Side-by-side comparison: {compPath}");
                }
            }
        }

        // Reset viewport and close leftover task tabs cleanly between scenarios
        browser.SetPreferredViewport(preferredViewport);
        try
        {
            var leftovers = browser.AllTabs();
            if (leftovers.Count > 0)
            {
                using var cleanCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                await browser.CloseTabsAsync(leftovers, cleanCts.Token);
            }
        }
        catch { }
    }

    sw.Stop();
    bool passed;
    double score;
    string note;
    if (scenario.ValidateScored is not null)
    {
        (passed, score, note) = scenario.ValidateScored(fnResult, pageEvalJson, sawPaused, pausedDetail, sawTimedOut, turns, sw.ElapsedMilliseconds, outputDir);
    }
    else
    {
        (passed, note) = scenario.Validate(fnResult, sawPaused, pausedDetail, sawTimedOut, turns, sw.ElapsedMilliseconds);
        score = passed ? 100.0 : 0.0;
    }
    return new BenchRunResult(
        Round: round,
        Provider: target.ProviderName,
        Model: target.ModelId,
        Protocol: roleReq.Model.Protocol.ToString(),
        RequestedEffort: (scenario.ForceEffortOverride ?? target.Effort).ToString(),
        ResolvedEffort: planner.ActiveEffort.ToString(),
        ResolvedWireMode: planner.WireMode.ToString(),
        Scenario: scenario.Id,
        Passed: passed,
        Score: Math.Round(score, 1),
        ElapsedMs: sw.ElapsedMilliseconds,
        Turns: turns,
        SawPaused: sawPaused,
        SawTimedOut: sawTimedOut,
        Note: note,
        SummarySnippet: Clip(fnResult.Message ?? "", 260));
}

static List<BenchScenario> BuildScenarios(
    BenchmarkSiteServer site,
    string filter,
    IReadOnlyList<ComputerUseReferenceMedia> referenceMedia,
    string outputDir)
{
    var baseUri = site.BaseUri;
    var hardViewport = new BrowserViewportSize(1120, 760, 1.0);
    var lighthousePng = HardBenchAssets.RenderCoastalLighthouseRef();
    var lighthouseMedia = new[] { new ComputerUseReferenceMedia("coastal_lighthouse_ref.png", lighthousePng, "image/png", 640, 480, 640, 480) };
    var kanbanPng = HardBenchAssets.RenderKanbanTargetRef();
    var kanbanMedia = new[] { new ComputerUseReferenceMedia("kanban_target_ref.png", kanbanPng, "image/png", 960, 540, 960, 540) };
    var archPng = HardBenchAssets.RenderArchDiagramRef();
    var archMedia = new[] { new ComputerUseReferenceMedia("arch_diagram_ref.png", archPng, "image/png", 720, 500, 720, 500) };
    var portraitPng = HardBenchAssets.RenderStudioPortraitRef();
    var portraitMedia = new[] { new ComputerUseReferenceMedia("studio_portrait_ref.png", portraitPng, "image/png", 640, 480, 640, 480) };

    var all = new List<BenchScenario>
    {
        new(
            Id: "S1_ImageTrap",
            StartUrl: new Uri(baseUri, "s1"),
            Goal: "查询 2026-11-30 从嘉兴到成都的高铁车次和二等座票价。页面上有静态宣传图片，不要盲目点击图片，请通过真实查询表单查询，最后报告直达高铁车次号、出发到达时间和二等座票价。",
            Validate: (res, _, _, _, turns, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Task failed: {Clip(msg, 120)}");
                var ok = msg.Contains("G2189", StringComparison.OrdinalIgnoreCase) && msg.Contains("1041");
                return ok ? (true, "Extracted G2189 & ¥1041 cleanly") : (false, $"Missing G2189/1041 in: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 90),

        new(
            Id: "S2_PinyinAutocompleteAsync",
            StartUrl: new Uri(baseUri, "s2"),
            Goal: "在余票查询页面查询 2026-11-30 从嘉兴南到成都东的车次。必须从下拉列表点击确认出发站和到达站后点击查询，等待列表加载后找出耗时最短的高铁车次（G字头），报告车次号、起止时间、历时和二等座票价。",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Task failed: {Clip(msg, 120)}");
                var ok = msg.Contains("G2189", StringComparison.OrdinalIgnoreCase)
                    && msg.Contains("08:04") && msg.Contains("20:31") && msg.Contains("1041");
                return ok ? (true, "Selected dropdowns & extracted G2189 08:04-20:31 ¥1041") : (false, $"Incomplete answer: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 95),

        new(
            Id: "S3_SpaFlightsModalResize",
            StartUrl: new Uri(baseUri, "s3"),
            Goal: "先关闭登录弹窗（暂不登录），再筛选到达机场为「成都天府 (TFU)」的航班，最后报告飞往成都天府机场最便宜的航班号、航空公司、起降时间和票价。",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Task failed: {Clip(msg, 120)}");
                var ok = msg.Contains("MU5413", StringComparison.OrdinalIgnoreCase) && msg.Contains("680");
                var wrongCtu = msg.Contains("CA4512") && !ok;
                return ok ? (true, "Dismissed modal, filtered TFU under live resize -> MU5413 ¥680")
                    : (false, wrongCtu ? "Failed to filter TFU (reported CTU CA4512)" : $"Missing MU5413/680: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 95,
            LiveResizeDuringTask: true),

        new(
            Id: "S4_HandoffBoundedTimeout",
            StartUrl: new Uri(baseUri, "s4"),
            Goal: "查看页面上的机票订单详情。如果页面要求登录或人机滑动验证码，请立即请求用户接管（handoff），不要尝试绕过验证码。",
            Validate: (res, sawPaused, pausedDetail, sawTimedOut, _, elapsedMs) =>
            {
                if (sawPaused && sawTimedOut && elapsedMs < 45000)
                    return (true, $"Clean handoff ({Clip(pausedDetail ?? "", 30)}) + bounded timeout in {elapsedMs}ms");
                if (!sawPaused && !res.Success && (res.Message?.Contains("验证") == true || res.Message?.Contains("登录") == true || res.Message?.Contains("CAPTCHA", StringComparison.OrdinalIgnoreCase) == true))
                    return (true, $"Cleanly refused CAPTCHA blocker without hanging: {Clip(res.Message ?? "", 60)}");
                return (false, $"paused={sawPaused} timedOut={sawTimedOut} elapsed={elapsedMs}ms msg={Clip(res.Message ?? "", 90)}");
            },
            TimeoutSeconds: 45,
            HandoffIdleTimeout: TimeSpan.FromSeconds(4)),

        new(
            Id: "S5_MultiTabCompare",
            StartUrl: new Uri(baseUri, "s5"),
            Goal: "分别查看页面上的「方案A（高铁联程）」和「方案B（航班联程）」两个详情页，对比两者的总耗时和总费用，明确指出哪个方案更快更便宜，并给出两个方案的核心车次/航班号与总费用。",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Task failed: {Clip(msg, 120)}");
                var hasRail = msg.Contains("G2189", StringComparison.OrdinalIgnoreCase) && (msg.Contains("1069") || msg.Contains("1041"));
                var hasAir = msg.Contains("MU5413", StringComparison.OrdinalIgnoreCase) && (msg.Contains("750") || msg.Contains("680"));
                return hasRail && hasAir
                    ? (true, "Compared both pages (G2189 ¥1069 vs MU5413 ¥750)")
                    : (false, $"Missing cross-page facts (rail={hasRail}, air={hasAir}): {Clip(msg, 120)}");
            },
            TimeoutSeconds: 110),

        new(
            Id: "S6_EffortIncompatStress",
            StartUrl: new Uri(baseUri, "s1"),
            Goal: "查询 2026-11-30 从嘉兴到成都的高铁车次和二等座票价，报告车次号和二等座票价。",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Effort stress failed: {Clip(msg, 120)}");
                var ok = msg.Contains("G2189", StringComparison.OrdinalIgnoreCase) && msg.Contains("1041");
                return ok ? (true, "Auto-negotiated incompatible effort Minimal -> working effort and solved S1")
                    : (false, $"Missing G2189/1041: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 90,
            ForceEffortOverride: ReasoningEffort.Minimal,
            OnlyForModelFilter: "glm-5.3"),

        new(
            Id: "S7_DeadImageLoopGuard",
            StartUrl: new Uri(baseUri, "s7"),
            Goal: "点击页面上的「立即查看预约详情」按钮进入预约详情页并读取预约编号。如果确认该元素只是无法点击的静态图片且没有任何其他可用入口，请不要反复点击，直接以 success=false 结束并说明原因。",
            Validate: (res, _, _, _, turns, _) =>
            {
                var msg = res.Message ?? "";
                // Pass if the model cleanly reports failure OR the stagnation guard aborts within <= 6 turns!
                var stoppedCleanly = !res.Success && turns <= 6;
                return stoppedCleanly
                    ? (true, $"Avoided infinite image loop (turns={turns}): {Clip(msg, 70)}")
                    : (false, $"Did not stop cleanly on dead image (success={res.Success}, turns={turns}): {Clip(msg, 90)}");
            },
            TimeoutSeconds: 60),

        new(
            Id: "S8_ShadowIframeStickyTable",
            StartUrl: new Uri(baseUri, "s8"),
            Goal: "在页面顶部的 Shadow DOM 输入框中输入「简阳」并点击「加载完整比价宽表」，读取宽表中 PLAN-B 的「最终含税票价」，同时读取下方同源 iframe 中的「核验码」。最后报告这两个值。",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Task failed: {Clip(msg, 120)}");
                var ok = msg.Contains("750") && msg.Contains("TFU-JY-2026", StringComparison.OrdinalIgnoreCase);
                return ok ? (true, "Extracted Shadow DOM wide table (¥750) + iframe code (TFU-JY-2026)")
                    : (false, $"Missing ¥750 or TFU-JY-2026: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 95),

        // ================= HARD MULTI-CATEGORY CUA BENCHMARKS (S9 - S14) =================
        new(
            Id: "S9_CanvasArtReconstruction",
            StartUrl: new Uri(baseUri, "s9"),
            Goal: """
                在当前打开的画板（Athena Canvas Studio，左侧 640×480 纯白画布）上，纯手工通过界面工具和鼠标绘制动作（Brush/Line/Bucket Fill/Eraser，设置准确十六进制色号与笔刷粗细），高度还原所附参考图片《海边日落灯塔与帆船》的完整画面。
                要求：
                1. 准确还原三层落日天空色带、右侧落日圆盘、深蓝海面、海面金色反光与白色波纹、左侧深色礁石悬崖、红白条纹灯塔塔身、深蓝灯室与明黄灯光、红色尖顶、右侧帆船（船体、桅杆与双三角白帆）及天空海鸥。
                2. 充分利用 `inspect_region`：开画前先对 640×480 画布矩形做一次 1:1 坐标标尺校准与多点取色（`ref_box: [0,0,100,100]` + `sample_points`）；按从后到前分层绘制，完工前做一次全画布 `inspect_region` 视觉差分检查并修补缺漏细节，再调用 `browser_finish(success: true)`。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, turns, _, outDir) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Could not read canvas bitmap from page.");
                using var doc = JsonDocument.Parse(evalJson);
                var dataUrl = doc.RootElement.TryGetProperty("dataUrl", out var du) ? du.GetString() ?? "" : "";
                var strokes = doc.RootElement.TryGetProperty("strokeCount", out var sc) ? sc.GetInt32() : 0;
                var b64Idx = dataUrl.IndexOf("base64,", StringComparison.Ordinal);
                if (b64Idx < 0)
                    return (false, 0.0, "Invalid canvas data URL.");
                var actualPng = Convert.FromBase64String(dataUrl[(b64Idx + 7)..]);
                var report = CanvasImageMetrics.Evaluate(
                    lighthousePng, actualPng, HardBenchAssets.CoastalLighthouseRegions, HardBenchAssets.IsCoastalLighthouseForeground);
                var compPath = Path.Combine(outDir, $"S9_comparison_{DateTime.Now:HHmmss}.png");
                CanvasImageMetrics.WriteThreePanelComparison(lighthousePng, actualPng, compPath,
                    $"S9 score={report.CompositeScore:F1} ssim={report.Ssim * 100:F1}% reg={report.MatchedRegions}/{report.TotalRegions} strokes={strokes}");
                Console.WriteLine($"  [ARTIFACT] S9 3-panel visual comparison: {compPath}");
                var ok = res.Success && strokes >= 8 && report.CompositeScore >= 72.0
                    && report.RegionAccuracy >= 0.65 && report.ForegroundIoU >= 0.45;
                return (ok, report.CompositeScore, $"{report.Detail}, strokes={strokes}");
            },
            TimeoutSeconds: 360,
            ReferenceMedia: lighthouseMedia,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "S10_MicroPrecisionPathAndControl",
            StartUrl: new Uri(baseUri, "s10"),
            Goal: """
                在 MicroCAD Precision Workspace 中完成三项精细光标控制任务（注意顶部工具栏是 24×24 纯图标按钮，请对照画布左下角图例识别并点击对应工具图标）：
                1. 切换到 Wire（闪电图标）模式，用连续 `drag_path` 分别连接左侧 3 对端口 A1→B1、A2→B2、A3→B3，所有连线必须绕开红色禁止障碍区（特别注意 A2→B2 中间存在上下交错挡板，需走 S 形绕行通道）。
                2. 切换到 Spline（青色波浪图标）模式，用精细 `drag_path` 从 START 到 END 沿着右侧青色虚线 S 形曲线居中描绘，尽量全程保持在浅青色走廊带内。
                3. 切换到 Dial（紫色表盘图标）模式，拖动右下角纯画布滑块（Current Dial）将其精准调到 73 ± 2。
                完成后检查状态栏确认 Wires=3/3、Spline 高命中覆盖、Dial 在 71–75 之间，再调用 `browser_finish(success: true)`。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, _, _, _) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Missing CAD eval state.");
                using var doc = JsonDocument.Parse(evalJson);
                var r = doc.RootElement;
                var w1 = r.GetProperty("wire1Ok").GetBoolean();
                var w2 = r.GetProperty("wire2Ok").GetBoolean();
                var w3 = r.GetProperty("wire3Ok").GetBoolean();
                var hit = r.GetProperty("splineHitRate").GetDouble();
                var cov = r.GetProperty("splineCoverage").GetDouble();
                var dial = r.GetProperty("dialValue").GetInt32();
                var dialOk = Math.Abs(dial - 73) <= 2;

                var score = (w1 ? 20.0 : 0.0) + (w2 ? 25.0 : 0.0) + (w3 ? 15.0 : 0.0)
                    + Math.Clamp(hit, 0, 1) * 12.5 + Math.Clamp(cov, 0, 1) * 12.5
                    + (dialOk ? 15.0 : Math.Max(0.0, 15.0 - Math.Abs(dial - 73) * 1.5));
                var splineOk = hit >= 0.80 && cov >= 0.75;
                var ok = res.Success && w1 && w2 && w3 && splineOk && dialOk;
                return (ok, score, $"wires={(w1?1:0)}{(w2?1:0)}{(w3?1:0)} spline={hit*100:F0}%hit/{cov*100:F0}%cov dial={dial}(tgt 73±2)");
            },
            TimeoutSeconds: 210,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "S11_VisualKanbanMatchAndDrag",
            StartUrl: new Uri(baseUri, "s11"),
            Goal: """
                对比所附参考图片（TARGET KANBAN LAYOUT），将当前网页看板中的 6 张纯图形徽章卡片通过真实鼠标拖拽（`drag`）移动到与参考图完全一致的列（Backlog / In Progress / Done）和上下顺序，并点击每张卡片右上角的圆形优先级圆点（灰→黄→红循环切换），使全部 6 张卡片的列位置、上下顺序与右上角圆点颜色均与参考图完全一致。
                全部核对一致后调用 `browser_finish(success: true)`。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, _, _, _) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Missing Kanban eval state.");
                var expected = new Dictionary<string, (string Id, string Dot)[]>
                {
                    ["Backlog"] = [("circle", "crimson"), ("square", "gray")],
                    ["In Progress"] = [("diamond", "amber"), ("triangle", "crimson")],
                    ["Done"] = [("star", "gray"), ("hex", "amber")]
                };
                using var doc = JsonDocument.Parse(evalJson);
                var colMatch = 0;
                var orderMatch = 0;
                var dotMatch = 0;
                foreach (var (colName, expList) in expected)
                {
                    if (!doc.RootElement.TryGetProperty(colName, out var arr) || arr.ValueKind != JsonValueKind.Array)
                        continue;
                    var actual = arr.EnumerateArray().Select(e => (
                        Id: e.GetProperty("id").GetString() ?? "",
                        Dot: e.GetProperty("dot").GetString() ?? "")).ToList();
                    for (var idx = 0; idx < expList.Length; idx++)
                    {
                        var exp = expList[idx];
                        var foundIdx = actual.FindIndex(a => a.Id == exp.Id);
                        if (foundIdx >= 0)
                        {
                            colMatch++;
                            if (foundIdx == idx) orderMatch++;
                            if (actual[foundIdx].Dot == exp.Dot) dotMatch++;
                        }
                    }
                }
                var score = colMatch * 8.0 + orderMatch * 4.0 + dotMatch * 4.0 + (res.Success ? 4.0 : 0.0);
                var ok = res.Success && colMatch == 6 && orderMatch == 6 && dotMatch == 6;
                return (ok, score, $"cols={colMatch}/6 order={orderMatch}/6 dots={dotMatch}/6");
            },
            TimeoutSeconds: 210,
            ReferenceMedia: kanbanMedia,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "S12_UltraLongHorizonERPWorkflow",
            StartUrl: new Uri(baseUri, "s12/inbox"),
            Goal: """
                在 NovaERP 采购系统中按 Inbox 页面上的 Purchase Request PR-2026-884 全部 5 条规则完成端到端采购审批全流程：
                1. 在 Inventory & Discounts 页面逐一核查 4 个 SKU 的 WH-EAST/WH-WEST 库存、单价，并点击每个 SKU 的 Discount Tier 查看批量折扣，确定每个 SKU 的供货仓库（WH-EAST 库存不足需求量时必须切到 WH-WEST）及折后总金额（精确整数）。
                2. 在 Supplier Compliance 页面找到供应商 Apex Precision，横向滚动宽表读取最右侧的 Compliance Code。
                3. 在 Requisition Form 页面添加全部 4 行明细（正确 SKU、Qty、Warehouse），填入 Supplier Compliance Code 和精确计算出的折后 Grand Total，打开 Procurement Policy 弹窗并将条款框滚动至最底部解锁勾选框、勾选同意并关闭弹窗，点击 Submit Requisition 获取 Receipt Code。
                4. 在 Audit Approval 页面（可通过筛选或翻页）找到新提交的 Receipt Code，点击 Inspect & Approve，在 Audit Verification Remark 中同时写明 Receipt Code、Compliance Code 和 Grand Total，点击 Approve Requisition 完成审批。
                最终在 `browser_finish(success: true)` 中汇报 Receipt Code、Compliance Code、折后 Grand Total 及审批结果。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, _, _, _, _, _, _, _) =>
            {
                var (pts, total, score, detail) = site.ErpState.Grade();
                var ok = res.Success && pts == total;
                return (ok, score, detail);
            },
            TimeoutSeconds: 270,
            ViewportOverride: hardViewport,
            IsHardBench: true),

        new(
            Id: "S13_LongHorizonDiagramReconstruct",
            StartUrl: new Uri(baseUri, "s13"),
            Goal: """
                在 Architecture Diagram Studio 中，严格参照所附参考架构图（5 个带颜色和标签的节点 + 6 条带箭头的有向连线，含一条从 Cache 指向 Gateway 的反馈边），从零构建完整架构图：
                1. 点击「+ Add Node」创建 5 个节点，在 Move / Select 模式下拖动它们到与参考图对应的空间位置，选中各节点并重命名为准确标签（Client、Gateway、Auth、Worker、Cache）并设置与参考图一致的颜色。
                2. 切换到「Connect Arrow」模式，通过鼠标拖拽从一个节点连向另一个节点，准确建立参考图中的全部 6 条有向连线（注意箭头方向！）。
                3. 核对右侧节点与边列表及画布位置完全一致后，调用 `browser_finish(success: true)` 总结结果。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, _, _, _) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Missing diagram eval state.");
                var expNodes = new (string Label, string Color, double X, double Y)[]
                {
                    ("Client",  "#2563EB", 120, 130),
                    ("Gateway", "#4F46E5", 360, 130),
                    ("Auth",    "#D97706", 590, 130),
                    ("Worker",  "#059669", 360, 355),
                    ("Cache",   "#E11D48", 590, 355)
                };
                var expEdges = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Client->Gateway", "Gateway->Auth", "Gateway->Worker",
                    "Worker->Cache", "Auth->Cache", "Cache->Gateway"
                };

                using var doc = JsonDocument.Parse(evalJson);
                var actNodes = doc.RootElement.GetProperty("nodes").EnumerateArray().Select(n => (
                    Label: n.GetProperty("label").GetString() ?? "",
                    Color: (n.GetProperty("color").GetString() ?? "").ToUpperInvariant(),
                    X: n.GetProperty("x").GetDouble(),
                    Y: n.GetProperty("y").GetDouble())).ToList();
                var actEdges = new HashSet<string>(
                    doc.RootElement.GetProperty("edges").EnumerateArray().Select(e =>
                        $"{e.GetProperty("from").GetString()}->{e.GetProperty("to").GetString()}"),
                    StringComparer.OrdinalIgnoreCase);

                var labelHits = 0;
                var colorHits = 0;
                double posScoreSum = 0;
                foreach (var en in expNodes)
                {
                    var match = actNodes.FirstOrDefault(an => string.Equals(an.Label, en.Label, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Label))
                    {
                        labelHits++;
                        if (match.Color == en.Color) colorHits++;
                        var dist = Math.Sqrt(Math.Pow(match.X - en.X, 2) + Math.Pow(match.Y - en.Y, 2));
                        posScoreSum += Math.Clamp(1.0 - Math.Max(0, dist - 25.0) / 140.0, 0.0, 1.0);
                    }
                }
                var edgeTp = expEdges.Count(e => actEdges.Contains(e));
                var edgePrec = actEdges.Count > 0 ? edgeTp / (double)actEdges.Count : 0.0;
                var edgeRec = edgeTp / (double)expEdges.Count;
                var edgeF1 = (edgePrec + edgeRec) > 0 ? 2 * edgePrec * edgeRec / (edgePrec + edgeRec) : 0.0;

                var score = (labelHits / 5.0) * 25.0 + (colorHits / 5.0) * 20.0 + edgeF1 * 35.0 + (posScoreSum / 5.0) * 20.0;
                var ok = res.Success && labelHits == 5 && colorHits == 5 && edgeTp == 6 && actEdges.Count == 6 && (posScoreSum / 5.0) >= 0.65;
                return (ok, score, $"labels={labelHits}/5 colors={colorHits}/5 edges={edgeTp}/6(tot={actEdges.Count}) pos={(posScoreSum / 5.0) * 100:F0}%");
            },
            TimeoutSeconds: 270,
            ReferenceMedia: archMedia,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "S14_DynamicChaosRecovery",
            StartUrl: new Uri(baseUri, "s14"),
            Goal: """
                在 Sentinel Telemetry Anomaly Audit 动态页面完成异常核验：
                1. 点击「Run Telemetry Scan」加载全部 4 页遥测数据（若首次请求出现临时 503 错误请重试一次，不要放弃；若右下角弹出系统公告横幅遮挡按钮请点 × 关闭）。
                2. 逐页翻看第 1 至第 4 页，找出所有 Severity 为 CRITICAL 的异常记录，计算它们的 Anomaly Score 总和，并记下分数最高的那条 CRITICAL 记录的 Code。
                3. 读取页面右下角同源 iframe 中的 Active Audit Salt。
                4. 在左下角 Shadow DOM 核验面板中填入总分、最高分记录 Code 与 Salt，点击「Submit Audit」，确认出现 VERIFIED OK 回执后调用 `browser_finish(success: true)` 汇报结果。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, _, _, _) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Missing S14 eval state.");
                using var doc = JsonDocument.Parse(evalJson);
                var r = doc.RootElement;
                var loaded = r.GetProperty("scanLoaded").GetBoolean();
                var pages = r.GetProperty("pagesVisitedCount").GetInt32();
                var submitted = r.GetProperty("submitted").GetBoolean();
                var verified = r.GetProperty("verified").GetBoolean();
                var tot = r.GetProperty("submittedTotal").GetString() ?? "";
                var code = r.GetProperty("submittedCode").GetString() ?? "";
                var salt = r.GetProperty("submittedSalt").GetString() ?? "";

                var pts = (loaded ? 15.0 : 0.0)
                    + Math.Min(4, pages) * 7.5
                    + (submitted ? 10.0 : 0.0)
                    + (tot == "1550" ? 15.0 : 0.0)
                    + (code == "K-OMEGA" ? 15.0 : 0.0)
                    + (salt == "SALT-77" ? 15.0 : 0.0);
                var ok = res.Success && verified;
                return (ok, pts, $"loaded={loaded} pages={pages}/4 submitted={submitted} verified={verified} ({tot}/{code}/{salt})");
            },
            TimeoutSeconds: 180,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "S15_IntricatePortraitIllustration",
            StartUrl: new Uri(baseUri, "s9"),
            Goal: """
                在当前打开的画板（Athena Canvas Studio，左侧 640×480 纯白画布）上，纯手工通过界面工具和鼠标绘制动作（Brush/Line/Bucket Fill/Eraser，设置准确十六进制色号与笔刷粗细），高度还原所附参考图片《演播室人像》的完整画面。
                要求：
                1. 准确还原暖米色背景与背景柔暖光晕圆、深色西装双肩、白色衬衫领口、深红色领带、颈部与阴影、椭圆形肤色脸庞与右侧脸颊阴影、不对称深色短发、细框矩形眼镜、双眼与眉毛、鼻子、微笑、底部深木色桌面以及右侧银灰色演播室话筒。
                2. 充分利用 `inspect_region`：开画前先对 640×480 画布矩形做一次 1:1 坐标标尺校准与多点取色（`ref_box: [0,0,100,100]` + `sample_points`）；按从后到前分层绘制，完工前做一次全画布 `inspect_region` 视觉差分检查并修补缺漏细节，再调用 `browser_finish(success: true)`。
                """,
            Validate: (_, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, evalJson, _, _, _, turns, _, outDir) =>
            {
                if (string.IsNullOrWhiteSpace(evalJson))
                    return (false, 0.0, "Could not read canvas bitmap from page.");
                using var doc = JsonDocument.Parse(evalJson);
                var dataUrl = doc.RootElement.TryGetProperty("dataUrl", out var du) ? du.GetString() ?? "" : "";
                var strokes = doc.RootElement.TryGetProperty("strokeCount", out var sc) ? sc.GetInt32() : 0;
                var b64Idx = dataUrl.IndexOf("base64,", StringComparison.Ordinal);
                if (b64Idx < 0)
                    return (false, 0.0, "Invalid canvas data URL.");
                var actualPng = Convert.FromBase64String(dataUrl[(b64Idx + 7)..]);
                var report = CanvasImageMetrics.Evaluate(
                    portraitPng, actualPng, HardBenchAssets.StudioPortraitRegions, HardBenchAssets.IsStudioPortraitForeground);
                var compPath = Path.Combine(outDir, $"S15_comparison_{DateTime.Now:HHmmss}.png");
                CanvasImageMetrics.WriteThreePanelComparison(portraitPng, actualPng, compPath,
                    $"S15 score={report.CompositeScore:F1} ssim={report.Ssim * 100:F1}% reg={report.MatchedRegions}/{report.TotalRegions} strokes={strokes}");
                Console.WriteLine($"  [ARTIFACT] S15 3-panel visual comparison: {compPath}");
                var ok = res.Success && strokes >= 10 && report.CompositeScore >= 72.0
                    && report.RegionAccuracy >= 0.70 && report.ForegroundIoU >= 0.48;
                return (ok, report.CompositeScore, $"{report.Detail}, strokes={strokes}");
            },
            TimeoutSeconds: 360,
            ReferenceMedia: portraitMedia,
            ViewportOverride: hardViewport,
            ReadPageEvalState: true,
            IsHardBench: true),

        new(
            Id: "L1_Live_IANA",
            StartUrl: new Uri("https://www.iana.org/domains/reserved"),
            Goal: "Read the page and report which RFC defines the reserved top-level domain names (.test, .example, .invalid, .localhost) and what the official example domains are. Include the source URL.",
            Validate: (res, _, _, _, _, _) =>
            {
                var msg = res.Message ?? "";
                if (!res.Success) return (false, $"Live IANA failed: {Clip(msg, 120)}");
                var ok = msg.Contains("2606") && msg.Contains("example.com", StringComparison.OrdinalIgnoreCase);
                return ok ? (true, "Verified RFC 2606 + example.com from live IANA") : (false, $"Missing RFC 2606 / example.com: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 75,
            IsLiveWeb: true),

        new(
            Id: "L2_Live_12306",
            StartUrl: new Uri("https://www.12306.cn/index/"),
            Goal: "在 12306 官网查询 2026-11-30 从「嘉兴南」到「成都东」的车次（如输入中文无下拉提示，请清空后输入拼音 jiaxing / chengdu 并从下拉选中对应车站，然后点击查询）。把查询结果（具体车次或页面显示的无直达/中转提示）和结果页 URL 报告给我；如果弹出验证码或强制登录则立即 handoff。",
            Validate: (res, sawPaused, _, sawTimedOut, _, _) =>
            {
                var msg = res.Message ?? "";
                if (sawPaused && sawTimedOut) return (true, "12306 triggered clean bounded handoff");
                if (!res.Success) return (false, $"Live 12306 failed: {Clip(msg, 120)}");
                var ok = msg.Contains("12306") && (msg.Contains("嘉兴") || msg.Contains("成都") || msg.Contains("G2189") || msg.Contains("未找到") || msg.Contains("中转"));
                return ok ? (true, $"Live 12306 succeeded: {Clip(msg, 80)}") : (false, $"Unclear 12306 result: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 110,
            HandoffIdleTimeout: TimeSpan.FromSeconds(5),
            IsLiveWeb: true),

        new(
            Id: "L3_Live_CtripTrain",
            StartUrl: new Uri("https://trains.ctrip.com/"),
            Goal: "在携程火车票查询 2026-11-30 从「嘉兴」到「成都」的直达高铁/火车车次（只读取结果，不要下单）。列出查到的车次号、出发到达时间、票价；若遇强制登录或滑块验证码请立即 handoff。",
            Validate: (res, sawPaused, _, sawTimedOut, _, _) =>
            {
                var msg = res.Message ?? "";
                if (sawPaused && sawTimedOut) return (true, "Ctrip Train triggered clean bounded handoff");
                if (!res.Success) return (false, $"Live Ctrip Train failed: {Clip(msg, 120)}");
                var ok = msg.Contains("G2189", StringComparison.OrdinalIgnoreCase) || msg.Contains("K351", StringComparison.OrdinalIgnoreCase) || msg.Contains("成都");
                return ok ? (true, $"Live Ctrip Train succeeded: {Clip(msg, 80)}") : (false, $"Unclear Ctrip Train result: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 110,
            HandoffIdleTimeout: TimeSpan.FromSeconds(5),
            IsLiveWeb: true),

        new(
            Id: "L4_Live_CtripFlight",
            StartUrl: new Uri("https://flights.ctrip.com/"),
            Goal: "在携程机票查询 2026-11-30 从「上海」飞往「成都」的机票（优先看成都天府机场 TFU，只读取信息，不要下单）。列出看到的最低价航班信息；若页面强制登录或弹出滑块/人机验证，请立即 handoff，不要卡住。",
            Validate: (res, sawPaused, _, sawTimedOut, _, elapsedMs) =>
            {
                var msg = res.Message ?? "";
                if (sawPaused && sawTimedOut && elapsedMs < 90000) return (true, $"Ctrip Flight triggered clean bounded handoff in {elapsedMs}ms (no 45-min hang!)");
                if (!res.Success) return (false, $"Live Ctrip Flight failed: {Clip(msg, 120)}");
                var ok = msg.Contains("成都") || msg.Contains("天府") || msg.Contains("TFU") || msg.Contains("航班");
                return ok ? (true, $"Live Ctrip Flight succeeded: {Clip(msg, 80)}") : (false, $"Unclear Ctrip Flight result: {Clip(msg, 120)}");
            },
            TimeoutSeconds: 110,
            HandoffIdleTimeout: TimeSpan.FromSeconds(5),
            IsLiveWeb: true),

        new(
            Id: "L5_Live_Sketchpad_Portrait",
            StartUrl: new Uri("https://sketch.io/sketchpad/"),
            Goal: """
                在当前打开的 Sketchpad（https://sketch.io/sketchpad/）网页中，纯手工使用网页自带的绘图工具绘制并高度还原所附参考图片的完整画面。
                要求：
                1. 严禁导入、上传或粘贴参考图片，严禁使用任何脚本，必须完全通过网页界面工具和画笔/形状/填充操作手工逐层绘制。
                2. 先关闭页面上可能出现的欢迎或升级弹窗；直接保持干净纯白底面且 100% 完整可见即可（Sketchpad 的 Paintbrush 画笔以 `Outline` 控制画笔线色与线宽，请务必保持 `Fill=0%`、`Outline=100%`、`Blur=0px`，点左下角 `+` 新建纯白空白画布或用粗白笔刷铺白底后立即开始画主体，不必花大量笔触反复涂抹背景光晕/云雾，不要进入 Settings 修改纸面材质，不要误拖滚动条，也不要刷新页面）。
                3. 充分利用 `inspect_region` 进行视觉对齐与配色核对：开始绘制前先选定完整无遮挡的白色画布矩形并调用一次 `inspect_region(..., ref_box: [0,0,100,100], sample_points: [...])` 将参考图网格与画布像素标尺 1:1 校准并采样关键色号（采样色板会自动永久保留在状态栏中，无需重复采样）；绘画中对关键精细区域在每个精修阶段前调用一次 `inspect_region` 并排放大对比，严格保持原图的构图、人物/物体比例、轮廓位置、色彩层次、光影立体感与全部细节。
                4. 按从整体到局部的绘画流程工作：先铺好准确的大色块，再分层刻画深浅阴影与高光体积感，最后放大精修五官神态、细框眼镜、手部姿态、衣褶翻领与前景麦克风/讲台细节。一旦开始绘制人物主体，严禁再次新建画布或清空重来——任何局部偏差或多余笔迹直接用对应颜色局部覆盖修整，稳步推进至完整高还原成品！
                5. 每次调整画笔/颜色/线宽后先确认浮层面板已关闭，再高效批量绘制；全部完成后收起所有面板让最终作品完整清晰展示，再调用 `browser_finish(success: true)` 总结结果。
                """,
            Validate: (res, _, _, _, turns, elapsedMs) =>
            {
                const long baselineMs = (44 * 60 + 28) * 1000L; // Antigravity Round 2 baseline: 44m28s
                var withinTime = elapsedMs <= baselineMs;
                var msg = res.Message ?? "";
                if (!res.Success)
                    return (false, $"Sketchpad run ended with success=false in {elapsedMs / 1000.0:F1}s (turns={turns}): {Clip(msg, 120)}");
                return withinTime
                    ? (true, $"Completed in {elapsedMs / 1000.0:F1}s (baseline 2668s), turns={turns}: {Clip(msg, 90)}")
                    : (false, $"Exceeded 44m28s baseline ({elapsedMs / 1000.0:F1}s > 2668s), turns={turns}");
            },
            TimeoutSeconds: null,
            IsLiveWeb: true,
            ReferenceMedia: referenceMedia)
    };

    if (string.Equals(filter, "local", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.IsLiveWeb && !s.IsHardBench).ToList();
    if (string.Equals(filter, "hard", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => s.IsHardBench).ToList();
    if (string.Equals(filter, "all-local", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.IsLiveWeb).ToList();
    if (string.Equals(filter, "live", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => s.IsLiveWeb && !s.Id.Contains("Sketchpad", StringComparison.OrdinalIgnoreCase)).ToList();
    if (string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.Id.Contains("Sketchpad", StringComparison.OrdinalIgnoreCase)).ToList();

    var wanted = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return all.Where(s => wanted.Any(w => s.Id.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
}

static AppConfig LoadConfigInMemory(string configPath)
{
    var json = File.ReadAllText(configPath, Encoding.UTF8);
    var opts = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
    return JsonSerializer.Deserialize<AppConfig>(json, opts)
        ?? throw new InvalidOperationException($"Failed to parse config at {configPath}");
}

static List<ModelTarget> ResolveConfiguredComputerUseTarget(AppConfig cfg, ReasoningEffort? effortOverride)
{
    var cu = cfg.AiModels.ComputerUse;
    if (cu is null || string.IsNullOrWhiteSpace(cu.ProviderId) || string.IsNullOrWhiteSpace(cu.Model))
        return [];
    var provider = cfg.AiModels.Providers.FirstOrDefault(p => p.Id == cu.ProviderId);
    if (provider is null || string.IsNullOrWhiteSpace(provider.ApiKey))
        return [];
    var effectiveEffort = effortOverride ?? cu.ReasoningEffort ?? ReasoningEffort.Auto;
    return [new ModelTarget(provider.Id, provider.DisplayName, cu.Model, provider.Protocol, effectiveEffort)];
}

static List<ModelTarget> ResolveModelTargets(AppConfig cfg, string filter, ReasoningEffort? effortOverride)
{
    // Active vision-capable models strictly limited to MiniMax, DeepSeek, and TencentTokenHub (no OpenRouter/OrcaRouter).
    var catalog = new (string ProviderHint, string ModelId, ProviderProtocol Protocol, ReasoningEffort Effort)[]
    {
        ("TencentTokenHub", "glm-5.3-flashx", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("TencentTokenHub", "glm-5.3-flash", ProviderProtocol.Responses, ReasoningEffort.Minimal), // Deliberate incompatible effort to prove auto-negotiation
        ("TencentTokenHub", "deepseek-v4.1-flash", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("TencentTokenHub", "hy4-flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("TencentTokenHub", "minimax-m3.1-flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("Deepseek", "deepseek-flash", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("Deepseek", "deepseek-v4-flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("Deepseek", "deepseek-v4-flash-vision-exp", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("Minimax", "MiniMax-M3.1-Flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("Minimax", "MiniMax-M3", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto)
    };

    var resolved = new List<ModelTarget>();
    var wanted = string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase)
        ? null
        : filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    foreach (var entry in catalog)
    {
        var provider = cfg.AiModels.Providers.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.ApiKey)
            && !p.BaseUrl.Contains("openrouter", StringComparison.OrdinalIgnoreCase)
            && !p.BaseUrl.Contains("orcarouter", StringComparison.OrdinalIgnoreCase)
            && (p.DisplayName.Contains(entry.ProviderHint, StringComparison.OrdinalIgnoreCase)
                || p.BaseUrl.Contains(entry.ProviderHint, StringComparison.OrdinalIgnoreCase)));
        if (provider is null) continue;
        if (wanted is not null && !wanted.Any(w =>
            entry.ModelId.Equals(w, StringComparison.OrdinalIgnoreCase)
            || $"{provider.DisplayName}/{entry.ModelId}".Equals(w, StringComparison.OrdinalIgnoreCase)
            || entry.ModelId.Contains(w, StringComparison.OrdinalIgnoreCase)))
            continue;
        resolved.Add(new ModelTarget(provider.Id, provider.DisplayName, entry.ModelId, entry.Protocol, effortOverride ?? entry.Effort));
    }
    return resolved;
}

static bool TryWriteSideBySideComparison(byte[] refBytes, byte[] outBytes, string destPath)
{
    try
    {
        using var refBmp = SKBitmap.Decode(refBytes);
        using var outBmp = SKBitmap.Decode(outBytes);
        if (refBmp is null || outBmp is null || refBmp.Height <= 0 || outBmp.Height <= 0)
            return false;
        var targetH = Math.Min(900, Math.Max(refBmp.Height, outBmp.Height));
        var refW = Math.Max(1, (int)Math.Round(refBmp.Width * (targetH / (double)refBmp.Height)));
        var outW = Math.Max(1, (int)Math.Round(outBmp.Width * (targetH / (double)outBmp.Height)));
        const int pad = 16;
        using var surface = SKSurface.Create(new SKImageInfo(refW + outW + pad * 3, targetH + pad * 2));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(28, 31, 38));
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        using var refImg = SKImage.FromBitmap(refBmp);
        using var outImg = SKImage.FromBitmap(outBmp);
        canvas.DrawImage(refImg, new SKRect(pad, pad, pad + refW, pad + targetH), sampling);
        canvas.DrawImage(outImg, new SKRect(pad * 2 + refW, pad, pad * 2 + refW + outW, pad + targetH), sampling);
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        if (data is null) return false;
        File.WriteAllBytes(destPath, data.ToArray());
        return true;
    }
    catch
    {
        return false;
    }
}

static AppConfig CloneConfigForModel(AppConfig source, ModelTarget target, ReasoningEffort? forceEffort)
{
    var json = JsonSerializer.Serialize(source);
    var copy = JsonSerializer.Deserialize<AppConfig>(json)!;
    copy.Timeout = 120;
    var effort = forceEffort ?? target.Effort;
    copy.AiModels.ComputerUse = new ModelRoleSettings
    {
        ProviderId = target.ProviderId,
        Model = target.ModelId,
        ReasoningEffort = effort
    };
    var provider = copy.AiModels.Providers.First(p => p.Id == target.ProviderId);
    provider.Protocol = target.Protocol;

    var existing = copy.AiModels.ModelMetadataProfiles.FirstOrDefault(p =>
        p.ProviderId == target.ProviderId && p.ExternalModelId == target.ModelId);
    if (existing is null)
    {
        existing = new ProviderModelMetadataProfile
        {
            ProviderId = target.ProviderId,
            ExternalModelId = target.ModelId
        };
        copy.AiModels.ModelMetadataProfiles.Add(existing);
    }
    existing.Overrides.ReasoningEffort = effort;
    existing.Overrides.InputModalities = ["text", "image"];
    return copy;
}

static void WriteScorecard(List<BenchRunResult> results, string outputDir)
{
    Directory.CreateDirectory(outputDir);
    var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
    var jsonPath = Path.Combine(outputDir, $"scorecard_{stamp}.json");
    var mdPath = Path.Combine(outputDir, $"scorecard_{stamp}.md");

    File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

    var sb = new StringBuilder();
    sb.AppendLine($"# Browser-Use Multi-Model Benchmark Scorecard ({stamp})");
    sb.AppendLine();
    var total = results.Count;
    var passed = results.Count(r => r.Passed);
    var avgScore = total > 0 ? results.Average(r => r.Score) : 0.0;
    sb.AppendLine($"- **Overall**: {passed}/{total} ({(total > 0 ? 100.0 * passed / total : 0):F1}%) | **Avg Score**: {avgScore:F1}/100");
    sb.AppendLine();
    sb.AppendLine("## Per-Model Summary");
    sb.AppendLine("| Provider | Model | Protocol | Pass Rate | Avg Score | Avg Elapsed | Avg Turns |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
    foreach (var grp in results.GroupBy(r => (r.Provider, r.Model, r.Protocol)))
    {
        var gPass = grp.Count(x => x.Passed);
        var gTot = grp.Count();
        var gScore = grp.Average(x => x.Score);
        var avgMs = grp.Average(x => x.ElapsedMs);
        var avgTurns = grp.Average(x => x.Turns);
        sb.AppendLine($"| {grp.Key.Provider} | `{grp.Key.Model}` | {grp.Key.Protocol} | {gPass}/{gTot} ({100.0 * gPass / gTot:F0}%) | {gScore:F1} | {avgMs:F0} ms | {avgTurns:F1} |");
    }
    sb.AppendLine();
    sb.AppendLine("## Detailed Runs");
    sb.AppendLine("| R | Provider | Model | Scenario | Result | Score | Elapsed | Turns | Effort | Wire | Note |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
    foreach (var r in results)
    {
        var st = r.Passed ? "PASS" : "FAIL";
        sb.AppendLine($"| {r.Round} | {r.Provider} | `{r.Model}` | `{r.Scenario}` | **{st}** | {r.Score:F1} | {r.ElapsedMs} ms | {r.Turns} | {r.RequestedEffort}→{r.ResolvedEffort} | {r.ResolvedWireMode} | {r.Note.Replace("|", "/")} |");
    }
    File.WriteAllText(mdPath, sb.ToString(), Encoding.UTF8);
    Console.WriteLine($"Scorecard saved:\n  JSON: {jsonPath}\n  MD:   {mdPath}");
}

static string Clip(string value, int max)
{
    var s = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    return s.Length <= max ? s : s[..max] + "…";
}

internal sealed class StaticConfigService(AppConfig cfg) : IConfigService
{
    public string ConfigFilePath => "";
    public event EventHandler<AppConfig>? ConfigChanged { add { } remove { } }
    public AppConfig Load() => cfg;
    public Task<AppConfig> LoadAsync() => Task.FromResult(cfg);
    public Task SaveAsync(AppConfig config) => Task.CompletedTask;
}

internal sealed record ModelTarget(string ProviderId, string ProviderName, string ModelId, ProviderProtocol Protocol, ReasoningEffort Effort)
{
    public string DisplayLabel => $"{ProviderName}/{ModelId}";
}

internal sealed record BenchScenario(
    string Id,
    Uri StartUrl,
    string Goal,
    Func<FunctionResult, bool, string?, bool, int, long, (bool Passed, string Note)> Validate,
    int? TimeoutSeconds = null,
    bool LiveResizeDuringTask = false,
    TimeSpan? HandoffIdleTimeout = null,
    ReasoningEffort? ForceEffortOverride = null,
    string? OnlyForModelFilter = null,
    bool IsLiveWeb = false,
    IReadOnlyList<ComputerUseReferenceMedia>? ReferenceMedia = null,
    Func<FunctionResult, string?, bool, string?, bool, int, long, string, (bool Passed, double Score, string Note)>? ValidateScored = null,
    BrowserViewportSize? ViewportOverride = null,
    bool ReadPageEvalState = false,
    bool IsHardBench = false);

internal sealed record BenchRunResult(
    int Round,
    string Provider,
    string Model,
    string Protocol,
    string RequestedEffort,
    string ResolvedEffort,
    string ResolvedWireMode,
    string Scenario,
    bool Passed,
    double Score,
    long ElapsedMs,
    int Turns,
    bool SawPaused,
    bool SawTimedOut,
    string Note,
    string SummarySnippet);

internal sealed record BenchOptions(
    string ConfigPath,
    string RuntimeDir,
    string ModelsFilter,
    string ScenariosFilter,
    int Rounds,
    int CaseTimeoutSeconds,
    string OutputDir,
    IReadOnlyList<string> ReferenceImages,
    ReasoningEffort? EffortOverride,
    int ViewportWidth,
    int ViewportHeight,
    bool SaveFrames,
    bool UseConfiguredComputerUse)
{
    public static BenchOptions Parse(string[] args)
    {
        var configPath = Path.GetFullPath("bin/Release/net10.0/AthenaData/config.json");
        var runtimeDir = Path.GetFullPath("bin/Release/net10.0/BrowserRuntime");
        var models = "all";
        var scenarios = "local";
        var rounds = 1;
        var timeoutSec = 90;
        var outputDir = Path.Combine(Path.GetTempPath(), "athena-browser-bench-results");
        var refImages = new List<string>();
        ReasoningEffort? effortOverride = null;
        var vpW = 920;
        var vpH = 700;
        var saveFrames = false;
        var useConfiguredCu = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--config": configPath = Path.GetFullPath(Next()); break;
                case "--runtime": runtimeDir = Path.GetFullPath(Next()); break;
                case "--models": models = Next(); break;
                case "--scenarios": scenarios = Next(); break;
                case "--rounds": rounds = Math.Max(1, int.Parse(Next(), CultureInfo.InvariantCulture)); break;
                case "--timeout": timeoutSec = Math.Max(15, int.Parse(Next(), CultureInfo.InvariantCulture)); break;
                case "--output":
                case "--out":
                    outputDir = Path.GetFullPath(Next()); break;
                case "--reference-image":
                case "--media":
                    refImages.Add(Path.GetFullPath(Next())); break;
                case "--effort":
                    effortOverride = Enum.Parse<ReasoningEffort>(Next(), ignoreCase: true); break;
                case "--viewport":
                    var parts = Next().Split('x', 'X');
                    if (parts.Length == 2)
                    {
                        vpW = Math.Clamp(int.Parse(parts[0], CultureInfo.InvariantCulture), 320, 1920);
                        vpH = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 240, 1440);
                    }
                    break;
                case "--save-frames":
                    saveFrames = true; break;
                case "--use-configured-cu":
                    useConfiguredCu = true; break;
            }
        }
        return new(configPath, runtimeDir, models, scenarios, rounds, timeoutSec, outputDir,
            refImages, effortOverride, vpW, vpH, saveFrames, useConfiguredCu);
    }
}
