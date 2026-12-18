using System.Net;
using System.Text;
using System.Text.Json;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

internal static class BrowserPlannerAndCursorTests
{
    public static async Task RunAsync()
    {
        await VerifyMultiTurnFunctionCallingAndImagePruningAsync();
        await VerifyResponsesFallbackChainAsync();
        await VerifyEffortFallbackOnEmptyIncompleteAndCachingAsync();
        await VerifyEffortFallbackOnChat400Async();
        VerifyRepeatedToolFailureGuardErrorStreak();
        await VerifyBrowserTaskControlBoundedHandoffTimeoutAsync();
        VerifyBrowserStagnationGuard();
        await VerifyReferenceMediaPinningAndMultiStepDragPathAsync();
        VerifyPartialProgressTrackerPayload();
        await VerifyCuaLongHorizonMemoryCycleGuardAndVisualQaAsync();
        VerifyStatefulCursorRendering();
        Console.WriteLine("[PASS] BrowserUsePlanner effort fallback, stagnation guard, partial progress payload, bounded handoff timeout, error-streak breaker, and minimalist cursor/shield rendering");
    }

    private static async Task VerifyMultiTurnFunctionCallingAndImagePruningAsync()
    {
        var requests = new List<JsonElement>();
        var round = 0;
        using var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            requests.Add(doc.RootElement.Clone());
            var n = Interlocked.Increment(ref round);
            var toolName = n < 5 ? "browser_act" : "browser_finish";
            var toolArgs = n < 5
                ? JsonSerializer.Serialize(new
                {
                    intention = $"step {n}",
                    notes = $"fact-{n}",
                    steps = new object[] { new { action = "wait", wait_ms = 200 } }
                })
                : """{"success":true,"summary":"All 4 batches completed"}""";
            var respJson = JsonSerializer.Serialize(new
            {
                id = $"chatcmpl-{n}",
                @object = "chat.completion",
                created = 1785580000,
                model = "vision-chat",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = "tool_calls",
                        message = new
                        {
                            role = "assistant",
                            content = (string?)null,
                            tool_calls = new[]
                            {
                                new
                                {
                                    id = $"call_{n}",
                                    type = "function",
                                    function = new { name = toolName, arguments = toolArgs }
                                }
                            }
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);

        using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);
        var model = new EffectiveOpenAiModel("custom", "test", "https://chat.test.invalid/v1", "k", "vision-chat",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.ChatCompletions);
        var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "p1", model, 30, CapabilitySupport.Supported, true, false);
        var planner = new BrowserUsePlanner(roleReq, "Check trains", transport, actionRetryCount: 1,
            imageClearThreshold: 4, imageClearBatch: 2);

        var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
        for (var step = 0; step < 5; step++)
        {
            var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, $"Page {step}", null, [],
                BrowserUri: new Uri($"https://example.org/p{step}"));
            var decision = await planner.DecideAsync(frame, $"prev-{step}", step, CancellationToken.None);
            if (step < 4)
            {
                Assert(decision.Kind == BrowserDecisionKind.Act && decision.Steps.Count == 1 && decision.Steps[0].Action == "wait",
                    "Planner must parse browser_act tool call with wait step.");
                planner.RecordExecution(frame, decision, new BrowserBatchExecutionResult(true, 1, 1, false, false, $"Waited step {step}"));
            }
            else
            {
                Assert(decision.Kind == BrowserDecisionKind.Finish && decision.Success,
                    "Planner must parse browser_finish tool call.");
            }
        }

