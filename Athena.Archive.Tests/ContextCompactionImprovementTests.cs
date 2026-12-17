#pragma warning disable OPENAI001
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using OpenAI.Responses;
using Serilog;

partial class Program
{
    static async Task TestCompactionIncompleteStreamRejectsPartialAndPreservesUsageAsync()
    {
        var effective = new EffectiveOpenAiModel(
            "OpenAI",
            "TestProvider",
            "https://responses-stream.test/v1",
            "test-key",
            "test-reasoning-model",
            Temperature: null,
            MaxOutputTokens: 100_000,
            Protocol: ProviderProtocol.Responses,
            Effort: ReasoningEffort.Medium);

        // Case 1: response.incomplete with 0 output text (thinking exhausted budget) -> throws typed exception AND carries Usage.
        using (var inner = new IncompleteSseHandler(partialDelta: null))
        using (var compat = new ResponsesCompatibilityHandler(inner))
        using (var zeroHttp = new HttpClient(compat, disposeHandler: false))
        {
            var client = new ResponsesClient(
                new ApiKeyCredential("test-key"),
                new ResponsesClientOptions
                {
                    Endpoint = new Uri("https://responses-stream.test/v1"),
                    Transport = new HttpClientPipelineTransport(zeroHttp)
                });
            var options = ResponsesCallHelpers.CreateOptions(effective, "system", null, 1024);
            options.InputItems.Add(ResponseItem.CreateUserMessageItem("summarize"));

            ResponsesStreamIncompleteException? caught = null;
            try
            {
                await ResponsesCallHelpers.StreamOutputTextAsync(client, options);
            }
            catch (ResponsesStreamIncompleteException ex)
            {
                caught = ex;
            }

            AssertTrue(caught != null, "0-char response.incomplete must throw ResponsesStreamIncompleteException");
            AssertEqual("max_output_tokens", caught!.IncompleteReason, "incomplete reason must preserve max_output_tokens");
            AssertEqual(0, caught.PartialOutputChars, "0-char incomplete must report 0 partial chars");
            AssertTrue(caught.Usage is { InputTokens: 3200, OutputTokens: 1024 },
                $"incomplete response must preserve provider Usage, saw {caught.Usage}");
        }

        // Case 2: response.incomplete AFTER streaming partial prose -> MUST throw and NEVER silently return truncated text!
        using (var inner = new IncompleteSseHandler(partialDelta: "1. Primary Request\n2"))
        using (var compat = new ResponsesCompatibilityHandler(inner))
        using (var partialHttp = new HttpClient(compat, disposeHandler: false))
        {
            var client = new ResponsesClient(
                new ApiKeyCredential("test-key"),
                new ResponsesClientOptions
                {
                    Endpoint = new Uri("https://responses-stream.test/v1"),
                    Transport = new HttpClientPipelineTransport(partialHttp)
                });
            var options = ResponsesCallHelpers.CreateOptions(effective, "system", null, 1024);
            options.InputItems.Add(ResponseItem.CreateUserMessageItem("summarize"));

            ResponsesStreamIncompleteException? caught = null;
            try
            {
                var returned = await ResponsesCallHelpers.StreamOutputTextAsync(client, options);
                throw new InvalidOperationException($"Truncated response must NOT return partial text: '{returned}'");
            }
            catch (ResponsesStreamIncompleteException ex)
            {
                caught = ex;
            }

            AssertTrue(caught != null, "partial-text response.incomplete must throw ResponsesStreamIncompleteException");
            AssertTrue(caught!.PartialOutputChars > 0, "partial-text incomplete must record partial output length");
            AssertTrue(caught.Usage is { InputTokens: 3200, OutputTokens: 1024 },
                "partial-text incomplete must still preserve Usage");
        }
    }

