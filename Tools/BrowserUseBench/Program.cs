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
    var targets = ResolveModelTargets(appConfig, opts.ModelsFilter);
    if (targets.Count == 0)
    {
        Console.Error.WriteLine("No matching configured models found in config.json.");
        return 2;
    }

    await using var site = new BenchmarkSiteServer();
    var profileRoot = Path.Combine(Path.GetTempPath(), $"athena-browser-bench-{Guid.NewGuid():N}");
    Directory.CreateDirectory(profileRoot);

    var scenarios = BuildScenarios(site.BaseUri, opts.ScenariosFilter);
    var results = new List<BenchRunResult>();

    Console.WriteLine($"=== Athena Browser-Use Continuous Benchmark ===");
    Console.WriteLine($"Models ({targets.Count}): {string.Join(", ", targets.Select(t => t.DisplayLabel))}");
    Console.WriteLine($"Scenarios ({scenarios.Count}): {string.Join(", ", scenarios.Select(s => s.Id))}");
    Console.WriteLine($"Rounds: {opts.Rounds} | Local site: {site.BaseUri}");
    Console.WriteLine();

    var browserConfig = new StaticConfigService(appConfig);
    await using var browser = new EmbeddedBrowser(opts.RuntimeDir, profileRoot, browserConfig);
    browser.SetPreferredViewport(new BrowserViewportSize(920, 700, 1.0));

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

                    var result = await RunSingleCaseAsync(browser, appConfig, probes, modelTarget, scenario, round, opts.CaseTimeoutSeconds);
                    results.Add(result);
                    var badge = result.Passed ? "PASS" : "FAIL";
                    Console.WriteLine(
                        $"[{badge}] R{round} | {modelTarget.DisplayLabel,-36} | {scenario.Id,-26} | {result.ElapsedMs,6}ms | turns={result.Turns,2} | eff={result.RequestedEffort}->{result.ResolvedEffort} | wire={result.ResolvedWireMode} | {result.Note}");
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
    Console.WriteLine();
    Console.WriteLine($"=== SUMMARY: {passedCount}/{results.Count} passed ({rate:F1}%) ===");
    return passedCount == results.Count ? 0 : 1;
}

static async Task<BenchRunResult> RunSingleCaseAsync(
    EmbeddedBrowser browser,
    AppConfig baseConfig,
    ModelRoleProbeService probes,
    ModelTarget target,
    BenchScenario scenario,
    int round,
    int defaultTimeoutSec)
{
    var sw = Stopwatch.StartNew();
    var turns = 0;
    var sawPaused = false;
    string? pausedDetail = null;
    var sawTimedOut = false;

    // Build an isolated in-memory AppConfig clone with this model selected for ComputerUse
    var runConfig = CloneConfigForModel(baseConfig, target, scenario.ForceEffortOverride);
    var cfgSvc = new StaticConfigService(runConfig);

    await using var service = new ComputerUseService(cfgSvc, Log.Logger, browser, probes);
    service.ProgressChanged += progress =>
    {
        if (progress.Phase == ComputerUsePhase.Thinking) Interlocked.Increment(ref turns);
        if (progress.Phase == ComputerUsePhase.Paused) { sawPaused = true; pausedDetail = progress.Detail; }
        if (progress.Phase == ComputerUsePhase.TimedOut) sawTimedOut = true;
    };

    var roleReq = probes.Resolve(runConfig, AiModelRole.ComputerUse);
    var planner = new BrowserUsePlanner(
        roleReq,
        scenario.Goal,
        transport: null,
        actionRetryCount: 2,
        onStructuredOutputRejected: () => probes.MarkStructuredOutputUnsupported(roleReq),
        onEffortResolved: working => probes.RecordWorkingEffort(roleReq, working));

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(scenario.TimeoutSeconds ?? defaultTimeoutSec));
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
            browserTimeLimit: TimeSpan.FromSeconds(scenario.TimeoutSeconds ?? defaultTimeoutSec),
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
        // Reset viewport and close leftover task tabs cleanly between scenarios
        browser.SetPreferredViewport(new BrowserViewportSize(920, 700, 1.0));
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
    var (passed, note) = scenario.Validate(fnResult, sawPaused, pausedDetail, sawTimedOut, turns, sw.ElapsedMilliseconds);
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
        ElapsedMs: sw.ElapsedMilliseconds,
        Turns: turns,
        SawPaused: sawPaused,
        SawTimedOut: sawTimedOut,
        Note: note,
        SummarySnippet: Clip(fnResult.Message ?? "", 260));
}

static List<BenchScenario> BuildScenarios(Uri baseUri, string filter)
{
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
            IsLiveWeb: true)
    };

    if (string.Equals(filter, "local", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.IsLiveWeb).ToList();
    if (string.Equals(filter, "live", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => s.IsLiveWeb).ToList();
    if (string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
        return all;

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

static List<ModelTarget> ResolveModelTargets(AppConfig cfg, string filter)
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
        resolved.Add(new ModelTarget(provider.Id, provider.DisplayName, entry.ModelId, entry.Protocol, entry.Effort));
    }
    return resolved;
}

static AppConfig CloneConfigForModel(AppConfig source, ModelTarget target, ReasoningEffort? forceEffort)
{
    var json = JsonSerializer.Serialize(source);
    var copy = JsonSerializer.Deserialize<AppConfig>(json)!;
    copy.Timeout = 60;
    copy.AiModels.ComputerUse = new ModelRoleSettings { ProviderId = target.ProviderId, Model = target.ModelId };
    var provider = copy.AiModels.Providers.First(p => p.Id == target.ProviderId);
    provider.Protocol = target.Protocol;

    var effort = forceEffort ?? target.Effort;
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
    sb.AppendLine($"- **Overall**: {passed}/{total} ({(total > 0 ? 100.0 * passed / total : 0):F1}%)");
    sb.AppendLine();
    sb.AppendLine("## Per-Model Summary");
    sb.AppendLine("| Provider | Model | Protocol | Pass Rate | Avg Elapsed | Avg Turns |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
    foreach (var grp in results.GroupBy(r => (r.Provider, r.Model, r.Protocol)))
    {
        var gPass = grp.Count(x => x.Passed);
        var gTot = grp.Count();
        var avgMs = grp.Average(x => x.ElapsedMs);
        var avgTurns = grp.Average(x => x.Turns);
        sb.AppendLine($"| {grp.Key.Provider} | `{grp.Key.Model}` | {grp.Key.Protocol} | {gPass}/{gTot} ({100.0 * gPass / gTot:F0}%) | {avgMs:F0} ms | {avgTurns:F1} |");
    }
    sb.AppendLine();
    sb.AppendLine("## Detailed Runs");
    sb.AppendLine("| R | Provider | Model | Scenario | Result | Elapsed | Turns | Effort | Wire | Note |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
    foreach (var r in results)
    {
        var st = r.Passed ? "PASS" : "FAIL";
        sb.AppendLine($"| {r.Round} | {r.Provider} | `{r.Model}` | `{r.Scenario}` | **{st}** | {r.ElapsedMs} ms | {r.Turns} | {r.RequestedEffort}→{r.ResolvedEffort} | {r.ResolvedWireMode} | {r.Note.Replace("|", "/")} |");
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
    bool IsLiveWeb = false);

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
    string OutputDir)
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
            }
        }
        return new(configPath, runtimeDir, models, scenarios, rounds, timeoutSec, outputDir);
    }
}
