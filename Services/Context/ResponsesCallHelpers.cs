// Responses API 调用辅助：本文件全部类型均为 OpenAI SDK 的 Experimental(OPENAI001) 面。
#pragma warning disable OPENAI001

using Athena.UI.Models;
using OpenAI.Chat;
using OpenAI.Responses;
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

namespace Athena.UI.Services.Context;

/// <summary>
/// 主对话与辅助角色共用的 Responses API 请求映射和辅助角色调用方法。
/// 约定：
/// - 协议跟随 <see cref="EffectiveOpenAiModel.Protocol"/>；Auto 在非主对话角色一律走 Chat Completions
///   （主对话的 Auto 判定才接模型元数据，见 ResponsesProtocolResolver）。
/// - 非流式：<see cref="CreateOptions"/> 造请求，响应文本读取统一走 GetFirstOutputText /
///   GetConcatenatedOutputText，等价于 chat 的 Content[0].Text / string.Concat(Content.Select(Text))。
/// - 流式：一律经 <see cref="StreamOutputTextAsync"/>，不要自己写 CreateResponseStreamingAsync 循环——
///   SDK 对 StreamingEnabled 有双向断言，该旗标由读取器统一置位。
/// </summary>
public static class ResponsesCallHelpers
{
    private static readonly PipelineTransport CompatibilityTransport = CreateCompatibilityTransport();

    /// <summary>该角色是否使用 Responses 传输（仅显式配置生效；Auto 视为 Chat Completions）。</summary>
    public static bool ShouldUseResponses(EffectiveOpenAiModel effective)
        => effective.Protocol == ProviderProtocol.Responses;

    /// <param name="transport">只给测试用：换掉进程级共享传输，其余选项与生产路径一致。</param>
    public static ResponsesClient CreateResponsesClient(
        EffectiveOpenAiModel effective,
        int timeoutSeconds,
        PipelineTransport? transport = null)
    {
        var options = new ResponsesClientOptions
        {
            RetryPolicy = new ClientRetryPolicy(OpenAiClientOptionsFactory.DefaultMaxRetries),
            NetworkTimeout = TimeSpan.FromSeconds(OpenAiClientOptionsFactory.NormalizeTimeoutSeconds(timeoutSeconds)),
            Transport = transport ?? CompatibilityTransport
        };
        if (!string.IsNullOrWhiteSpace(effective.BaseUrl))
        {
            options.Endpoint = new Uri(effective.BaseUrl.Trim());
        }
        return new ResponsesClient(new ApiKeyCredential(effective.ApiKey), options);
    }

    // Process-wide transport: the SDK clients share its connection pool for the app lifetime.
#pragma warning disable CA2000 // Ownership intentionally transfers through the handler chain to the static transport.
    private static PipelineTransport CreateCompatibilityTransport()
    {
        var networkHandler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.Brotli
        };
        var httpClient = new HttpClient(new ResponsesCompatibilityHandler(networkHandler))
        {
            // System.ClientModel owns the per-request network timeout; avoid a second,
            // conflicting HttpClient timeout for long-running Responses streams.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        return new HttpClientPipelineTransport(httpClient);
    }
#pragma warning restore CA2000