    static async Task TestCompactionMapReduceSingletonPassThroughAndZeroProgressGuardAsync()
    {
        var mainPolicy = CompressionTestPolicy(100_000, 80_000, 8_192);
        // Tight compression window (~6K tokens -> chunk budget ~6K chars) to force multi-chunk Map + Reduce.
        var tightPolicy = CompressionTestPolicy(8_000, 6_000, 4_096);

        var messages = new List<ChatMessage>();
        for (var i = 1; i <= 6; i++)
        {
            messages.Add(new ChatMessage
            {
                Id = $"mr-u-{i}",
                Role = "user",
                Content = $"Round {i} requirement details: " + new string((char)('a' + (i % 20)), 2_800)
            });
            messages.Add(new ChatMessage
            {
                Id = $"mr-a-{i}",
                Role = "assistant",
                Content = $"Round {i} engineering response: " + new string((char)('A' + (i % 20)), 2_800)
            });
        }

        var plan = new CompressionPlanner().CreatePlan(new CompressionPlanRequest(
            "conv-mr-guard", 1, "fp-mr", CompressionTriggerMode.Manual, null,
            messages, 30_000, 4_096, mainPolicy, tightPolicy)).Plan!;

        // Scenario A: Map returns large chunks (> half of reduce budget) -> triggers zero-progress forced-condense ONCE,
        // condensed outputs then pack and merge in 1 layer instead of spinning 3 idle layers!
        var condenseGen = new AdaptiveMapReduceGenerator();
        var resultA = await new CompressionCandidateGenerator(condenseGen, new TestPromptService(), new ProviderErrorClassifier(), Log.Logger)
            .GenerateAsync(plan);
        AssertTrue(resultA.Candidate != null, $"Forced-condense must converge cleanly, got error: {resultA.Error}");
        AssertTrue(condenseGen.ForcedCondenseCalls > 0, "Oversized map outputs must trigger bounded forced-condense guidance");
        AssertEqual(condenseGen.MapCalls + condenseGen.ForcedCondenseCalls + 1, condenseGen.TotalCalls,
            $"Converged run must finish in 1 merge layer after forced condense with zero idle spins; map={condenseGen.MapCalls}, condense={condenseGen.ForcedCondenseCalls}, total={condenseGen.TotalCalls}");

        // Scenario B: Stubborn model ignores condense instruction and keeps emitting oversized chunks ->
        // must fail fast right after 1 forced-condense attempt instead of spinning 3 reduce layers!
        var stubbornGen = new StubbornOversizedGenerator(chunkChars: 6_500);
        var resultB = await new CompressionCandidateGenerator(stubbornGen, new TestPromptService(), new ProviderErrorClassifier(), Log.Logger)
            .GenerateAsync(plan);
        AssertTrue(resultB.Candidate == null, "Stubborn zero-progress summaries must fail fast");
        AssertTrue(resultB.Error.Contains("condense", StringComparison.OrdinalIgnoreCase)
                   || resultB.Error.Contains("merge", StringComparison.OrdinalIgnoreCase),
            $"Failure reason should explain reduce non-convergence, saw '{resultB.Error}'");
        AssertTrue(stubbornGen.Calls <= stubbornGen.MapCalls * 2,
            $"Zero-progress guard must stop after 1 condense pass instead of spinning 3 layers; map={stubbornGen.MapCalls}, total={stubbornGen.Calls}");

        // Scenario C: Singleton pass-through in Reduce — 3 chunks each ~2,100 chars pack into [2, 1] under ~4.9K budget:
        // Reduce layer 1 must call LLM ONLY ONCE (for the pair) and pass the singleton through with 0 calls!
        var threeChunkGen = new FixedSizeMapReduceGenerator(mapChars: 2_100, reduceChars: 2_000);
        var threeChunkPlan = new CompressionPlanner().CreatePlan(new CompressionPlanRequest(
            "conv-mr-single", 1, "fp-mr-s", CompressionTriggerMode.Manual, null,
            messages.Take(6).ToList(), 20_000, 4_096, mainPolicy, tightPolicy)).Plan!;
        var resultC = await new CompressionCandidateGenerator(threeChunkGen, new TestPromptService(), new ProviderErrorClassifier(), Log.Logger)
            .GenerateAsync(threeChunkPlan);
        AssertTrue(resultC.Candidate != null, $"Singleton pass-through case must succeed, got: {resultC.Error}");
        AssertTrue(threeChunkGen.ReduceCalls == Math.Max(1, threeChunkGen.MapCalls - 1),
            $"Singleton groups must pass through without LLM self-merge: map={threeChunkGen.MapCalls}, reduce={threeChunkGen.ReduceCalls}");
    }

