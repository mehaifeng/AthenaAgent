using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using System;
using System.ClientModel;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
// OpenAI SDK Experimental 面（OPENAI001）：本文件直接使用 Responses 类型。
#pragma warning disable OPENAI001

namespace Athena.UI.Services.Context;

public sealed class OpenAiCompressionTextGenerator : ICompressionTextGenerator
{
    private readonly OpenAiModelRuntimeFactory _modelFactory;

    public OpenAiCompressionTextGenerator(OpenAiModelRuntimeFactory modelFactory)
    {
        _modelFactory = modelFactory;
    }

    public string ModelFingerprint
    {
        get
        {
            var model = _modelFactory.Resolve(AiModelRole.ContextCompression);
            var material = string.Join('\u001f', model.ProviderPreset, model.BaseUrl, model.Model);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        }
    }

    /// <summary>最近一次成功调用的供应商 usage（只覆盖有实测的那条传输路径；没有则为 null）。</summary>
    public TokenUsageSnapshot? LastUsage { get; private set; }

    public async Task<string?> GenerateAsync(
        string systemPrompt,
        string userPrompt,
        int maxOutputTokens,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effective = _modelFactory.Resolve(AiModelRole.ContextCompression);
        effective.ValidateChatRole(AiModelRole.ContextCompression);
        var outputTokens = Math.Min(maxOutputTokens, effective.MaxOutputTokens);
        // 压缩是本应用输出量最大的辅助调用，不能和 256 token 的审批共用一个扁平超时。
        var timeoutSeconds = OpenAiClientOptionsFactory.ResolveTimeoutSeconds(
            _modelFactory.TimeoutSeconds, outputTokens);

        // 必须走流式。非流式响应会被 SDK 整包缓冲，网络超时因此覆盖「生成完整篇摘要」的
        // 全过程——实测栈顶正是 HttpConnection.ChunkedEncodingReadStream.CopyToAsyncCore。
        // 流式下超时只覆盖首字节，长摘要不再被自身的生成耗时判定为网络故障。
        if (ResponsesCallHelpers.ShouldUseResponses(effective))
        {
            // 自动思考档位在 8K 摘要预算下容易被推理链耗尽而触发 incomplete 重试（如 deepseek-flash）；
            // 当压缩角色使用 Auto 时直接以 Low 起步，显式指定档位则按用户设置执行。
            var initialEffort = effective.Effort == ReasoningEffort.Auto
                ? ReasoningEffort.Low
                : effective.Effort;
            var effortChain = ModelRoleProbeService.BuildEffortFallbackChain(initialEffort, preferFast: true);
            if (effective.Effort == ReasoningEffort.Auto && !effortChain.Contains(ReasoningEffort.Auto))
                effortChain = [.. effortChain, ReasoningEffort.Auto];
            var maxAttempts = Math.Min(3, effortChain.Count);
            ResponsesStreamIncompleteException? lastIncomplete = null;

            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidateModel = effective with { Effort = effortChain[attempt] };
                var responses = ResponsesCallHelpers.CreateResponsesClient(candidateModel, timeoutSeconds);
                var options = ResponsesCallHelpers.CreateOptions(candidateModel, systemPrompt, (float?)candidateModel.Temperature, outputTokens);
                options.InputItems.Add(ResponseItem.CreateUserMessageItem(userPrompt));
                try
                {
                    var (text, usage) = await ResponsesCallHelpers.StreamOutputTextAsync(responses, options, cancellationToken);
                    LastUsage = usage;
                    return text.Trim();
                }
                catch (ResponsesStreamIncompleteException ex)
                {
                    if (ex.Usage != null) LastUsage = ex.Usage;
                    lastIncomplete = ex;
                    if (attempt + 1 < maxAttempts)
                    {
                        Log.Warning(
                            "Compression Responses call ended incomplete ({Reason}, partialChars={PartialChars}, outputBudget={Budget}) at effort={CurrentEffort}; stepping down to effort={NextEffort}",
                            ex.IncompleteReason, ex.PartialOutputChars, outputTokens, effortChain[attempt], effortChain[attempt + 1]);
                        continue;
                    }
                    throw;
                }
                catch (ClientResultException ex) when (attempt > 0 && attempt + 1 < maxAttempts && IsEffortRejection(ex))
                {
                    // 降档后的推理档位（如 minimal/none）可能不被该端点支持，顺延尝试链中下一档。
                    Log.Warning(
                        "Compression fallback effort={Effort} rejected by provider ({Status}); trying next effort={NextEffort}",
                        effortChain[attempt], ex.Status, effortChain[attempt + 1]);
                }
            }

            if (lastIncomplete != null) throw lastIncomplete;
            return string.Empty;
        }

        var builder = new StringBuilder();
        TokenUsageSnapshot? chatUsage = null;
        ChatFinishReason? finishReason = null;
        var client = _modelFactory.CreateChatClient(AiModelRole.ContextCompression, timeoutSeconds);
        var stream = client.CompleteChatStreamingAsync(
            [new SystemChatMessage(systemPrompt), new UserChatMessage(userPrompt)],
            new ChatCompletionOptions
            {
                Temperature = (float?)effective.Temperature,
                MaxOutputTokenCount = outputTokens
            },
            cancellationToken);
        // 同 Responses 侧：SSE 续体不要回到发起线程（压缩多半由 UI 线程发起，一次摘要
        // 是几千个事件的反序列化）。
        await foreach (var update in stream.ConfigureAwait(false))
        {
            if (update.FinishReason is { } fr)
                finishReason = fr;
            if (update.Usage is { } u)
            {
                chatUsage = new TokenUsageSnapshot(
                    u.InputTokenCount,
                    u.InputTokenDetails?.CachedTokenCount ?? 0,
                    u.OutputTokenCount,
                    u.TotalTokenCount,
                    null,
                    null,
                    effective.Model,
                    DateTimeOffset.UtcNow);
            }
            foreach (var part in update.ContentUpdate)
                builder.Append(part.Text);
        }
        LastUsage = chatUsage;
        if (finishReason == ChatFinishReason.Length)
        {
            throw new ResponsesStreamIncompleteException("max_output_tokens", chatUsage, builder.Length);
        }
        return builder.ToString().Trim();
    }

    private static bool IsEffortRejection(ClientResultException ex)
        => ex.Status is 400 or 422
           && (ex.Message.Contains("effort", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("reasoning", StringComparison.OrdinalIgnoreCase));
}
