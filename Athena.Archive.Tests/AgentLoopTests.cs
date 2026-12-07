#pragma warning disable OPENAI001
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using Serilog;

partial class Program
{
    static async Task TestAgentLoopStreamingEarlyDispatchResponsesAsync()
    {
        var toolStartedBeforeStreamEnd = false;
        var streamCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool0Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executedOrder = new ConcurrentQueue<string>();

        var transport = new ScriptedTransport("responses", [
            ct => YieldResponsesTwoReadsAndWriteAsync(tool0Started, streamCompleted, ct),
            _ => Task.FromResult(YieldPlainTextAsync("all done"))
        ]);

        var registry = new DelegateRegistry((name, args, ct) =>
        {
            executedOrder.Enqueue($"{name}:{args}");
            if (name == "read_system_file" && args.Contains("a.txt", StringComparison.Ordinal))
            {
                toolStartedBeforeStreamEnd = !streamCompleted.Task.IsCompleted;
                tool0Started.TrySetResult();
            }
            return Task.FromResult(FunctionResult.SuccessResult($"ok:{name}"));
        });

        var timeline = new ExecutionTimelineCollector("msg-stream-1", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        var (request, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Balanced, maxParallel: 4, timeline: timeline);
        var engine = new AgentLoopEngine();

        var outcome = await engine.RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);
        AssertTrue(outcome.Succeeded && outcome.FinalText == "all done", $"expected success, got: {outcome.FinalText}");
        AssertTrue(toolStartedBeforeStreamEnd, "Responses OutputItemDone should start read_system_file(a.txt) BEFORE the model stream finishes");

        // 写屏障校验：read(a) 与 read(b) 可抢跑，但 write(c) 与后面的 read(d) 绝不能早于 write(c) 执行。
        var order = executedOrder.ToArray();
        AssertEqual(4, order.Length, "all 4 tool calls must execute");
        var writeIdx = Array.FindIndex(order, s => s.StartsWith("write_system_file:", StringComparison.Ordinal));
        var readDIdx = Array.FindIndex(order, s => s.Contains("d.txt", StringComparison.Ordinal));
        AssertTrue(writeIdx >= 2 && readDIdx > writeIdx, $"write barrier violated: [{string.Join(", ", order)}]");

        // 上下文回填顺序必须严格等于原始提交序 0, 1, 2, 3。
        var toolMessages = context.Messages.Where(m => m.Role == "tool").Select(m => m.ToolCallId).ToArray();
        AssertEqual("c0,c1,c2,c3", string.Join(",", toolMessages), "tool results must be emitted in exact submission order");

        // 时间线中 MODEL 与 TOOLS 泳道必须真实重叠（第一个工具开始时间 < 第一轮模型结束时间）。
        var snap = timeline.Snapshot();
        var modelSpan = snap.Spans.First(s => s.Kind == ExecutionTimelineKind.ModelRequest && s.Round == 1);
        var readASpan = snap.Spans.First(s => s.Kind == ExecutionTimelineKind.ToolCall && s.Name == "read_system_file");
        AssertTrue(readASpan.StartUs < modelSpan.EndUs, $"timeline should overlap: tool start={readASpan.StartUs}us, model end={modelSpan.EndUs}us");
    }

    static async Task TestAgentLoopChatInterleavedDeltaCancelsSpeculativeAsync()
    {
        var tool0Executions = new ConcurrentQueue<string>();
        var firstLaunched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new ScriptedTransport("chat", [
            ct => YieldInterleavedChatUpdatesAsync(firstLaunched, ct),
            _ => YieldPlainTextAsync("recovered")
        ]);

        var registry = new DelegateRegistry((name, args, ct) =>
        {
            tool0Executions.Enqueue(args);
            firstLaunched.TrySetResult();
            return Task.FromResult(FunctionResult.SuccessResult($"read:{args}"));
        });

        var (request, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Balanced, maxParallel: 4);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);
        AssertTrue(outcome.Succeeded && outcome.FinalText == "recovered", "interleaved chat stream should complete cleanly");