    static Task TestCompactionInvokeToolUnwrapForRecentFilesAndClearingAsync()
    {
        var messages = new List<ChatMessage>
        {
            new() { Id = "u1", Role = "user", Content = "Check files via both direct tools and invoke_tool" },
            new()
            {
                Id = "a1",
                Role = "assistant",
                ToolCallsJson =
                    "[{\"id\":\"c-direct\",\"functionName\":\"read_system_file\",\"arguments\":\"{\\\"path\\\":\\\"/repo/direct.cs\\\"}\"}," +
                    "{\"id\":\"c-obj\",\"functionName\":\"invoke_tool\",\"arguments\":\"{\\\"tool\\\":\\\"read_system_file\\\",\\\"arguments\\\":{\\\"path\\\":\\\"/repo/nested_obj.cs\\\"}}\"}," +
                    "{\"id\":\"c-str\",\"functionName\":\"invoke_tool\",\"arguments\":\"{\\\"tool_name\\\":\\\"modify_system_file\\\",\\\"arguments\\\":\\\"{\\\\\\\"file_path\\\\\\\":\\\\\\\"/repo/nested_str.yaml\\\\\\\"}\\\"}\"}]"
            },
            new() { Id = "t1", Role = "tool", ToolCallId = "c-direct", Content = new string('D', 5_000) },
            new() { Id = "t2", Role = "tool", ToolCallId = "c-obj", Content = new string('O', 5_000) },
            new() { Id = "t3", Role = "tool", ToolCallId = "c-str", Content = new string('S', 5_000) },
            new() { Id = "t4", Role = "tool", ToolCallId = "c-recent", Content = new string('R', 4_000) }
        };

        var material = messages.Select(m => new CompressionMaterialMessage(
            m.Id, m.Role, m.Content, m.ToolCallId, m.ToolCallsJson, m.ReasoningContent, DateTime.UtcNow, [])).ToList();
        var paths = CompressionAppendix.ExtractFilePaths(material).ToList();
        AssertTrue(paths.Contains("/repo/direct.cs"), "Direct tool path must be extracted");
        AssertTrue(paths.Contains("/repo/nested_obj.cs"), "invoke_tool object-nested path must be extracted");
        AssertTrue(paths.Contains("/repo/nested_str.yaml"), "invoke_tool string-nested file_path must be extracted");

        var contextMessages = messages.Select(m => new ContextMessage
        {
            Id = m.Id,
            Role = m.Role,
            Content = m.Content,
            ToolCallId = m.ToolCallId,
            ToolCallsJson = m.ToolCallsJson
        }).ToList();
        var index = ToolResultClearing.BuildToolNameIndex(contextMessages);
        AssertEqual("read_system_file", index["c-direct"], "Direct tool name must map directly");
        AssertEqual("read_system_file", index["c-obj"], "invoke_tool with 'tool' field must unwrap to real tool name");
        AssertEqual("modify_system_file", index["c-str"], "invoke_tool with 'tool_name' field must unwrap to real tool name");

        var placeholder = ToolResultClearing.BuildPlaceholder(contextMessages[3], index);
        AssertTrue(placeholder.Contains("tool=read_system_file", StringComparison.Ordinal)
                   && !placeholder.Contains("tool=invoke_tool", StringComparison.Ordinal),
            $"Cleared placeholder must name the unwrapped target tool, saw '{placeholder}'");
        return Task.CompletedTask;
    }

    static Task TestCompactionShortManualHistoryPreCheckAsync()
    {
        var planner = new CompressionPlanner();
        var mainPolicy = CompressionTestPolicy(1_000_000, 256_000, 25_600);
        var compressionPolicy = CompressionTestPolicy(1_000_000, 256_000, 25_600);

        var shortMessages = new List<ChatMessage>
        {
            new() { Id = "s-u1", Role = "user", Content = "Hello, what port does Postgres use?" },
            new() { Id = "s-a1", Role = "assistant", Content = "Default is 5432." },
            new() { Id = "s-u2", Role = "user", Content = "Thanks!" },
            new() { Id = "s-a2", Role = "assistant", Content = "You're welcome." }
        };

        // First-time manual compression on short history (< 1,800 chars) must be rejected locally at 0 model cost.
        var manualShort = planner.CreatePlan(new CompressionPlanRequest(
            "conv-short", 1, "fp-short", CompressionTriggerMode.Manual, null,
            shortMessages, 400, 25_600, mainPolicy, compressionPolicy));
        AssertTrue(manualShort.Plan == null, "Short first-time manual compression must return null plan");
        AssertEqual(CompressionPlanner.HistoryTooShortReason, manualShort.Reason,
            "Short first-time manual compression must return HistoryTooShortReason");

        // Incremental manual compression WITH an existing summary is allowed even for short new turns.
        var manualWithExisting = planner.CreatePlan(new CompressionPlanRequest(
            "conv-short", 2, "fp-short-2", CompressionTriggerMode.Manual, "Previous summary prose...",
            shortMessages, 400, 25_600, mainPolicy, compressionPolicy));
        AssertTrue(manualWithExisting.Plan != null,
            "Manual compression with existing summary must remain allowed even for short incremental turns");

        // Auto compression is governed by token threshold and must not be blocked by the manual short-history check.
        var autoShort = planner.CreatePlan(new CompressionPlanRequest(
            "conv-short", 1, "fp-short-auto", CompressionTriggerMode.Auto, null,
            shortMessages, 260_000, 25_600, mainPolicy, compressionPolicy));
        AssertTrue(autoShort.Plan != null,
            "Threshold-triggered auto compression must not be blocked by the manual short-history pre-check");

        return Task.CompletedTask;
    }

