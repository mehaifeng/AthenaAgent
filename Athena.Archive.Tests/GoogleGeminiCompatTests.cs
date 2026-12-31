using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;

partial class Program
{
    static async Task TestGoogleGeminiThoughtSignatureRoundTripAndParallelIndexAsync()
    {
        // 1) 单工具调用 SSE（复现 2026-12-31 Google generativelanguage.googleapis.com/v1beta/openai/ 真实流形态：
        //    tool_calls[0] 省略 index、携带 extra_content.google.thought_signature、末尾 finish_reason=stop）
        const string singleSig = "EpsDC_TEST_SINGLE_SIG==";
        var singleSse = """
            data: {"choices":[{"delta":{"role":"assistant","tool_calls":[{"extra_content":{"google":{"thought_signature":"__SIG__"}},"function":{"arguments":"{\"path\":\"/tmp\"}","name":"list_dir"},"id":"call_single_1","type":"function"}]},"index":0}],"created":1798700990,"id":"v1","model":"models/gemini-4-helium","object":"chat.completion.chunk","usage":{"completion_tokens":20,"prompt_tokens":108,"total_tokens":175}}

            data: {"choices":[{"delta":{"role":"assistant"},"finish_reason":"stop","index":0}],"created":1798700990,"id":"v1","model":"models/gemini-4-helium","object":"chat.completion.chunk","usage":{"completion_tokens":20,"prompt_tokens":108,"total_tokens":175}}

            data: [DONE]

            """.Replace("__SIG__", singleSig, StringComparison.Ordinal);

        var singleRound = await ExecuteModelRoundWithSseAsync(singleSse, "Google", "https://generativelanguage.googleapis.com/v1beta/openai/", "models/gemini-4-helium");
        AssertEqual(1, singleRound.ToolCalls.Count, "单工具调用应产出 1 条 ToolCallInfo");
        AssertEqual("call_single_1", singleRound.ToolCalls[0].Id, "ToolCall Id 应准确还原");
        AssertEqual("list_dir", singleRound.ToolCalls[0].FunctionName, "ToolCall FunctionName 应准确还原");
        AssertEqual("{\"path\":\"/tmp\"}", singleRound.ToolCalls[0].Arguments, "ToolCall Arguments 应准确还原");
        AssertEqual(singleSig, singleRound.ToolCalls[0].ThoughtSignature, "Google extra_content.google.thought_signature 必须被提取");

        // 2) ToolCallsJson 持久化兼容：非空时保留，null 时不写出多余键；大参数折叠不得丢弃 ThoughtSignature
        var serializedWithSig = JsonSerializer.Serialize(singleRound.ToolCalls);
        AssertTrue(serializedWithSig.Contains("ThoughtSignature", StringComparison.Ordinal)
                   && serializedWithSig.Contains(singleSig, StringComparison.Ordinal),
            "含签名的 ToolCallInfo 序列化应保留 ThoughtSignature");
        var deserializedWithSig = JsonSerializer.Deserialize<List<ToolCallInfo>>(serializedWithSig)!;
        AssertEqual(singleSig, deserializedWithSig[0].ThoughtSignature, "反序列化应完整还原 ThoughtSignature");

        var serializedWithoutSig = JsonSerializer.Serialize(new[] { new ToolCallInfo("c_plain", "list_dir", "{}") });
        AssertFalse(serializedWithoutSig.Contains("ThoughtSignature", StringComparison.Ordinal),
            "无签名的 ToolCallInfo 序列化不得写入 ThoughtSignature:null，保持非 Gemini 存档零膨胀");

        var bigPayload = new string('x', ToolResultClearing.LargeArgumentFoldMinChars + 512);
        var bigCallsJson = JsonSerializer.Serialize(new[]
        {
            new ToolCallInfo("call_big", "write_system_file", JsonSerializer.Serialize(new { path = "/tmp/a.txt", content = bigPayload }), singleSig)
        });
        var foldedJson = ToolResultClearing.FoldToolCallsJson(bigCallsJson, new HashSet<string>(["call_big"], StringComparer.Ordinal));
        var foldedCalls = JsonSerializer.Deserialize<List<ToolCallInfo>>(foldedJson!)!;
        AssertEqual(singleSig, foldedCalls[0].ThoughtSignature, "Layer-1 大参数折叠不得擦除 ThoughtSignature");

        // 3) 并行工具调用 SSE（复现 Google 真实线形：两个独立 chunk 均省略 index，SDK 默认均报 Index=0，
        //    但携带互异 id，且仅首个调用带 thought_signature）
        const string parallelSig = "EoUE_TEST_PARALLEL_SIG==";
        var parallelSse = """
            data: {"choices":[{"delta":{"role":"assistant","tool_calls":[{"extra_content":{"google":{"thought_signature":"__SIG__"}},"function":{"arguments":"{\"city\":\"Tokyo\"}","name":"get_weather"},"id":"call_par_1","type":"function"}]},"index":0}],"created":1798701019,"id":"v2","model":"models/gemini-4-helium","object":"chat.completion.chunk"}

            data: {"choices":[{"delta":{"role":"assistant","tool_calls":[{"function":{"arguments":"{\"city\":\"Paris\"}","name":"get_weather"},"id":"call_par_2","type":"function"}]},"index":0}],"created":1798701019,"id":"v2","model":"models/gemini-4-helium","object":"chat.completion.chunk"}

            data: {"choices":[{"delta":{"role":"assistant"},"finish_reason":"stop","index":0}],"created":1798701019,"id":"v2","model":"models/gemini-4-helium","object":"chat.completion.chunk","usage":{"completion_tokens":36,"prompt_tokens":107,"total_tokens":205}}

            data: [DONE]

            """.Replace("__SIG__", parallelSig, StringComparison.Ordinal);

        var parallelRound = await ExecuteModelRoundWithSseAsync(parallelSse, "Google", "https://generativelanguage.googleapis.com/v1beta/openai/", "models/gemini-4-helium");
        AssertEqual(2, parallelRound.ToolCalls.Count,
            $"省略 index 的并行工具调用必须拆成 2 条独立调用，实际 {parallelRound.ToolCalls.Count}");
        AssertEqual("call_par_1", parallelRound.ToolCalls[0].Id, "第 1 条并行调用 Id 应保持不变");
        AssertEqual("{\"city\":\"Tokyo\"}", parallelRound.ToolCalls[0].Arguments, "第 1 条并行调用参数 JSON 必须保持完整未被拼坏");
        AssertEqual(parallelSig, parallelRound.ToolCalls[0].ThoughtSignature, "第 1 条并行调用应保留 thought_signature");
        AssertEqual("call_par_2", parallelRound.ToolCalls[1].Id, "第 2 条并行调用 Id 应分配到独立槽位");
        AssertEqual("{\"city\":\"Paris\"}", parallelRound.ToolCalls[1].Arguments, "第 2 条并行调用参数 JSON 必须保持完整");
        AssertEqual<string?>(null, parallelRound.ToolCalls[1].ThoughtSignature, "第 2 条并行调用无签名时应为 null");

        // 4) 回放序列化校验：AppendAssistantWithTools + ChatCompletionsTransport 真实 HTTP 发包
        var replayMessages = new List<OpenAI.Chat.ChatMessage>
        {
            new SystemChatMessage("sys"),
            new UserChatMessage("check weather")
        };
        ChatCompletionsTransport.Instance.AppendAssistantWithTools(replayMessages, string.Empty, parallelRound.ToolCalls, reasoningContent: null);
        ChatCompletionsTransport.Instance.AppendToolResult(replayMessages, "call_par_1", "{\"temp\":\"20C\"}");
        ChatCompletionsTransport.Instance.AppendToolResult(replayMessages, "call_par_2", "{\"temp\":\"15C\"}");

        string? capturedRequestBody = null;
        const string replySse =
            """
            data: {"choices":[{"delta":{"content":"Tokyo 20C, Paris 15C","role":"assistant"},"finish_reason":"stop","index":0}],"created":1798701025,"id":"v3","model":"models/gemini-4-helium","object":"chat.completion.chunk"}

            data: [DONE]

            """;
        using var captureHandler = new GeminiCaptureHttpHandler(
            replySse,
            HttpStatusCode.OK,
            "text/event-stream",
            body => capturedRequestBody = body);
        using var httpClient = new HttpClient(captureHandler);
        var clientOptions = OpenAiClientOptionsFactory.Create("https://generativelanguage.googleapis.com/v1beta/openai/", 30);
        clientOptions.Transport = new HttpClientPipelineTransport(httpClient);
        var chatClient = new OpenAI.Chat.ChatClient("models/gemini-4-helium", new ApiKeyCredential("sk-test"), clientOptions);
        var runtime = CreateGeminiTestRuntime(chatClient, "Google", "https://generativelanguage.googleapis.com/v1beta/openai/", "models/gemini-4-helium");

        var textParts = new List<string>();
        await foreach (var upd in ChatCompletionsTransport.Instance.StreamUpdatesAsync(runtime, replayMessages, 4096, CancellationToken.None))
        {
            if (upd.Text != null) textParts.Add(upd.Text);
        }
        AssertEqual("Tokyo 20C, Paris 15C", string.Concat(textParts), "回放请求应正常消费回复流");
        AssertTrue(!string.IsNullOrWhiteSpace(capturedRequestBody), "应捕获到发往 Google 端点的实际 JSON 请求体");

        using var reqDoc = JsonDocument.Parse(capturedRequestBody!);
        var assistantWire = reqDoc.RootElement.GetProperty("messages")[2];
        var wireCalls = assistantWire.GetProperty("tool_calls");
        AssertEqual(2, wireCalls.GetArrayLength(), "请求体应包含 2 条 tool_calls");
        AssertEqual(
            parallelSig,
            wireCalls[0].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString(),
            "第 1 条 tool_call 必须回传原样 extra_content.google.thought_signature");
        AssertFalse(
            wireCalls[1].TryGetProperty("extra_content", out _),
            "第 2 条并行 tool_call 本身无签名且第 1 条已有签名，不得额外注入多余 extra_content");
    }