    /// <summary>
    /// 构造请求选项：system 提示进 Instructions；工具进 FunctionTool；json_object 走 TextOptions。
    /// 非流式调用保留 StreamingEnabled 默认值；主对话传输与
    /// <see cref="StreamOutputTextAsync"/> 在实际打开流时置位。
    /// </summary>
    public static CreateResponseOptions CreateOptions(
        EffectiveOpenAiModel effective,
        string? instructions,
        float? temperature,
        int? maxOutputTokens,
        IReadOnlyList<ChatTool>? tools = null,
        bool jsonObjectFormat = false)
    {
        var options = new CreateResponseOptions
        {
            Model = effective.Model,
            Instructions = instructions ?? string.Empty,
            Temperature = temperature,
            TopP = null,
            MaxOutputTokenCount = maxOutputTokens,
            // 无状态：Athena 自管上下文，非流式单发也不使用服务端 store。
            StoredOutputEnabled = false,
        };
        if (tools != null)
        {
            foreach (var tool in tools)
            {
                options.Tools.Add(new FunctionTool(
                    tool.FunctionName,
                    tool.FunctionParameters,
                    tool.FunctionSchemaIsStrict)
                {
                    FunctionDescription = tool.FunctionDescription ?? string.Empty,
                });
            }
        }
        if (jsonObjectFormat)
        {
            options.TextOptions = new ResponseTextOptions
            {
                TextFormat = ResponseTextFormat.CreateJsonObjectFormat(),
            };
        }
        if (effective.Effort != ReasoningEffort.Auto)
        {
            options.ReasoningOptions = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = MapEffort(effective.Effort)
            };
        }
        return options;
    }

    private static ResponseReasoningEffortLevel MapEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None => ResponseReasoningEffortLevel.None,
        ReasoningEffort.Minimal => ResponseReasoningEffortLevel.Minimal,
        ReasoningEffort.Low => ResponseReasoningEffortLevel.Low,
        ReasoningEffort.Medium => ResponseReasoningEffortLevel.Medium,
        ReasoningEffort.High => ResponseReasoningEffortLevel.High,
        ReasoningEffort.XHigh => (ResponseReasoningEffortLevel)"xhigh",
        ReasoningEffort.Max => (ResponseReasoningEffortLevel)"max",
        _ => ResponseReasoningEffortLevel.Medium
    };

    /// <summary>
    /// 流式读取一次 Responses 调用产出的 output_text。
    /// StreamingEnabled 由本方法置位：SDK 对这面旗有双向断言（非流式选项进流式方法直接抛
    /// InvalidOperationException），把它交给调用方去记，只会得到一个运行期才暴露的失败——
    /// 压缩改流式时复用了非流式工厂，正是这样让 Responses 端点上的压缩全线静默失效。
    /// 服务端 failed/error 事件按异常抛出：静默返回空串会让上层把「供应商拒绝」误报成「模型没输出」。
    /// </summary>
    /// <param name="onDelta">每来一段 output_text 增量就叫一次（游戏里居民的气泡边收边显示）；不要的传 null。</param>
    public static async Task<(string Text, TokenUsageSnapshot? Usage)> StreamOutputTextAsync(
        ResponsesClient client,
        CreateResponseOptions options,
        CancellationToken cancellationToken = default,
        Action<string>? onDelta = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        options.StreamingEnabled = true;
        var builder = new StringBuilder();
        ResponseResult? completed = null;
        // ConfigureAwait(false)：整条 SSE 的续体（含每个事件的 JSON 反序列化）默认会回到调用线程，
        // 而辅助角色多半从 UI 线程发起。一次几千事件的摘要流因此把界面线程当成解析线程用。
        await foreach (var update in client
                           .CreateResponseStreamingAsync(options, cancellationToken)
                           .ConfigureAwait(false))
        {
            switch (update)
            {
                case StreamingResponseOutputTextDeltaUpdate delta:
                    builder.Append(delta.Delta);
                    onDelta?.Invoke(delta.Delta);
                    break;
                case StreamingResponseCompletedUpdate done:
                    completed = done.Response;
                    break;
                case StreamingResponseIncompleteUpdate incomplete:
                    // 推理或长摘要撞上 max_output_tokens 时服务端发的是 response.incomplete，
                    // 而非 response.completed；漏接它会让 completed 为 null、丢失 usage 并静默放行半截残片。
                    completed = incomplete.Response;
                    break;
                case StreamingResponseFailedUpdate failed:
                    throw new ClientResultException(
                        $"Responses request failed (response {failed.Response.Id})", response: null, innerException: null);
                case StreamingResponseErrorUpdate error:
                    throw new ClientResultException(
                        $"Responses stream error: {error.Message} ({error.Code})", response: null, innerException: null);
            }
        }

        var usage = ExtractUsage(completed);

        // 先判 Incomplete 再返文本：无论输出了 0 字符还是半截正文，只要服务端明确宣告被输出预算截断，
        // 就绝不能把写到一半的残片当成完整摘要提交。
        if (completed?.Status == ResponseStatus.Incomplete)
        {
            var reason = completed.IncompleteStatusDetails?.Reason.ToString() ?? "unknown";
            var partialChars = builder.Length > 0 ? builder.Length : GetConcatenatedOutputText(completed).Length;
            throw new ResponsesStreamIncompleteException(reason, usage, partialChars);
        }

        if (builder.Length > 0) return (builder.ToString(), usage);
        if (completed == null) return (string.Empty, usage);

        // 有端点只在终局事件里给全文，不发增量：先按最终响应兜底取一次。
        var finalText = GetConcatenatedOutputText(completed);
        if (!string.IsNullOrEmpty(finalText)) return (finalText, usage);

        return (string.Empty, usage);
    }

    /// <summary>从最终响应里提取供应商回报的 usage（压缩模型调用也有 usage，这是审计下界的数据源）。</summary>
    private static TokenUsageSnapshot? ExtractUsage(ResponseResult? response)
    {
        if (response?.Usage is not { } u) return null;
        var input = u.InputTokenCount;
        var output = u.OutputTokenCount;
        if (input <= 0 && output <= 0) return null;
        return new TokenUsageSnapshot(
            input,
            u.InputTokenDetails?.CachedTokenCount ?? 0,
            output,
            u.TotalTokenCount,
            response.Id,
            ProviderId: null,
            ModelId: response.Model,
            DateTimeOffset.UtcNow);
    }

    /// <summary>把 chat 形状的消息列表转换为 input items（system 并入 Instructions 由调用方负责）。</summary>
    public static void AddInputItems(CreateResponseOptions options, IEnumerable<OpenAI.Chat.ChatMessage> messages)
    {
        foreach (var item in BuildInputItems(messages))
        {
            options.InputItems.Add(item);
        }
    }

    /// <summary>与 chat Content[0].Text 等价：取输出里第一条 assistant 消息的第一段 output_text。</summary>
    public static string? GetFirstOutputText(ResponseResult response)
    {
        var firstMessage = response.OutputItems.OfType<MessageResponseItem>().FirstOrDefault();
        if (firstMessage == null)
        {
            return null;
        }
        var firstText = firstMessage.Content.FirstOrDefault(part => part.Kind == ResponseContentPartKind.OutputText);
        return firstText?.Text;
    }

    /// <summary>与 string.Concat(Content.Select(Text)) 等价：拼接所有 assistant 消息的 output_text。</summary>
    public static string GetConcatenatedOutputText(ResponseResult response)
        => string.Concat(response.OutputItems
            .OfType<MessageResponseItem>()
            .SelectMany(message => message.Content)
            .Where(part => part.Kind == ResponseContentPartKind.OutputText)
            .Select(part => part.Text));

    /// <summary>与 ChatCompletion.ToolCalls 等价：提取全部 function_call 输出项。</summary>
    public static IReadOnlyList<ToolCallInfo> GetFunctionCalls(ResponseResult response)
        => response.OutputItems
            .OfType<FunctionCallResponseItem>()
            .Select(call => new ToolCallInfo(
                call.CallId ?? string.Empty,
                call.FunctionName ?? string.Empty,
                call.FunctionArguments?.ToString() ?? string.Empty))
            .ToList();

    /// <summary>把一个调用结果追加为 FunctionCallOutputResponseItem（等价于 ToolChatMessage 回填）。</summary>
    public static ResponseItem CreateFunctionCallOutputItem(string callId, string resultJson)
        => ResponseItem.CreateFunctionCallOutputItem(callId, resultJson);

    internal static List<ResponseItem> BuildInputItems(IEnumerable<OpenAI.Chat.ChatMessage> messages)
    {
        var items = new List<ResponseItem>();
        foreach (var message in messages)
        {
            switch (message)
            {
                case SystemChatMessage:
                    // 已并入 Instructions。
                    break;
                case UserChatMessage user:
                    items.Add(ResponseItem.CreateUserMessageItem(BuildContentParts(user.Content)));
                    break;
                case AssistantChatMessage assistant:
                    var text = string.Concat(assistant.Content
                        .Where(part => part.Kind == ChatMessageContentPartKind.Text)
                        .Select(part => part.Text));
                    // A round that goes straight to its tool calls has no text, and an empty
                    // output_text item in front of the function_call is rejected by OrcaRouter's
                    // /responses (HTTP 400, "internal MaaS component"; measured 2026-10-07: the
                    // empty string alone fails, whitespace passes, dropping the item passes).
                    // OpenAI's own output carries a call as a standalone item, so nothing is lost.
                    if (text.Length > 0)
                    {
                        items.Add(ResponseItem.CreateAssistantMessageItem(text));
                    }
                    foreach (var call in assistant.ToolCalls)
                    {
                        items.Add(ResponseItem.CreateFunctionCallItem(
                            call.Id,
                            call.FunctionName,
                            call.FunctionArguments));
                    }
                    break;
                case ToolChatMessage tool:
                    items.Add(ResponseItem.CreateFunctionCallOutputItem(
                        tool.ToolCallId,
                        string.Concat(tool.Content
                            .Where(part => part.Kind == ChatMessageContentPartKind.Text)
                            .Select(part => part.Text))));
                    break;
            }
        }
        return items;
    }

    internal static List<ResponseContentPart> BuildContentParts(IEnumerable<ChatMessageContentPart> parts)
    {
        var list = new List<ResponseContentPart>();
        foreach (var part in parts)
        {
            switch (part.Kind)
            {
                case ChatMessageContentPartKind.Text when !string.IsNullOrEmpty(part.Text):
                    list.Add(ResponseContentPart.CreateInputTextPart(part.Text));
                    break;
                case ChatMessageContentPartKind.Image when part.ImageBytes != null:
                    // SDK 的 BinaryData 重载要求 MediaType 非空；chat 侧的字节不带媒体类型时补一个。
                    var imageBytes = part.ImageBytes.MediaType is { Length: > 0 }
                        ? part.ImageBytes
                        : BinaryData.FromBytes(part.ImageBytes.ToArray(), part.ImageBytesMediaType ?? "image/png");
                    list.Add(ResponseContentPart.CreateInputImagePart(imageBytes, ResponseImageDetailLevel.Auto));
                    break;
                case ChatMessageContentPartKind.Image when part.ImageUri != null:
                    list.Add(ResponseContentPart.CreateInputImagePart(part.ImageUri, ResponseImageDetailLevel.Auto));
                    break;
            }
        }
        return list;
    }
}

/// <summary>
/// Responses 流式（或 Chat Completions 流式）因输出预算耗尽（<c>response.incomplete</c> / <c>finish_reason=length</c>）
/// 未完整结束时抛出，携带官方 <see cref="Usage"/> 与原因，避免调用方把半截文本当作有效摘要提交。
/// </summary>
public sealed class ResponsesStreamIncompleteException : ClientResultException
{
    public string IncompleteReason { get; }
    public TokenUsageSnapshot? Usage { get; }
    public int PartialOutputChars { get; }

    public ResponsesStreamIncompleteException(string incompleteReason, TokenUsageSnapshot? usage, int partialOutputChars)
        : base(BuildMessage(incompleteReason, partialOutputChars))
    {
        IncompleteReason = incompleteReason;
        Usage = usage;
        PartialOutputChars = partialOutputChars;
    }

    private static string BuildMessage(string reason, int partialOutputChars)
        => partialOutputChars > 0
            ? $"Responses stream ended incomplete ({reason}) after outputting {partialOutputChars} characters; output budget was exhausted before completion."
            : $"Responses stream ended incomplete ({reason}) before producing complete output; output budget was exhausted.";
}