        Assert(planner.ClearedImageCount == 2, $"Expected 2 cleared images after 4-turn threshold, got {planner.ClearedImageCount}.");
        var lastReq = requests[^1];
        Assert(!lastReq.TryGetProperty("temperature", out _), "ComputerUse auxiliary role must never send temperature.");
        Assert(lastReq.TryGetProperty("tools", out var toolsEl) && toolsEl.GetArrayLength() == 3,
            "ChatCompletions browser planner must declare 3 browser tools.");
        var lastMessages = lastReq.GetProperty("messages").EnumerateArray().ToArray();
        var imagePartCount = lastMessages.Sum(m =>
            m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Count(p => p.TryGetProperty("type", out var t) && t.GetString() == "image_url")
                : 0);
        Assert(imagePartCount == 3, $"Expected 3 active images after grow-only pruning, got {imagePartCount}.");
    }

    private static async Task VerifyResponsesFallbackChainAsync()
    {
        var callCount = 0;
        var structuredRejected = false;
        using var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                Assert(doc.RootElement.TryGetProperty("tools", out _), "Attempt 1 must start in FunctionCalling mode.");
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"tools unsupported for vision model"}}""",
                        Encoding.UTF8, "application/json")
                };
            }
            if (n == 2)
            {
                Assert(!doc.RootElement.TryGetProperty("tools", out _)
                    && doc.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString() == "json_schema",
                    "Attempt 2 must downgrade to JsonSchema mode.");
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"json_schema rejected"}}""",
                        Encoding.UTF8, "application/json")
                };
            }
            Assert(!doc.RootElement.TryGetProperty("tools", out _) && !doc.RootElement.TryGetProperty("text", out _),
                "Attempt 3 must downgrade to PlainJson mode.");
            var ok = JsonSerializer.Serialize(new
            {
                id = "resp_fallback",
                @object = "response",
                created_at = 1785580000,
                status = "completed",
                model = "vision-resp",
                output = new[]
                {
                    new
                    {
                        id = "msg_1",
                        type = "message",
                        role = "assistant",
                        status = "completed",
                        content = new[]
                        {
                            new
                            {
                                type = "output_text",
                                text = """<think>check schedule</think> {"kind":"act","intention":"查询车次","steps":[{"action":"wait","wait_ms":400},{"action":"extract","extract_kind":"table"}]}""",
                                annotations = Array.Empty<object>()
                            }
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);

        using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);
        var model = new EffectiveOpenAiModel("custom", "test", "https://resp.test.invalid/v1", "k", "vision-resp",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.Responses);
        var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "p2", model, 30, CapabilitySupport.Supported, true, false);
        var planner = new BrowserUsePlanner(roleReq, "Fallback test", transport, actionRetryCount: 1,
            onStructuredOutputRejected: () => structuredRejected = true);

        var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
        var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, "Test page", null, [],
            BrowserUri: new Uri("https://example.org/"));
        var decision = await planner.DecideAsync(frame, "", 0, CancellationToken.None);

        Assert(callCount == 3 && structuredRejected && planner.WireMode == BrowserPlannerWireMode.PlainJson,
            "Planner must cleanly downgrade FunctionCalling -> JsonSchema -> PlainJson on 400 invalid_request errors.");
        Assert(decision.Kind == BrowserDecisionKind.Act && decision.Steps.Count == 2
            && decision.Steps[0].Action == "wait" && decision.Steps[1].Action == "extract"
            && decision.Intention == "查询车次",
            "PlainJson fallback must strip <think> and parse multi-step batch decisions.");
    }

    private static async Task VerifyEffortFallbackOnEmptyIncompleteAndCachingAsync()
    {
        // Reproduces TencentTokenHub glm-5.3-flashx exact behavior:
        // effort="minimal" returns HTTP 200 {"object":"response","output_text":"","status":"incomplete"}
        // while effort="low" returns status="completed" with function_call!
        var seenEfforts = new List<string>();
        ReasoningEffort? cachedWorking = null;
        using var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var effort = doc.RootElement.TryGetProperty("reasoning", out var r) && r.TryGetProperty("effort", out var e)
                ? e.GetString() ?? "(null)"
                : "(omitted)";
            seenEfforts.Add(effort);

            if (effort == "minimal")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"resp_inc","object":"response","created_at":1785580000,"model":"glm-5.3-flashx","status":"incomplete","output":[]}""",
                        Encoding.UTF8, "application/json")
                };
            }

            var ok = JsonSerializer.Serialize(new
            {
                id = "resp_ok",
                @object = "response",
                created_at = 1785580000,
                status = "completed",
                model = "glm-5.3-flashx",
                output = new[]
                {
                    new
                    {
                        id = "fc_1",
                        type = "function_call",
                        call_id = "call_1",
                        name = "browser_finish",
                        arguments = """{"success":true,"summary":"Effort fallback worked"}""",
                        status = "completed"
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);

        var model = new EffectiveOpenAiModel("custom", "tokenhub", "https://tokenhub.test.invalid/v1", "k", "glm-5.3-flashx",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.Responses, Effort: ReasoningEffort.Minimal);
        var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "th", model, 30, CapabilitySupport.Supported, true, false, ReasoningEffort.Minimal);
        var planner = new BrowserUsePlanner(roleReq, "Test effort fallback", transport, actionRetryCount: 1,
            onEffortResolved: eff => cachedWorking = eff);

        var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
        var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, "Page", null, [], BrowserUri: new Uri("https://example.org/"));
        var decision = await planner.DecideAsync(frame, "", 0, CancellationToken.None);

        Assert(decision.Kind == BrowserDecisionKind.Finish && decision.Success,
            "Planner must recover from HTTP 200 empty status=incomplete by switching reasoning effort.");
        Assert(seenEfforts.Count == 2 && seenEfforts[0] == "minimal" && seenEfforts[1] == "low",
            $"Expected effort fallback [minimal -> low], got [{string.Join(", ", seenEfforts)}].");
        Assert(cachedWorking == ReasoningEffort.Low && planner.ActiveEffort == ReasoningEffort.Low,
            $"Expected resolved effort Low to be cached, got {cachedWorking}.");
        Assert(planner.WireMode == BrowserPlannerWireMode.FunctionCalling,
            "Effort fallback must keep FunctionCalling wire mode intact.");
    }

    private static async Task VerifyEffortFallbackOnChat400Async()
    {
        var seenEfforts = new List<string>();
        using var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var effort = doc.RootElement.TryGetProperty("reasoning_effort", out var e) ? e.GetString() ?? "(null)" : "(omitted)";
            seenEfforts.Add(effort);
            if (effort != "(omitted)")
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"rejected by an internal MaaS component: unsupported reasoning_effort"}}""",
                        Encoding.UTF8, "application/json")
                };
            }
            var ok = JsonSerializer.Serialize(new
            {
                id = "chatcmpl_ok",
                @object = "chat.completion",
                created = 1785580000,
                model = "glm-5.3-flashx",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = "tool_calls",
                        message = new
                        {
                            role = "assistant",
                            content = (string?)null,
                            tool_calls = new[]
                            {
                                new
                                {
                                    id = "c1",
                                    type = "function",
                                    function = new { name = "browser_finish", arguments = """{"success":true,"summary":"Recovered by omitting reasoning_effort"}""" }
                                }
                            }
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);

        var model = new EffectiveOpenAiModel("custom", "chat", "https://chat.test.invalid/v1", "k", "glm-5.3-flashx",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.ChatCompletions, Effort: ReasoningEffort.Low);
        var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "p3", model, 30, CapabilitySupport.Supported, true, false, ReasoningEffort.Low);
        var planner = new BrowserUsePlanner(roleReq, "Test chat 400 effort fallback", transport, actionRetryCount: 1);

        var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
        var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, "Page", null, [], BrowserUri: new Uri("https://example.org/"));
        var decision = await planner.DecideAsync(frame, "", 0, CancellationToken.None);

        Assert(decision.Kind == BrowserDecisionKind.Finish && decision.Success, "Chat 400 effort rejection must fall back to omitted effort.");
        Assert(seenEfforts[^1] == "(omitted)" && planner.ActiveEffort == ReasoningEffort.Auto,
            $"Expected final effort Auto/(omitted), got {planner.ActiveEffort} via [{string.Join(", ", seenEfforts)}].");
        Assert(planner.WireMode == BrowserPlannerWireMode.FunctionCalling, "Effort rejection must not drop FunctionCalling unnecessarily.");
    }

    private static void VerifyRepeatedToolFailureGuardErrorStreak()
    {
        var guard = new RepeatedToolFailureGuard(limit: 3);
        const string err = "The Computer Use model response ended with status Incomplete.";
        guard.Record("run_computer_task", """{"startingUrl":"https://www.12306.cn"}""", succeeded: false, err);
        guard.Record("run_computer_task", """{"startingUrl":"https://trains.ctrip.com"}""", succeeded: false, err);
        Assert(!guard.ShouldBlock("run_computer_task", """{"startingUrl":"https://www.baidu.com"}"""),
            "Guard must allow up to 2 failures before blocking on the 3rd.");
        guard.Record("run_computer_task", """{"startingUrl":"https://www.baidu.com"}""", succeeded: false, err);
        Assert(guard.ShouldBlock("run_computer_task", """{"startingUrl":"https://flights.ctrip.com"}"""),
            "Guard must block after 3 consecutive identical-error failures even when startingUrl changes.");
        var msg = guard.BuildBlockedMessage("run_computer_task", """{"startingUrl":"https://flights.ctrip.com"}""");
        Assert(msg.Contains("same underlying error", StringComparison.OrdinalIgnoreCase),
            "Blocked message must explain why changing URLs/arguments will not fix a provider/model error.");

        guard.Record("run_computer_task", """{"startingUrl":"https://ok.example"}""", succeeded: true);
        Assert(!guard.ShouldBlock("run_computer_task", """{"startingUrl":"https://ok.example"}"""),
            "A successful call must clear the error streak.");
    }

    private static async Task VerifyBrowserTaskControlBoundedHandoffTimeoutAsync()
    {
        using var deadline = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        string? pausedReason = null;
        BrowserPauseKind? pausedKind = null;
        using var control = new BrowserTaskControl(
            run.Token,
            deadline,
            activeLimit: TimeSpan.FromSeconds(10),
            paused: (reason, kind) => { pausedReason = reason; pausedKind = kind; },
            resumed: () => { },
            handoffIdleLimit: TimeSpan.FromMilliseconds(220),
            wallClockCeiling: TimeSpan.FromSeconds(5));

        control.Pause("Please complete login CAPTCHA", BrowserPauseKind.AgentHandoff);
        Assert(control.IsPaused && pausedKind == BrowserPauseKind.AgentHandoff && pausedReason == "Please complete login CAPTCHA",
            "Handoff pause must record kind and reason.");

        var timedOut = false;
        try
        {
            await control.NextObservationAsync(run.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = control.TimedOutWhilePaused;
        }
        Assert(timedOut, "Unanswered handoff pause MUST time out cleanly instead of hanging indefinitely.");
    }

    private static void VerifyBrowserStagnationGuard()
    {
        var guard = new ComputerUseService.BrowserStagnationGuard();
        var noOpImg = new BrowserBatchExecutionResult(true, 1, 1, false, false, "NO EFFECT",
            HadAnyEffect: false, NoOpTargetKey: "xy:240,192", HitNonInteractiveElement: true);

        var r1 = guard.Evaluate(noOpImg);
        Assert(!r1.ShouldAbort && r1.Warning is null, "1st no-op should not abort.");
        var r2 = guard.Evaluate(noOpImg);
        Assert(!r2.ShouldAbort && r2.Warning is not null && r2.Warning.Contains("STAGNATION WARNING", StringComparison.Ordinal),
            "2nd consecutive no-op on same target must emit STAGNATION WARNING.");
        var r3 = guard.Evaluate(noOpImg);
        Assert(r3.ShouldAbort && r3.Message.Contains("infinite loop", StringComparison.OrdinalIgnoreCase),
            "3rd consecutive no-op on same target must abort the loop.");

        // Identical PageFingerprint across repeated extract turns on a dead-end page must warn at turns 4-5 and abort at turn 6!
        guard.Reset();
        var staticExtract = new BrowserBatchExecutionResult(true, 1, 1, false, false, "Extracted text",
            ExtractedData: "Static page with zero controls", HadAnyEffect: true, FinalFingerprint: "http://dead|tok|0,0|0|0|0|10|abc|v1|def|body|");
        Assert(!guard.Evaluate(staticExtract).ShouldAbort, "Turn 1 on static page must not abort.");
        Assert(!guard.Evaluate(staticExtract).ShouldAbort, "Turn 2 on static page must not abort.");
        Assert(!guard.Evaluate(staticExtract).ShouldAbort, "Turn 3 on static page must not abort.");
        var f4 = guard.Evaluate(staticExtract);
        Assert(!f4.ShouldAbort && f4.Warning is not null && f4.Warning.Contains("STAGNATION WARNING", StringComparison.Ordinal),
            "Turn 4 with identical fingerprint must emit STAGNATION WARNING even after extract.");
        var f5 = guard.Evaluate(staticExtract);
        Assert(!f5.ShouldAbort && f5.Warning is not null && f5.Warning.Contains("STAGNATION WARNING", StringComparison.Ordinal),
            "Turn 5 with identical fingerprint must emit STAGNATION WARNING.");
        var f6 = guard.Evaluate(staticExtract);
        Assert(f6.ShouldAbort && f6.Message.Contains("dead-end", StringComparison.OrdinalIgnoreCase),
            "Turn 6 with identical fingerprint must abort cleanly.");

        // Persistent mandatory blocking gate must warn immediately and auto-escalate to AgentHandoff by turn 3!
        guard.Reset();
        var gateHit = new BrowserBatchExecutionResult(true, 1, 1, false, false, "Tried close",
            HadAnyEffect: true, FinalFingerprint: "https://flights.ctrip.com/|t1|0,0|0|1|12|100|h1|v1|i1|body|login",
            HasBlockingGate: true, BlockingGateDismissible: false, BlockingGateKind: "login", BlockingGateSummary: "账号登录");
        var g1 = guard.Evaluate(gateHit);
        Assert(!g1.ShouldHandoff && g1.Warning is not null && g1.Warning.Contains("BLOCKING GATE", StringComparison.Ordinal),
            "1st turn with non-dismissible blocking gate must emit immediate BLOCKING GATE directive.");
        var g2 = guard.Evaluate(gateHit with { FinalFingerprint = "https://flights.ctrip.com/|t2|0,0|0|1|12|100|h2|v2|i1|body|login" });
        Assert(!g2.ShouldHandoff && g2.Warning is not null && g2.Warning.Contains("BLOCKING GATE WARNING", StringComparison.Ordinal),
            "2nd turn with persistent blocking gate must emit BLOCKING GATE WARNING even across reload/URL change.");
        var g3 = guard.Evaluate(gateHit with { FinalFingerprint = "https://flights.ctrip.com/|t3|0,0|0|1|12|100|h3|v3|i1|body|login" });
        Assert(g3.ShouldHandoff && !g3.ShouldAbort,
            "3rd turn with persistent blocking gate must auto-escalate to AgentHandoff instead of looping or failing.");
    }

    private static async Task VerifyReferenceMediaPinningAndMultiStepDragPathAsync()
    {
        // 1. Verify ComputerUseMediaLoader loads, normalizes, and auto-inherits user-turn image attachments.
        var tempDir = Directory.CreateTempSubdirectory("athena-cu-media-");
        try
        {
            var imgPath = Path.Combine(tempDir.FullName, "ref.webp");
            using (var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(320, 240)))
            {
                surface.Canvas.Clear(SkiaSharp.SKColors.RoyalBlue);
                using var snap = surface.Snapshot();
                using var encoded = snap.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 90);
                File.WriteAllBytes(imgPath, encoded.ToArray());
            }

            var loaded = ComputerUseMediaLoader.ResolveAndLoad([imgPath], null, null, out var err);
            Assert(err is null && loaded.Count == 1
                && loaded[0].MimeType is "image/png" or "image/jpeg"
                && loaded[0].OriginalWidth == 320 && loaded[0].OriginalHeight == 240,
                $"WebP reference image must normalize to PNG/JPEG with original dimensions preserved (err={err}).");

            var fakeAttachment = new ChatAttachment
            {
                FileName = "ref.webp",
                StoredPath = imgPath,
                Kind = AttachmentKind.Image,
                MimeType = "image/webp"
            };
            var mediaCtx = new Athena.UI.Services.SubAgents.ToolConversationMediaContext(
                AllowImageAccess: true,
                WorkspaceDirectory: tempDir.FullName,
                ActiveScopeDirectories: [],
                LatestUserTurnImageAttachments: [fakeAttachment],
                ConversationImageAttachments: [fakeAttachment]);

            var inherited = ComputerUseMediaLoader.ResolveAndLoad(null, mediaCtx, null, out var inheritErr);
            Assert(inheritErr is null && inherited.Count == 1 && inherited[0].Label == "ref.webp",
                "Omitted mediaPaths must auto-inherit image attachments from the latest user turn.");

            var optedOut = ComputerUseMediaLoader.ResolveAndLoad([], mediaCtx, null, out var optOutErr);
            Assert(optOutErr is null && optedOut.Count == 0,
                "Explicit empty mediaPaths=[] must opt out of auto-inheriting attachments.");

            var byName = ComputerUseMediaLoader.ResolveAndLoad(["ref.webp"], mediaCtx, null, out var byNameErr);
            Assert(byNameErr is null && byName.Count == 1,
                "mediaPaths must resolve conversation attachment filenames.");

            // 2. Verify BrowserUsePlanner pins reference media across image pruning and parses 12-step drag/drag_path batch!
            var requests = new List<JsonElement>();
            var callIndex = 0;
            using var handler = new DelegateHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                requests.Add(doc.RootElement.Clone());
                var n = Interlocked.Increment(ref callIndex);
                string toolName;
                string toolArgs;
                if (n == 1)
                {
                    var steps = new List<object>
                    {
                        new { action = "drag", x = 100, y = 100, to_x = 200, to_y = 200 },
                        new { action = "drag_path", points = new[] { new[] { 120, 120 }, new[] { 150, 140 }, new[] { 180, 130 } } }
                    };
                    for (var k = 0; k < 10; k++)
                        steps.Add(new { action = "drag", x = 100 + k * 5, y = 220, to_x = 120 + k * 5, to_y = 250 });
                    toolName = "browser_act";
                    toolArgs = JsonSerializer.Serialize(new { intention = "draw batch", steps });
                }
                else if (n < 5)
                {
                    toolName = "browser_act";
                    toolArgs = """{"intention":"wait","steps":[{"action":"wait","wait_ms":100}]}""";
                }
                else
                {
                    toolName = "browser_finish";
                    toolArgs = """{"success":true,"summary":"Done"}""";
                }
                var respJson = JsonSerializer.Serialize(new
                {
                    id = $"chatcmpl-ref-{n}",
                    @object = "chat.completion",
                    created = 1785580000,
                    model = "vision-chat",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            finish_reason = "tool_calls",
                            message = new
                            {
                                role = "assistant",
                                content = (string?)null,
                                tool_calls = new[]
                                {
                                    new { id = $"call_ref_{n}", type = "function", function = new { name = toolName, arguments = toolArgs } }
                                }
                            }
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(respJson, Encoding.UTF8, "application/json")
                };
            });
            using var http = new HttpClient(handler, disposeHandler: false);
            using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);
            var model = new EffectiveOpenAiModel("custom", "test", "https://chat.test.invalid/v1", "k", "vision-chat",
                Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.ChatCompletions);
            var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "p1", model, 30, CapabilitySupport.Supported, true, false);
            var planner = new BrowserUsePlanner(roleReq, "Draw portrait", transport, actionRetryCount: 1,
                imageClearThreshold: 4, imageClearBatch: 2, referenceMedia: loaded);

            var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
            for (var step = 0; step < 5; step++)
            {
                var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, $"Canvas {step}", null, [],
                    BrowserUri: new Uri("https://sketch.io/sketchpad/"));
                var decision = await planner.DecideAsync(frame, "", step, CancellationToken.None);
                if (step == 0)
                {
                    Assert(decision.Steps.Count == 12
                        && decision.Steps[0].Action == "drag"
                        && decision.Steps[1].Action == "drag_path"
                        && decision.Steps[1].Points is { Count: 3 },
                        $"Planner must support >8 batch steps plus drag & drag_path (got {decision.Steps.Count}).");
                }
                if (step < 4)
                    planner.RecordExecution(frame, decision, new BrowserBatchExecutionResult(true, decision.Steps.Count, decision.Steps.Count, false, false, "ok"));
            }

            Assert(planner.ClearedImageCount == 2, "Old observation screenshots must still be pruned.");
            var finalMessages = requests[^1].GetProperty("messages").EnumerateArray().ToArray();
            var latestUserParts = finalMessages[^1].GetProperty("content").EnumerateArray().ToArray();
            var latestUserImages = latestUserParts.Count(p => p.TryGetProperty("type", out var t) && t.GetString() == "image_url");
            Assert(latestUserImages == 2,
                $"Latest turn must carry both the 1 fresh gridded reference image and the current observation screenshot side-by-side (got {latestUserImages}).");
            var archivedTurn0IsPlainText = finalMessages[1].GetProperty("content").ValueKind == JsonValueKind.String;
            Assert(archivedTurn0IsPlainText,
                "Archived Turn 0 must not duplicate the reference image once it is paired directly with the latest turn.");

            // 2b. Verify visual coordinate grid, pixel ruler, and magnified region crop rendering.
            var (refGridBytes, _) = ComputerUseMediaLoader.RenderReferencePercentageGrid(loaded[0].ImageBytes, loaded[0].MimeType);
            using (var refGridBmp = SkiaSharp.SKBitmap.Decode(refGridBytes))
                Assert(refGridBmp is not null && refGridBmp.Width == 320 && refGridBmp.Height == 240,
                    "Reference percentage grid must preserve exact dimensions.");
            var (rulerBytes, _) = ComputerUseMediaLoader.RenderViewportPixelRuler(loaded[0].ImageBytes, loaded[0].MimeType);
            using (var rulerBmp = SkiaSharp.SKBitmap.Decode(rulerBytes))
                Assert(rulerBmp is not null && rulerBmp.Width == 320 && rulerBmp.Height == 240,
                    "Viewport pixel ruler must preserve exact dimensions.");
            var crop = ComputerUseMediaLoader.RenderMagnifiedRegion(loaded[0].ImageBytes, 40, 20, 200, 180, isPercentageBox: false, "canvas");
            Assert(crop is not null && crop.Value.Description.Contains("x=40..200", StringComparison.Ordinal),
                "RenderMagnifiedRegion must crop and annotate original pixel coordinates.");
            var refCrop = ComputerUseMediaLoader.RenderMagnifiedRegion(loaded[0].ImageBytes, 25, 10, 75, 60, isPercentageBox: true, "reference");
            Assert(refCrop is not null && refCrop.Value.Description.Contains("25%..75%", StringComparison.Ordinal),
                "RenderMagnifiedRegion must support percentage reference crop boxes.");
            var (mappedBytes, _) = ComputerUseMediaLoader.RenderReferencePixelMappedGrid(loaded[0].ImageBytes, loaded[0].MimeType, 50, 20, 950, 780);
            using (var mappedBmp = SkiaSharp.SKBitmap.Decode(mappedBytes))
                Assert(mappedBmp is not null && mappedBmp.Width == 320 && mappedBmp.Height == 240,
                    "RenderReferencePixelMappedGrid must preserve reference dimensions.");
            var sbs = ComputerUseMediaLoader.RenderSideBySideComparison(loaded[0].ImageBytes, loaded[0].ImageBytes, 40, 20, 200, 180, [10, 10, 80, 80], "ref.webp");
            Assert(sbs is not null && sbs.Value.Description.Contains("3-panel visual QA comparison", StringComparison.Ordinal),
                "RenderSideBySideComparison must compose synchronized reference, live, and diff panels.");
            var hexSample = ComputerUseMediaLoader.SampleReferenceColors(loaded[0].ImageBytes, [new(50, 50)], calibratedBox: null);
            Assert(hexSample is not null && hexSample.Contains("=#4", StringComparison.OrdinalIgnoreCase) && hexSample.Contains("69E", StringComparison.OrdinalIgnoreCase),
                $"SampleReferenceColors must sample RoyalBlue (~#4169E1), got '{hexSample}'.");

            // 3. Verify BrowserStagnationGuard resets stagnation when visual pixels change on a <canvas> even if DOM fingerprint stays identical.
            var guard = new ComputerUseService.BrowserStagnationGuard();
            byte[] MakeSolidPng(SkiaSharp.SKColor color)
            {
                using var s = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(64, 64));
                s.Canvas.Clear(color);
                using var snap = s.Snapshot();
                using var d = snap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                return d.ToArray();
            }
            var colors = new[] { SkiaSharp.SKColors.White, SkiaSharp.SKColors.Blue, SkiaSharp.SKColors.Red, SkiaSharp.SKColors.Green, SkiaSharp.SKColors.Yellow, SkiaSharp.SKColors.Orange, SkiaSharp.SKColors.Purple, SkiaSharp.SKColors.Black };
            for (var i = 0; i < colors.Length; i++)
            {
                var fp = DesktopFrameAnalyzer.ComputeFingerprint(MakeSolidPng(colors[i]), "https://sketch.io/sketchpad/", 64, 64);
                var outcome = guard.Evaluate(new BrowserBatchExecutionResult(true, 10, 10, false, false, "drawn", HadAnyEffect: true, FinalFingerprint: "same-dom-canvas"), fp);
                Assert(!outcome.ShouldAbort, $"Visual canvas progress at turn {i + 1} must never trigger DOM stagnation abort.");
            }
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void VerifyPartialProgressTrackerPayload()
    {
        var tracker = new ComputerUseService.BrowserRunProgressTracker();
        Assert(tracker.BuildFailurePayload("runtime_error", 100, 0, null, null) is null,
            "Empty tracker with zero observations must not emit empty partial progress.");

        var frame = new ComputerUseFrame(
            Image: [1], MimeType: "image/png", Width: 900, Height: 700,
            Tree: "携程火车票查询\nhttps://trains.ctrip.com/list\nViewport: 900x700 CSS px\n[e1] button 搜索 at (100, 100)\nG2189 嘉兴南→成都东 二等座 ¥1041",
            CaptureId: null, Elements: [], BrowserUri: new Uri("https://trains.ctrip.com/list"));
        tracker.RecordObservation(frame);
        tracker.RecordTurn(1, frame,
            new BrowserPlanDecision(BrowserDecisionKind.Act, [new BrowserStepAction("extract", ExtractKind: "table")], Intention: "提取直达车次"),
            new BrowserBatchExecutionResult(true, 1, 1, false, false, "Step 1/1 (extract): Extracted table (3 items)",
                ExtractedData: "G2189 | 嘉兴南→成都东 | ¥1041"));

        var notes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["https://trains.ctrip.com/list"] = "直达高铁 G2189 二等座 ¥1041"
        };
        tracker.SetInFlightDecision(2, "准备翻页查看下一班次");
        var payload = tracker.BuildFailurePayload("user_stopped", 180000, 1, notes, null, pauseReason: "等待扫码登录");
        Assert(payload is not null, "Tracker must produce a structured partial progress payload after exploration.");

        var json = Athena.UI.Services.Interfaces.FunctionResult
            .FailureResult("Computer Use was interrupted by user. Partial progress gathered before stopping is preserved in data.", payload)
            .ToJson();
        Assert(json.Contains("\"partialProgress\":true", StringComparison.Ordinal)
            && json.Contains("trains.ctrip.com/list", StringComparison.Ordinal)
            && json.Contains("G2189", StringComparison.Ordinal)
            && json.Contains("¥1041", StringComparison.Ordinal)
            && json.Contains("recordedNotes", StringComparison.Ordinal)
            && json.Contains("recentExtracts", StringComparison.Ordinal)
            && json.Contains("lastObservedPage", StringComparison.Ordinal)
            && json.Contains("准备翻页查看下一班次", StringComparison.Ordinal)
            && json.Contains("等待扫码登录", StringComparison.Ordinal),
            $"Failure FunctionResult JSON must preserve exploratory findings for the main model: {json}");
    }

    private static async Task VerifyCuaLongHorizonMemoryCycleGuardAndVisualQaAsync()
    {
        // 1. CompactArchivedObservation strips stale [eN] coordinates while retaining page title, URL, and text facts.
        var rawObs = """
            Observation 1, screenshot size 1120 × 760 pixels | Elapsed: 0m05s.
            Page observation:
            ERP Purchase Orders
            http://127.0.0.1:9000/s12/orders
            Viewport: 1120x760 CSS px
            [e1] button Approve at (420, 180)
            [e2] input Filter at (210, 95)
            PO-9921 Vendor=AlphaCorp Total=48200
            """;
        var compacted = BrowserUsePlanner.CompactArchivedObservation(rawObs);
        Assert(!compacted.Contains("[e1]", StringComparison.Ordinal) && !compacted.Contains("at (420, 180)", StringComparison.Ordinal),
            $"CompactArchivedObservation must strip stale interactive coordinates: {compacted}");
        Assert(compacted.Contains("ERP Purchase Orders", StringComparison.Ordinal)
            && compacted.Contains("http://127.0.0.1:9000/s12/orders", StringComparison.Ordinal)
            && compacted.Contains("PO-9921 Vendor=AlphaCorp Total=48200", StringComparison.Ordinal),
            $"CompactArchivedObservation must retain title, URL, and visible text facts: {compacted}");

        // 2. Archived Extracted data retention (>320 chars) + hard anti-inspect chaining guard (rejects 3rd consecutive inspect-only turn).
        var requests = new List<JsonElement>();
        var callCount = 0;
        using var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            requests.Add(doc.RootElement.Clone());
            var n = Interlocked.Increment(ref callCount);
            string toolArgs = n switch
            {
                1 => """{"intention":"extract table","steps":[{"action":"extract","extract_kind":"table"}]}""",
                2 => """{"intention":"inspect 1","steps":[{"action":"inspect_region","x":10,"y":10,"to_x":120,"to_y":120}]}""",
                3 => """{"intention":"inspect 2","steps":[{"action":"inspect_region","x":20,"y":20,"to_x":140,"to_y":140}]}""",
                4 => """{"intention":"inspect 3 blocked","steps":[{"action":"inspect_region","x":30,"y":30,"to_x":150,"to_y":150}]}""",
                _ => """{"intention":"click real control","steps":[{"action":"click","x":100,"y":100}]}"""
            };
            var respJson = JsonSerializer.Serialize(new
            {
                id = $"chatcmpl-cua-{n}",
                @object = "chat.completion",
                created = 1785580000,
                model = "vision-chat",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = "tool_calls",
                        message = new
                        {
                            role = "assistant",
                            content = (string?)null,
                            tool_calls = new[]
                            {
                                new
                                {
                                    id = $"call_{n}",
                                    type = "function",
                                    function = new { name = "browser_act", arguments = toolArgs }
                                }
                            }
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);
        var model = new EffectiveOpenAiModel("custom", "test", "https://chat.test.invalid/v1", "k", "vision-chat",
            Temperature: null, MaxOutputTokens: 4096, Protocol: ProviderProtocol.ChatCompletions);
        var roleReq = new RoleModelRequest(AiModelRole.ComputerUse, "p1", model, 30, CapabilitySupport.Supported, true, false);
        var planner = new BrowserUsePlanner(roleReq, "Extract ERP table then interact", transport, actionRetryCount: 1,
            imageClearThreshold: 2, imageClearBatch: 1);

        var pngStub = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7Z0WQAAAAASUVORK5CYII=");
        var frame = new ComputerUseFrame(pngStub, "image/png", 800, 600, "Orders\nhttps://erp.local/orders\nRow 1", null, [],
            BrowserUri: new Uri("https://erp.local/orders"));
        var longExtract = new string('A', 600) + "_MARKER_END_900";
        var d0 = await planner.DecideAsync(frame, "", 0, CancellationToken.None);
        planner.RecordExecution(frame, d0, new BrowserBatchExecutionResult(true, 1, 1, false, false, "Step 1/1 (extract): ok", ExtractedData: longExtract));

        var dummyCrop = new ComputerUseRegionCrop("crop", pngStub, "image/png", 10, 10, 120, 120, pngStub);
        var d1 = await planner.DecideAsync(frame, "ok", 1, CancellationToken.None);
        planner.RecordExecution(frame, d1, new BrowserBatchExecutionResult(true, 1, 1, false, false, "inspect 1", InspectedRegions: [dummyCrop]));

        var d2 = await planner.DecideAsync(frame, "ok", 2, CancellationToken.None);
        planner.RecordExecution(frame, d2, new BrowserBatchExecutionResult(true, 1, 1, false, false, "inspect 2", InspectedRegions: [dummyCrop]));

        // Turn 3: first model response tries a 3rd consecutive inspect_region-only batch -> planner rejects & retries -> accepts click.
        var d3 = await planner.DecideAsync(frame, "ok", 3, CancellationToken.None);
        Assert(callCount == 5, $"Expected planner to reject 3rd consecutive inspect_region turn and retry once (calls={callCount}).");
        Assert(d3.Kind == BrowserDecisionKind.Act && d3.Steps.Count == 1 && d3.Steps[0].Action == "click",
            $"Expected retry after anti-inspect rejection to return click action, got {d3.Steps[0].Action}.");

        // Verify archived Turn 0 preserved Extracted data past 320 chars!
        Assert(planner.ClearedImageCount >= 1, "Turn 0 screenshot must be archived after threshold=2.");
        var lastReqJson = requests[^1].GetRawText();
        Assert(lastReqJson.Contains("_MARKER_END_900", StringComparison.Ordinal),
            "Archived turn tool output must preserve Extracted data past 320 chars (up to 2800 chars).");

        // 3. Cross-page revisit cycle detection in BrowserStagnationGuard.
        var cycleGuard = new ComputerUseService.BrowserStagnationGuard();
        const string fpA = "https://erp.local/a|10|0|0|0|0|0|txA|visA";
        const string fpB = "https://erp.local/b|10|0|0|0|0|0|txB|visB";
        var sawCycleWarning = false;
        var sawCycleAbort = false;
        for (var i = 0; i < 14; i++)
        {
            var fp = (i % 2 == 0) ? fpA : fpB;
            var outcome = cycleGuard.Evaluate(new BrowserBatchExecutionResult(true, 1, 1, true, false, "nav", HadAnyEffect: true, FinalFingerprint: fp));
            if (!string.IsNullOrEmpty(outcome.Warning) && outcome.Warning.Contains("[CYCLE WARNING]", StringComparison.Ordinal))
                sawCycleWarning = true;
            if (outcome.ShouldAbort)
            {
                sawCycleAbort = outcome.Message.Contains("cross-page revisit loop", StringComparison.Ordinal);
                break;
            }
        }
        Assert(sawCycleWarning, "BrowserStagnationGuard must emit [CYCLE WARNING] on repeated unchanged cross-page revisits.");
        Assert(sawCycleAbort, "BrowserStagnationGuard must abort after persistent unchanged cross-page revisit loop.");

        // 4. Quantitative 3-panel mismatch hotspots + 3x3 median eyedropper with percentage safety-net.
        byte[] MakeSplitRefPng()
        {
            using var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(200, 200));
            using var leftPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#DC2626") };
            using var rightPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColor.Parse("#2563EB") };
            surf.Canvas.DrawRect(0, 0, 100, 200, leftPaint);
            surf.Canvas.DrawRect(100, 0, 100, 200, rightPaint);
            // Inject single-pixel white noise right at (50, 100) to verify 3x3 median immunity.
            using var noisePaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White };
            surf.Canvas.DrawRect(50, 100, 1, 1, noisePaint);
            using var snap = surf.Snapshot();
            using var enc = snap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return enc.ToArray();
        }
        byte[] MakeWhitePng()
        {
            using var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(200, 200));
            surf.Canvas.Clear(SkiaSharp.SKColors.White);
            using var snap = surf.Snapshot();
            using var enc = snap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return enc.ToArray();
        }

        var refPng = MakeSplitRefPng();
        var livePng = MakeWhitePng();
        var sbs = ComputerUseMediaLoader.RenderSideBySideComparison(refPng, livePng, 0, 0, 200, 200, [0, 0, 100, 100], "split.png");
        Assert(sbs is not null
            && sbs.Value.Description.Contains("pixel match=0.0%", StringComparison.Ordinal)
            && sbs.Value.Description.Contains("Top mismatch hotspots (exact screen px):", StringComparison.Ordinal)
            && (sbs.Value.Description.Contains("ref #DC2626 vs live #FFFFFF", StringComparison.Ordinal)
                || sbs.Value.Description.Contains("ref #2563EB vs live #FFFFFF", StringComparison.Ordinal)),
            $"RenderSideBySideComparison must report quantitative pixel match and mismatch hotspots: {sbs?.Description}");

        // Sample points in 0..100% space passed alongside a calibrated box (200..800, 100..600): safety net must treat them as percentages & 3x3 median must ignore single-pixel noise!
        var sampled = ComputerUseMediaLoader.SampleReferenceColors(refPng, [new(25, 50), new(75, 50)], calibratedBox: (200, 100, 800, 600));
        Assert(sampled is not null
            && sampled.Contains("(25%,50%)=#DC2626", StringComparison.OrdinalIgnoreCase)
            && sampled.Contains("(75%,50%)=#2563EB", StringComparison.OrdinalIgnoreCase),
            $"SampleReferenceColors must apply percentage safety-net and 3x3 median noise filtering, got '{sampled}'.");
    }

    private static void VerifyStatefulCursorRendering()
    {
        var states = new (string Title, ComputerUseCursor Cursor)[]
        {
            ("Observing", ComputerUseCursor.Observe(null, "扫描页面")),
            ("Thinking", ComputerUseCursor.Think(null, "思考规划")),
            ("Moving", ComputerUseCursor.MoveBrowser(null, 0.32, 0.44, "定位出发站", new NormalizedRect(0.14, 0.30, 0.42, 0.28))),
            ("Clicking", ComputerUseCursor.ClickAt(null, 0.38, 0.48, "点击查询", new NormalizedRect(0.20, 0.32, 0.36, 0.28))),
            ("Typing", ComputerUseCursor.TypeAt(null, 0.30, 0.45, "输入 jiaxing", new NormalizedRect(0.12, 0.32, 0.46, 0.26))),
            ("Scrolling", ComputerUseCursor.ScrollAt(null, 0.36, 0.44, "down", "向下滚动")),
            ("Waiting", ComputerUseCursor.Wait(null, "等待车次加载")),
            ("Extracting", ComputerUseCursor.Extract(null, "提取车次表", new NormalizedRect(0.10, 0.22, 0.52, 0.44))),
            ("Paused", ComputerUseCursor.Pause(null, "请完成登录验证"))
        };

        Assert(states[0].Cursor.IsAnimating && states[1].Cursor.IsAnimating && !states[^1].Cursor.IsAnimating,
            "Observing/Thinking must stay animated while Paused stays idle.");

        using var bitmap = new RenderTargetBitmap(new PixelSize(480, 320), new Vector(96, 96));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            var viewport = new Rect(0, 0, 480, 320);
            ComputerUseCursorDrawing.DrawInteractionShield(ctx, viewport, "AI 操作中 · 已防误触锁定", blockedPulse: 0);
            ComputerUseCursorDrawing.DrawInteractionShield(ctx, viewport, "AI 正在操作 · 点击「接管」后可手动交互", blockedPulse: 0.85);
            foreach (var (_, cursor) in states)
            {
                var (nx, ny) = cursor.Position;
                var pos = new Point(nx * viewport.Width, ny * viewport.Height);
                Rect? hl = cursor.HighlightRect is { } hr
                    ? new Rect(hr.Left * viewport.Width, hr.Top * viewport.Height, hr.Width * viewport.Width, hr.Height * viewport.Height)
                    : null;
                ComputerUseCursorDrawing.Draw(ctx, pos, viewport, cursor, hl);
            }
            ComputerUseCursorDrawing.Draw(ctx, new Point(475, 315), viewport, states[1].Cursor, null);
        }

        var sheetPath = Environment.GetEnvironmentVariable("ATHENA_RENDER_CURSOR_SHEET");
        if (!string.IsNullOrWhiteSpace(sheetPath))
            RenderCursorContactSheet(sheetPath, states);
    }

    private static void RenderCursorContactSheet(string path, (string Title, ComputerUseCursor Cursor)[] states)
    {
        const int cols = 3;
        const int cellW = 280;
        const int cellH = 140;
        const int pad = 16;
        const int sectionGap = 28;
        var totalW = cols * cellW + (cols + 1) * pad;
        var rowsPerTheme = (int)Math.Ceiling(states.Length / (double)cols);
        var sectionH = rowsPerTheme * cellH + (rowsPerTheme + 1) * pad + 26;
        var totalH = sectionH * 2 + sectionGap;

        using var sheet = new RenderTargetBitmap(new PixelSize(totalW * 2, totalH * 2), new Vector(192, 192));
        using (var ctx = sheet.CreateDrawingContext())
        {
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#0F1115")), new Rect(0, 0, totalW, totalH));
            DrawThemeSection(ctx, "LIGHT WEBPAGE SURFACE · MINIMALIST GEEK CURSOR", 0, totalW, sectionH, isDark: false, states, cols, cellW, cellH, pad);
            DrawThemeSection(ctx, "DARK WEBPAGE SURFACE · MINIMALIST GEEK CURSOR", sectionH + sectionGap, totalW, sectionH, isDark: true, states, cols, cellW, cellH, pad);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618 // Avalonia 12 headless test snapshot helper
        sheet.Save(path);
#pragma warning restore CS0618
    }

    private static void DrawThemeSection(
        DrawingContext ctx, string heading, int yOffset, int totalW, int sectionH, bool isDark,
        (string Title, ComputerUseCursor Cursor)[] states, int cols, int cellW, int cellH, int pad)
    {
        var sectionBg = isDark ? Color.Parse("#14171D") : Color.Parse("#F5F7FA");
        var cellBg = isDark ? Color.Parse("#1C2028") : Color.Parse("#FFFFFF");
        var cellBorder = isDark ? Color.Parse("#2B313D") : Color.Parse("#DCE2EA");
        var mockUi = isDark ? Color.Parse("#262C36") : Color.Parse("#EDF1F6");
        var labelBrush = new SolidColorBrush(isDark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));
        var tf = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

        ctx.FillRectangle(new SolidColorBrush(sectionBg), new Rect(0, yOffset, totalW, sectionH));
        var headerText = new FormattedText(heading, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11, labelBrush);
        ctx.DrawText(headerText, new Point(pad, yOffset + 10));

        for (var i = 0; i < states.Length; i++)
        {
            var col = i % cols;
            var row = i / cols;
            var x = pad + col * (cellW + pad);
            var y = yOffset + 32 + row * (cellH + pad);
            var cell = new Rect(x, y, cellW, cellH);

            ctx.DrawRectangle(new SolidColorBrush(cellBg), new Pen(new SolidColorBrush(cellBorder), 1), cell, 8, 8);
            // Faint mock page elements inside each cell
            ctx.DrawRectangle(new SolidColorBrush(mockUi), null, new Rect(x + 14, y + 36, 130, 26), 5, 5);
            ctx.DrawRectangle(new SolidColorBrush(mockUi), null, new Rect(x + 14, y + 72, 210, 10), 3, 3);
            ctx.DrawRectangle(new SolidColorBrush(mockUi), null, new Rect(x + 14, y + 90, 165, 10), 3, 3);

            var titleText = new FormattedText(states[i].Title, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10.5, labelBrush);
            ctx.DrawText(titleText, new Point(x + 12, y + 9));

            var cursor = states[i].Cursor;
            if (cursor.State != ComputerUseCursorState.Paused)
            {
                var pulse = i == 3 ? 0.8 : 0.0;
                var badge = pulse > 0 ? "AI 正在操作 · 点击「接管」可介入" : "AI 操作中 · 已锁定";
                ComputerUseCursorDrawing.DrawInteractionShield(ctx, cell, badge, pulse);
            }
            var pos = new Point(x + cellW * 0.34, y + cellH * 0.44);
            Rect? hl = cursor.HighlightRect is not null
                ? new Rect(x + 14, y + 36, 130, 26)
                : null;
            ComputerUseCursorDrawing.Draw(ctx, pos, cell, cursor, hl);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
