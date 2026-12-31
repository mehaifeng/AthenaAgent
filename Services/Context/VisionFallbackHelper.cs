#pragma warning disable OPENAI001
using Athena.UI.Models;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Context;

/// <summary>
/// 统一视觉能力判定与 <c>ImageRecognition</c> 降级描述辅助工具，
/// 供主对话附件降级与 <c>AgentLoopEngine</c> 工具读图降级共用。
/// </summary>
public static class VisionFallbackHelper
{
    public readonly record struct FallbackImageInput(string Label, byte[] Bytes, string MimeType);

    /// <summary>
    /// 元数据非空且不包含 <c>image</c> 时，明确视为不支持图片输入；
    /// 空集合代表未知（例如手动/自定义模型），保持乐观直传。
    /// </summary>
    public static bool IsImageInputExplicitlyUnsupported(ResolvedModelMetadata metadata)
        => metadata.InputModalities.Count > 0
           && !metadata.InputModalities.Contains("image");

    /// <summary>
    /// 启发式判定异常是否来自供应商拒绝图片输入（常见于 HTTP 400/415/422 或错误消息包含 image/vision/modal/unsupported）。
    /// </summary>
    public static bool IsLikelyImageInputFailure(Exception ex)
    {
        if (ex is ClientResultException clientException
            && clientException.Status is 400 or 415 or 422)
        {
            return true;
        }

        var normalized = ex.Message.ToLowerInvariant();
        return normalized.Contains("image", StringComparison.Ordinal)
               || normalized.Contains("vision", StringComparison.Ordinal)
               || normalized.Contains("modal", StringComparison.Ordinal)
               || normalized.Contains("unsupported", StringComparison.Ordinal);
    }

    /// <summary>调用独立配置的 <c>ImageRecognition</c> 视觉模型，返回客观视觉观察文本；不可用或失败时返回 null。</summary>
    public static async Task<string?> DescribeImagesAsync(
        EffectiveOpenAiModel? imageRecognitionModel,
        int timeoutSeconds,
        IReadOnlyList<FallbackImageInput> images,
        string prompt,
        CancellationToken cancellationToken)
    {
        if (imageRecognitionModel is not { } effective)
        {
            Log.Information("No image-recognition model available in the request snapshot; continuing without visual fallback description");
            return null;
        }

        if (images == null || images.Count == 0)
            return null;

        try
        {
            var parts = new List<ChatMessageContentPart>
            {
                ChatMessageContentPart.CreateTextPart(prompt)
            };

            foreach (var image in images)
            {
                if (image.Bytes is not { Length: > 0 }) continue;
                var mime = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
                if (!string.IsNullOrWhiteSpace(image.Label))
                {
                    parts.Add(ChatMessageContentPart.CreateTextPart($"[Image: {image.Label}]"));
                }
                parts.Add(ChatMessageContentPart.CreateImagePart(
                    BinaryData.FromBytes(image.Bytes),
                    mime,
                    ChatImageDetailLevel.Auto));
            }

            if (parts.Count <= 1) return null;

            string description;
            if (ResponsesCallHelpers.ShouldUseResponses(effective))
            {
                var responses = ResponsesCallHelpers.CreateResponsesClient(effective, timeoutSeconds);
                var responsesOptions = ResponsesCallHelpers.CreateOptions(
                    effective,
                    "You are an image recognition fallback. Return factual visual observations only.",
                    (float?)effective.Temperature,
                    effective.MaxOutputTokens);
                responsesOptions.InputItems.Add(ResponseItem.CreateUserMessageItem(ResponsesCallHelpers.BuildContentParts(parts)));
                var result = await responses.CreateResponseAsync(responsesOptions, cancellationToken).ConfigureAwait(false);
                description = ResponsesCallHelpers.GetConcatenatedOutputText(result.Value);
            }
            else
            {
                var options = OpenAiClientOptionsFactory.Create(effective.BaseUrl, timeoutSeconds);
                var client = new OpenAIClient(new ApiKeyCredential(effective.ApiKey), options).GetChatClient(effective.Model);
                var completion = await client.CompleteChatAsync(
                    new OpenAI.Chat.ChatMessage[]
                    {
                        new SystemChatMessage("You are an image recognition fallback. Return factual visual observations only."),
                        new UserChatMessage(parts)
                    },
                    new ChatCompletionOptions
                    {
                        Temperature = (float?)effective.Temperature,
                        MaxOutputTokenCount = effective.MaxOutputTokens
                    },
                    cancellationToken).ConfigureAwait(false);
                description = string.Concat(completion.Value.Content.Select(part => part.Text));
            }

            return string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Image-recognition model fallback failed; continuing with a sanitized image-unavailable notice");
            return null;
        }
    }

    public static Task<string?> DescribeToolVisualOutputsAsync(
        EffectiveRequestRuntimeSnapshot runtime,
        IReadOnlyList<ToolVisualOutput> outputs,
        CancellationToken cancellationToken)
    {
        var inputs = outputs
            .Where(o => o.ImageBytes is { Length: > 0 })
            .Select(o => new FallbackImageInput(o.Label, o.ImageBytes, o.MimeType))
            .ToArray();
        return DescribeImagesAsync(
            runtime.ImageRecognitionModel,
            runtime.TimeoutSeconds,
            inputs,
            "Describe every local image accurately and concisely for another assistant. Include visible text, layout, colors, objects, patterns, and concrete visual details.",
            cancellationToken);
    }
}