    static Task TestGoogleGeminiCrossModelThoughtSignatureGatingAndFallbackAsync()
    {
        static EffectiveOpenAiModel MakeModel(string preset, string baseUrl, string modelId)
            => new(preset, preset, baseUrl, "sk-test", modelId, 0.7, 65536);

        static ResolvedModelMetadata MakeMeta(string? catalogId)
            => new(
                "p1",
                "alias",
                new ModelMatchResult(
                    catalogId == null ? ModelMatchStatus.Unmatched : ModelMatchStatus.Matched,
                    catalogId,
                    null, null, null, null, true, [], [], "rev", false),
                new ResolvedMetadataValue<long>(1_000_000, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<long?>(65536, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                []);

        // 1) 目标识别门控
        AssertTrue(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("Google", "https://generativelanguage.googleapis.com/v1beta/openai/", "models/gemini-4-helium"), null),
            "Google 官方端点必须启用 Gemini thought_signature 处理");
        AssertTrue(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("Custom", "https://us-central1-aiplatform.googleapis.com/v1beta1/projects/p/locations/us-central1/endpoints/openapi", "google/gemini-3-pro"), null),
            "Vertex AI googleapis.com 端点必须启用");
        AssertTrue(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("OpenRouter", "https://openrouter.ai/api/v1", "google/gemini-3.1-pro-preview"), null),
            "OpenRouter 上的 google/gemini-* 模型必须启用");
        AssertTrue(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("Custom", "https://proxy.example.com/v1", "my-alias"), MakeMeta("google/gemini-helium")),
            "目录钉选到 google/gemini-* 的别名模型应启用");

        AssertFalse(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("OpenAI", "https://api.openai.com/v1", "gpt-5"), MakeMeta("openai/gpt-5")),
            "OpenAI 模型不得注入 Gemini 签名");
        AssertFalse(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("Deepseek", "https://api.deepseek.com/v1", "deepseek-chat"), null),
            "DeepSeek 模型不得注入 Gemini 签名");
        AssertFalse(ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(
                MakeModel("OpenRouter", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4"), MakeMeta("anthropic/claude-sonnet-4")),
            "OpenRouter 非 Gemini 模型不得注入 Gemini 签名");

        // 2) 跨模型/旧存档兜底：历史 tool_calls 缺签名且发往 Google 时，在克隆消息的第 1 条 tool_call 补 skip_thought_signature_validator
        var legacyMessages = new List<OpenAI.Chat.ChatMessage>
        {
            new UserChatMessage("continue"),
        };
        ChatCompletionsTransport.Instance.AppendAssistantWithTools(
            legacyMessages,
            string.Empty,
            [
                new ToolCallInfo("legacy_1", "list_dir", "{\"path\":\"/tmp\"}"),
                new ToolCallInfo("legacy_2", "read_file", "{\"path\":\"/tmp/a\"}")
            ],
            reasoningContent: "deepseek reasoning");
        ChatCompletionsTransport.Instance.AppendToolResult(legacyMessages, "legacy_1", "{}");
        ChatCompletionsTransport.Instance.AppendToolResult(legacyMessages, "legacy_2", "{}");

        var googleModel = MakeModel("Google", "https://generativelanguage.googleapis.com/v1beta/openai/", "models/gemini-4-helium");
        var preparedForGoogle = ChatCompletionsTransport.PrepareMessages(legacyMessages, googleModel, null);
        AssertFalse(ReferenceEquals(legacyMessages, preparedForGoogle), "补兜底签名时应返回新列表，不原地修改调用方消息");

        var patchedJson = ModelReaderWriter.Write(preparedForGoogle[1]).ToString();
        using (var doc = JsonDocument.Parse(patchedJson))
        {
            var calls = doc.RootElement.GetProperty("tool_calls");
            AssertEqual(
                ChatCompletionsTransport.SkipThoughtSignatureValidator,
                calls[0].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString(),
                "缺签名历史发往 Google 时，应在首个 tool_call 注入 skip_thought_signature_validator");
            AssertFalse(calls[1].TryGetProperty("extra_content", out _),
                "同组第 2 条 tool_call 无需重复注入兜底签名");
            AssertEqual("deepseek reasoning", doc.RootElement.GetProperty("reasoning_content").GetString(),
                "克隆消息不得丢失原有 reasoning_content 扩展字段");
        }

        // 原调用方消息必须保持干净未被污染
        var originalJson = ModelReaderWriter.Write(legacyMessages[1]).ToString();
        AssertFalse(originalJson.Contains("thought_signature", StringComparison.Ordinal),
            "PrepareMessages 不得原地篡改调用方的 AssistantChatMessage");

        // 非 Gemini 目标不得注入兜底签名，且零拷贝返回原列表
        var openAiModel = MakeModel("OpenAI", "https://api.openai.com/v1", "gpt-5");
        var preparedForOpenAi = ChatCompletionsTransport.PrepareMessages(legacyMessages, openAiModel, null);
        AssertTrue(ReferenceEquals(legacyMessages, preparedForOpenAi), "非 Gemini 目标应原样返回列表且零拷贝");

        // 3) 已有真实签名的助手消息发往 Google 时不得被 skip_thought_signature_validator 覆盖
        var signedMessages = new List<OpenAI.Chat.ChatMessage>();
        ChatCompletionsTransport.Instance.AppendAssistantWithTools(
            signedMessages,
            string.Empty,
            [new ToolCallInfo("g_1", "list_dir", "{}", "REAL_GOOGLE_SIG")],
            reasoningContent: null);
        var preparedSigned = ChatCompletionsTransport.PrepareMessages(signedMessages, googleModel, null);
        AssertTrue(ReferenceEquals(signedMessages, preparedSigned), "已有真实签名时不得改写或替换");
        AssertEqual("REAL_GOOGLE_SIG", ChatCompletionsTransport.TryReadThoughtSignature(((AssistantChatMessage)preparedSigned[0]).ToolCalls[0]),
            "真实签名必须原样保留");

        // 4) Glaux BuildGlauxWireMessages 跨模型切换：Gemini 保留、非 Gemini 剥离存储的 ThoughtSignature
        var glauxCtx = new ConversationContext();
        glauxCtx.AddUserMessage("check");
        glauxCtx.AddAssistantMessage(
            string.Empty,
            toolCallsJson: JsonSerializer.Serialize(new[] { new ToolCallInfo("c1", "list_dir", "{}", "GLAUX_SIG") }));
        glauxCtx.AddToolMessage("c1", "{}");

        var glauxForGoogle = GlauxAgentService.BuildGlauxWireMessages("sys", glauxCtx, ChatCompletionsTransport.Instance, includeGeminiThoughtSignatures: true);
        AssertEqual("GLAUX_SIG", ChatCompletionsTransport.TryReadThoughtSignature(((AssistantChatMessage)glauxForGoogle[2]).ToolCalls[0]),
            "Glaux 发往 Google 时应保留历史 ThoughtSignature");
        var glauxForNonGoogle = GlauxAgentService.BuildGlauxWireMessages("sys", glauxCtx, ChatCompletionsTransport.Instance, includeGeminiThoughtSignatures: false);
        AssertEqual<string?>(null, ChatCompletionsTransport.TryReadThoughtSignature(((AssistantChatMessage)glauxForNonGoogle[2]).ToolCalls[0]),
            "Glaux 切换到非 Gemini 模型时不得泄露旧的 Gemini ThoughtSignature");

        return Task.CompletedTask;
    }

    static async Task TestProviderErrorClassifierGoogleArrayBodyExtractionAsync()
    {
        var classifier = new ProviderErrorClassifier();

        // 1) 真实复现 Google 流式端点 400 JSON 数组响应体：OpenAI SDK 自己不解数组，只报 Status: 400 (Bad Request)
        const string googleMissingSigBody = """
            [{
              "error": {
                "code": 400,
                "message": "Function call is missing a thought_signature in functionCall parts.",
                "status": "INVALID_ARGUMENT"
              }
            }]
            """;
        var ex = await CaptureChatStreamingClientResultExceptionAsync(HttpStatusCode.BadRequest, googleMissingSigBody);
        AssertEqual(400, ex.Status, "应捕获到 HTTP 400 ClientResultException");
        AssertFalse(ex.Message.Contains("thought_signature", StringComparison.OrdinalIgnoreCase),
            "对照组：OpenAI SDK 对顶层 JSON 数组错误体不会把 error.message 放进 ex.Message");

        var classified = classifier.Classify(ex);
        AssertEqual(ProviderErrorCategory.InvalidRequest, classified.Category, "缺少 thought_signature 应归类为 InvalidRequest");
        AssertTrue(classified.SafeProviderMessage.Contains("INVALID_ARGUMENT", StringComparison.Ordinal)
                   && classified.SafeProviderMessage.Contains("thought_signature", StringComparison.Ordinal),
            $"分类器必须从 GetRawResponse 提取 Google 真实错误文案，实际={classified.SafeProviderMessage}");

        // 2) Google JSON 数组里的上下文溢出 + 凭据脱敏：必须准确识别为 ContextOverflow 且脱敏 Bearer
        const string googleOverflowBody = """
            [{
              "error": {
                "code": 400,
                "message": "The input token count exceeds the maximum context length (Authorization: Bearer sk-secret-999).",
                "status": "INVALID_ARGUMENT"
              }
            }]
            """;
        var overflowEx = await CaptureChatStreamingClientResultExceptionAsync(HttpStatusCode.BadRequest, googleOverflowBody);
        var overflowClassified = classifier.Classify(overflowEx);
        AssertEqual(ProviderErrorCategory.ContextOverflow, overflowClassified.Category,
            "Google 数组错误体中的上下文溢出必须归类为 ContextOverflow");
        AssertFalse(overflowClassified.SafeProviderMessage.Contains("sk-secret-999", StringComparison.Ordinal),
            "提取的原始错误体同样必须经过凭据脱敏");
        AssertTrue(overflowClassified.SafeProviderMessage.Contains("[redacted]", StringComparison.Ordinal),
            "凭据脱敏标记应保留");

        // 3) 标准 OpenAI 对象错误体：SDK 已把 message 放进 ex.Message 时不得重复拼接两遍
        const string openAiBody = """{"error":{"message":"Invalid model specified","type":"invalid_request_error","code":"model_not_found"}}""";
        var openAiEx = await CaptureChatStreamingClientResultExceptionAsync(HttpStatusCode.BadRequest, openAiBody);
        var openAiClassified = classifier.Classify(openAiEx);
        var firstIdx = openAiClassified.SafeProviderMessage.IndexOf("Invalid model specified", StringComparison.Ordinal);
        var lastIdx = openAiClassified.SafeProviderMessage.LastIndexOf("Invalid model specified", StringComparison.Ordinal);
        AssertTrue(firstIdx >= 0 && firstIdx == lastIdx,
            $"标准 OpenAI 错误体不应被重复拼接，实际={openAiClassified.SafeProviderMessage}");
    }

    private static async Task<ModelRoundResult> ExecuteModelRoundWithSseAsync(
        string sse,
        string preset,
        string baseUrl,
        string modelId)
    {
        using var handler = new GeminiCaptureHttpHandler(sse, HttpStatusCode.OK, "text/event-stream", null);
        using var httpClient = new HttpClient(handler);
        var options = OpenAiClientOptionsFactory.Create(baseUrl, 30);
        options.Transport = new HttpClientPipelineTransport(httpClient);
        var chatClient = new OpenAI.Chat.ChatClient(modelId, new ApiKeyCredential("sk-test"), options);
        var runtime = CreateGeminiTestRuntime(chatClient, preset, baseUrl, modelId);
        var loopReq = new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = [new UserChatMessage("hi")],
            Context = new ConversationContext(),
            Policy = new AgentLoopPolicy(),
            GetRetryOptions = static () => new ProviderRetryOptions { MaxAttempts = 0 },
            GetApprovalMode = static () => ToolApprovalMode.Off,
            GetSensitiveLocations = static () => SensitiveLocations.From(new FileSystemPolicyConfig(), null),
            GetMaxParallelToolCalls = static () => 1,
            RebuildMessages = static () => [new UserChatMessage("hi")],
            EnterToolScope = static _ => new NoOpDisposable()
        };
        var executor = new ModelStreamExecutor(new ProviderErrorClassifier());
        return await executor.ExecuteRoundAsync(
            loopReq,
            loopReq.Messages,
            "req-1",
            iteration: 1,
            requestOutputTokens: 4096,
            canAttemptOverflowRecovery: false,
            executionTimeline: null,
            observer: NullAgentLoopObserver.Instance,
            cancellationToken: CancellationToken.None);
    }

    private static EffectiveRequestRuntimeSnapshot CreateGeminiTestRuntime(
        OpenAI.Chat.ChatClient chatClient,
        string preset,
        string baseUrl,
        string modelId)
    {
        var effective = new EffectiveOpenAiModel(preset, preset, baseUrl, "sk-test", modelId, 0.7, 65536);
        var metadata = new ResolvedModelMetadata(
            "p-google",
            modelId,
            new ModelMatchResult(ModelMatchStatus.Unmatched, null, null, null, null, null, true, [], [], "rev", false),
            new ResolvedMetadataValue<long>(1_048_576, MetadataValueSource.ApplicationDefault),
            new ResolvedMetadataValue<long?>(65536, MetadataValueSource.ApplicationDefault),
            new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ApplicationDefault),
            new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ApplicationDefault),
            new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unsupported, MetadataValueSource.ApplicationDefault),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            []);
        var policy = new ResolvedContextPolicy(
            1_048_576, 1_048_576, 65536, 0, 983_040, 256_000, false, 4096, true, 16_000,
            ContextPolicyValueSource.ApplicationDefaultAssumption, ContextPolicyValueSource.AppDefault, [], 65536, 96_000);
        return new EffectiveRequestRuntimeSnapshot(
            "req-gemini",
            chatClient,
            effective,
            null,
            metadata,
            policy,
            new OpenAiModelExecutionPolicyIdentity("p-google", modelId, "none", "rev", 1_048_576, 65536, 1, ProviderProtocol.ChatCompletions),
            new ChatCompletionOptions { MaxOutputTokenCount = 65536 },
            [],
            "fp",
            true,
            "sys",
            30,
            1,
            DateTimeOffset.UtcNow,
            Transport: ChatCompletionsTransport.Instance);
    }

    private static async Task<ClientResultException> CaptureChatStreamingClientResultExceptionAsync(
        HttpStatusCode statusCode,
        string responseBody)
    {
        using var handler = new GeminiCaptureHttpHandler(responseBody, statusCode, "application/json", null);
        using var httpClient = new HttpClient(handler);
        var options = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("https://generativelanguage.googleapis.com/v1beta/openai/"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(httpClient)
        };
        var chatClient = new OpenAI.Chat.ChatClient("models/gemini-4-helium", new ApiKeyCredential("sk-test"), options);
        try
        {
            await foreach (var _ in chatClient.CompleteChatStreamingAsync([new UserChatMessage("hi")]))
            {
            }
        }
        catch (ClientResultException ex)
        {
            return ex;
        }
        throw new InvalidOperationException($"Expected ClientResultException for HTTP {(int)statusCode}.");
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class GeminiCaptureHttpHandler(
        string responseBody,
        HttpStatusCode statusCode,
        string contentType,
        Action<string>? onRequestBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (onRequestBody != null && request.Content != null)
            {
                onRequestBody(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, contentType)
            };
        }
    }
}
