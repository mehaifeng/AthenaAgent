using System.ClientModel.Primitives;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Diagnostics;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Serilog;
using Athena.UI.Controls;
using Avalonia;
using Avalonia.Threading;
using SkiaSharp;

internal static class DesktopComputerUseTests
{
    internal static async Task VerifyNativeContractAsync()
    {
        if (!DesktopCursorDisplay.MatchesPortalMonitor(new(2048, 0, 1920, 1080), new(4096, 0, 3840, 2160))
            || DesktopCursorDisplay.MatchesPortalMonitor(new(2048, 0, 1920, 1080), new(0, 0, 3840, 2160)))
            throw new InvalidOperationException("A shared secondary monitor must show the cursor only on its own XWayland output.");
        var desktop = ComputerUseTarget.Desktop;
        var scoped = new ComputerUseTarget(123, 456, "Scoped document", "Editor");
        var browser = ComputerUseTarget.FromBrowserAddress("https://example.org/")!;
        if (ComputerUseFunctions.ResolveTarget(null, null, null, browser) != desktop
            || ComputerUseFunctions.ResolveTarget(null, null, scoped, browser) != scoped
            || ComputerUseFunctions.ResolveTarget(null, "desktop", scoped, browser) != desktop
            || ComputerUseFunctions.ResolveTarget(null, "browser", scoped, browser) != browser
            || ComputerUseFunctions.ResolveTarget("https://example.org/", null, scoped, null) != browser)
            throw new InvalidOperationException("Desktop, explicit window and browser requests must reach the intended surface.");
        var shortcut = ComputerUsePlanner.ReadScreenAction("""{"action":"press_key","key":"Ctrl+End"}""", desktop: true);
        var typing = ComputerUsePlanner.ReadScreenAction("""{"action":"type_text","text":"桌面"}""", desktop: true);
        var targetedTyping = ComputerUsePlanner.ReadScreenAction("""{"action":"type_text","x":312.5,"y":488,"text":"Hi！文件传输助手"}""", desktop: true);
        if (shortcut.Key != "Ctrl+End" || typing.Text != "桌面" || typing.X is not null || typing.Y is not null)
            throw new InvalidOperationException("Desktop keyboard input must use the current focus without requiring a click point.");
        if (targetedTyping.X != 312.5 || targetedTyping.Y != 488 || targetedTyping.Text != "Hi！文件传输助手")
            throw new InvalidOperationException("Desktop type_text must preserve screenshot coordinates when provided.");
        bool rejectedPartial = false;
        try { ComputerUsePlanner.ReadScreenAction("""{"action":"type_text","x":312,"y":null,"text":"partial"}""", desktop: true); }
        catch (JsonException) { rejectedPartial = true; }
        bool rejectedElement = false;
        try { ComputerUsePlanner.ReadScreenAction("""{"action":"type_text","element":2,"text":"wrong"}""", desktop: true); }
        catch (JsonException) { rejectedElement = true; }
        if (!rejectedPartial || !rejectedElement)
            throw new InvalidOperationException("Desktop type_text must reject half-specified coordinates or browser element indices.");
        var dummyFrame = new ComputerUseFrame([1, 2, 3, 4], "image/jpeg", 1280, 800, "", "snap", [], IsDesktop: true);
        if (ComputerUseService.ResolveActionPoint(dummyFrame, targetedTyping) != (312.5, 488)
            || ComputerUseService.ResolveActionPoint(dummyFrame, typing) != (640, 400))
            throw new InvalidOperationException("Desktop type_text point resolution must honor explicit coordinates and default to center when omitted.");
        var planner = new ComputerUsePlanner(new RoleModelRequest(AiModelRole.ComputerUse, "test",
            new EffectiveOpenAiModel("custom", "test", "https://api.example.invalid/v1", "k", "gpt-test", null, 4096),
            30, CapabilitySupport.Supported, true, false), "Type text", browser: false, desktop: true);
        planner.RememberProgress(dummyFrame, typing);
        var unchangedReport = planner.BuildObservationReport(dummyFrame, "ok", 1);
        if (unchangedReport.Contains("already be ready for keyboard input", StringComparison.Ordinal)
            || !unchangedReport.Contains("may not have keyboard focus", StringComparison.Ordinal))
            throw new InvalidOperationException("Unchanged screenshot after desktop typing must warn about missing focus instead of encouraging blind retries.");
        if (OperatingSystem.IsLinux())
        {
            foreach (var (preview, logical, source) in new[] { (1440, 2048, 3072), (900, 1280, 1920), (1440, 1920, 1920) })
            {
                foreach (double pixel in new[] { 0d, preview * .33, preview * .75, preview - .5 })
                {
                    var (absolute, relative) = PortalDesktopSession.MapPointerAxis(pixel, preview, logical, source);
                    var landed = absolute * logical / source + relative;
                    if (absolute < 0 || absolute >= logical || Math.Abs(landed - pixel * logical / preview) > .00001)
                        throw new InvalidOperationException("The complete shared monitor must be reachable within the portal's absolute bounds.");
                }
            }
            var directory = Directory.CreateTempSubdirectory("athena-portal-test-");
            try
            {
                var cache = new PortalRestoreToken(directory.FullName);
                cache.Save("first-test-token");
                cache.Save("replacement-test-token");
                if (File.GetUnixFileMode(directory.GetFiles().Single().FullName) != (UnixFileMode.UserRead | UnixFileMode.UserWrite)
                    || cache.Take() != "replacement-test-token" || cache.Take() is not null)
                    throw new InvalidOperationException("Only the owner can read a remembered portal token, and only one caller may claim it.");
            }
            finally { directory.Delete(true); }
        }
        var calls = new List<(string Tool, JsonElement Args)>();
        Task<JsonElement> Driver(string tool, object args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add((tool, JsonSerializer.SerializeToElement(args)));
            return Task.FromResult(tool == "get_desktop_state"
                ? JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new { screen_width = 2560, screen_height = 1600, screenshot_width = 1280, screenshot_height = 800, capture_id = "snap" },
                    content = new[] { new { type = "image", mimeType = "image/png", data = "AA==" } }
                })
                : JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "OK" } } }));
        }

        await using IComputerUseSession session = new NativeDesktopSession("test", Driver);
        var frame = await session.ObserveAsync(CancellationToken.None);
        if (!frame.IsDesktop || frame.Width != 1280 || frame.Height != 800 || calls[^1].Tool != "get_desktop_state")
            throw new InvalidOperationException("The desktop must observe the display at its actual screenshot size.");
        await session.ActAsync(frame, new("click", 17, 29), 17, 29, CancellationToken.None);
        var click = calls[^1].Args;
        if (click.GetProperty("scope").GetString() != "desktop" || click.GetProperty("capture_id").GetString() != "snap" ||
            click.GetProperty("x").GetInt32() != 17 || click.TryGetProperty("pid", out _))
            throw new InvalidOperationException("Pixels in a scaled desktop screenshot must be bound to that capture.");
        bool rejected = false;
        try { await session.ActAsync(frame, new("click", 17, 29), 17, 29, CancellationToken.None); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("A desktop frame must expire after an action.");
        frame = await session.ObserveAsync(CancellationToken.None);
        await session.ActAsync(frame, new("press_key", Key: "Alt+Tab"), 0, 0, CancellationToken.None);
        var hotkey = calls[^1];
        if (hotkey.Tool != "hotkey" || hotkey.Args.GetProperty("keys")[0].GetString() != "alt" ||
            hotkey.Args.GetProperty("keys")[1].GetString() != "tab" || hotkey.Args.TryGetProperty("x", out _))
            throw new InvalidOperationException("A desktop switch must go to the foreground as one modifier chord.");
        frame = await session.ObserveAsync(CancellationToken.None);
        int beforeUnfocusedType = calls.Count;
        await session.ActAsync(frame, new("type_text", Text: "桌面"), 0, 0, CancellationToken.None);
        if (calls.Count != beforeUnfocusedType + 1 || calls[^1].Tool != "type_text" || calls[^1].Args.TryGetProperty("window_id", out _) ||
            calls[^1].Args.GetProperty("text").GetString() != "桌面" || DesktopKeys.TryParse("A+Tab", out _))
            throw new InvalidOperationException("Desktop typing must use current focus and chords must have valid modifiers.");
        frame = await session.ObserveAsync(CancellationToken.None);
        int beforeTargetedType = calls.Count;
        await session.ActAsync(frame, new("type_text", X: 42, Y: 88, Text: "Hi！文件传输助手"), 42, 88, CancellationToken.None);
        if (calls.Count != beforeTargetedType + 2
            || calls[^2].Tool != "click" || calls[^2].Args.GetProperty("x").GetInt32() != 42 || calls[^2].Args.GetProperty("y").GetInt32() != 88
            || calls[^2].Args.GetProperty("capture_id").GetString() != "snap"
            || calls[^1].Tool != "type_text" || calls[^1].Args.GetProperty("text").GetString() != "Hi！文件传输助手")
            throw new InvalidOperationException("Targeted desktop type_text must click the requested field before entering text.");
        if (!PortalClipboard.IsSupportedTextMime("text/plain;charset=utf-8")
            || !PortalClipboard.IsSupportedTextMime("UTF8_STRING")
            || PortalClipboard.IsSupportedTextMime("image/png"))
            throw new InvalidOperationException("Portal clipboard MIME filtering must allow UTF-8 text formats and reject binary formats.");
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("ATHENA_PORTAL_CLIPBOARD_TEST_SERVICE") is { Length: > 0 } testService)
            await VerifyPortalClipboardWireAsync(testService);
        await VerifyDesktopRefactorAsync();
        Console.WriteLine("[PASS] Desktop capture binding, whole-display input, focus switching, targeted typing and stale frame rejection");
    }

    private static async Task VerifyDesktopRefactorAsync()
    {
        // 1. DesktopFrameAnalyzer: Retina PNG downscale + JPEG compression + 16x16 perceptual diff
        static byte[] MakeSolidPng(int w, int h, SKColor bg, Action<SKCanvas>? draw = null)
        {
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            canvas.Clear(bg);
            draw?.Invoke(canvas);
            using var img = surface.Snapshot();
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        // Realistic photographic/gradient Retina PNG (> 1 MB & > 1440px) compresses to smaller JPEG at 1440x900
        static byte[] MakeGradientPhotoPng(int w, int h)
        {
            using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            var rng = new Random(42);
            var pixels = bmp.GetPixelSpan();
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var off = (y * w + x) * 4;
                    var noise = rng.Next(-6, 7);
                    pixels[off] = (byte)Math.Clamp((x * 255 / w) + noise, 0, 255);
                    pixels[off + 1] = (byte)Math.Clamp((y * 255 / h) + noise, 0, 255);
                    pixels[off + 2] = (byte)Math.Clamp(((x + y) * 127 / (w + h)) + noise, 0, 255);
                    pixels[off + 3] = 255;
                }
            }
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        var largePng = MakeGradientPhotoPng(2880, 1800);
        var opt = DesktopFrameAnalyzer.OptimizeScreenshot(largePng, "image/png", 2880, 1800);
        if (!opt.WasCompressed || opt.MimeType != "image/jpeg" || opt.Width != 1440 || opt.Height != 900 || opt.Bytes.Length >= largePng.Length / 4)
            throw new InvalidOperationException($"Retina screenshot optimization failed: mime={opt.MimeType}, size={opt.Width}x{opt.Height}, bytes={opt.Bytes.Length}/{largePng.Length}");

        // Perceptual diff: identical -> false; tiny top-right clock tick -> false; real UI panel change -> true; window change -> true
        var basePng = MakeSolidPng(1280, 800, SKColor.Parse("#F5F7FA"), c =>
        {
            using var p = new SKPaint { Color = SKColor.Parse("#2563EB") };
            c.DrawRect(200, 200, 300, 120, p);
        });
        var clockTickPng = MakeSolidPng(1280, 800, SKColor.Parse("#F5F7FA"), c =>
        {
            using var p = new SKPaint { Color = SKColor.Parse("#2563EB") };
            c.DrawRect(200, 200, 300, 120, p);
            using var dot = new SKPaint { Color = SKColors.Black };
            c.DrawRect(1240, 8, 6, 8, dot); // Tiny clock digit pixel tweak in top-right status bar
        });
        var realChangePng = MakeSolidPng(1280, 800, SKColor.Parse("#F5F7FA"), c =>
        {
            using var p = new SKPaint { Color = SKColor.Parse("#15803D") };
            c.DrawRect(200, 200, 300, 120, p); // Button/card switched blue -> green
        });
        var thinSliderPng = MakeSolidPng(1280, 800, SKColor.Parse("#F5F7FA"), c =>
        {
            using var p = new SKPaint { Color = SKColor.Parse("#2563EB") };
            c.DrawRect(200, 200, 300, 120, p);
            using var bar = new SKPaint { Color = SKColor.Parse("#1D4ED8") };
            c.DrawRect(220, 410, 400, 10, bar); // Thin 10px slider fill (tests box-average vs subsampling aliasing)
        });

        var fpBase = DesktopFrameAnalyzer.ComputeFingerprint(basePng, "AppA — Main (#1:10)", 1280, 800);
        var fpClock = DesktopFrameAnalyzer.ComputeFingerprint(clockTickPng, "AppA — Main (#1:10)", 1280, 800);
        var fpChanged = DesktopFrameAnalyzer.ComputeFingerprint(realChangePng, "AppA — Main (#1:10)", 1280, 800);
        var fpSlider = DesktopFrameAnalyzer.ComputeFingerprint(thinSliderPng, "AppA — Main (#1:10)", 1280, 800);
        var fpWinSwitch = DesktopFrameAnalyzer.ComputeFingerprint(basePng, "AppB — Target (#2:20)", 1280, 800);

        if (DesktopFrameAnalyzer.Compare(fpBase, fpBase).VisuallyChanged)
            throw new InvalidOperationException("Identical desktop frames must not report visual change.");
        if (DesktopFrameAnalyzer.Compare(fpBase, fpClock).VisuallyChanged)
            throw new InvalidOperationException("Tiny menu-bar clock tick must be ignored by perceptual diff.");
        if (!DesktopFrameAnalyzer.Compare(fpBase, fpChanged).VisuallyChanged)
            throw new InvalidOperationException("Real content color/UI change must be detected by perceptual diff.");
        if (!DesktopFrameAnalyzer.Compare(fpBase, fpSlider).VisuallyChanged)
            throw new InvalidOperationException("Thin 10px slider bar change must be detected by box-averaged perceptual diff.");
        if (!DesktopFrameAnalyzer.Compare(fpBase, fpWinSwitch).VisuallyChanged || !DesktopFrameAnalyzer.Compare(fpBase, fpWinSwitch).WindowChanged)
            throw new InvalidOperationException("Foreground window change must be detected by perceptual diff.");

        // Security / password gate detection & 2-turn auto-handoff escalation
        var (secDetected, secMsg) = DesktopFrameAnalyzer.DetectSecurityGate(
            [new DesktopWindowInfo(4001, 41, "SecurityAgent", "Admin Auth", 100, 100, 400, 300, 0, true)],
            [new ComputerUseElement(1, "s00000001:1", "AXSecureTextField", "管理员密码")],
            "");
        if (!secDetected || string.IsNullOrWhiteSpace(secMsg))
            throw new InvalidOperationException("DesktopFrameAnalyzer must detect AXSecureTextField / SecurityAgent password gates.");
        var secGuard = new ComputerUseService.DesktopStagnationGuard();
        var secTurn1 = secGuard.Evaluate(fpBase, new DesktopBatchExecutionResult(true, 1, 1, false, false, "click", HadAnyEffect: false, FinalFingerprint: fpBase), hasSecurityGate: true, securityGateSummary: secMsg);
        var secTurn2 = secGuard.Evaluate(fpBase, new DesktopBatchExecutionResult(true, 1, 1, false, false, "click", HadAnyEffect: false, FinalFingerprint: fpBase), hasSecurityGate: true, securityGateSummary: secMsg);
        if (secTurn1.ShouldHandoff || !secTurn2.ShouldHandoff)
            throw new InvalidOperationException("DesktopStagnationGuard must auto-escalate persistent security gates to AgentHandoff on turn 2.");

        // 2. DesktopUsePlanner parsing (tools + fallback JSON + legacy single action)
        var toolDecision = DesktopUsePlanner.ParseToolDecision("desktop_act", """
            {
              "intention": "填写表单并切换窗口",
              "notes": "SRC-8472",
              "steps": [
                { "action": "type_text", "ref": "e1", "text": "嘉兴 → 成都", "clear": true, "press_enter": true },
                { "action": "drag", "x": 100, "y": 200, "to_x": 500, "to_y": 200, "duration_ms": 150 },
                { "action": "focus_window", "pid": 2002, "window_id": 22 }
              ]
            }
            """);
        if (toolDecision.Kind != DesktopDecisionKind.Act || toolDecision.Steps.Count != 3
            || toolDecision.Steps[0].EffectiveElementIndex != 1 || !toolDecision.Steps[0].Clear || !toolDecision.Steps[0].PressEnter
            || toolDecision.Steps[1].Action != "drag" || toolDecision.Steps[1].ToX != 500 || toolDecision.Steps[1].DurationMs != 150
            || toolDecision.Steps[2].Action != "focus_window" || toolDecision.Steps[2].Pid != 2002)
            throw new InvalidOperationException("DesktopUsePlanner failed to parse multi-step desktop_act tool call.");

        // Incremental notes accumulation (same window must never overwrite earlier verified findings)
        var noteStore = new Dictionary<string, string>(StringComparer.Ordinal);
        DesktopUsePlanner.AppendNote(noteStore, "iPhone Mirroring", 3, "Step 1: swiped left/right, page dots moved");
        DesktopUsePlanner.AppendNote(noteStore, "iPhone Mirroring", 6, "Step 2: Chrome opened and scrolled");
        if (!noteStore["iPhone Mirroring"].Contains("Step 1", StringComparison.Ordinal)
            || !noteStore["iPhone Mirroring"].Contains("Step 2", StringComparison.Ordinal))
            throw new InvalidOperationException("DesktopUsePlanner.AppendNote must accumulate notes per window instead of overwriting.");

        var handoffDecision = DesktopUsePlanner.ParseToolDecision("desktop_handoff", """{"summary":"请输入管理员密码"}""");
        if (handoffDecision.Kind != DesktopDecisionKind.Handoff || handoffDecision.Summary != "请输入管理员密码")
            throw new InvalidOperationException("DesktopUsePlanner failed to parse desktop_handoff.");

        var jsonFallback = DesktopUsePlanner.ParseDecisionFromText("""
            <think>checking</think>
            {"kind":"finish","success":true,"summary":"Verified 579"}
            """);
        if (jsonFallback.Kind != DesktopDecisionKind.Finish || !jsonFallback.Success || jsonFallback.Summary != "Verified 579")
            throw new InvalidOperationException("DesktopUsePlanner failed to parse PlainJson finish after <think> block.");

        // 3. DesktopUsePlanner HTTP effort negotiation + wire downgrade + NO temperature sent
        var capturedBodies = new List<string>();
        var callCount = 0;
        using var fakeHandler = new FakeHttpHandler(req =>
        {
            capturedBodies.Add(req);
            callCount++;
            if (callCount == 1)
                return (HttpStatusCode.BadRequest, """{"error":{"message":"invalid value for reasoning.effort: low"}}""");
            if (callCount == 2)
                return (HttpStatusCode.BadRequest, """{"error":{"message":"tools parameter not supported"}}""");
            return (HttpStatusCode.OK, """
                {
                  "id":"chatcmpl-1","object":"chat.completion","created":1700000000,"model":"test-vision",
                  "choices":[{"index":0,"message":{"role":"assistant","content":"{\"kind\":\"finish\",\"intention\":null,\"notes\":null,\"success\":true,\"summary\":\"done\",\"steps\":null}"},"finish_reason":"stop"}]
                }
                """);
        });
        using var fakeHttp = new HttpClient(fakeHandler);
        using var fakeTransport = new HttpClientPipelineTransport(fakeHttp);
        ReasoningEffort? resolvedEffort = null;
        var plannerReq = new RoleModelRequest(
            AiModelRole.ComputerUse,
            "test",
            new EffectiveOpenAiModel("custom", "test", "https://api.example.invalid/v1", "k", "test-vision", null, 4096,
                Protocol: ProviderProtocol.ChatCompletions, Effort: ReasoningEffort.Low),
            30, CapabilitySupport.Supported, true, false);
        var desktopPlanner = new DesktopUsePlanner(plannerReq, "Test desktop", isDesktop: true, transport: fakeTransport,
            onEffortResolved: eff => resolvedEffort = eff);
        var probeFrame = new ComputerUseFrame(basePng, "image/png", 1280, 800, "Window", "cap-1", [], IsDesktop: true)
        {
            FrontmostWindowKey = "AppA",
            VisualFingerprint = fpBase
        };
        var negotiated = await desktopPlanner.DecideAsync(probeFrame, "", 0, CancellationToken.None);
        if (negotiated.Kind != DesktopDecisionKind.Finish || !negotiated.Success || resolvedEffort is null
            || desktopPlanner.WireMode != DesktopPlannerWireMode.JsonSchema)
            throw new InvalidOperationException($"DesktopUsePlanner negotiation failed: kind={negotiated.Kind}, effort={resolvedEffort}, wire={desktopPlanner.WireMode}");
        if (capturedBodies.Any(b => b.Contains("\"temperature\"", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("DesktopUsePlanner MUST NOT send temperature on ComputerUse role.");

        // 4. NativeDesktopSession rich observation, atomic capture_id, focus_window halt, Unicode safe clipboard paste & privacy_sensitive guard
        var batchCalls = new List<(string Tool, JsonElement Args)>();
        var privacySensitiveClipboard = false;
        var currentClipboardText = "user-original-clip";
        var captureBytesB64 = Convert.ToBase64String(basePng);
        var changedBytesB64 = Convert.ToBase64String(realChangePng);
        var obsCount = 0;

        Task<JsonElement> RichDriver(string tool, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var el = JsonSerializer.SerializeToElement(args);
            batchCalls.Add((tool, el));
            return tool switch
            {
                "check_permissions" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new
                    {
                        screen_recording = true,
                        accessibility = false,
                        source = new { responsible_bundle_id = "com.test.host" }
                    },
                    content = new[] { new { type = "text", text = "ok" } }
                })),
                "list_windows" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new
                    {
                        windows = new[]
                        {
                            new { pid = 2001, window_id = 21L, app_name = "BenchSource", title = "Source", layer = 0, z_index = 0, bounds = new { x = 100, y = 100, width = 480, height = 340 } },
                            new { pid = 2002, window_id = 22L, app_name = "BenchTarget", title = "Target", layer = 0, z_index = 1, bounds = new { x = 640, y = 160, width = 500, height = 380 } }
                        }
                    },
                    content = new[] { new { type = "text", text = "ok" } }
                })),
                "get_window_state" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new
                    {
                        tree_markdown = "[1] AXButton \"Submit\"",
                        elements = new[]
                        {
                            new { element_index = 1, element_token = "s00000001:1", role = "AXButton", label = "Submit", frame = new { x = 200, y = 200, width = 100, height = 40 } }
                        }
                    },
                    content = new[] { new { type = "text", text = "ok" } }
                })),
                "get_desktop_state" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new { screen_width = 1280, screen_height = 800, screenshot_width = 1280, screenshot_height = 800, capture_id = $"cap-{++obsCount}" },
                    content = new[] { new { type = "image", mimeType = "image/png", data = obsCount == 1 ? captureBytesB64 : changedBytesB64 } }
                })),
                "clipboard_read" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    structuredContent = new { supported = true, privacy_sensitive = privacySensitiveClipboard, text = currentClipboardText },
                    content = new[] { new { type = "text", text = currentClipboardText } }
                })),
                "clipboard_write" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    content = new[] { new { type = "text", text = currentClipboardText = el.GetProperty("text").GetString() ?? "" } }
                })),
                _ => Task.FromResult(JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "OK" } } }))
            };
        }

        var permStatus = await NativeDesktopSession.CheckPermissionsAsync(RichDriver, CancellationToken.None);
        if (!permStatus.ScreenRecording || permStatus.Accessibility || permStatus.IsReady || permStatus.ResponsibleBundleId != "com.test.host")
            throw new InvalidOperationException("NativeDesktopSession.CheckPermissionsAsync did not parse permission payload.");

        // Embedded macOS Cua Driver throws on set_agent_cursor_enabled(false) when its own overlay is unavailable;
        // Athena must treat disabling the driver's duplicate cursor as best-effort and never abort desktop tasks.
        await ComputerUseService.TryDisableDriverCursorAsync(
            (tool, _, _) => tool == "set_agent_cursor_enabled"
                ? Task.FromException<JsonElement>(new InvalidOperationException("macOS agent cursor overlay is unavailable: this runtime owner has no certified AppKit main-thread host adapter"))
                : Task.FromResult(default(JsonElement)),
            "s-cursor-test", Log.Logger, CancellationToken.None);

        // Athena's own DesktopCursorDisplay overlay window must be filtered out of ParseWindows.
        var filteredWindows = NativeDesktopSession.ParseWindows(JsonSerializer.SerializeToElement(new
        {
            structuredContent = new
            {
                windows = new[]
                {
                    new { pid = Environment.ProcessId, window_id = 999L, app_name = "Athena.UI", title = "Athena Computer Use Cursor", layer = 0, z_index = 2, bounds = new { x = 0, y = 0, width = 228, height = 96 } },
                    new { pid = 3001, window_id = 31L, app_name = "NeteaseMusic", title = "网易云音乐", layer = 0, z_index = 1, bounds = new { x = 100, y = 100, width = 1000, height = 700 } }
                }
            }
        }));
        if (filteredWindows.Count != 1 || filteredWindows[0].AppName != "NeteaseMusic")
            throw new InvalidOperationException("ParseWindows must exclude Athena's own DesktopCursorDisplay window.");

        await using var richSession = new NativeDesktopSession("rich-test", RichDriver);
        var richFrame = await richSession.ObserveAsync(CancellationToken.None);
        if (richFrame.VisibleWindows?.Count != 2 || richFrame.Elements.Count != 1
            || !richFrame.Tree.Contains("BenchSource", StringComparison.Ordinal)
            || !richFrame.Tree.Contains("[e1] AXButton", StringComparison.Ordinal)
            || batchCalls[^1].Tool != "get_desktop_state")
            throw new InvalidOperationException("NativeDesktopSession rich observation failed to attach window roster and AX elements.");

        // Archived screenshot placeholder must clearly say earlier image was archived (not missing)
        var archivedTurn = new DesktopUsePlanner.TurnRecord(2, "Obs 3", [1, 2, 3], "image/jpeg") { ImageCleared = true };
        var currentTurn = new DesktopUsePlanner.TurnRecord(6, "Obs 7", [4, 5, 6], "image/jpeg");
        var builtArchiveMsgs = desktopPlanner.BuildMessages(currentTurn, "", toolMode: true);
        if (builtArchiveMsgs.Count < 1)
            throw new InvalidOperationException("DesktopUsePlanner.BuildMessages must emit observation messages.");
        var archivedOnly = new DesktopUsePlanner(plannerReq, "Test", isDesktop: true);
        var archivedMsgList = archivedOnly.BuildMessages(archivedTurn, "", toolMode: true);
        var archivedText = string.Concat(archivedMsgList[0].Content.Select(p => p.Text));
        if (!archivedText.Contains("archived after you already inspected it", StringComparison.Ordinal))
            throw new InvalidOperationException("Archived history screenshot placeholder must clearly distinguish pruning from missing screenshots.");

        // Batch 1: two pixel clicks (second MUST NOT reuse consumed capture_id) + drag with custom duration_ms + Unicode type_text (clipboard paste + restore) + focus_window (halts remaining step!)
        batchCalls.Clear();
        var batchDecision = new DesktopPlanDecision(DesktopDecisionKind.Act,
        [
            new("click", X: 300, Y: 300),
            new("drag", X: 300, Y: 300, ToX: 500, ToY: 300, DurationMs: 150),
            new("click", X: 350, Y: 350),
            new("type_text", Text: "嘉兴 → 成都", Clear: true),
            new("focus_window", Pid: 2002, WindowId: 22),
            new("click", X: 700, Y: 300) // MUST be skipped after focus_window!
        ], Intention: "多步操作");

        var batchRes = await richSession.ExecuteBatchAsync(
            richFrame, batchDecision,
            isSuperseded: () => false,
            onPhase: (_, _, _) => Task.CompletedTask,
            observeFresh: ct => richSession.ObserveAsync(ct),
            CancellationToken.None);

        if (!batchRes.StoppedForWindowChange || batchRes.ExecutedCount != 5 || !batchRes.HadAnyEffect || batchRes.NextFrame is null)
            throw new InvalidOperationException($"Batch execution mismatch: winChange={batchRes.StoppedForWindowChange}, exec={batchRes.ExecutedCount}, effect={batchRes.HadAnyEffect}");
        if (!batchCalls.Any(c => c.Tool == "drag" && c.Args.GetProperty("duration_ms").GetInt32() == 150))
            throw new InvalidOperationException("NativeDesktopSession drag must forward custom duration_ms.");
        var clickCalls = batchCalls.Where(c => c.Tool == "click").ToList();
        if (clickCalls.Count != 3 || !clickCalls[0].Args.TryGetProperty("capture_id", out _)
            || clickCalls[1].Args.TryGetProperty("capture_id", out _)
            || clickCalls[2].Args.TryGetProperty("capture_id", out _))
            throw new InvalidOperationException("NativeDesktopSession must consume capture_id atomically on first pixel click only (including subsequent title-bar focus clicks).");
        if (!batchCalls.Any(c => c.Tool == "clipboard_write" && c.Args.GetProperty("text").GetString() == "嘉兴 → 成都")
            || currentClipboardText != "user-original-clip")
            throw new InvalidOperationException("Unicode type_text must paste via clipboard and restore previous clipboard text.");
        if (!batchCalls.Any(c => c.Tool == "bring_to_front" && c.Args.GetProperty("pid").GetInt32() == 2002 && c.Args.GetProperty("window_id").GetInt64() == 22))
            throw new InvalidOperationException("focus_window must call bring_to_front with pid and window_id.");

        // Batch 2: privacy_sensitive clipboard MUST NOT be overwritten!
        privacySensitiveClipboard = true;
        currentClipboardText = "super-secret-password";
        batchCalls.Clear();
        var privacyRes = await richSession.ExecuteBatchAsync(
            batchRes.NextFrame!, new DesktopPlanDecision(DesktopDecisionKind.Act, [new("type_text", Text: "中文测试")]),
            isSuperseded: () => false,
            onPhase: (_, _, _) => Task.CompletedTask,
            observeFresh: ct => richSession.ObserveAsync(ct),
            CancellationToken.None);
        if (batchCalls.Any(c => c.Tool == "clipboard_write") || !batchCalls.Any(c => c.Tool == "type_text"))
            throw new InvalidOperationException("privacy_sensitive clipboard must never be overwritten; must fall back to direct type_text.");

        // 5. DesktopStagnationGuard + DesktopTaskControl bounded handoff + DesktopRunProgressTracker partialProgress
        var guard = new ComputerUseService.DesktopStagnationGuard();
        for (var i = 1; i <= 4; i++)
        {
            var outcome = guard.Evaluate(fpBase, new DesktopBatchExecutionResult(
                AllSucceeded: true, ExecutedCount: 1, TotalCount: 1,
                StoppedForWindowChange: false, StoppedForHuman: false, Report: "click",
                HadAnyEffect: false, NoOpTargetKey: "px:10:12", FinalFingerprint: fpBase, FrontmostWindowKey: "AppA"));
            if (i == 3 && string.IsNullOrEmpty(outcome.Warning))
                throw new InvalidOperationException("DesktopStagnationGuard must warn on 3rd identical no-op click.");
            if (i == 4 && !outcome.ShouldAbort)
                throw new InvalidOperationException("DesktopStagnationGuard must abort on 4th identical no-op click.");
        }

        // DesktopTaskControl bounded handoff timeout (never hangs)
        using var deadlineCts = new CancellationTokenSource();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineCts.Token);
        using var taskCtrl = new DesktopTaskControl(runCts.Token, deadlineCts, TimeSpan.FromMinutes(3),
            (_, _) => { }, () => { }, handoffIdleLimit: TimeSpan.FromMilliseconds(150));
        taskCtrl.Pause("需要输入密码", DesktopPauseKind.AgentHandoff);
        await Task.Delay(320);
        if (!taskCtrl.TimedOutWhilePaused || !deadlineCts.IsCancellationRequested)
            throw new InvalidOperationException("DesktopTaskControl must enforce bounded handoff idle timeout.");

        // DesktopRunProgressTracker produces partialProgress JSON (including inFlightAction & pauseReason on user_stopped)
        var tracker = new ComputerUseService.DesktopRunProgressTracker();
        tracker.RecordObservation(richFrame);
        tracker.SetInFlightDecision(1, "读取剪贴板并等待");
        tracker.RecordTurn(1, richFrame, batchDecision, batchRes with { ClipboardData = "SRC-8472" });
        tracker.SetInFlightDecision(2, "准备点击确认");
        var partialJson = Athena.UI.Services.Interfaces.FunctionResult.FailureResult(
            "Computer Use was interrupted by user. Partial progress gathered before stopping is preserved in data.",
            tracker.BuildFailurePayload("user_stopped", 2500, 1,
                new Dictionary<string, string> { ["BenchSource"] = "SRC-8472" },
                pauseReason: "需要输入管理员密码")).ToJson();
        if (!partialJson.Contains("\"partialProgress\":true", StringComparison.Ordinal)
            || !partialJson.Contains("BenchSource", StringComparison.Ordinal)
            || !partialJson.Contains("SRC-8472", StringComparison.Ordinal)
            || !partialJson.Contains("准备点击确认", StringComparison.Ordinal)
            || !partialJson.Contains("需要输入管理员密码", StringComparison.Ordinal))
            throw new InvalidOperationException("DesktopRunProgressTracker failed to serialize partialProgress findings.");

        // NativeDesktopSession.ExecuteBatchAsync interrupted mid-batch preserves completed clipboard_read & step logs
        using var midBatchCts = new CancellationTokenSource();
        var midBatchSession = new NativeDesktopSession("mid-batch-session", async (tool, args, ct) =>
        {
            if (tool == "get_desktop_state")
            {
                return JsonDocument.Parse($$"""
                    {
                      "structuredContent": {
                        "screen_width": 640,
                        "screen_height": 480,
                        "screenshot_width": 640,
                        "screenshot_height": 480,
                        "capture_id": "cap-mid"
                      },
                      "content": [
                        { "type": "image", "mimeType": "image/png", "data": "{{Convert.ToBase64String(MakeSolidPng(640, 480, SKColor.Parse("#505A64")))}}" }
                      ]
                    }
                    """).RootElement.Clone();
            }
            if (tool == "list_windows")
            {
                return JsonDocument.Parse("""{"structuredContent":{"windows":[]},"content":[{"type":"text","text":"ok"}]}""").RootElement.Clone();
            }
            if (tool == "clipboard_read")
            {
                return JsonDocument.Parse("""
                    {
                      "structuredContent": {
                        "supported": true,
                        "privacy_sensitive": false,
                        "text": "MID_BATCH_CLIP_42"
                      },
                      "content": []
                    }
                    """).RootElement.Clone();
            }
            return JsonDocument.Parse("""{"structuredContent":{},"content":[{"type":"text","text":"ok"}]}""").RootElement.Clone();
        });
        var midFrame = await midBatchSession.ObserveAsync(CancellationToken.None);
        var midDecision = new DesktopPlanDecision(
            DesktopDecisionKind.Act,
            [
                new DesktopStepAction("clipboard_read"),
                new DesktopStepAction("wait", WaitMs: 5000)
            ],
            Intention: "读取剪贴板后等待");
        var midBatchTask = midBatchSession.ExecuteBatchAsync(
            midFrame,
            midDecision,
            isSuperseded: () => false,
            onPhase: (phase, _, _) =>
            {
                if (phase == ComputerUsePhase.Waiting) midBatchCts.Cancel();
                return Task.CompletedTask;
            },
            observeFresh: ct => midBatchSession.ObserveAsync(ct),
            midBatchCts.Token);
        var midBatchRes = await midBatchTask;
        if (midBatchRes.ExecutedCount != 1
            || midBatchRes.ClipboardData != "MID_BATCH_CLIP_42"
            || !midBatchRes.Report.Contains("Interrupted by user", StringComparison.Ordinal))
            throw new InvalidOperationException($"Mid-batch desktop cancellation lost completed step/clipboard data: exec={midBatchRes.ExecutedCount}, clip={midBatchRes.ClipboardData}, report={midBatchRes.Report}");

        // End-to-end RunDesktopPlanAsync mid-batch interruption preserves planner.Notes + mid-batch clipboardReads + recentActions + lastObservedState
        using var stopRunHandler = new FakeHttpHandler(_ => (HttpStatusCode.OK, """
            {
              "id":"chatcmpl-stop","object":"chat.completion","created":1700000000,"model":"test-vision",
              "choices":[{
                "index":0,
                "message":{
                  "role":"assistant",
                  "tool_calls":[{
                    "id":"call_act_1",
                    "type":"function",
                    "function":{
                      "name":"desktop_act",
                      "arguments":"{\"intention\":\"读取剪贴板并等待\",\"notes\":\"Verified window state: READY\",\"steps\":[{\"action\":\"clipboard_read\"},{\"action\":\"wait\",\"wait_ms\":5000}]}"
                    }
                  }]
                },
                "finish_reason":"tool_calls"
              }]
            }
            """));
        using var stopRunHttp = new HttpClient(stopRunHandler);
        using var stopRunTransport = new HttpClientPipelineTransport(stopRunHttp);
        var stopRunPlanner = new DesktopUsePlanner(plannerReq, "Read clipboard then wait", isDesktop: true, transport: stopRunTransport);
        using var runStopCts = new CancellationTokenSource();
        var stopRunCfg = new HeadlessConfigService(new AppConfig());
        await using var stopRunBrowser = new EmbeddedBrowser(stopRunCfg);
        await using var stopRunSvc = new ComputerUseService(stopRunCfg, Log.Logger, stopRunBrowser, new ModelRoleProbeService(), stopRunTransport);
        stopRunSvc.ProgressChanged += progress =>
        {
            if (progress.Phase == ComputerUsePhase.Waiting) runStopCts.Cancel();
        };
        var stoppedDesktopRes = await stopRunSvc.RunDesktopPlanAsync(
            ComputerUseTarget.Desktop,
            stopRunPlanner,
            runStopCts.Token,
            sessionFactory: _ => Task.FromResult<IDesktopBatchSession>(new NativeDesktopSession("e2e-stop-session", (tool, _, _) =>
            {
                if (tool == "get_desktop_state")
                {
                    return Task.FromResult(JsonDocument.Parse($$"""
                        {
                          "structuredContent": {
                            "screen_width": 640,
                            "screen_height": 480,
                            "screenshot_width": 640,
                            "screenshot_height": 480,
                            "capture_id": "cap-e2e"
                          },
                          "content": [
                            { "type": "image", "mimeType": "image/png", "data": "{{Convert.ToBase64String(MakeSolidPng(640, 480, SKColor.Parse("#505A64")))}}" }
                          ]
                        }
                        """).RootElement.Clone());
                }
                if (tool == "list_windows")
                {
                    return Task.FromResult(JsonDocument.Parse("""
                        {
                          "structuredContent": {
                            "windows": [
                              { "pid": 3100, "window_id": 88, "app_name": "Notes", "title": "Draft", "layer": 0, "z_index": 0, "bounds": { "x": 10, "y": 10, "width": 500, "height": 400 } }
                            ]
                          },
                          "content": [{ "type": "text", "text": "ok" }]
                        }
                        """).RootElement.Clone());
                }
                if (tool == "clipboard_read")
                {
                    return Task.FromResult(JsonDocument.Parse("""
                        {
                          "structuredContent": {
                            "supported": true,
                            "privacy_sensitive": false,
                            "text": "RUN_DESKTOP_MID_CLIP_99"
                          },
                          "content": []
                        }
                        """).RootElement.Clone());
                }
                return Task.FromResult(JsonDocument.Parse("""{"structuredContent":{},"content":[{"type":"text","text":"ok"}]}""").RootElement.Clone());
            })));
        var stoppedDesktopJson = stoppedDesktopRes.ToJson();
        if (stoppedDesktopRes.Success
            || !stoppedDesktopJson.Contains("interrupted", StringComparison.OrdinalIgnoreCase)
            || !stoppedDesktopJson.Contains("\"partialProgress\":true", StringComparison.Ordinal)
            || !stoppedDesktopJson.Contains("user_stopped", StringComparison.Ordinal)
            || !stoppedDesktopJson.Contains("Verified window state: READY", StringComparison.Ordinal)
            || !stoppedDesktopJson.Contains("RUN_DESKTOP_MID_CLIP_99", StringComparison.Ordinal)
            || !stoppedDesktopJson.Contains("Notes", StringComparison.Ordinal))
            throw new InvalidOperationException($"RunDesktopPlanAsync mid-batch stop must return structured partialProgress with notes and clipboard: {stoppedDesktopJson}");

        // ComputerUseViewModel tracks pause/resume/permission banner (including NeedsRestartForPostEvent) & new phases
        var vmCfg = new HeadlessConfigService(new AppConfig());
        await using var vmBrowser = new EmbeddedBrowser(vmCfg);
        await using var vmSvc = new ComputerUseService(vmCfg, Log.Logger, vmBrowser, new ModelRoleProbeService());
        var vm = new ComputerUseViewModel(vmSvc, new SimpleTestLocalization());
        vm.ApplyPermissionStatus(new DesktopPermissionStatus(ScreenRecording: false, Accessibility: true, ResponsibleBundleId: "com.athena.ai"));
        if (!vm.NeedsMacPermissions || !vm.MissingScreenRecording || vm.MissingAccessibility || !vm.MacPermissionSummary.Contains("com.athena.ai", StringComparison.Ordinal))
            throw new InvalidOperationException("ComputerUseViewModel did not surface missing macOS Screen Recording status.");
        vm.ApplyPermissionStatus(new DesktopPermissionStatus(ScreenRecording: true, Accessibility: true, ResponsibleBundleId: "com.athena.ai", PostEvent: false));
        if (!vm.NeedsMacPermissions || vm.MissingScreenRecording || !vm.MissingAccessibility || !vm.MacPermissionSummary.Contains("PostEvent", StringComparison.Ordinal))
            throw new InvalidOperationException("ComputerUseViewModel did not surface macOS NeedsRestartForPostEvent status.");
        vm.Update(new ComputerUseProgress(ComputerUsePhase.Paused, Detail: "请输入管理员密码"));
        if (!vm.IsPaused || vm.PauseReason != "请输入管理员密码")
            throw new InvalidOperationException("ComputerUseViewModel did not reflect Paused phase.");
        vm.Update(new ComputerUseProgress(ComputerUsePhase.Resumed));
        if (vm.IsPaused)
            throw new InvalidOperationException("ComputerUseViewModel did not clear IsPaused on Resumed phase.");

        await VerifyDesktopCuaVisualAndCycleUpgradesAsync();
        Console.WriteLine("[PASS] Desktop refactor suite: Retina JPEG + perceptual diff, DesktopUsePlanner negotiation, rich AX/window observation, safe Unicode clipboard paste, stagnation guard, bounded handoff, partialProgress & ViewModel");
    }

    private static async Task VerifyDesktopCuaVisualAndCycleUpgradesAsync()
    {
        static byte[] MakePng(int w, int h, Action<SKCanvas> draw)
        {
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            draw(surface.Canvas);
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        // 1. DesktopFrameAnalyzer RGB 32x32 perceptual diff detects isoluminant chrominance swaps.
        // Green (0,148,0) lum=86 vs Orange-Red (220,35,0) lum=86 (exact same grayscale luminance!).
        var isoGreen = MakePng(128, 128, c => c.Clear(new SKColor(0, 148, 0)));
        var isoRed = MakePng(128, 128, c => c.Clear(new SKColor(220, 35, 0)));
        var fpGreen = DesktopFrameAnalyzer.ComputeFingerprint(isoGreen, "CanvasApp", 128, 128);
        var fpRed = DesktopFrameAnalyzer.ComputeFingerprint(isoRed, "CanvasApp", 128, 128);
        var isoDiff = DesktopFrameAnalyzer.Compare(fpGreen, fpRed);
        if (!isoDiff.VisuallyChanged)
            throw new InvalidOperationException("DesktopFrameAnalyzer RGB perceptual diff failed to detect isoluminant color change.");

        // 2. DesktopUsePlanner.CompactArchivedObservation strips @(x,y) while keeping active window and text facts.
        var rawDesktopObs = """
            Observation 1, screenshot size 1000 × 700 pixels | Elapsed: 0m04s.
            Desktop observation:
            Current desktop: 1000x700
            Visible windows:
            - [ACTIVE] Ledger — Invoice #8842 (pid=10, win=20)
            - BackgroundApp — Ignored (pid=11, win=21)
            [e1] TextField Amount=12500 @(320, 240)
            """;
        var compactDesktop = DesktopUsePlanner.CompactArchivedObservation(rawDesktopObs);
        if (compactDesktop.Contains("@(320, 240)", StringComparison.Ordinal)
            || compactDesktop.Contains("BackgroundApp", StringComparison.Ordinal)
            || !compactDesktop.Contains("Invoice #8842", StringComparison.Ordinal)
            || !compactDesktop.Contains("Amount=12500", StringComparison.Ordinal))
            throw new InvalidOperationException($"DesktopUsePlanner.CompactArchivedObservation unexpected output: {compactDesktop}");

        // 3. Desktop inspect_region Turn-1 calibration + Turn-1 percentage sample_points ordering + 3-panel diff.
        var splitRefBytes = MakePng(200, 200, c =>
        {
            using var p1 = new SKPaint { Color = SKColor.Parse("#1D4ED8") };
            using var p2 = new SKPaint { Color = SKColor.Parse("#F59E0B") };
            c.DrawRect(0, 0, 100, 200, p1);
            c.DrawRect(100, 0, 100, 200, p2);
        });
        var liveCanvasBytes = MakePng(900, 640, c => c.Clear(SKColors.White));
        var reqBodies = new List<string>();
        var turnNum = 0;
        using var desktopHandler = new FakeHttpHandler(body =>
        {
            reqBodies.Add(body);
            var n = Interlocked.Increment(ref turnNum);
            if (n == 1)
            {
                return (HttpStatusCode.OK, """
                    {
                      "id":"chatcmpl-d1","object":"chat.completion","created":1700000000,"model":"test-vision",
                      "choices":[{
                        "index":0,
                        "message":{
                          "role":"assistant",
                          "tool_calls":[{
                            "id":"call_inspect_1",
                            "type":"function",
                            "function":{
                              "name":"desktop_act",
                              "arguments":"{\"intention\":\"校准画布并取色\",\"steps\":[{\"action\":\"inspect_region\",\"x\":200,\"y\":120,\"to_x\":760,\"to_y\":560,\"ref_box\":[0,0,100,100],\"sample_points\":[[25,50],[75,50]]}]}"
                            }
                          }]
                        },
                        "finish_reason":"tool_calls"
                      }]
                    }
                    """);
            }
            return (HttpStatusCode.OK, """
                {
                  "id":"chatcmpl-d2","object":"chat.completion","created":1700000000,"model":"test-vision",
                  "choices":[{
                    "index":0,
                    "message":{
                      "role":"assistant",
                      "tool_calls":[{
                        "id":"call_click_2",
                        "type":"function",
                        "function":{
                          "name":"desktop_act",
                          "arguments":"{\"intention\":\"开始绘制\",\"steps\":[{\"action\":\"click\",\"x\":300,\"y\":250}]}"
                        }
                      }]
                    },
                    "finish_reason":"tool_calls"
                  }]
                }
                """);
        });
        using var desktopHttp = new HttpClient(desktopHandler);
        using var desktopTransport = new HttpClientPipelineTransport(desktopHttp);
        var model = new EffectiveOpenAiModel("custom", "test", "https://api.example.invalid/v1", "k", "test-vision",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.ChatCompletions);
        var req = new RoleModelRequest(AiModelRole.ComputerUse, "p1", model, 30, CapabilitySupport.Supported, true, false);
        var refMedia = new[] { new ComputerUseReferenceMedia("ref.png", splitRefBytes, "image/png", 200, 200, 200, 200) };
        var desktopPlanner = new DesktopUsePlanner(req, "Draw reference on canvas", isDesktop: true, transport: desktopTransport, referenceMedia: refMedia);

        var desktopFrame = new ComputerUseFrame(liveCanvasBytes, "image/png", 900, 640, "PaintApp", "cap-1", [], IsDesktop: true)
        {
            FrontmostWindowKey = "PaintApp"
        };
        var dec1 = await desktopPlanner.DecideAsync(desktopFrame, "", 0, CancellationToken.None);
        if (dec1.Steps.Count != 1
            || dec1.Steps[0].Action != "inspect_region"
            || dec1.Steps[0].RefBox is not { Count: 4 }
            || dec1.Steps[0].SamplePoints is not { Count: 2 })
            throw new InvalidOperationException("DesktopUsePlanner failed to parse inspect_region ref_box and sample_points.");

        if (!NativeDesktopSession.TryCreateRegionCrop(desktopFrame, dec1.Steps[0], out var crop, out var cropErr) || crop is null)
            throw new InvalidOperationException($"NativeDesktopSession.TryCreateRegionCrop failed: {cropErr}");
        desktopPlanner.RecordExecution(desktopFrame, dec1,
            new DesktopBatchExecutionResult(true, 1, 1, false, false, "Step 1: inspect_region ok", InspectedRegions: [crop]));

        _ = await desktopPlanner.DecideAsync(desktopFrame, "Step 1: inspect_region ok", 1, CancellationToken.None);
        var turn2Req = reqBodies[^1];
        if (!turn2Req.Contains("CALIBRATED 1:1 COORDINATE GRID ACTIVE", StringComparison.Ordinal)
            || !turn2Req.Contains("x=200..760, y=120..560", StringComparison.Ordinal)
            || !turn2Req.Contains("#1D4ED8", StringComparison.OrdinalIgnoreCase)
            || !turn2Req.Contains("#F59E0B", StringComparison.OrdinalIgnoreCase)
            || !turn2Req.Contains("pixel match=", StringComparison.Ordinal))
            throw new InvalidOperationException($"Desktop Turn-1 inspect_region calibration + eyedropper + 3-panel diff missing expected data: {turn2Req[..Math.Min(1200, turn2Req.Length)]}");

        // 4. DesktopStagnationGuard exempts inspect_region from unchanged-frame abort and warns on 3rd unchanged window cycle.
        var guard = new ComputerUseService.DesktopStagnationGuard();
        for (var i = 0; i < 6; i++)
        {
            var inspectOut = guard.Evaluate(fpGreen,
                new DesktopBatchExecutionResult(true, 1, 1, false, false, "inspect", FinalFingerprint: fpGreen, InspectedRegions: [crop]));
            if (inspectOut.ShouldAbort || !string.IsNullOrEmpty(inspectOut.Warning))
                throw new InvalidOperationException("DesktopStagnationGuard must not penalize read-only inspect_region turns as unchanged-frame stagnation.");
        }

        var fpWinA = DesktopFrameAnalyzer.ComputeFingerprint(isoGreen, "WinA", 128, 128);
        var fpWinB = DesktopFrameAnalyzer.ComputeFingerprint(isoRed, "WinB", 128, 128);
        var sawDesktopCycleWarn = false;
        for (var i = 0; i < 6; i++)
        {
            var fp = (i % 2 == 0) ? fpWinA : fpWinB;
            var res = guard.Evaluate(null, new DesktopBatchExecutionResult(
                true, 1, 1, StoppedForWindowChange: true, StoppedForHuman: false, "switch",
                FinalFingerprint: fp, FrontmostWindowKey: fp.FrontmostWindowKey));
            if (!string.IsNullOrEmpty(res.Warning) && res.Warning.Contains("[CYCLE WARNING]", StringComparison.Ordinal))
                sawDesktopCycleWarn = true;
        }
        if (!sawDesktopCycleWarn)
            throw new InvalidOperationException("DesktopStagnationGuard must emit [CYCLE WARNING] on 3rd return to an unchanged window state.");
    }

    private sealed class SimpleTestLocalization : ILocalizationService
    {
        public string CurrentLanguage => "en-US";
        public IReadOnlyList<string> AvailableLanguages => ["en-US", "zh-CN"];
        public IReadOnlyList<string> AvailableLanguageNames => ["English", "简体中文"];
        public int GetLanguageIndex(string languageCode) => languageCode == "zh-CN" ? 1 : 0;
        public void SwitchLanguage(string languageCode) { }
        public string GetString(string key) => key;
        public string GetString(string key, string defaultValue) => string.IsNullOrEmpty(defaultValue) ? key : defaultValue;
        public event EventHandler? LanguageChanged { add { } remove { } }
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
    }

    private sealed class FakeHttpHandler(Func<string, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var (status, reply) = respond(body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task VerifyPortalClipboardWireAsync(string service)
    {
        var address = Tmds.DBus.Protocol.DBusAddress.Session ?? throw new InvalidOperationException("No test D-Bus session.");
        using var bus = new Tmds.DBus.Protocol.DBusConnection(address);
        await bus.ConnectAsync();
        const string sessionPath = "/org/freedesktop/portal/desktop/session/test/athena";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var clipboard = await PortalClipboard.AttachAsync(bus, sessionPath, _ => { }, cts.Token, service);
        if (!await PortalClipboard.RequestAsync(bus, sessionPath, cts.Token, service))
            throw new InvalidOperationException("PortalClipboard.RequestAsync failed against test portal.");
        await Task.Delay(120, cts.Token);
        bool shortcutSent = false;
        bool pasted = await clipboard.PasteTextAsync("Hi！文件传输助手", async ct =>
        {
            shortcutSent = true;
            var w = bus.GetMessageWriter();
            Tmds.DBus.Protocol.MessageBuffer msg;
            try
            {
                w.WriteMethodCallHeader(service, "/org/freedesktop/portal/desktop", "athena.test.Trigger", "SimulatePaste", "s");
                w.WriteString("UTF8_STRING");
                msg = w.CreateMessage();
            }
            finally { w.Dispose(); }
            await bus.CallMethodAsync(msg).WaitAsync(ct);
        }, cts.Token);
        if (!shortcutSent || !pasted)
            throw new InvalidOperationException("PortalClipboard.PasteTextAsync did not complete transfer on simulated paste.");
        // Allow the test portal to read back the restored clipboard before starting a second paste.
        await Task.Delay(80, cts.Token);
        // Second call without any SelectionTransfer must report false instead of succeeding silently.
        bool silentPasted = await clipboard.PasteTextAsync("ignored-when-unfocused", _ => Task.CompletedTask, cts.Token);
        if (silentPasted)
            throw new InvalidOperationException("PortalClipboard.PasteTextAsync must report false when no control reads the clipboard.");
        Console.WriteLine("[PASS] PortalClipboard D-Bus wire transfer, UTF-8 FD write/EOF, restore and no-reader detection");
    }

    // Explicit opt-in only. Uses the same interactive tool, configured vision role, native
    // permission picker and capture/input implementation as chat. Never run as part of unattended CI.
    internal static int RunLive(string goal)
    {
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        using var stop = new CancellationTokenSource();
        var run = Task.Run(async () =>
        {
            try { return await RunLiveAsync(goal); }
            finally { stop.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(stop.Token);
        return run.GetAwaiter().GetResult();
    }

    private static async Task<int> RunLiveAsync(string goal)
    {
        var path = Environment.GetEnvironmentVariable("ATHENA_DESKTOP_SMOKE_CONFIG")
            ?? throw new InvalidOperationException("Specify a Computer Use model configuration for the live desktop smoke.");
        var config = JsonSerializer.Deserialize<AppConfig>(await File.ReadAllTextAsync(path),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException("Missing smoke model configuration.");
        var settings = new HeadlessConfigService(config);
        await using var browser = new EmbeddedBrowser(settings);
        var probes = new ModelRoleProbeService();
        await using var service = new ComputerUseService(settings, Log.Logger, browser, probes) { CursorDisplay = new DesktopCursorDisplay() };
        string? previewPath = Environment.GetEnvironmentVariable("ATHENA_DESKTOP_SMOKE_PREVIEW");
        string? fixtureCheck = Environment.GetEnvironmentVariable("ATHENA_DESKTOP_SMOKE_CHECK");
        if (fixtureCheck is not null)
        {
            // Resolve the capability probe before the fixture asks the desktop user to yield the keyboard.
            var model = probes.Resolve(config, AiModelRole.ComputerUse);
            if (probes.NeedsVisionProof(model))
                await probes.TestAsync(model, CancellationToken.None);
            CheckFixture(fixtureCheck, "begin", 90000);
        }
        service.ProgressChanged += p =>
        {
            // A live fixture can assert its workspace and foreground window before an image leaves the process.
            if (fixtureCheck is not null && p.Frame is not null && p.Phase is ComputerUsePhase.Observing or ComputerUsePhase.Moving)
                CheckFixture(fixtureCheck, "check", 3000);
            var digest = p.Phase == ComputerUsePhase.Observing && p.Frame is { } f
                ? Convert.ToHexString(SHA256.HashData(f.Image))[..12] : "";
            if (previewPath is not null && p.Phase == ComputerUsePhase.Observing && p.Frame is { } frame)
            {
                File.WriteAllBytes(previewPath + ".new", frame.Image);
                File.Move(previewPath + ".new", previewPath, true);
            }
            Console.WriteLine($"Desktop {p.Phase} {p.Frame?.Width}x{p.Frame?.Height} {digest} {p.Detail}");
        };
        using var interactive = ToolApprovalContext.EnterInteractive(goal);
        var result = await new ComputerUseFunctions(service).RunComputerTaskAsync(goal);
        Console.WriteLine(result.ToJson());
        if (PortalDesktopSession.IsWayland && Environment.GetEnvironmentVariable("ATHENA_DESKTOP_SMOKE_VERIFY_RESTORE") == "1")
        {
            if (!PortalRestoreToken.ForUser().IsAvailable) throw new InvalidOperationException("GNOME did not grant persistent desktop access.");
            using var restoreLimit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var timer = Stopwatch.StartNew();
            await using IComputerUseSession resumed = await PortalDesktopSession.OpenAsync(restoreLimit.Token);
            var frame = await resumed.ObserveAsync(restoreLimit.Token);
            Console.WriteLine($"[PASS] Fresh portal connection restored the authorized {frame.Width}x{frame.Height} monitor in {timer.ElapsedMilliseconds} ms.");
        }
        return result.Success ? 0 : 1;
    }

    private static void CheckFixture(string executable, string phase, int timeoutMs)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, ArgumentList = { phase } };
        using var check = Process.Start(start) ?? throw new InvalidOperationException("The desktop fixture check could not start.");
        if (!check.WaitForExit(timeoutMs))
        {
            check.Kill(entireProcessTree: true);
            throw new TimeoutException("The desktop fixture check timed out.");
        }
        if (check.ExitCode != 0) throw new InvalidOperationException("The desktop left the expected test workspace or window.");
    }
}
