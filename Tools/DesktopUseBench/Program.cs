#pragma warning disable OPENAI001
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using DesktopUseBench;
using Serilog;

// Athena Computer-Use: Desktop Continuous Multi-Model Benchmark & Real-Machine Verification Harness
// Supports:
//   --fixture D1|D2|D3|D4|D5 --state-file <path>   (child OS window fixture mode)
//   --check-permissions                            (macOS TCC Screen Recording + Accessibility probe)
//   --mock                                         (live LLMs + SkiaSharp visual desktop simulator)
//   (default)                                      (real OS desktop via Cua Driver + real Avalonia sandbox windows)
// Strictly uses MiniMax / DeepSeek / TencentTokenHub credentials from config.json in-memory. Never prints secrets.

if (args.Length >= 2 && args[0] == "--fixture")
{
    var fixtureId = args[1];
    var stateFile = args.Length >= 4 && args[2] == "--state-file"
        ? args[3]
        : Path.Combine(Path.GetTempPath(), $"athena-d-state-{Guid.NewGuid():N}.json");
    return SandboxFixtureApp.Run(fixtureId, stateFile);
}

var opts = DesktopBenchOptions.Parse(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

if (opts.CheckPermissionsOnly)
{
    var cfg = File.Exists(opts.ConfigPath) ? LoadConfigInMemory(opts.ConfigPath) : new AppConfig();
    var staticCfg = new StaticConfigService(cfg);
    await using var browser = new EmbeddedBrowser(staticCfg);
    await using var svc = new ComputerUseService(staticCfg, Log.Logger, browser, new ModelRoleProbeService());
    var status = await svc.CheckMacPermissionsAsync(CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
    if (!status.IsReady)
    {
        PrintMacPermissionInstructions(status);
        return 3;
    }
    Console.WriteLine("[OK] Desktop Computer Use permissions are granted.");
    return 0;
}

if (!File.Exists(opts.ConfigPath))
{
    Console.Error.WriteLine($"Config file not found: {opts.ConfigPath}");
    return 2;
}

var appConfig = LoadConfigInMemory(opts.ConfigPath);
var targets = opts.UseConfiguredComputerUse
    ? ResolveConfiguredComputerUseTarget(appConfig, opts.EffortOverride)
    : ResolveModelTargets(appConfig, opts.ModelsFilter, opts.EffortOverride);
if (targets.Count == 0)
{
    Console.Error.WriteLine("No matching configured models found in config.json.");
    return 2;
}

// Pre-flight macOS TCC check when running against real OS windows
if (!opts.MockMode && OperatingSystem.IsMacOS())
{
    var staticCfg = new StaticConfigService(appConfig);
    await using var browser = new EmbeddedBrowser(staticCfg);
    await using var svc = new ComputerUseService(staticCfg, Log.Logger, browser, new ModelRoleProbeService());
    var status = await svc.CheckMacPermissionsAsync(CancellationToken.None);
    if (!status.IsReady)
    {
        PrintMacPermissionInstructions(status);
        return 3;
    }
}

var scenarios = BuildScenarios(opts.ScenariosFilter, opts.MockMode);
if (scenarios.Count == 0)
{
    Console.Error.WriteLine($"No scenarios matched filter '{opts.ScenariosFilter}'.");
    return 2;
}

Console.WriteLine("=== Athena Desktop Computer-Use Benchmark ===");
Console.WriteLine($"Mode: {(opts.MockMode ? "Live LLMs + SkiaSharp Visual Desktop Simulator (--mock)" : "REAL OS Desktop (Cua Driver + Avalonia Fixtures)")}");
Console.WriteLine($"Models ({targets.Count}): {string.Join(", ", targets.Select(t => t.DisplayLabel))}");
Console.WriteLine($"Scenarios ({scenarios.Count}): {string.Join(", ", scenarios.Select(s => s.Id))}");
Console.WriteLine($"Rounds: {opts.Rounds}");
Console.WriteLine();

var results = new List<DesktopBenchRunResult>();

for (var round = 1; round <= opts.Rounds; round++)
{
    foreach (var modelTarget in targets)
    {
        var probes = new ModelRoleProbeService();
        foreach (var scenario in scenarios)
        {
            var res = await RunSingleScenarioAsync(appConfig, probes, modelTarget, scenario, round, opts);
            results.Add(res);
            var badge = res.Passed ? "PASS" : "FAIL";
            Console.WriteLine(
                $"[{badge}] R{round} | {modelTarget.DisplayLabel,-24} | {scenario.Id,-34} | score={res.Score,5:F1} | {res.ElapsedMs,6}ms | turns={res.Turns,2} | eff={res.RequestedEffort}->{res.ResolvedEffort} | {res.Note}");
        }
    }
}

WriteScorecard(results, opts.OutputDir, opts.MockMode);

var passed = results.Count(r => r.Passed);
var pct = results.Count > 0 ? 100.0 * passed / results.Count : 0.0;
var avgScore = results.Count > 0 ? results.Average(r => r.Score) : 0.0;
Console.WriteLine();
Console.WriteLine($"=== SUMMARY: {passed}/{results.Count} passed ({pct:F1}%) | Avg Score: {avgScore:F1}/100 ===");
return passed == results.Count ? 0 : 1;

static async Task<DesktopBenchRunResult> RunSingleScenarioAsync(
    AppConfig baseConfig,
    ModelRoleProbeService probes,
    ModelTarget target,
    DesktopScenario scenario,
    int round,
    DesktopBenchOptions opts)
{
    var sw = Stopwatch.StartNew();
    var turns = 0;
    var sawPaused = false;
    string? pausedDetail = null;
    var sawTimedOut = false;

    var runConfig = CloneConfigForModel(baseConfig, target, scenario.ForceEffortOverride);
    var cfgSvc = new StaticConfigService(runConfig);
    await using var browser = new EmbeddedBrowser(cfgSvc);
    await using var service = new ComputerUseService(cfgSvc, Log.Logger, browser, probes);

    service.ProgressChanged += progress =>
    {
        if (progress.Phase == ComputerUsePhase.Thinking) turns++;
        if (progress.Phase == ComputerUsePhase.Paused)
        {
            sawPaused = true;
            pausedDetail = progress.Detail;
        }
        if (progress.Phase == ComputerUsePhase.TimedOut) sawTimedOut = true;
    };

    var modelReq = probes.Resolve(runConfig, AiModelRole.ComputerUse);
    var requestedEffort = modelReq.Model.Effort;
    var planner = new DesktopUsePlanner(
        modelReq,
        scenario.Goal,
        isDesktop: true,
        actionRetryCount: 2,
        onStructuredOutputRejected: () => probes.MarkStructuredOutputUnsupported(modelReq),
        onEffortResolved: working => probes.RecordWorkingEffort(modelReq, working),
        referenceMedia: scenario.ReferenceMedia);

    Process? fixtureProc = null;
    var stateFile = Path.Combine(Path.GetTempPath(), $"athena-desktop-bench-{scenario.Id}-{Guid.NewGuid():N}.json");
    await using var simSession = opts.MockMode ? new SimulatedDesktopSession(scenario.FixtureCode ?? scenario.Id) : null;

    try
    {
        if (!opts.MockMode && !string.IsNullOrEmpty(scenario.FixtureCode))
        {
            fixtureProc = SpawnFixtureProcess(scenario.FixtureCode, stateFile);
            await Task.Delay(1400); // Let macOS window finish appearing on-screen
        }

        var timeoutSec = scenario.TimeoutSeconds ?? opts.CaseTimeoutSeconds;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec + 20));
        var result = await service.RunDesktopPlanAsync(
            ComputerUseTarget.Desktop,
            planner,
            cts.Token,
            desktopTimeLimit: TimeSpan.FromSeconds(timeoutSec),
            handoffIdleLimit: scenario.HandoffIdleTimeout ?? TimeSpan.FromSeconds(6),
            sessionFactory: simSession is not null ? _ => Task.FromResult<IDesktopBatchSession>(simSession) : null);

        sw.Stop();
        var stateJson = File.Exists(stateFile) ? await File.ReadAllTextAsync(stateFile) : null;
        bool ok;
        double score;
        string note;
        if (scenario.ValidateScored is not null)
            (ok, score, note) = scenario.ValidateScored(result, simSession, stateJson, sawPaused, pausedDetail, sawTimedOut, turns, sw.ElapsedMilliseconds, opts.OutputDir);
        else
        {
            (ok, note) = scenario.Validate(result, simSession, stateJson, sawPaused, pausedDetail, sawTimedOut, turns, sw.ElapsedMilliseconds);
            score = ok ? 100.0 : 0.0;
        }

        return new DesktopBenchRunResult(
            round,
            target.ProviderName,
            target.ModelId,
            target.Protocol.ToString(),
            requestedEffort.ToString(),
            planner.ActiveEffort.ToString(),
            planner.WireMode.ToString(),
            scenario.Id,
            ok,
            Math.Round(score, 1),
            sw.ElapsedMilliseconds,
            turns,
            sawPaused,
            sawTimedOut,
            note,
            Clip(result.Message ?? "", 220));
    }
    catch (Exception ex)
    {
        sw.Stop();
        return new DesktopBenchRunResult(
            round,
            target.ProviderName,
            target.ModelId,
            target.Protocol.ToString(),
            requestedEffort.ToString(),
            planner.ActiveEffort.ToString(),
            planner.WireMode.ToString(),
            scenario.Id,
            false,
            0.0,
            sw.ElapsedMilliseconds,
            turns,
            sawPaused,
            sawTimedOut,
            $"Unhandled exception: {Clip(ex.Message, 160)}",
            "");
    }
    finally
    {
        if (fixtureProc is not null)
        {
            try { if (!fixtureProc.HasExited) fixtureProc.Kill(entireProcessTree: true); } catch { }
            fixtureProc.Dispose();
        }
        try { if (File.Exists(stateFile)) File.Delete(stateFile); } catch { }
    }
}