    private sealed class IncompleteSseHandler : HttpMessageHandler
    {
        private readonly string? _partialDelta;

        public IncompleteSseHandler(string? partialDelta) => _partialDelta = partialDelta;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            sb.Append("event: response.created\n");
            sb.Append("data: {\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"resp_inc_1\",\"object\":\"response\",\"created_at\":1776000000,\"status\":\"in_progress\",\"model\":\"test-reasoning-model\",\"output\":[]}}\n\n");
            var seq = 1;
            if (!string.IsNullOrEmpty(_partialDelta))
            {
                var escaped = System.Text.Json.JsonSerializer.Serialize(_partialDelta);
                sb.Append("event: response.output_text.delta\n");
                sb.Append($"{{\"type\":\"response.output_text.delta\",\"sequence_number\":{seq++},\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":{escaped}}}\n\n".Replace("{\"type\"", "data: {\"type\""));
            }
            sb.Append("event: response.incomplete\n");
            sb.Append($"data: {{\"type\":\"response.incomplete\",\"sequence_number\":{seq},\"response\":{{\"id\":\"resp_inc_1\",\"object\":\"response\",\"created_at\":1776000000,\"status\":\"incomplete\",\"incomplete_details\":{{\"reason\":\"max_output_tokens\"}},\"model\":\"test-reasoning-model\",\"output\":[],\"usage\":{{\"input_tokens\":3200,\"output_tokens\":1024,\"total_tokens\":4224}}}}}}\n\n");

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(response);
        }
    }

    private sealed class AdaptiveMapReduceGenerator : ICompressionTextGenerator
    {
        public string ModelFingerprint => "adaptive-mr-test";
        public TokenUsageSnapshot? LastUsage => null;
        public int TotalCalls { get; private set; }
        public int MapCalls { get; private set; }
        public int ForcedCondenseCalls { get; private set; }

        public Task<string?> GenerateAsync(string systemPrompt, string userPrompt, int maxOutputTokens, CancellationToken cancellationToken = default)
        {
            TotalCalls++;
            if (userPrompt.Contains("Condense this partial summary", StringComparison.OrdinalIgnoreCase))
            {
                ForcedCondenseCalls++;
                return Task.FromResult<string?>("Tightly condensed summary #" + TotalCalls + " " + new string('C', 900));
            }
            if (userPrompt.Contains("Merge these partial summaries", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<string?>("Merged final summary " + new string('M', 1_200));
            }
            MapCalls++;
            // Initial map calls intentionally emit oversized summaries (~6,200 chars each, exceeding half the tight budget)
            return Task.FromResult<string?>($"Chunk summary {TotalCalls}: " + new string('S', 6_200));
        }
    }

    private sealed class StubbornOversizedGenerator : ICompressionTextGenerator
    {
        private readonly int _chunkChars;
        public string ModelFingerprint => "stubborn-mr-test";
        public TokenUsageSnapshot? LastUsage => null;
        public int Calls { get; private set; }
        public int MapCalls { get; private set; }

        public StubbornOversizedGenerator(int chunkChars) => _chunkChars = chunkChars;

        public Task<string?> GenerateAsync(string systemPrompt, string userPrompt, int maxOutputTokens, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (userPrompt.Contains("Conversation material to summarize", StringComparison.OrdinalIgnoreCase))
            {
                MapCalls++;
            }
            return Task.FromResult<string?>($"Oversized-{Calls}-" + new string('X', _chunkChars));
        }
    }

    private sealed class FixedSizeMapReduceGenerator : ICompressionTextGenerator
    {
        private readonly int _mapChars;
        private readonly int _reduceChars;
        public string ModelFingerprint => "fixed-mr-test";
        public TokenUsageSnapshot? LastUsage => null;
        public int MapCalls { get; private set; }
        public int ReduceCalls { get; private set; }

        public FixedSizeMapReduceGenerator(int mapChars, int reduceChars)
        {
            _mapChars = mapChars;
            _reduceChars = reduceChars;
        }

        public Task<string?> GenerateAsync(string systemPrompt, string userPrompt, int maxOutputTokens, CancellationToken cancellationToken = default)
        {
            if (userPrompt.Contains("Conversation material to summarize", StringComparison.OrdinalIgnoreCase))
            {
                MapCalls++;
                return Task.FromResult<string?>($"Map-{MapCalls}-" + new string('M', _mapChars));
            }
            ReduceCalls++;
            return Task.FromResult<string?>($"Reduce-{ReduceCalls}-" + new string('R', _reduceChars));
        }
    }
}
