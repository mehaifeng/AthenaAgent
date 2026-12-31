#pragma warning disable OPENAI001
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using Serilog;

partial class Program
{
    static Task TestDecoupledClearingAndCompactionThresholdsAsync()
    {
        var resolver = new ModelContextPolicyResolver();

        var unknown = CreateResolvedMetadata(1_000_000, MetadataValueSource.ApplicationDefault, null);
        var unknownPolicy = resolver.Resolve(unknown, new AppContextPolicy(), null, AiModelRole.MainConversation);
        AssertEqual(160_000L, unknownPolicy.CompressionThresholdTokens, "unknown model auto compaction threshold must be 160K");
        AssertEqual(80_000L, unknownPolicy.EffectiveToolResultClearingThresholdTokens, "unknown model auto clearing soft threshold must be 80K");
        AssertEqual(40_000L, unknownPolicy.KeepRecentToolResultChars, "default recent tool-result retention must be 40K chars");

        var giantKnown = CreateResolvedMetadata(1_048_576, MetadataValueSource.AutomaticCatalog, 64_000);
        var giantPolicy = resolver.Resolve(giantKnown, new AppContextPolicy(), null, AiModelRole.MainConversation);
        AssertEqual(160_000L, giantPolicy.CompressionThresholdTokens, "1M known model auto compaction threshold must cap at 160K");
        AssertEqual(80_000L, giantPolicy.EffectiveToolResultClearingThresholdTokens, "1M known model auto clearing threshold must be 80K");

        var midKnown = CreateResolvedMetadata(128_000, MetadataValueSource.AutomaticCatalog, 32_000);
        var midPolicy = resolver.Resolve(midKnown, new AppContextPolicy(), null, AiModelRole.MainConversation);
        AssertEqual(84_480L, midPolicy.CompressionThresholdTokens, "128K known model auto threshold remains 80% of B");
        AssertEqual(42_240L, midPolicy.EffectiveToolResultClearingThresholdTokens, "128K known model clearing threshold scales to half of T");

        var customApp = new AppContextPolicy
        {
            CompressionThresholdMode = CompressionThresholdMode.Custom,
            CustomCompressionThresholdTokens = 300_000
        };
        var customPolicy = resolver.Resolve(giantKnown, customApp, null, AiModelRole.MainConversation);
        AssertEqual(300_000L, customPolicy.CompressionThresholdTokens, "explicit custom threshold must NOT be capped by 160K auto ceiling");
        AssertEqual(96_000L, customPolicy.EffectiveToolResultClearingThresholdTokens, "clearing soft threshold caps cleanly at 96K even for large custom T");

        return Task.CompletedTask;
    }