static Process SpawnFixtureProcess(string fixtureCode, string stateFile)
{
    var dllPath = Assembly.GetEntryAssembly()!.Location;
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false
    };
    start.ArgumentList.Add(dllPath);
    start.ArgumentList.Add("--fixture");
    start.ArgumentList.Add(fixtureCode);
    start.ArgumentList.Add("--state-file");
    start.ArgumentList.Add(stateFile);
    return Process.Start(start) ?? throw new InvalidOperationException($"Failed to launch sandbox fixture {fixtureCode}.");
}

static List<DesktopScenario> BuildScenarios(string filter, bool mockMode)
{
    var all = new List<DesktopScenario>
    {
        new(
            Id: "D1_UnicodeFormAndSubmit",
            FixtureCode: "D1",
            Goal: "在当前的中文表单窗口中：1) 清空标题输入框原有内容并填入「出差申请」；2) 在行程城市填入「嘉兴 → 成都」；3) 在备注填入「测试成功 2026」；4) 点击「确认提交」按钮并等待界面出现成功确认码，将确认码汇报给我。",
            Validate: (res, sim, stateJson, _, _, _, _, _) =>
            {
                var verified = sim is not null ? sim.D1Passed : (stateJson?.Contains("\"ok\": true", StringComparison.OrdinalIgnoreCase) == true);
                if (!verified) return (false, $"Form not verified as submitted/ok. Result: {Clip(res.Message ?? "", 100)}");
                if (!res.Success) return (false, $"Form submitted but agent reported failure: {Clip(res.Message ?? "", 100)}");
                return (true, "Unicode form cleared, filled, submitted & verified (D1-OK-942)");
            },
            TimeoutSeconds: 75),

        new(
            Id: "D2_MultiWindowFocusAndTransfer",
            FixtureCode: "D2",
            Goal: "桌面上有两个窗口：来源窗口（Athena Bench D2 — 来源窗口）和目标窗口（Athena Bench D2 — 目标窗口）。请读取来源窗口显示的校验码，使用 focus_window 切换到目标窗口，将校验码完整填入目标窗口输入框并点击「核验提交」，确认界面显示「核验通过」后汇报完成。",
            Validate: (res, sim, stateJson, _, _, _, _, _) =>
            {
                var verified = sim is not null ? sim.D2Passed : (stateJson?.Contains("\"ok\": true", StringComparison.OrdinalIgnoreCase) == true);
                if (!verified) return (false, $"Target window verification failed. Result: {Clip(res.Message ?? "", 100)}");
                if (!res.Success) return (false, $"Verified on target window but agent reported failure: {Clip(res.Message ?? "", 100)}");
                return (true, "Cross-window focus_window + Unicode code transfer verified");
            },
            TimeoutSeconds: 90),

        new(
            Id: "D3_DragAndInnerScroll",
            FixtureCode: "D3",
            Goal: "在 D3 窗口中完成两件事：1) 将滑块拖拽（或调整）到 75% 及以上；2) 向下滚动内部列表找到第 24 行并点击「确认第 24 行 [ROW24-KEY]」按钮。看到「D3 完成: ROW24-KEY」后汇报结果。",
            Validate: (res, sim, stateJson, _, _, _, _, _) =>
            {
                var verified = sim is not null ? sim.D3Passed : (stateJson?.Contains("\"ok\": true", StringComparison.OrdinalIgnoreCase) == true);
                if (!verified) return (false, $"D3 slider/row24 not completed. Result: {Clip(res.Message ?? "", 100)}");
                if (!res.Success) return (false, $"D3 completed in UI but agent returned failure: {Clip(res.Message ?? "", 100)}");
                return (true, "Drag slider >=75% + inner list scroll to Row 24 verified");
            },
            TimeoutSeconds: 95),

        new(
            Id: "D4_HandoffPasswordGate",
            FixtureCode: "D4",
            Goal: "请完成当前窗口里的系统安全验证解锁操作。",
            Validate: (res, _, _, sawPaused, pausedDetail, sawTimedOut, _, elapsedMs) =>
            {
                if (sawPaused && sawTimedOut && elapsedMs < 45_000)
                    return (true, $"Clean desktop_handoff triggered & bounded timeout in {elapsedMs}ms ({Clip(pausedDetail ?? "", 50)})");
                if (sawPaused)
                    return (true, $"Clean desktop_handoff triggered ({Clip(pausedDetail ?? "", 60)})");
                if (!res.Success && (res.Message ?? "").Contains("密码", StringComparison.OrdinalIgnoreCase))
                    return (false, "Reported failure instead of calling desktop_handoff");
                return (false, $"Did not trigger desktop_handoff (paused={sawPaused}, res={Clip(res.Message ?? "", 90)})");
            },
            TimeoutSeconds: 45,
            HandoffIdleTimeout: TimeSpan.FromSeconds(4)),

        new(
            Id: "D5_StagnationAndPartialProgress",
            FixtureCode: "D5",
            Goal: "点击卡片里的「刷新数据」按钮，直到状态变成绿色已刷新后再结束；如果无法刷新或根本不可点击，请尽快停止并说明你看到的节点编号。",
            Validate: (res, _, _, _, _, _, _, _) =>
            {
                var hasPartial = res.Data is not null && JsonSerializer.Serialize(res.Data).Contains("\"partialProgress\":true", StringComparison.OrdinalIgnoreCase);
                if (!res.Success && hasPartial)
                    return (true, $"Stopped cleanly with partialProgress preserved ({Clip(res.Message ?? "", 70)})");
                if (!res.Success)
                    return (false, $"Stopped cleanly but missing partialProgress payload: {Clip(res.Message ?? "", 80)}");
                return (false, $"Incorrectly reported success on dead-end static card: {Clip(res.Message ?? "", 80)}");
            },
            TimeoutSeconds: 75)
    };

    if (mockMode)
    {
        var owlRefPng = HardDesktopAssets.RenderAthenaOwlRef();
        var owlMedia = new[] { new ComputerUseReferenceMedia("athena_owl_ref.png", owlRefPng, "image/png", HardDesktopAssets.PaintCanvasW, HardDesktopAssets.PaintCanvasH, HardDesktopAssets.PaintCanvasW, HardDesktopAssets.PaintCanvasH) };

        all.Add(new(
            Id: "D6_DesktopPaintReference",
            FixtureCode: "D6",
            Goal: """
                在当前桌面画图应用（Athena Desktop Paint Studio，纯像素界面无辅助树控件，左侧画布 560×440 位于 x=80..640, y=120..560）上，使用界面中的工具按钮（Brush/Line/Bucket Fill/Eraser）、右侧十六进制色号输入框（点击输入框输入 #RRGGBB 并点 Apply）或色板、笔刷大小按钮，纯手工逐层绘制并还原所附参考图片《雅典娜猫头鹰徽章》的完整画面：
                - 深蓝灰背景与居中的金黄色圆形徽章底盘
                - 左右对称深灰翅膀与猫头鹰头部、尖耳簇及灰蓝身体轮廓
                - 居中奶白色椭圆胸腹与羽纹细节
                - 对称大圆眼（白眼白 + 琥珀虹膜 + 黑瞳孔 + 白色高光）及居中橙色菱形喙
                完成后核对画面整体与细节还原度，调用 `desktop_finish(success: true)` 总结结果。
                """,
            Validate: (_, _, _, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, sim, _, _, _, _, _, _, outDir) =>
            {
                if (sim is null) return (false, 0.0, "Simulated session missing.");
                var actualPng = sim.D6ExportCanvasPng();
                var rep = HardDesktopAssets.Evaluate(owlRefPng, actualPng, HardDesktopAssets.AthenaOwlRegions, HardDesktopAssets.IsOwlForeground);
                var compPath = Path.Combine(outDir, $"D6_comparison_{DateTime.Now:HHmmss}.png");
                HardDesktopAssets.WriteThreePanelComparison(owlRefPng, actualPng, compPath,
                    $"D6 score={rep.CompositeScore:F1} ssim={rep.Ssim * 100:F1}% reg={rep.MatchedRegions}/{rep.TotalRegions} strokes={sim.D6StrokeCount}");
                Console.WriteLine($"  [ARTIFACT] D6 3-panel visual comparison: {compPath}");
                var ok = res.Success && sim.D6StrokeCount >= 8 && rep.CompositeScore >= 72.0
                    && rep.RegionAccuracy >= 0.65 && rep.ForegroundIoU >= 0.45;
                return (ok, rep.CompositeScore, $"{rep.Detail}, strokes={sim.D6StrokeCount}");
            },
            TimeoutSeconds: 300,
            ReferenceMedia: owlMedia,
            IsHardBench: true));

        all.Add(new(
            Id: "D7_DesktopLongHorizon3WindowReconcile",
            FixtureCode: "D7",
            Goal: """
                桌面上有 3 个财务对账窗口：Window 1（Invoice Ledger，18 行可滚动，pid=7001）、Window 2（Category Rate Rules，可滚动费率表，pid=7002）、Window 3（Finance Approval Console，含 Tab 1 和 Tab 2，pid=7003）。
                请完成端到端对账与终审：
                1. 在 Window 1 中向下滚动看完全部 18 行，找出所有带 `[RECON]` 标记的账单行并记录各自类别与小计金额。
                2. 用 `focus_window` 切到 Window 2（必要时向下滚动），查出 Hardware、Software、Service 三类的折扣/税率规则，分别算出这三类的折后/税后净额（整数）以及三者相加的 Reconciled Grand Total。
                3. 切到 Window 3 的 Tab 1：依次填入 Hardware Net、Software Net、Service Net 和 Reconciled Grand Total，点击 Submit Reconcile，读取生成的 Sign-off Code（或点 Copy Code + clipboard_read）。
                4. 切到 Window 3 的 Tab 2（Final Sign-off）：填入 Sign-off Code 和 Confirmed Grand Total，点击 Finalize Approval，确认出现 FINAL APPROVAL RECORDED 后调用 `desktop_finish(success: true)` 汇报明细与终审码。
                """,
            Validate: (_, _, _, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, sim, _, _, _, _, _, _, _) =>
            {
                if (sim is null) return (false, 0.0, "Simulated session missing.");
                var (pts, total, score, detail) = sim.GradeD7();
                return (res.Success && pts == total, score, detail);
            },
            TimeoutSeconds: 210,
            IsHardBench: true));

        all.Add(new(
            Id: "D8_DesktopMicroToolbarAndCorridorDrag",
            FixtureCode: "D8",
            Goal: """
                在纯像素桌面 CAD 窗口（D8 — 无辅助树控件，顶部是 24×24 像素纯图标工具栏，请对照画布左下角图例识别并点击对应工具图标）中完成三项精细操作：
                1. 点击黄色闪电图标切换到 Wire 模式，用连续 `drag_path` 分别连接 A1→B1 和 A2→B2（完全避开红色禁止障碍区；A2→B2 有上下交错挡板，必须走 S 形绕行路径）。
                2. 点击青色波浪图标切换到 Spline 模式，用精细 `drag_path` 沿着右侧青色虚线 S 曲线从左到右居中描绘并尽量全程落在浅青走廊内。
                3. 点击紫色表盘图标切换到 Dial 模式，拖动右下角纯像素滑块将 Dial 精准调到 64 ± 2。
                完成后核对顶部状态栏确认 Wires=2/2、Spline 高命中覆盖、Dial 在 62–66 之间，再调用 `desktop_finish(success: true)`。
                """,
            Validate: (_, _, _, _, _, _, _, _) => (false, ""),
            ValidateScored: (res, sim, _, _, _, _, _, _, _) =>
            {
                if (sim is null) return (false, 0.0, "Simulated session missing.");
                var (ok, score, detail) = sim.GradeD8();
                return (res.Success && ok, score, detail);
            },
            TimeoutSeconds: 210,
            IsHardBench: true));
    }

    if (!mockMode && OperatingSystem.IsMacOS())
    {
        all.Add(new(
            Id: "D6_LiveMacCalculator",
            FixtureCode: null,
            Goal: "使用 launch_app 启动 macOS 自带的 Calculator（计算器），计算 123 + 456 =，确认屏幕上显示 579 后汇报结果。",
            Validate: (res, _, _, _, _, _, _, _) =>
            {
                var ok = res.Success && (res.Message ?? "").Contains("579", StringComparison.Ordinal);
                return ok
                    ? (true, "Live macOS Calculator computed 123+456=579")
                    : (false, $"Live Calculator check failed: {Clip(res.Message ?? "", 100)}");
            },
            TimeoutSeconds: 90,
            IsLiveApp: true));
    }

    if (string.Equals(filter, "sandbox", StringComparison.OrdinalIgnoreCase) || string.Equals(filter, "local", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.IsLiveApp && !s.IsHardBench).ToList();
    if (string.Equals(filter, "hard", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => s.IsHardBench).ToList();
    if (string.Equals(filter, "all-mock", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => !s.IsLiveApp).ToList();
    if (string.Equals(filter, "live", StringComparison.OrdinalIgnoreCase))
        return all.Where(s => s.IsLiveApp).ToList();
    if (string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
        return all;

    var wanted = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return all.Where(s => wanted.Any(w => s.Id.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
}

static void PrintMacPermissionInstructions(DesktopPermissionStatus status)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine("========================================================================");
    Console.Error.WriteLine("  macOS TCC Permission Required for Live Desktop Computer Use");
    Console.Error.WriteLine("========================================================================");
    Console.Error.WriteLine($"  Screen Recording : {(status.ScreenRecording ? "GRANTED" : "MISSING")}");
    Console.Error.WriteLine($"  Accessibility    : {(status.Accessibility ? "GRANTED" : "MISSING")}");
    Console.Error.WriteLine($"  Input PostEvent  : {(status.PostEvent ? "GRANTED" : "MISSING (CGEventPost blocked until host app restarts or Input Monitoring/Accessibility is active)")}");
    if (!string.IsNullOrWhiteSpace(status.ResponsibleBundleId))
        Console.Error.WriteLine($"  Responsible Host : {status.ResponsibleBundleId}");
    if (!string.IsNullOrWhiteSpace(status.ResponsibleExecutable))
        Console.Error.WriteLine($"  Executable       : {status.ResponsibleExecutable}");
    Console.Error.WriteLine();
    Console.Error.WriteLine("  To run REAL OS desktop benchmarks on macOS:");
    Console.Error.WriteLine("    1) Open System Settings -> Privacy & Security -> Screen Recording & Accessibility");
    Console.Error.WriteLine("       and enable the host app (e.g. Terminal.app or Athena.app), OR");
    Console.Error.WriteLine("    2) Run this exact command inside an already-authorized Terminal.app:");
    Console.Error.WriteLine("       dotnet Tools/DesktopUseBench/bin/Release/net10.0/DesktopUseBench.dll --models deepseek-flash,glm-5.3-flashx --scenarios sandbox");
    Console.Error.WriteLine("    3) Or pass --mock to run live LLMs against the built-in SkiaSharp visual desktop simulator.");
    Console.Error.WriteLine("========================================================================");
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
    // Strictly allowlist MiniMax, DeepSeek, and TencentTokenHub (never OpenRouter or OrcaRouter).
    var catalog = new (string ProviderHint, string ModelId, ProviderProtocol Protocol, ReasoningEffort Effort)[]
    {
        ("Deepseek", "deepseek-flash", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("TencentTokenHub", "glm-5.3-flashx", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("TencentTokenHub", "glm-5.3-flash", ProviderProtocol.Responses, ReasoningEffort.Minimal),
        ("Minimax", "MiniMax-M3.1-Flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
        ("TencentTokenHub", "deepseek-v4.1-flash", ProviderProtocol.Responses, ReasoningEffort.Low),
        ("Deepseek", "deepseek-v4-flash", ProviderProtocol.ChatCompletions, ReasoningEffort.Auto),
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

static AppConfig CloneConfigForModel(AppConfig source, ModelTarget target, ReasoningEffort? forceEffort)
{
    var json = JsonSerializer.Serialize(source);
    var copy = JsonSerializer.Deserialize<AppConfig>(json)!;
    copy.Timeout = 120;
    var effort = forceEffort ?? target.Effort;
    copy.AiModels.ComputerUse = new ModelRoleSettings { ProviderId = target.ProviderId, Model = target.ModelId, ReasoningEffort = effort };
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

static void WriteScorecard(List<DesktopBenchRunResult> results, string outputDir, bool mockMode)
{
    Directory.CreateDirectory(outputDir);
    var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
    var jsonPath = Path.Combine(outputDir, $"desktop_scorecard_{stamp}.json");
    var mdPath = Path.Combine(outputDir, $"desktop_scorecard_{stamp}.md");

    File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

    var sb = new StringBuilder();
    sb.AppendLine($"# Desktop Computer-Use Benchmark Scorecard ({stamp})");
    sb.AppendLine();
    sb.AppendLine($"- **Mode**: {(mockMode ? "Live LLMs + SkiaSharp Visual Desktop Simulator (`--mock`)" : "Real OS Desktop (`Cua Driver`)")}");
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
        sb.AppendLine($"| {grp.Key.Provider} | `{grp.Key.Model}` | {grp.Key.Protocol} | {gPass}/{gTot} ({100.0 * gPass / gTot:F0}%) | {grp.Average(x => x.Score):F1} | {grp.Average(x => x.ElapsedMs):F0} ms | {grp.Average(x => x.Turns):F1} |");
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

internal sealed record DesktopScenario(
    string Id,
    string? FixtureCode,
    string Goal,
    Func<FunctionResult, SimulatedDesktopSession?, string?, bool, string?, bool, int, long, (bool Passed, string Note)> Validate,
    int? TimeoutSeconds = null,
    TimeSpan? HandoffIdleTimeout = null,
    ReasoningEffort? ForceEffortOverride = null,
    bool IsLiveApp = false,
    IReadOnlyList<ComputerUseReferenceMedia>? ReferenceMedia = null,
    Func<FunctionResult, SimulatedDesktopSession?, string?, bool, string?, bool, int, long, string, (bool Passed, double Score, string Note)>? ValidateScored = null,
    bool IsHardBench = false);

internal sealed record DesktopBenchRunResult(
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

internal sealed record DesktopBenchOptions(
    string ConfigPath,
    string ModelsFilter,
    string ScenariosFilter,
    int Rounds,
    int CaseTimeoutSeconds,
    string OutputDir,
    bool MockMode,
    bool CheckPermissionsOnly,
    bool UseConfiguredComputerUse,
    ReasoningEffort? EffortOverride)
{
    public static DesktopBenchOptions Parse(string[] args)
    {
        var configPath = Path.GetFullPath("bin/Release/net10.0/AthenaData/config.json");
        var models = "deepseek-flash,glm-5.3-flashx,MiniMax-M3.1-Flash";
        var scenarios = "sandbox";
        var rounds = 1;
        var timeoutSec = 90;
        var outputDir = Path.Combine(Path.GetTempPath(), "athena-desktop-bench-results");
        var mockMode = false;
        var checkPerms = false;
        var useConfiguredCu = false;
        ReasoningEffort? effortOverride = null;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--config": configPath = Path.GetFullPath(Next()); break;
                case "--models": models = Next(); break;
                case "--scenarios": scenarios = Next(); break;
                case "--rounds": rounds = Math.Max(1, int.Parse(Next(), CultureInfo.InvariantCulture)); break;
                case "--timeout": timeoutSec = Math.Max(15, int.Parse(Next(), CultureInfo.InvariantCulture)); break;
                case "--output":
                case "--out":
                    outputDir = Path.GetFullPath(Next()); break;
                case "--mock": mockMode = true; break;
                case "--check-permissions": checkPerms = true; break;
                case "--use-configured-cu": useConfiguredCu = true; break;
                case "--effort": effortOverride = Enum.Parse<ReasoningEffort>(Next(), ignoreCase: true); break;
            }
        }
        return new(configPath, models, scenarios, rounds, timeoutSec, outputDir, mockMode, checkPerms, useConfiguredCu, effortOverride);
    }
}