        var toolMsg = context.Messages.First(m => m.Role == "tool" && m.ToolCallId == "chat_c0");
        AssertTrue(toolMsg.Content!.Contains("final", StringComparison.Ordinal),
            $"reused result must come from final args after interleaved delta invalidation, got: {toolMsg.Content}");
    }

    static async Task TestAgentLoopAutomaticConcurrentAdjudicationAndOrderedPromptsAsync()
    {
        var activeJudges = 0;
        var peakJudges = 0;
        var judgeCalls = new ConcurrentQueue<string>();
        var promptOrder = new ConcurrentQueue<string>();
        var allJudgesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamCompleted = false;
        var sawPromptBeforeStreamEnd = false;

        var evaluator = new StubApprovalEvaluator(async (req, ct) =>
        {
            judgeCalls.Enqueue($"{req.FunctionName}:{req.ArgumentsJson}");
            var now = Interlocked.Increment(ref activeJudges);
            while (true)
            {
                var prev = Volatile.Read(ref peakJudges);
                if (now <= prev || Interlocked.CompareExchange(ref peakJudges, now, prev) == prev) break;
            }
            if (now >= 3) allJudgesStarted.TrySetResult();
            // 故意让 index=2 最快返回、index=1 次之、index=0 最慢返回，验证弹窗仍严格按 0 -> 2 顺序弹出。
            await Task.WhenAny(allJudgesStarted.Task, Task.Delay(1500, ct));
            var reqArgs = req.ArgumentsJson ?? string.Empty;
            var delayMs = reqArgs.Contains("f0", StringComparison.Ordinal) ? 90
                : reqArgs.Contains("f1", StringComparison.Ordinal) ? 40 : 10;
            await Task.Delay(delayMs, ct);
            Interlocked.Decrement(ref activeJudges);

            return reqArgs.Contains("f1", StringComparison.Ordinal)
                ? ToolApprovalDecision.JudgeAllowed("read f1 authorized")
                : ToolApprovalDecision.AskUser($"confirm {reqArgs}", "low");
        });

        var prompter = new StubApprovalPrompter(async (req, ct) =>
        {
            if (!streamCompleted) sawPromptBeforeStreamEnd = true;
            promptOrder.Enqueue(req.ArgumentsJson ?? string.Empty);
            await Task.Delay(15, ct);
            return ToolApprovalScope.AllowOnce;
        });

        var config = new AppConfig { ToolApprovalMode = ToolApprovalMode.Automatic, MaxParallelToolCalls = 4 };
        var configService = new FakeConfigService(config);
        var approvalService = new ToolApprovalService(configService, prompter, Log.Logger, aiEvaluator: evaluator);

        var executed = new ConcurrentQueue<string>();
        var registry = new DelegateRegistry(async (name, args, ct) =>
        {
            var decision = await approvalService.EvaluateAsync(name, args, ct, "read file");
            if (!decision.Approved) return FunctionResult.FailureResult(decision.Reason);
            executed.Enqueue(args);
            return FunctionResult.SuccessResult($"content:{args}");
        });

        var transport = new ScriptedTransport("responses", [
            ct => YieldThreeReadsWithStreamMarkerAsync(() => streamCompleted = true, allJudgesStarted, ct),
            _ => YieldPlainTextAsync("done")
        ]);

        var (request, _) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Automatic, maxParallel: 4, config: config);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);

        AssertTrue(outcome.Succeeded, "automatic concurrent round must succeed");
        AssertEqual(3, judgeCalls.Count, "every single read-only call MUST be reviewed by the approval model (zero local bypass)");
        AssertTrue(peakJudges >= 2, $"expected concurrent approval model reviews (peak >= 2), observed peak={peakJudges}");
        AssertFalse(sawPromptBeforeStreamEnd, "no user approval popup may appear before the model stream completes cleanly");

        var prompts = promptOrder.ToArray();
        AssertEqual(2, prompts.Length, "only f0 and f2 asked user; f1 was allowed directly by judge");
        AssertTrue(prompts[0].Contains("f0", StringComparison.Ordinal) && prompts[1].Contains("f2", StringComparison.Ordinal),
            $"popups must strictly follow submission order (f0 then f2), got: [{string.Join(" -> ", prompts)}]");
    }

    static async Task TestAgentLoopStreamTruncationCancelsSpeculativeWithoutPopupAsync()
    {
        var popupCount = 0;
        var judgeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var evaluator = new StubApprovalEvaluator(async (req, ct) =>
        {
            judgeEntered.TrySetResult();
            await Task.Delay(10, ct);
            return ToolApprovalDecision.AskUser("need user confirmation", "low");
        });
        var prompter = new StubApprovalPrompter((_, _) =>
        {
            Interlocked.Increment(ref popupCount);
            return Task.FromResult(ToolApprovalScope.AllowOnce);
        });

        var config = new AppConfig { ToolApprovalMode = ToolApprovalMode.Automatic, MaxParallelToolCalls = 4 };
        var approvalService = new ToolApprovalService(new FakeConfigService(config), prompter, Log.Logger, aiEvaluator: evaluator);
        var executedCount = 0;
        var registry = new DelegateRegistry(async (name, args, ct) =>
        {
            var d = await approvalService.EvaluateAsync(name, args, ct);
            if (!d.Approved) return FunctionResult.FailureResult(d.Reason);
            Interlocked.Increment(ref executedCount);
            return FunctionResult.SuccessResult("ok");
        });

        var transport = new ScriptedTransport("responses", [
            ct => YieldTruncatedResponsesRoundAsync(judgeEntered, ct),
            _ => Task.FromResult(YieldPlainTextAsync("retried ok"))
        ]);

        var (request, _) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Automatic, maxParallel: 4, config: config);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);

        AssertTrue(outcome.Succeeded && outcome.FinalText == "retried ok", "loop should recover cleanly after truncated round");
        AssertEqual(0, popupCount, "truncated stream MUST NOT trigger any approval popup");
        AssertEqual(0, executedCount, "truncated stream MUST NOT retain/execute unapproved tool");
    }

    static async Task TestOrderedApprovalPromptGateNoDeadlockWhenMaxParallelIsOneOrTwoAsync()
    {
        foreach (var limit in new[] { 1, 2 })
        {
            using var gate = new OrderedApprovalPromptGate(limit, startStreamReleased: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var promptOrder = new ConcurrentQueue<int>();

            // 故意反序启动 4 个并发任务：即使 3 先于 0 拿到 adjudication 槽位，释放后再等 prompt 槽位，也绝不能死锁。
            var tasks = Enumerable.Range(0, 4).Reverse().Select(async idx =>
            {
                var slot = gate.GetSlot(idx);
                using (await slot.AcquireAdjudicationSlotAsync(timeout.Token))
                {
                    await Task.Delay(5, timeout.Token);
                }

                if (idx == 1)
                {
                    slot.MarkNoPromptNeeded();
                }
                else
                {
                    using (await slot.AcquirePromptSlotAsync(timeout.Token))
                    {
                        promptOrder.Enqueue(idx);
                        await Task.Delay(5, timeout.Token);
                    }
                }

                using (await slot.AcquireExecutionSlotAsync(timeout.Token))
                {
                    await Task.Delay(2, timeout.Token);
                }
            }).ToArray();

            await Task.WhenAll(tasks);
            AssertEqual("0,2,3", string.Join(",", promptOrder), $"limit={limit} must preserve strict prompt order without deadlock");
        }
    }

    static async Task TestAgentLoopSteerSkipsPendingPreAdjudicatedPromptAsync()
    {
        var pendingSteer = false;
        var promptTargets = new ConcurrentQueue<string>();

        var evaluator = new StubApprovalEvaluator((req, _) =>
            Task.FromResult(ToolApprovalDecision.AskUser("confirm", "low")));
        var prompter = new StubApprovalPrompter((req, _) =>
        {
            promptTargets.Enqueue(req.ArgumentsJson ?? string.Empty);
            // 用户批准第 0 条时，同步模拟中途发来 Steer 引导。
            pendingSteer = true;
            return Task.FromResult(ToolApprovalScope.AllowOnce);
        });

        var config = new AppConfig { ToolApprovalMode = ToolApprovalMode.Automatic, MaxParallelToolCalls = 4 };
        var approvalService = new ToolApprovalService(new FakeConfigService(config), prompter, Log.Logger, aiEvaluator: evaluator);
        var registry = new DelegateRegistry(async (name, args, ct) =>
        {
            var d = await approvalService.EvaluateAsync(name, args, ct);
            return d.Approved ? FunctionResult.SuccessResult("ok") : FunctionResult.FailureResult(d.Reason);
        });

        var transport = new ScriptedTransport("responses", [
            _ => YieldTwoReadsAsync(),
            _ => YieldPlainTextAsync("steered answer")
        ]);

        var steerConsumed = false;
        var injector = new DelegateBoundaryInjector(
            hasSkip: () => pendingSteer,
            dequeue: () =>
            {
                if (!pendingSteer || steerConsumed) return [];
                steerConsumed = true;
                pendingSteer = false;
                return [new AgentLoopBoundaryMessage("s1", "stop reading second file", DateTime.Now, IsUserAuthored: true)];
            });

        var (request, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Automatic, maxParallel: 4, config: config, injector: injector);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);

        AssertTrue(outcome.Succeeded && outcome.FinalText == "steered answer", "steered round should succeed");
        AssertEqual(1, promptTargets.Count, "second pre-adjudicated call waiting on prompt gate must be skipped without popping stale card");
        var tool1 = context.Messages.First(m => m.Role == "tool" && m.ToolCallId == "r1");
        AssertTrue(tool1.Content!.Contains("steering message", StringComparison.OrdinalIgnoreCase),
            $"expected steer skip message on r1, got: {tool1.Content}");
    }

    // ── Helpers ──

    private static (AgentLoopRequest Request, ConversationContext Context) BuildTestLoopRequest(
        ICompletionTransport transport,
        IFunctionRegistry registry,
        ToolApprovalMode mode,
        int maxParallel,
        AppConfig? config = null,
        ExecutionTimelineCollector? timeline = null,
        IBoundaryMessageInjector? injector = null)
    {
        var effectiveConfig = config ?? new AppConfig { ToolApprovalMode = mode, MaxParallelToolCalls = maxParallel };
        var effectiveModel = new EffectiveOpenAiModel("Custom", "Test", "http://127.0.0.1:1/v1", "k", "m", null, 4096);
        var tools = new[]
        {
            ChatTool.CreateFunctionTool("read_system_file", "read", BinaryData.FromString("""{"type":"object"}""")),
            ChatTool.CreateFunctionTool("write_system_file", "write", BinaryData.FromString("""{"type":"object"}"""))
        };
        var baseRuntime = AgentLoopEngine.BuildAuxiliaryRuntimeSnapshot(
            "test-provider",
            effectiveModel,
            new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("k"), OpenAiClientOptionsFactory.Create("http://127.0.0.1:1/v1")).GetChatClient("m"),
            responsesClient: null,
            tools,
            "sys",
            30);
        var runtime = baseRuntime with { Transport = transport };

        var context = new ConversationContext { ConversationId = "conv-test" };
        context.AddUserMessage("read files", isUserAuthored: true);
        var messages = new List<OpenAI.Chat.ChatMessage> { new SystemChatMessage("sys"), new UserChatMessage("read files") };

        var req = new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = messages,
            Context = context,
            FunctionRegistry = registry,
            Policy = new AgentLoopPolicy
            {
                EnableStreamingEarlyDispatch = true,
                EnableStreamRetries = false,
                EnableTruncationRepair = true,
                TrackContextMessages = true
            },
            GetRetryOptions = () => effectiveConfig.ProviderRetry,
            GetApprovalMode = () => effectiveConfig.ToolApprovalMode,
            GetSensitiveLocations = () => SensitiveLocations.From(effectiveConfig.FileSystemPolicy, null),
            GetMaxParallelToolCalls = () => effectiveConfig.MaxParallelToolCalls,
            RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages("sys", context, transport),
            EnterToolScope = scope =>
            {
                var c = ToolExecutionContext.Enter(scope.CancellationToken);
                var a = ToolApprovalContext.EnterInteractive(scope.DelegatedTask, null);
                return new ScopePair(a, c);
            },
            InitialDelegatedTask = ToolApprovalContext.DescribeTask(context.ApprovalUserRequests),
            ExecutionTimeline = timeline,
            BoundaryInjector = injector
        };
        return (req, context);
    }

    private static async Task<IAsyncEnumerable<NormalizedUpdate>> YieldResponsesTwoReadsAndWriteAsync(
        TaskCompletionSource tool0Started,
        TaskCompletionSource streamCompleted,
        CancellationToken ct)
    {
        await Task.CompletedTask;
        return Inner(ct);

        async IAsyncEnumerable<NormalizedUpdate> Inner([EnumeratorCancellation] CancellationToken token)
        {
            yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallId: "c0", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"a.txt"}""");
            yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallCompleted: true);

            // 等待 tool[0] 真的在流结束前开始执行（最多 2s，避免失败时挂起）。
            await Task.WhenAny(tool0Started.Task, Task.Delay(2000, token));
            await Task.Delay(20, token);

            yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallId: "c1", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"b.txt"}""");
            yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallCompleted: true);
            yield return new NormalizedUpdate(ToolCallIndex: 2, ToolCallId: "c2", ToolCallName: "write_system_file", ToolCallArgumentsDelta: """{"path":"c.txt"}""");
            yield return new NormalizedUpdate(ToolCallIndex: 2, ToolCallCompleted: true);
            yield return new NormalizedUpdate(ToolCallIndex: 3, ToolCallId: "c3", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"d.txt"}""");
            yield return new NormalizedUpdate(ToolCallIndex: 3, ToolCallCompleted: true);

            streamCompleted.TrySetResult();
            yield return new NormalizedUpdate(FinishReason: TransportFinishReason.ToolCalls);
        }
    }

    private static async IAsyncEnumerable<NormalizedUpdate> YieldInterleavedChatUpdatesAsync(
        TaskCompletionSource firstLaunched,
        [EnumeratorCancellation] CancellationToken token)
    {
        // 初始空参数在 index 推进到 1 时触发保守抢跑；随后交错 delta 回到 index=0 补全真实参数，必须作废重跑。
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallId: "chat_c0", ToolCallName: "read_system_file");
        yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallId: "chat_c1", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"other"}""");
        await Task.WhenAny(firstLaunched.Task, Task.Delay(1000, token));
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallArgumentsDelta: """{"path":"final.txt"}""");
        yield return new NormalizedUpdate(FinishReason: TransportFinishReason.ToolCalls);
    }

    private static async IAsyncEnumerable<NormalizedUpdate> YieldThreeReadsWithStreamMarkerAsync(
        Action markCompleted,
        TaskCompletionSource allJudgesStarted,
        [EnumeratorCancellation] CancellationToken token)
    {
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallId: "a0", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"f0"}""");
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallCompleted: true);
        yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallId: "a1", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"f1"}""");
        yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallCompleted: true);
        yield return new NormalizedUpdate(ToolCallIndex: 2, ToolCallId: "a2", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"f2"}""");
        yield return new NormalizedUpdate(ToolCallIndex: 2, ToolCallCompleted: true);

        await Task.WhenAny(allJudgesStarted.Task, Task.Delay(1500, token));
        await Task.Delay(60, token); // 让 f2/f0 的 judge 在流结束前返回，验证弹窗被流闸门拦住。
        markCompleted();
        yield return new NormalizedUpdate(FinishReason: TransportFinishReason.ToolCalls);
    }

    private static async Task<IAsyncEnumerable<NormalizedUpdate>> YieldTruncatedResponsesRoundAsync(
        TaskCompletionSource judgeEntered,
        CancellationToken ct)
    {
        await Task.CompletedTask;
        return Inner(ct);

        async IAsyncEnumerable<NormalizedUpdate> Inner([EnumeratorCancellation] CancellationToken token)
        {
            yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallId: "t0", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"x"}""");
            yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallCompleted: true);
            await Task.WhenAny(judgeEntered.Task, Task.Delay(1500, token));
            await Task.Delay(40, token);
            yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallId: "t1", ToolCallName: "write_system_file", ToolCallArgumentsDelta: "{\"path\":");
            yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallIncomplete: true);
            yield return new NormalizedUpdate(FinishReason: TransportFinishReason.Length);
        }
    }

    private static async IAsyncEnumerable<NormalizedUpdate> YieldTwoReadsAsync()
    {
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallId: "r0", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"first"}""");
        yield return new NormalizedUpdate(ToolCallIndex: 0, ToolCallCompleted: true);
        yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallId: "r1", ToolCallName: "read_system_file", ToolCallArgumentsDelta: """{"path":"second"}""");
        yield return new NormalizedUpdate(ToolCallIndex: 1, ToolCallCompleted: true);
        yield return new NormalizedUpdate(FinishReason: TransportFinishReason.ToolCalls);
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<NormalizedUpdate> YieldPlainTextAsync(string text)
    {
        yield return new NormalizedUpdate(Text: text);
        yield return new NormalizedUpdate(FinishReason: TransportFinishReason.Stop);
        await Task.CompletedTask;
    }

    private sealed class ScriptedTransport(
        string id,
        IReadOnlyList<Func<CancellationToken, Task<IAsyncEnumerable<NormalizedUpdate>>>> rounds) : ICompletionTransport
    {
        private int _round;

        public ScriptedTransport(string id, IReadOnlyList<Func<CancellationToken, IAsyncEnumerable<NormalizedUpdate>>> syncRounds)
            : this(id, syncRounds.Select(fn => (Func<CancellationToken, Task<IAsyncEnumerable<NormalizedUpdate>>>)(ct => Task.FromResult(fn(ct)))).ToArray())
        {
        }

        public string TransportId => id;

        public async IAsyncEnumerable<NormalizedUpdate> StreamUpdatesAsync(
            EffectiveRequestRuntimeSnapshot runtime,
            IReadOnlyList<OpenAI.Chat.ChatMessage> messages,
            int maxOutputTokens,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var idx = Interlocked.Increment(ref _round) - 1;
            var seq = await rounds[idx](cancellationToken);
            await foreach (var item in seq.WithCancellation(cancellationToken))
            {
                yield return item;
            }
        }

        public void AppendAssistantWithTools(List<OpenAI.Chat.ChatMessage> messages, string content, IReadOnlyList<ToolCallInfo> toolCalls, string? reasoningContent)
        {
            var msg = new AssistantChatMessage(content ?? string.Empty);
            foreach (var c in toolCalls)
                msg.ToolCalls.Add(ChatToolCall.CreateFunctionToolCall(c.Id, c.FunctionName, BinaryData.FromString(c.Arguments)));
            messages.Add(msg);
        }

        public void AppendToolResult(List<OpenAI.Chat.ChatMessage> messages, string callId, string resultJson)
            => messages.Add(new ToolChatMessage(callId, resultJson));

        public bool IsToolCallArgumentsComplete(string? arguments)
            => id == "responses" || ChatCompletionsTransport.Instance.IsToolCallArgumentsComplete(arguments);
    }

    private sealed class DelegateRegistry(Func<string, string, CancellationToken, Task<FunctionResult>> execute) : IFunctionRegistry
    {
        public bool HasFunctions => true;
        public IEnumerable<object> GetToolDefinitions(bool includeOfficeTools = false) => [];
        public IEnumerable<object> GetToolDefinitions(IEnumerable<string> toolNames) => [];
        public Task<FunctionResult> ExecuteAsync(string functionName, string argumentsJson)
            => execute(functionName, argumentsJson, ToolExecutionContext.CurrentCancellationToken);
    }

    private sealed class StubApprovalEvaluator(Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> fn) : IAiToolApprovalEvaluator
    {
        public Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class StubApprovalPrompter(Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalScope>> fn) : IToolApprovalPrompter
    {
        public Task<ToolApprovalScope> PromptAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class DelegateBoundaryInjector(Func<bool> hasSkip, Func<IReadOnlyList<AgentLoopBoundaryMessage>> dequeue) : IBoundaryMessageInjector
    {
        public bool HasPendingSkipSignal() => hasSkip();
        public IReadOnlyList<AgentLoopBoundaryMessage> DequeueBoundaryMessages() => dequeue();
        public ExecutionTimelineCollector? OnBoundaryMessageInjected(AgentLoopBoundaryMessage message, ExecutionTimelineCollector? currentTimeline) => currentTimeline;
    }

    private sealed class ScopePair(IDisposable a, IDisposable b) : IDisposable
    {
        public void Dispose() { a.Dispose(); b.Dispose(); }
    }
}