    static async Task TestLayer1MinSavingsGateAndHysteresisAsync()
    {
        using var harness = new TestHarness();
        var orchestrator = new ContextBudgetOrchestrator();
        var state = new ContextBudgetOrchestrator.SessionState { MeasuredTokens = 90_000 };
        var policy = CreateConvergenceTestPolicy(compressionThreshold: 160_000, clearingThreshold: 80_000, keepRecentChars: 40_000);
        var runtime = CreateConvergenceTestRuntime(policy);

        // 1) Old tool output is only 10K chars (< 36K min savings) -> soft clearing MUST NOT bust KV cache.
        var context = new ConversationContext { ConversationId = "conv-hyst" };
        context.AddUserMessage("analyze dataset", id: "u1");
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c1", "execute_terminal_command", "{\"command\":\"echo a\"}") }),
            id: "a1");
        context.AddToolMessage(new string('x', 10_000), toolCallId: "c1", id: "t1");
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c2", "execute_terminal_command", "{\"command\":\"echo b\"}") }),
            id: "a2");
        context.AddToolMessage(new string('y', 45_000), toolCallId: "c2", id: "t2");

        var req = CreateConvergenceLoopRequest(harness.PathService, runtime, context);
        var res1 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-1", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 5);
        AssertFalse(res1.RequestWasRebuilt, "soft clearing below 36K min savings must NOT bust KV cache");
        AssertEqual(0, context.ClearedToolResultIds.Count, "no tool results should be cleared below min savings gate");

        // 2) Add another large output so older results (t1 + t2 = 55K > 36K) fall outside 40K recent zone -> soft clearing fires!
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c3", "read_system_file", "{\"path\":\"/app/data.csv\"}") }),
            id: "a3");
        context.AddToolMessage(new string('z', 45_000), toolCallId: "c3", id: "t3");
        state.MeasuredTokens = 95_000;

        var res2 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-2", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 6);
        AssertTrue(res2.RequestWasRebuilt, "soft clearing above 36K reclaimable must fire");
        AssertEqual(2, context.ClearedToolResultIds.Count, "both older tool results outside 40K recent zone should be cleared");
        AssertTrue(context.PostClearingMeasurePending, "post-clearing measurement must be pending");

        // 3) Observe post-clearing usage = 78K -> hysteresis floor sets to 78K + 32K = 110K.
        ContextBudgetOrchestrator.ObserveUsage(
            runtime, context, state, res2.Prepared, res2.SentPrefixCount,
            new TokenUsageSnapshot(76_000, 10_000, 2_000, 78_000),
            0, null, "req-2", 6, NullAgentLoopObserver.Instance);
        AssertFalse(context.PostClearingMeasurePending, "post-clearing pending flag clears after observation");
        AssertFalse(context.CompactionDueAfterClearing, "usage below 160K hard threshold must NOT schedule Layer-2");
        AssertEqual(110_000L, state.NextClearingFloorTokens, "hysteresis floor must advance by 32K step");

        // 4) Add another 50K tool output, set measured to 95K (< 110K hysteresis floor) -> must NOT clear again yet!
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c4", "read_system_file", "{\"path\":\"/app/more.csv\"}") }),
            id: "a4");
        context.AddToolMessage(new string('w', 50_000), toolCallId: "c4", id: "t4");
        state.MeasuredTokens = 95_000;
        var res3 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-3", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 7);
        AssertFalse(res3.RequestWasRebuilt, "hysteresis floor must prevent thrashing KV cache before +32K growth");
    }

    static Task TestHistoricalLargeToolArgsFoldingProjectionOnlyAsync()
    {
        var largeContent = new string('A', 12_000);
        var nestedLarge = new string('B', 8_000);
        var directArgs = JsonSerializer.Serialize(new { path = "/app/solver.py", content = largeContent });
        var invokeArgs = JsonSerializer.Serialize(new
        {
            tool = "write_system_file",
            arguments = JsonSerializer.Serialize(new { path = "/app/nested.py", content = nestedLarge })
        });
        var toolCallsJson = JsonSerializer.Serialize(new[]
        {
            new ToolCallInfo("call-write-1", "write_system_file", directArgs),
            new ToolCallInfo("call-invoke-1", "invoke_tool", invokeArgs)
        });

        var messages = new List<ContextMessage>
        {
            new() { Id = "a1", Role = "assistant", Content = "", ToolCallsJson = toolCallsJson },
            new() { Id = "t1", Role = "tool", ToolCallId = "call-write-1", Content = "{\"success\":true}" },
            new() { Id = "t2", Role = "tool", ToolCallId = "call-invoke-1", Content = "{\"success\":true}" }
        };

        var reclaimable = ToolResultClearing.MeasureReclaimableChars(messages, ["t1", "t2"]);
        AssertTrue(reclaimable >= 19_000, $"reclaimable chars must count folded large tool args (got {reclaimable})");

        var clearedCallIds = ToolResultClearing.BuildClearedToolCallIdSet(messages, ["t1", "t2"]);
        var foldedJson = ToolResultClearing.FoldToolCallsJson(toolCallsJson, clearedCallIds);
        AssertTrue(foldedJson != null && foldedJson.Length < 1_200, $"folded ToolCallsJson should shrink drastically (got {foldedJson?.Length})");
        AssertTrue(foldedJson!.Contains("/app/solver.py", StringComparison.Ordinal), "short path field must survive direct arg folding");
        AssertTrue(foldedJson.Contains("/app/nested.py", StringComparison.Ordinal), "nested short path field must survive invoke_tool folding");
        AssertEqual(toolCallsJson, messages[0].ToolCallsJson, "persisted/in-memory ContextMessage ToolCallsJson must stay immutable");

        // Verify valid JSON structure for both outer array and inner arguments strings
        using var outerDoc = JsonDocument.Parse(foldedJson);
        AssertEqual(JsonValueKind.Array, outerDoc.RootElement.ValueKind, "folded ToolCallsJson must remain a JSON array");
        foreach (var call in outerDoc.RootElement.EnumerateArray())
        {
            var argsStr = call.GetProperty("Arguments").GetString();
            using var innerDoc = JsonDocument.Parse(argsStr!);
            AssertEqual(JsonValueKind.Object, innerDoc.RootElement.ValueKind, "each folded Arguments payload must remain a valid JSON object");
        }

        // Verify CompressionPlanner folds cleared large tool args in CompressionMaterialMessage too
        var chatMsgs = messages.Select(m => new Athena.UI.Models.ChatMessage
        {
            Id = m.Id,
            Role = m.Role,
            Content = m.Content,
            ToolCallId = m.ToolCallId,
            ToolCallsJson = m.ToolCallsJson
        }).ToList();
        var policy = CreateConvergenceTestPolicy(160_000, 80_000, 40_000);
        var plan = new CompressionPlanner().CreatePlan(new CompressionPlanRequest(
            "conv-fold", 1, "fp-1", CompressionTriggerMode.Auto, null, chatMsgs, 90_000, 4096, policy, policy,
            ClearedToolResultIds: ["t1", "t2"]));
        AssertEqual(CompressionPlanStatus.Ready, plan.Status, "compression plan must be ready");
        var plannedAssistant = plan.Plan!.Material.Single(m => m.Id == "a1");
        AssertTrue((plannedAssistant.ToolCallsJson?.Length ?? int.MaxValue) < 1_200,
            "compression material must receive folded large tool args");

        return Task.CompletedTask;
    }

    static async Task TestLongHorizonRoundDepthEscalatesDirectlyToLayer2Async()
    {
        using var harness = new TestHarness();
        var planner = new CompressionPlanner();
        var fakeGenerator = new FixedSummaryCompressionGenerator(
            "1. Primary Request\nLong-horizon debugging.\n2. Current State\nConverged cleanly at iteration 52.");
        var validator = new CompressionValidator();
        var orchestrator = new ContextBudgetOrchestrator(planner, fakeGenerator, validator);

        var policy = CreateConvergenceTestPolicy(compressionThreshold: 160_000, clearingThreshold: 80_000, keepRecentChars: 40_000);
        var runtime = CreateConvergenceTestRuntime(policy);
        var context = new ConversationContext { ConversationId = "conv-long" };
        context.AddUserMessage("Diagnose multi-step system issue", id: "u1");
        // Simulate 52 rounds dominated by assistant reasoning with tiny tool outputs (total tool results < 36K!)
        for (var i = 1; i <= 20; i++)
        {
            context.AddAssistantMessage(
                $"Step {i}",
                toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo($"c-{i}", "execute_terminal_command", "{\"command\":\"status\"}") }),
                reasoningContent: new string('r', 3_000),
                id: $"a-{i}");
            context.AddToolMessage("ok", toolCallId: $"c-{i}", id: $"t-{i}");
        }

        var committedTransitions = 0;
        var observer = new RecordingConvergenceObserver(() => committedTransitions++);
        var req = CreateConvergenceLoopRequest(
            harness.PathService,
            runtime,
            context,
            hasExternalCommitter: true,
            runtimeState: () => ["shell_cwd: /app/work", "active_job: job_abcd | ShellCommand | daemon | qemu"]);
        var state = new ContextBudgetOrchestrator.SessionState { MeasuredTokens = 125_000 };

        // At iteration 52 (>= 50) & 125K (>= 120K floor) with tiny reclaimable tool results -> MUST skip Layer-1 and compact directly!
        var res = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-long-1", forcedByOverflow: false, observer, CancellationToken.None, iteration: 52);
        AssertTrue(res.RequestWasRebuilt, "long-horizon depth gate must rebuild context via Layer-2");
        AssertEqual(1, committedTransitions, "Layer-2 compaction must commit once");
        AssertEqual(0, observer.ClearedEventCount, "low-yield Layer-1 must be skipped when escalating directly to Layer-2");
        AssertEqual(52, state.LastCompactionIteration, "LastCompactionIteration must record iteration 52");
        AssertTrue(context.Summary != null && context.Summary.Contains("shell_cwd: /app/work", StringComparison.Ordinal),
            "committed summary must include live [runtime_state] shell_cwd");
        AssertTrue(context.Summary!.Contains("active_job: job_abcd | ShellCommand | daemon | qemu", StringComparison.Ordinal),
            "committed summary must include active background job");

        // Cooldown check: at iteration 60 (only +8 rounds < 30 cooldown) and 125K (< 160K hard threshold), do NOT re-compact!
        context.AddUserMessage("keep going " + new string('k', 2_000), id: "u2");
        state.MeasuredTokens = 125_000;
        var resCooldown = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-long-2", forcedByOverflow: false, observer, CancellationToken.None, iteration: 60);
        AssertEqual(1, committedTransitions, "long-horizon cooldown must prevent re-compaction within 30 rounds below hard threshold");
        AssertFalse(resCooldown.RequestWasRebuilt, "no reduction should happen during long-horizon cooldown below hard threshold");
    }

    static Task TestCompressionAppendixRuntimeStateRoundTripAsync()
    {
        var summary1 = CompressionAppendix.Build(
            "Summary body line 1.",
            [new CompressionHardAnchor("attachment_id", "att-1")],
            ["/app/main.py"],
            [new CompressionAppendix.UserRequest("Fix solver", 10)],
            ["shell_cwd: /app/build", "active_job: job_1111 | ShellCommand | daemon | server"]);

        var parsed1 = CompressionAppendix.Parse(summary1);
        AssertEqual("Summary body line 1.", parsed1.Prose, "prose must exclude [runtime_state] block");
        AssertEqual(1, parsed1.HardFacts.Count, "hard facts must survive round-trip");
        AssertEqual(1, parsed1.RecentFiles.Count, "recent files must survive round-trip");
        AssertEqual(1, parsed1.UserRequests.Count, "user requests must survive round-trip");
        AssertEqual(2, parsed1.RuntimeState?.Count ?? 0, "runtime state entries must parse cleanly");

        // Re-compacting replaces [runtime_state] with fresh live snapshot instead of accumulating stale rows
        var summary2 = CompressionAppendix.Build(
            parsed1.Prose + "\nUpdated.",
            parsed1.HardFacts,
            parsed1.RecentFiles,
            parsed1.UserRequests,
            ["shell_cwd: /app/dist"]);
        var parsed2 = CompressionAppendix.Parse(summary2);
        AssertEqual(1, parsed2.RuntimeState?.Count ?? 0, "re-built summary must overwrite old runtime state");
        AssertEqual("shell_cwd: /app/dist", parsed2.RuntimeState![0], "latest shell_cwd must win");
        AssertFalse(summary2.Contains("job_1111", StringComparison.Ordinal), "finished jobs must not accumulate across compactions");

        return Task.CompletedTask;
    }

    static Task TestToolOutputSpillStoreAndTruncationPointerAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"athena-spill-unit-{Guid.NewGuid():N}");
        var siblingEvil = tempRoot + "-evil";
        try
        {
            var rawPayload = string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"row-{i:D4}: " + new string('v', 40)));
            var spill = ToolOutputSpillStore.TrySpill("conv:test/scope", "execute_terminal_command", rawPayload, tempRoot);
            AssertTrue(spill.HasValue, "TrySpill must persist oversized output");
            AssertTrue(File.Exists(spill!.Value.FilePath), "spilled file must exist on disk");
            AssertEqual(1500, spill.Value.TotalLines, "spilled line count must be exact");
            AssertEqual(rawPayload, File.ReadAllText(spill.Value.FilePath), "spilled file content must match raw output verbatim");
            AssertTrue(ToolOutputSpillStore.IsPathInsideSpillRoot(spill.Value.FilePath, StringComparison.Ordinal, tempRoot),
                "spilled file must be recognized inside spill root");
            AssertFalse(ToolOutputSpillStore.IsPathInsideSpillRoot(Path.Combine(siblingEvil, "x.log"), StringComparison.Ordinal, tempRoot),
                "sibling directory with matching prefix must NOT pass boundary check");

            var wrappedJson = JsonSerializer.Serialize(new { success = true, data = new { text = rawPayload } });
            var truncated = ToolResultTruncator.Apply(wrappedJson, 4_000, spill);
            AssertTrue(truncated.Truncated, "oversized tool JSON must be truncated");
            AssertTrue(truncated.Json.Length <= 4_000, $"truncated JSON must respect budget (got {truncated.Json.Length})");
            using var doc = JsonDocument.Parse(truncated.Json);
            AssertEqual(spill.Value.FilePath, doc.RootElement.GetProperty("fullOutputPath").GetString(),
                "truncated JSON must expose fullOutputPath");
            AssertEqual(1500, doc.RootElement.GetProperty("fullOutputLines").GetInt32(),
                "truncated JSON must expose fullOutputLines");

            ToolOutputSpillStore.CleanupScope("conv:test/scope", tempRoot);
            AssertFalse(File.Exists(spill.Value.FilePath), "CleanupScope must remove scope spill files");

            // Also test live FileSystemService read-only allowlist on default RootDirectory
            using var harness = new TestHarness();
            var cfgSvc = new ConfigService(harness.PathService);
            var fs = new FileSystemService(cfgSvc, harness.PathService, Log.Logger);
            var liveSpill = ToolOutputSpillStore.TrySpill("fs-check", "terminal", "line-one\nline-two\n");
            AssertTrue(liveSpill.HasValue, "live spill must succeed");
            try
            {
                var readBack = fs.GetAbsoluteSecurePath(liveSpill!.Value.FilePath);
                AssertEqual(liveSpill.Value.FilePath, readBack, "FileSystemService must allow read access to spill files");
                var writeBlocked = false;
                try
                {
                    fs.GetAbsoluteSecureWritePath(liveSpill.Value.FilePath, 100);
                }
                catch (UnauthorizedAccessException)
                {
                    writeBlocked = true;
                }
                AssertTrue(writeBlocked, "FileSystemService must deny model writes into spill directory");
            }
            finally
            {
                ToolOutputSpillStore.CleanupScope("fs-check");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }

        return Task.CompletedTask;
    }

    static Task TestUnknownToolFuzzySuggestionAndPromptHygieneAsync()
    {
        var activeTools = new[]
        {
            "execute_terminal_command",
            "read_system_file",
            "write_system_file",
            "edit_system_file",
            "search_in_file",
            "invoke_tool",
            "search_tools",
            "manage_background_jobs"
        };

        AssertEqual("execute_terminal_command", ToolNameSuggestion.FindClosest("execute_command", activeTools),
            "execute_command hallucination should suggest execute_terminal_command");
        AssertEqual("invoke_tool", ToolNameSuggestion.FindClosest("execute_tool", activeTools),
            "execute_tool hallucination should suggest invoke_tool");
        AssertEqual("read_system_file", ToolNameSuggestion.FindClosest("read_file", activeTools),
            "read_file should suggest read_system_file");
        AssertEqual("write_system_file", ToolNameSuggestion.FindClosest("write_file", activeTools),
            "write_file should suggest write_system_file");
        AssertEqual<string?>(null, ToolNameSuggestion.FindClosest("totally_unrelated_xyz_abc", activeTools),
            "unrelated names must return null instead of misleading suggestions");

        // Prompt hygiene assertions
        AssertFalse(PromptTemplates.ToolCallingPolicy.Contains("must be one executable name", StringComparison.OrdinalIgnoreCase),
            "stale CLI single-executable contradiction must be removed from ToolCallingPolicy");
        AssertTrue(PromptTemplates.ToolCallingPolicy.Contains("Empirical Verification & Iteration", StringComparison.Ordinal),
            "ToolCallingPolicy must include universal empirical verification guidance");
        AssertFalse(PromptTemplates.MainPersona.Contains("constitutionally incapable", StringComparison.OrdinalIgnoreCase),
            "runtime MainPersona (AthenaSoul.md) must not contain the extreme token-saving phrasing");

        // Verify FileSystemGlobalConfig default write cap updated to 50 MB and tightened inline output caps
        AssertEqual(52_428_800L, new FileSystemGlobalConfig().MaxWriteSizeBytes,
            "default file write cap must be 50 MB for data-science files");
        AssertEqual(16_000, new AppConfig().MaxTerminalOutputChars, "default MaxTerminalOutputChars must be 16K");
        AssertEqual(32_000, new AppConfig().MaxToolResultChars, "default MaxToolResultChars must be 32K");

        return Task.CompletedTask;
    }

    private static ResolvedContextPolicy CreateConvergenceTestPolicy(long compressionThreshold, long clearingThreshold, long keepRecentChars)
        => new(
            ModelContextWindowTokens: 1_000_000,
            ContextWindowTokens: 1_000_000,
            OutputReserveTokens: 16_000,
            SafetyMarginTokens: 32_768,
            AvailableInputBudgetTokens: 951_232,
            CompressionThresholdTokens: compressionThreshold,
            AutoCompress: true,
            SummaryMaxTokens: 8_192,
            ToolResultClearingEnabled: true,
            KeepRecentToolResultChars: keepRecentChars,
            ContextWindowSource: ContextPolicyValueSource.ApplicationDefaultAssumption,
            CompressionThresholdSource: ContextPolicyValueSource.AppDefault,
            Warnings: Array.Empty<string>(),
            MaxOutputCeilingTokens: 64_000,
            ToolResultClearingThresholdTokens: clearingThreshold);

    private static EffectiveRequestRuntimeSnapshot CreateConvergenceTestRuntime(ResolvedContextPolicy policy)
    {
        var model = new EffectiveOpenAiModel(
            "OpenAI", "Test", "https://example.invalid/v1", "test-key", "test-model",
            Temperature: null, MaxOutputTokens: 16_000, Protocol: ProviderProtocol.ChatCompletions, Effort: ReasoningEffort.Auto);
        var meta = CreateResolvedMetadata(1_000_000, MetadataValueSource.ApplicationDefault, 64_000);
        var execId = new OpenAiModelExecutionPolicyIdentity("prov", "test-model", "r1", "c1", 1_000_000, 16_000, 1, ProviderProtocol.ChatCompletions);
        var compSnap = new EffectiveContextPolicySnapshot(meta, policy, "c1", "prov", "test-model");
        return new EffectiveRequestRuntimeSnapshot(
            RequestId: "req-snap",
            ChatClient: null!,
            MainModel: model,
            ImageRecognitionModel: null,
            ModelMetadata: meta,
            ContextPolicy: policy,
            ExecutionPolicyIdentity: execId,
            ChatOptions: new ChatCompletionOptions(),
            ToolDefinitions: Array.Empty<ChatTool>(),
            ToolFingerprint: "fp-tools",
            FunctionCallingEnabled: true,
            BaseSystemPrompt: "sys",
            TimeoutSeconds: 60,
            RequestFormatVersion: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            CompressionPolicySnapshot: compSnap,
            ResponsesClient: null,
            Transport: ChatCompletionsTransport.Instance);
    }

    private static AgentLoopRequest CreateConvergenceLoopRequest(
        IPlatformPathService pathService,
        EffectiveRequestRuntimeSnapshot runtime,
        ConversationContext context,
        bool hasExternalCommitter = false,
        Func<IReadOnlyList<string>>? runtimeState = null,
        CancellationToken skipCompressionToken = default)
    {
        var preparer = new ContextRequestPreparer(new TokenFingerprintService(pathService));
        return new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = [new SystemChatMessage("sys"), new UserChatMessage("run")],
            Context = context,
            Policy = new AgentLoopPolicy
            {
                EnableToolResultClearing = true,
                EnableCompaction = true
            },
            GetRetryOptions = static () => new ProviderRetryOptions(),
            GetApprovalMode = static () => ToolApprovalMode.Off,
            GetSensitiveLocations = static () => SensitiveLocations.From(new FileSystemPolicyConfig(), null),
            GetMaxParallelToolCalls = static () => 1,
            RebuildMessages = () => [new SystemChatMessage("sys"), new UserChatMessage("rebuilt")],
            EnterToolScope = static _ => new NoopDisposable(),
            PrepareRequest = (msgs, reqId) => preparer.Prepare(runtime, msgs, context, reqId, context.Revision),
            SkipCompressionToken = skipCompressionToken,
            HasExternalCompressionCommitter = hasExternalCommitter,
            HasToolResultsClearedListener = true,
            GetRuntimeStateSnapshot = runtimeState
        };
    }

    static async Task TestSkipCompressionSuppressesRepeatedProactiveTriggersUntilOverflowAsync()
    {
        using var harness = new TestHarness();
        using var skipCts = new CancellationTokenSource();
        var planner = new CompressionPlanner();
        var generatorCalls = 0;
        var generator = new SkipAwareCompressionGenerator(
            "1. Primary Request\nOverflow recovery summary.",
            () =>
            {
                var count = Interlocked.Increment(ref generatorCalls);
                if (count == 1) skipCts.Cancel(); // Simulate user clicking "Skip compression" mid-generation
            });
        var orchestrator = new ContextBudgetOrchestrator(planner, generator, new CompressionValidator());
        var policy = CreateConvergenceTestPolicy(compressionThreshold: 160_000, clearingThreshold: 80_000, keepRecentChars: 40_000);
        var runtime = CreateConvergenceTestRuntime(policy);
        var context = new ConversationContext { ConversationId = "conv-skip" };
        context.AddUserMessage("Long task", id: "u1");
        for (var i = 1; i <= 10; i++)
        {
            context.AddAssistantMessage($"Step {i}",
                toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo($"c-{i}", "read_system_file", "{\"path\":\"a.png\"}") }),
                reasoningContent: new string('r', 2_000),
                id: $"a-{i}");
            context.AddToolMessage("{\"kind\":\"image\"}", toolCallId: $"c-{i}", id: $"t-{i}");
        }

        var committed = 0;
        var observer = new RecordingConvergenceObserver(() => committed++);
        var req = CreateConvergenceLoopRequest(
            harness.PathService, runtime, context, hasExternalCommitter: true, skipCompressionToken: skipCts.Token);
        var state = new ContextBudgetOrchestrator.SessionState { MeasuredTokens = 125_000 };

        // Round 52: user skips proactive long-horizon compression mid-flight.
        var r1 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-skip-1", forcedByOverflow: false, observer, CancellationToken.None, iteration: 52);
        AssertFalse(r1.RequestWasRebuilt, "skipped compression must keep original context");
        AssertEqual(1, generatorCalls, "first attempt should invoke generator once before user cancels");
        AssertEqual(1, observer.SkippedProgressCount, "Skipped progress should be reported exactly once");
        AssertTrue(state.CompressionSkippedByUserInTurn, "state must record user skip for this turn");

        // Rounds 53..55: even with new messages & usage above both long-horizon (120K) and hard threshold (160K),
        // proactive compaction must stay suppressed (zero re-planning / zero repeated Skipped events).
        for (var it = 53; it <= 55; it++)
        {
            context.AddAssistantMessage($"Step {it}",
                toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo($"c-{it}", "read_system_file", "{\"path\":\"b.png\"}") }),
                reasoningContent: new string('r', 2_000),
                id: $"a-{it}");
            context.AddToolMessage("{\"kind\":\"image\"}", toolCallId: $"c-{it}", id: $"t-{it}");
            state.MeasuredTokens = 175_000;
            var rNext = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], $"req-skip-{it}", forcedByOverflow: false, observer, CancellationToken.None, iteration: it);
            AssertFalse(rNext.RequestWasRebuilt, $"round {it} must not proactively re-trigger after user skip");
        }
        AssertEqual(1, generatorCalls, "subsequent proactive rounds after skip must NOT invoke compression generator again");
        AssertEqual(1, observer.SkippedProgressCount, "Skipped progress must NOT spam UI on subsequent rounds");

        // Round 56: real provider ContextOverflow (forcedByOverflow=true) must still be allowed to rescue the turn!
        var rOverflow = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-overflow", forcedByOverflow: true, observer, CancellationToken.None, iteration: 56);
        AssertTrue(rOverflow.RequestWasRebuilt, "reactive ContextOverflow recovery must still succeed even if proactive compaction was skipped earlier");
        AssertEqual(2, generatorCalls, "reactive overflow recovery should run generator once more");
        AssertEqual(1, committed, "reactive overflow recovery must commit");
    }

    static async Task TestSoftClearingZeroReclaimableBackoffAvoidsIdleSpinAsync()
    {
        using var harness = new TestHarness();
        var orchestrator = new ContextBudgetOrchestrator();
        var policy = CreateConvergenceTestPolicy(compressionThreshold: 256_000, clearingThreshold: 96_000, keepRecentChars: 40_000);
        var runtime = CreateConvergenceTestRuntime(policy);
        var context = new ConversationContext { ConversationId = "conv-soft-backoff" };
        context.AddUserMessage("Inspect images", id: "u1");
        for (var i = 1; i <= 5; i++)
        {
            context.AddAssistantMessage("",
                toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo($"c-{i}", "read_system_file", "{\"path\":\"p.png\"}") }),
                id: $"a-{i}");
            context.AddToolMessage("{\"kind\":\"image\",\"width\":1536}", toolCallId: $"c-{i}", id: $"t-{i}");
        }

        var state = new ContextBudgetOrchestrator.SessionState { MeasuredTokens = 105_000 };
        var req = CreateConvergenceLoopRequest(harness.PathService, runtime, context);

        // 1) First soft trigger sees 0 clearable results (< 40K keepRecentChars) -> arms backoff watermark >= 40K.
        var res1 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-sb-1", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 10);
        AssertFalse(res1.RequestWasRebuilt, "zero-reclaimable soft trigger must not rebuild");
        AssertTrue(state.SoftClearingBackoffUntilToolResultChars >= 40_000,
            $"zero-reclaimable soft trigger must arm backoff watermark >= 40K, got {state.SoftClearingBackoffUntilToolResultChars}");

        // 2) Adding small outputs stays backed off without clearing.
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c-6", "read_system_file", "{\"path\":\"q.png\"}") }),
            id: "a-6");
        context.AddToolMessage("{\"kind\":\"image\"}", toolCallId: "c-6", id: "t-6");
        state.MeasuredTokens = 108_000;
        var res2 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-sb-2", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 11);
        AssertFalse(res2.RequestWasRebuilt, "small tool growth below backoff watermark must stay backed off");

        // 3) Adding enough real tool output (45K + 45K = 90K) lifts backoff immediately and clears older results!
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c-7", "execute_terminal_command", "{\"command\":\"cat big1\"}") }),
            id: "a-7");
        context.AddToolMessage(new string('A', 45_000), toolCallId: "c-7", id: "t-7");
        context.AddAssistantMessage("",
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c-8", "execute_terminal_command", "{\"command\":\"cat big2\"}") }),
            id: "a-8");
        context.AddToolMessage(new string('B', 45_000), toolCallId: "c-8", id: "t-8");
        state.MeasuredTokens = 120_000;

        var res3 = await orchestrator.PrepareRoundAsync(req, state, req.Messages, [], "req-sb-3", forcedByOverflow: false, NullAgentLoopObserver.Instance, CancellationToken.None, iteration: 12);
        AssertTrue(res3.RequestWasRebuilt, "once real tool output exceeds backoff watermark and min savings, Layer-1 must fire");
        AssertTrue(context.ClearedToolResultIds.Count >= 6, $"older tool results must be cleared, got {context.ClearedToolResultIds.Count}");
        AssertEqual(0L, state.SoftClearingBackoffUntilToolResultChars, "backoff watermark resets after clearing");
    }

    private sealed class SkipAwareCompressionGenerator(string summaryBody, Action onEnter) : ICompressionCandidateGenerator
    {
        public Task<CompressionGenerationResult> GenerateAsync(
            CompressionPlan plan,
            CancellationToken cancellationToken = default,
            Action<CompressionProgress>? onProgress = null)
        {
            onEnter();
            cancellationToken.ThrowIfCancellationRequested();
            var previous = CompressionAppendix.Parse(plan.ExistingSummary);
            var full = CompressionAppendix.Build(
                summaryBody,
                previous.HardFacts,
                CompressionAppendix.MergeRecentFiles(previous.RecentFiles, plan.Material),
                CompressionAppendix.MergeUserRequests(previous.UserRequests, plan.Material),
                plan.RuntimeState);
            var candidate = new CompressionCandidate(
                Guid.NewGuid().ToString("N"),
                plan.PlanId,
                plan.BaseRevision,
                full,
                "fake-model",
                plan.PromptVersion,
                DateTimeOffset.UtcNow,
                UsedLocalFallback: false,
                SummaryTokens: 120);
            return Task.FromResult(CompressionGenerationResult.Generated(candidate));
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class FixedSummaryCompressionGenerator(string summaryBody) : ICompressionCandidateGenerator
    {
        public Task<CompressionGenerationResult> GenerateAsync(
            CompressionPlan plan,
            CancellationToken cancellationToken = default,
            Action<CompressionProgress>? onProgress = null)
        {
            var previous = CompressionAppendix.Parse(plan.ExistingSummary);
            var full = CompressionAppendix.Build(
                summaryBody,
                previous.HardFacts,
                CompressionAppendix.MergeRecentFiles(previous.RecentFiles, plan.Material),
                CompressionAppendix.MergeUserRequests(previous.UserRequests, plan.Material),
                plan.RuntimeState);
            var candidate = new CompressionCandidate(
                Guid.NewGuid().ToString("N"),
                plan.PlanId,
                plan.BaseRevision,
                full,
                "fake-model",
                plan.PromptVersion,
                DateTimeOffset.UtcNow,
                UsedLocalFallback: false,
                SummaryTokens: 120);
            return Task.FromResult(CompressionGenerationResult.Generated(candidate));
        }
    }

    private sealed class RecordingConvergenceObserver(Action onCommitted) : IAgentLoopObserver
    {
        public int ClearedEventCount { get; private set; }
        public int SkippedProgressCount { get; private set; }

        public void OnToolResultsCleared(IReadOnlyList<string> clearedIds) => ClearedEventCount++;

        public void OnCompressionProgress(CompressionProgress progress)
        {
            if (progress.Phase == CompressionProgressPhase.Skipped) SkippedProgressCount++;
        }

        public Task<CompressionCommitResult>? OnCompressionTransitionAsync(CompressionTransition transition, CancellationToken cancellationToken)
        {
            onCommitted();
            return Task.FromResult(CompressionCommitResult.Committed(transition.BaseRevision + 1));
        }
    }
}
