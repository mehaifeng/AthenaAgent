using Athena.UI.Models;
using OpenAI.Chat;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

namespace Athena.UI.Services.Context;

/// <summary>
/// Chat Completions 传输实现：包住 <see cref="EffectiveRequestRuntimeSnapshot.ChatClient"/> 的流式调用，
/// 并把增量（正文 / 推理文本 / 工具参数 / usage / 完成原因）归一化为 <see cref="NormalizedUpdate"/>。
/// 行为与重构前的主对话流式环逐字节一致（回归基线）。
/// </summary>
public sealed class ChatCompletionsTransport : ICompletionTransport
{
    internal const string SkipThoughtSignatureValidator = "skip_thought_signature_validator";

    public static ChatCompletionsTransport Instance { get; } = new();

    public string TransportId => "chat";

    public async IAsyncEnumerable<NormalizedUpdate> StreamUpdatesAsync(
        EffectiveRequestRuntimeSnapshot runtime,
        IReadOnlyList<OpenAI.Chat.ChatMessage> messages,
        int maxOutputTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var preparedMessages = PrepareMessages(messages, runtime.MainModel, runtime.ModelMetadata);
        var stream = runtime.ChatClient.CompleteChatStreamingAsync(
            preparedMessages,
            PrepareOptions(runtime.ChatOptions, maxOutputTokens, runtime.PromptCacheKey, runtime.EnableOpenRouterAnthropicCacheControl),
            cancellationToken);
        var sawAnyResponseData = false;
        var toolCallIndexTracker = new ToolCallIndexTracker();
        await using var enumerator = stream.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            StreamingChatCompletionUpdate update;
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) break;
                update = enumerator.Current;
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "value" && ex.ActualValue is string unknownValue)
            {
                // 兜底层：SDK 的闭集枚举遇到未知取值会在反序列化时直接抛，异常从 MoveNextAsync 里飞出来。
                // ProviderStreamSanitizer 已经改掉了 finish_reason 的非空未知值和三个枚举字段的空白串，走到这里
                // 说明是 role / tool_calls[].type 的非空未知值（或响应体不是 SSE 形状，清洗器没有接手）。
                // 这不是上游中断，是我们读不懂它的格式：曾经报成 ProviderStreamInterruptedException，于是被重试、
                // 被说成「临时故障，回复继续即可」，连这句英文本身都被标成了「供应商原话」。
                throw new ProviderStreamIncompatibleException(DescribeEnumField(ex), unknownValue, ex);
            }

            // 供应商回报的真实 token 用量随最后一个 chunk 到达（SDK 已自动开启 include_usage）。
            if (update.Usage != null)
            {
                sawAnyResponseData = true;
                var usage = update.Usage;
                yield return new NormalizedUpdate(
                    Usage: new TokenUsageSnapshot(
                        usage.InputTokenCount,
                        usage.InputTokenDetails?.CachedTokenCount ?? 0,
                        usage.OutputTokenCount,
                        usage.TotalTokenCount),
                    ReasoningTokenCount: usage.OutputTokenDetails?.ReasoningTokenCount,
                    InputModalityUsage: ExtractInputModalityUsage(update, usage));
            }

            // 第三方 OpenAI 兼容端点的思考文本扩展字段（DeepSeek 等）；官方端点不返回。
#pragma warning disable SCME0001
            if (update.Patch.TryGetValue("$.choices[0].delta.reasoning_content"u8, out string? reasoningChunk)
                && reasoningChunk != null)
            {
                sawAnyResponseData = true;
                yield return new NormalizedUpdate(ReasoningText: reasoningChunk);
            }
#pragma warning restore SCME0001

            foreach (var contentPart in update.ContentUpdate)
            {
                if (!string.IsNullOrEmpty(contentPart.Text))
                {
                    sawAnyResponseData = true;
                    yield return new NormalizedUpdate(Text: contentPart.Text);
                }
            }

            foreach (var toolCallUpdate in update.ToolCallUpdates)
            {
                sawAnyResponseData = true;
                var effectiveIndex = toolCallIndexTracker.Resolve(toolCallUpdate.Index, toolCallUpdate.ToolCallId);
                string? argsText = null;
                if (toolCallUpdate.FunctionArgumentsUpdate != null
                    && toolCallUpdate.FunctionArgumentsUpdate.ToMemory().Length > 0)
                {
                    try
                    {
                        argsText = toolCallUpdate.FunctionArgumentsUpdate.ToString();
                    }
                    catch (ArgumentNullException)
                    {
                    }
                }

                yield return new NormalizedUpdate(
                    ToolCallIndex: effectiveIndex,
                    ToolCallId: toolCallUpdate.ToolCallId,
                    ToolCallName: toolCallUpdate.FunctionName,
                    ToolCallArgumentsDelta: string.IsNullOrEmpty(argsText) ? null : argsText,
                    ToolCallThoughtSignature: TryReadThoughtSignature(toolCallUpdate));
            }

            if (update.FinishReason != null)
            {
                sawAnyResponseData = true;
                yield return new NormalizedUpdate(FinishReason: MapFinishReason(update.FinishReason.Value));
            }

            // 被 ProviderStreamSanitizer 摘下来的原始 finish_reason（OpenRouter 的上游中途失败是 "error"）。
            // 本轮回复就停在这里：把它当成正常收尾，界面上只会剩半句话而没有任何解释。
            if (TryReadRawFinishReason(update) is { } rawFinishReason)
            {
                throw new ProviderStreamInterruptedException(
                    DescribeProviderInterruption(update, rawFinishReason),
                    rawFinishReason,
                    TryReadPatchString(update, "$.error.code"));
            }
        }

        // 部分 OpenAI 兼容端点会用 HTTP 200 + 空流（或携带 error 字段的 SSE chunk）回应上游失败，
        // 例如 OpenRouter 在图片解码失败时返回 choices=[] + error，而 OpenAI SDK 会静默丢弃该
        // error chunk、不抛异常。若不拦截，主对话会把「异常空响应」当成成功空回复，什么都不输出。
        if (!sawAnyResponseData)
        {
            throw new InvalidOperationException(
                "Provider returned an empty streaming response (no content, no finish reason, and no usage). "
                + "The upstream may have rejected the request; for requests with images, this usually means "
                + "the provider could not decode an attached image.");
        }
    }

    public void AppendAssistantWithTools(
        List<OpenAI.Chat.ChatMessage> messages,
        string content,
        IReadOnlyList<ToolCallInfo> toolCalls,
        string? reasoningContent)
    {
        var message = new AssistantChatMessage(content ?? "");
        foreach (var toolCall in toolCalls)
        {
            var wireCall = ChatToolCall.CreateFunctionToolCall(
                toolCall.Id,
                toolCall.FunctionName,
                BinaryData.FromString(toolCall.Arguments));
            ApplyThoughtSignature(wireCall, toolCall.ThoughtSignature);
            message.ToolCalls.Add(wireCall);
        }

        ApplyReasoningContent(message, reasoningContent);
        messages.Add(message);
    }

    public void AppendToolResult(List<OpenAI.Chat.ChatMessage> messages, string callId, string resultJson)
        => messages.Add(new ToolChatMessage(callId, resultJson));

    public bool IsToolCallArgumentsComplete(string? arguments)
    {
        // 空串 / "{}" 视为合法（无参工具的常见输出）；只有能完整解析的对象/数组才算完整。
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return true;
        }

        try
        {
            using var _ = JsonDocument.Parse(arguments);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 逐请求的输出上限：快照里的 options 是整个回合共用的一份，绝不能就地改写
    /// （下一轮、以及并发读它的估算/指纹路径都会跟着变）。这里按 SDK 的持久化模型做一份
    /// 完整副本——温度、TopP、工具、推理强度乃至 Patch 扩展字段都会原样带过来——只改这一个值。
    /// 值与快照一致时直接复用，省掉这次拷贝。
    /// </summary>
    internal static ChatCompletionOptions PrepareOptions(
        ChatCompletionOptions options,
        int maxOutputTokens,
        string? promptCacheKey,
        bool enableOpenRouterAnthropicCacheControl = false)
    {
        var needsCapCopy = maxOutputTokens > 0 && options.MaxOutputTokenCount != maxOutputTokens;
        var needsCacheKey = !string.IsNullOrEmpty(promptCacheKey);
        var needsAnthropicCacheControl = enableOpenRouterAnthropicCacheControl;
        if (!needsCapCopy && !needsCacheKey && !needsAnthropicCacheControl)
        {
            return options;
        }

        var copy = ModelReaderWriter.Read<ChatCompletionOptions>(ModelReaderWriter.Write(options));
        if (copy == null)
        {
            return options;
        }

        if (needsCapCopy)
        {
            copy.MaxOutputTokenCount = maxOutputTokens;
        }
        if (needsCacheKey)
        {
#pragma warning disable SCME0001
            copy.Patch.Set("$.prompt_cache_key"u8, promptCacheKey!);
#pragma warning restore SCME0001
        }
        if (needsAnthropicCacheControl)
        {
#pragma warning disable SCME0001
            copy.Patch.Set("$.cache_control"u8, "{\"type\":\"ephemeral\"}"u8);
#pragma warning restore SCME0001
        }
        return copy;
    }

    /// <summary>
    /// 仅对 OpenRouter 端点上的 Anthropic Claude 模型启用顶层 <c>cache_control: {"type":"ephemeral"}</c>
    /// （Chat Completions 自动缓存断点）；绝不对 OrcaRouter、官方 OpenAI 或其他第三方端点注入，避免严格校验端点报 400。
    /// </summary>
    internal static bool ShouldEnableOpenRouterAnthropicCacheControl(
        EffectiveOpenAiModel model,
        ResolvedModelMetadata? metadata)
    {
        if (!IsOpenRouterEndpoint(model.ProviderPreset, model.BaseUrl))
        {
            return false;
        }

        return IsAnthropicModelId(model.Model)
               || IsAnthropicModelId(metadata?.Match.SelectedCatalogModelId);
    }

    private static bool IsOpenRouterEndpoint(string? providerPreset, string? baseUrl)
    {
        if (string.Equals(providerPreset?.Trim(), "OpenRouter", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host is { } host
               && (host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
                   || host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAnthropicModelId(string? modelId)
        => !string.IsNullOrWhiteSpace(modelId)
           && modelId.Trim().StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 判断本次请求是否发往 Google Gemini 模型或 Google OpenAI 兼容端点（含 Vertex AI / OpenRouter / OrcaRouter 上的 Gemini）。
    /// Gemini 3/4 思考模型在 OpenAI 兼容接口中通过 <c>tool_calls[].extra_content.google.thought_signature</c>
    /// 校验多轮工具调用连续性，缺失会直接返回 HTTP 400。
    /// </summary>
    internal static bool ShouldUseGeminiThoughtSignatures(
        EffectiveOpenAiModel model,
        ResolvedModelMetadata? metadata)
    {
        var preset = model.ProviderPreset?.Trim();
        if (string.Equals(preset, "Google", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preset, "Gemini", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(model.BaseUrl)
            && Uri.TryCreate(model.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            && uri.Host is { } host
            && (host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return IsGeminiModelId(model.Model)
               || IsGeminiModelId(metadata?.Match.SelectedCatalogModelId);
    }

    private static bool IsGeminiModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var trimmed = modelId.Trim();
        return trimmed.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("models/gemini", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("google/gemini", StringComparison.OrdinalIgnoreCase)
               || trimmed.Contains("/gemini", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 向 Google/Gemini 目标发送前做最后一道兜底：若某条含工具调用的助手消息没有任何真实
    /// <c>thought_signature</c>（例如跨模型切到 Google、读取旧存档或配对清理移除了首个并行调用），
    /// 按 Google 官方文档规范在拷贝消息的第一个 tool_call 上附带 <see cref="SkipThoughtSignatureValidator"/>，
    /// 不原地修改调用方消息列表。非 Gemini 目标直接原样返回，零拷贝。
    /// </summary>
    internal static IReadOnlyList<OpenAI.Chat.ChatMessage> PrepareMessages(
        IReadOnlyList<OpenAI.Chat.ChatMessage> messages,
        EffectiveOpenAiModel model,
        ResolvedModelMetadata? metadata)
    {
        if (!ShouldUseGeminiThoughtSignatures(model, metadata))
        {
            return messages;
        }

        List<OpenAI.Chat.ChatMessage>? rewritten = null;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not AssistantChatMessage assistant || assistant.ToolCalls.Count == 0)
            {
                continue;
            }

            if (HasAnyThoughtSignature(assistant.ToolCalls))
            {
                continue;
            }

            var cloned = CloneAssistantWithFallbackThoughtSignature(assistant);
            if (cloned == null)
            {
                continue;
            }

            rewritten ??= new List<OpenAI.Chat.ChatMessage>(messages);
            rewritten[i] = cloned;
        }

        return rewritten ?? messages;
    }

    private static bool HasAnyThoughtSignature(IList<ChatToolCall> toolCalls)
    {
        for (var i = 0; i < toolCalls.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(TryReadThoughtSignature(toolCalls[i])))
            {
                return true;
            }
        }
        return false;
    }

    private static AssistantChatMessage? CloneAssistantWithFallbackThoughtSignature(AssistantChatMessage assistant)
    {
        try
        {
            var copy = ModelReaderWriter.Read<OpenAI.Chat.ChatMessage>(ModelReaderWriter.Write(assistant)) as AssistantChatMessage;
            if (copy == null || copy.ToolCalls.Count == 0)
            {
                return null;
            }

            ApplyThoughtSignature(copy.ToolCalls[0], SkipThoughtSignatureValidator);
            return copy;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>从流式工具调用增量读取 Google 扩展字段 <c>extra_content.google.thought_signature</c>。</summary>
    internal static string? TryReadThoughtSignature(StreamingChatToolCallUpdate toolCallUpdate)
    {
#pragma warning disable SCME0001
        try
        {
            return toolCallUpdate.Patch.TryGetValue("$.extra_content.google.thought_signature"u8, out string? value)
                   && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            return null;
        }
#pragma warning restore SCME0001
    }

    /// <summary>从非流式或已构造的 <see cref="ChatToolCall"/> 读取 Google 扩展字段 <c>extra_content.google.thought_signature</c>。</summary>
    internal static string? TryReadThoughtSignature(ChatToolCall toolCall)
    {
#pragma warning disable SCME0001
        try
        {
            return toolCall.Patch.TryGetValue("$.extra_content.google.thought_signature"u8, out string? value)
                   && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            return null;
        }
#pragma warning restore SCME0001
    }

    /// <summary>把 Google <c>thought_signature</c> 写回工具调用的 <c>extra_content.google.thought_signature</c> 扩展字段。</summary>
    internal static void ApplyThoughtSignature(ChatToolCall toolCall, string? thoughtSignature)
    {
        if (string.IsNullOrWhiteSpace(thoughtSignature))
        {
            return;
        }

#pragma warning disable SCME0001
        toolCall.Patch.Set("$.extra_content.google.thought_signature"u8, thoughtSignature);
#pragma warning restore SCME0001
    }

    /// <summary>
    /// 解析流式 <c>delta.tool_calls[]</c> 的有效槽位索引。
    /// Google OpenAI 兼容端点省略 <c>index</c> 字段，导致同一轮并行工具调用在 SDK 中全部默认落到 <c>Index=0</c>
    /// 且携带互不相同的 <c>id</c>；若直接按 <c>Index</c> 归并，后一个调用会覆盖前一个 <c>id</c> 并把两段 JSON 拼坏。
    /// 当不同非空 <c>id</c> 撞在同一个上报 <c>index</c> 时，自动分配新的单调槽位，同时保持无 <c>id</c> 的续片归属不变。
    /// </summary>
    internal sealed class ToolCallIndexTracker
    {
        private readonly Dictionary<string, int> _effectiveIndexById = new(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _idByEffectiveIndex = new();
        private readonly Dictionary<int, int> _lastEffectiveIndexByReportedIndex = new();
        private int _nextSyntheticIndex;

        public int Resolve(int reportedIndex, string? toolCallId)
        {
            if (!string.IsNullOrEmpty(toolCallId))
            {
                if (_effectiveIndexById.TryGetValue(toolCallId, out var existingIndex))
                {
                    _lastEffectiveIndexByReportedIndex[reportedIndex] = existingIndex;
                    return existingIndex;
                }

                int effectiveIndex;
                if (_idByEffectiveIndex.TryGetValue(reportedIndex, out var ownerId)
                    && !string.Equals(ownerId, toolCallId, StringComparison.Ordinal))
                {
                    effectiveIndex = _nextSyntheticIndex;
                    while (_idByEffectiveIndex.ContainsKey(effectiveIndex))
                    {
                        effectiveIndex++;
                    }
                }
                else
                {
                    effectiveIndex = reportedIndex;
                }

                _effectiveIndexById[toolCallId] = effectiveIndex;
                _idByEffectiveIndex[effectiveIndex] = toolCallId;
                _lastEffectiveIndexByReportedIndex[reportedIndex] = effectiveIndex;
                _nextSyntheticIndex = Math.Max(_nextSyntheticIndex, effectiveIndex + 1);
                return effectiveIndex;
            }

            if (_lastEffectiveIndexByReportedIndex.TryGetValue(reportedIndex, out var mappedIndex))
            {
                return mappedIndex;
            }

            _nextSyntheticIndex = Math.Max(_nextSyntheticIndex, reportedIndex + 1);
            return reportedIndex;
        }
    }

    /// <summary>把推理内容写回 chat 消息的 reasoning_content 扩展字段（DeepSeek 系校验要求回放）。</summary>
    internal static void ApplyReasoningContent(AssistantChatMessage message, string? reasoningContent)
    {
        if (reasoningContent == null)
        {
            return;
        }

#pragma warning disable SCME0001
        message.Patch.Set("$.reasoning_content"u8, reasoningContent);
#pragma warning restore SCME0001
    }

    /// <summary>
    /// 读回 <see cref="ProviderStreamSanitizer"/> 从 finish_reason 上摘下来的原始取值。
    /// SDK 把它不认识的字段原样留在 Patch 里，路径与 reasoning_content 同理。
    /// </summary>
    private static string? TryReadRawFinishReason(StreamingChatCompletionUpdate update)
    {
        var raw = TryReadPatchString(update, $"$.choices[0].{ProviderStreamSanitizer.RawFinishReasonProperty}");
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    /// <summary>
    /// SDK 只说 "Unknown ChatToolCallKind value."——换成用户能在原始流里对上号的 JSON 路径。
    /// 映射之外的枚举原样给出类型名，诊断不能因为这里认不出而丢掉。
    /// </summary>
    private static string DescribeEnumField(ArgumentOutOfRangeException ex)
    {
        const string prefix = "Unknown ";
        var message = ex.Message;
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        var end = start < 0 ? -1 : message.IndexOf(" value", start + prefix.Length, StringComparison.Ordinal);
        if (end < 0) return "an enumerated field";

        return message[(start + prefix.Length)..end] switch
        {
            "ChatFinishReason" => "choices[].finish_reason",
            "ChatMessageRole" => "choices[].delta.role",
            "ChatToolCallKind" => "choices[].delta.tool_calls[].type",
            var enumName => enumName
        };
    }

    /// <summary>失败 chunk 里供应商自己的说法（OpenRouter 放在顶层 error 对象里），没有就给一句通用描述。</summary>
    private static string DescribeProviderInterruption(StreamingChatCompletionUpdate update, string rawFinishReason)
    {
        var providerMessage = TryReadPatchString(update, "$.error.message");
        return string.IsNullOrWhiteSpace(providerMessage)
            ? $"The provider ended the response stream with finish_reason=\"{rawFinishReason}\" and gave no further detail."
            : providerMessage!;
    }

    private static string? TryReadPatchString(StreamingChatCompletionUpdate update, string jsonPath)
    {
#pragma warning disable SCME0001
        try
        {
            return update.Patch.TryGetValue(System.Text.Encoding.UTF8.GetBytes(jsonPath), out string? value) ? value : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            // 该路径上是个非字符串（数字 error.code、对象形态的 error 等）。诊断信息缺一条无所谓，
            // 但不能因为读它而把一次本来说得清楚的中断变成另一个异常。
            return null;
        }
#pragma warning restore SCME0001
    }

    private static TransportFinishReason MapFinishReason(ChatFinishReason reason) => reason switch
    {
        ChatFinishReason.ToolCalls or ChatFinishReason.FunctionCall => TransportFinishReason.ToolCalls,
        ChatFinishReason.Length => TransportFinishReason.Length,
        ChatFinishReason.ContentFilter => TransportFinishReason.Incomplete,
        _ => TransportFinishReason.Stop
    };

    private static ProviderInputModalityUsage? ExtractInputModalityUsage(
        StreamingChatCompletionUpdate update,
        ChatTokenUsage usage)
    {
        long? audioTokens = usage.InputTokenDetails?.AudioTokenCount is > 0
            ? usage.InputTokenDetails.AudioTokenCount
            : null;
        var imageTokens = TryGetUsageDetail(update, "image_tokens");
        var textTokens = TryGetUsageDetail(update, "text_tokens");
        return audioTokens.HasValue || imageTokens.HasValue || textTokens.HasValue
            ? new ProviderInputModalityUsage(textTokens, imageTokens, audioTokens)
            : null;
    }

    private static long? TryGetUsageDetail(StreamingChatCompletionUpdate update, string fieldName)
    {
#pragma warning disable SCME0001
        var promptPath = System.Text.Encoding.UTF8.GetBytes($"$.usage.prompt_tokens_details.{fieldName}");
        if (update.Patch.TryGetValue(promptPath, out long promptValue) && promptValue >= 0)
            return promptValue;
        var inputPath = System.Text.Encoding.UTF8.GetBytes($"$.usage.input_tokens_details.{fieldName}");
        return update.Patch.TryGetValue(inputPath, out long inputValue) && inputValue >= 0
            ? inputValue
            : null;
#pragma warning restore SCME0001
    }
}
