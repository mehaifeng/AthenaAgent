#pragma warning disable OPENAI001
using Athena.UI.Models;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.AgentLoop;

/// <summary>单轮模型流式请求的结果快照。</summary>
public sealed class ModelRoundResult
{
    public bool OverflowRecoveryRequested { get; init; }
    public bool ImageInputRejectionRecoveryRequested { get; init; }
    public Exception? OverflowFailure { get; init; }
    public ProviderErrorClassification? OverflowClassification { get; init; }
    public bool TerminalFailure { get; init; }
    public ChatTurnFailure? Failure { get; init; }
    public string? DiagnosticText { get; init; }
    public string AssistantContent { get; init; } = string.Empty;
    public string? ReasoningContent { get; init; }
    public IReadOnlyList<ToolCallInfo> ToolCalls { get; init; } = Array.Empty<ToolCallInfo>();
    public TransportFinishReason? FinishReason { get; init; }
    public TokenUsageSnapshot? Usage { get; init; }
    public long ReasoningTokens { get; init; }
    public ProviderInputModalityUsage? InputModalityUsage { get; init; }
    public bool AnyIncompleteToolCall { get; init; }
    public long CompletedModelSpan { get; init; }
}

/// <summary>
/// 单轮模型流式调用执行器：负责开流、SSE 增量归并、可见输出前瞬时断流重试与退避、
/// 上下文溢出恢复信号提取，以及逐个工具调用参数完成钩子（供 Phase 2 流式抢跑消费）。
/// </summary>
public sealed class ModelStreamExecutor
{
    private readonly IProviderErrorClassifier _errorClassifier;

    public ModelStreamExecutor(IProviderErrorClassifier? errorClassifier = null)
    {
        _errorClassifier = errorClassifier ?? new ProviderErrorClassifier();
    }

    public static bool IsRetryableStreamFailure(ProviderErrorCategory category, bool streamStarted)
        => category == ProviderErrorCategory.StreamInterrupted
           || (streamStarted && category == ProviderErrorCategory.TimeoutOrNetwork);

    public async Task<ModelRoundResult> ExecuteRoundAsync(
        AgentLoopRequest request,
        IReadOnlyList<OpenAI.Chat.ChatMessage> messages,
        string apiRequestId,
        int iteration,
        int requestOutputTokens,
        bool canAttemptOverflowRecovery,
        ExecutionTimelineCollector? executionTimeline,
        IAgentLoopObserver observer,
        CancellationToken cancellationToken,
        StreamingToolExecutor? streamingExecutor = null,
        bool canAttemptToolImageFallback = false)
    {
        var runtime = request.Runtime;
        var policy = request.Policy;
        var toolCallBuilders = new Dictionary<int, ToolCallBuilder>();
        var earlyDispatchedIndices = new HashSet<int>();
        var assistantContent = new StringBuilder();
        var assistantReasoning = new StringBuilder();
        var retryCount = 0;
        var retryWaited = TimeSpan.Zero;
        var isResponsesTransport = string.Equals(runtime.Transport?.TransportId, "responses", StringComparison.Ordinal);
        var streamIdleTimeout = policy.StreamIdleTimeout
            ?? TimeSpan.FromSeconds(Math.Max(runtime.TimeoutSeconds, 180));

        while (true)
        {
            var modelSpan = executionTimeline?.Begin(
                ExecutionTimelineLane.Model,
                ExecutionTimelineKind.ModelRequest,
                "model",
                round: iteration,
                attempt: retryCount + 1) ?? 0;

            toolCallBuilders.Clear();
            earlyDispatchedIndices.Clear();
            var highestSeenToolIndex = -1;
            TransportFinishReason? finishReason = null;
            assistantContent.Clear();
            assistantReasoning.Clear();
            TokenUsageSnapshot? usage = null;
            long reasoningTokens = 0;
            ProviderInputModalityUsage? inputModalityUsage = null;
            var anyIncompleteToolCall = false;
            (long Input, long Cached, long Output, long Total)? lastReportedUsage = null;
            var visibleTextEmitted = false;
            var streamStarted = false;
            Exception? attemptFailure = null;
            IAsyncEnumerable<NormalizedUpdate>? stream = null;
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            try
            {
                stream = runtime.Transport!.StreamUpdatesAsync(runtime, messages, requestOutputTokens, attemptCts.Token);
            }
            catch (Exception ex)
            {
                attemptFailure = ex;
            }

            if (attemptFailure == null && stream == null)
            {
                executionTimeline?.End(modelSpan, ExecutionTimelineState.Failed);
                const string noStreamMessage = "无法获取响应流";
                var failure = new ChatTurnFailure(noStreamMessage, Category: null);
                observer.OnProviderError(failure);
                return new ModelRoundResult
                {
                    TerminalFailure = true,
                    Failure = failure,
                    DiagnosticText = $"[API 错误: {noStreamMessage}]"
                };
            }

            if (stream != null)
            {
                await using var updates = stream.GetAsyncEnumerator(attemptCts.Token);
                while (true)
                {
                    NormalizedUpdate update;
                    try
                    {
                        attemptCts.CancelAfter(streamIdleTimeout);
                        var hasNext = await updates.MoveNextAsync();
                        attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (!hasNext) break;
                        update = updates.Current;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        executionTimeline?.End(modelSpan, ExecutionTimelineState.Cancelled);
                        throw;
                    }
                    catch (OperationCanceledException ex) when (attemptCts.IsCancellationRequested)
                    {
                        attemptFailure = new ProviderStreamInterruptedException(
                            $"Model response stream stalled with no data for {(int)Math.Ceiling(streamIdleTimeout.TotalSeconds)}s.",
                            innerException: ex);
                        break;
                    }
                    catch (Exception ex)
                    {
                        attemptFailure = ex;
                        break;
                    }

                    streamStarted = true;

                    if (update.Usage is { } snapshotUsage)
                    {
                        executionTimeline?.Usage(modelSpan, snapshotUsage.InputTokens, snapshotUsage.OutputTokens, snapshotUsage.CachedInputTokens);
                        usage = snapshotUsage;
                        reasoningTokens = update.ReasoningTokenCount ?? 0;
                        inputModalityUsage = update.InputModalityUsage;
                        var observed = (snapshotUsage.InputTokens, snapshotUsage.CachedInputTokens, snapshotUsage.OutputTokens, snapshotUsage.TotalTokens);
                        if (lastReportedUsage != observed)
                        {
                            lastReportedUsage = observed;
                            observer.OnUsageReported(new TokenUsageSnapshot(
                                observed.Item1,
                                observed.Item2,
                                observed.Item3,
                                observed.Item4,
                                apiRequestId,
                                runtime.ExecutionPolicyIdentity.ProviderId,
                                runtime.ExecutionPolicyIdentity.ExternalModelId,
                                DateTimeOffset.UtcNow));
                        }
                    }

                    if (!string.IsNullOrEmpty(update.ReasoningText))
                    {
                        assistantReasoning.Append(update.ReasoningText);
                        observer.OnReasoningDelta(update.ReasoningText);
                    }

                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        executionTimeline?.FirstText(modelSpan);
                        var text = update.Text;
                        visibleTextEmitted = true;
                        request.AccumulatedContentBuilder?.Append(text);
                        assistantContent.Append(text);
                        await observer.OnTextDeltaAsync(text, cancellationToken);
                    }

                    if (update.ToolCallIndex is { } index)
                    {
                        // 工具参数流尚未向用户输出可见正文；若中途瞬断，AbortSpeculativeAsync 可零副作用撤回只读预执行，
                        // 因此不在此处封死重试与溢出恢复通道。

                        // Chat Completions 没有单项 done 事件：当流推进到更大的 tool_call index 时，
                        // 尝试把此前参数已闭合为合法 JSON 对象的只读调用提前派发。
                        if (!isResponsesTransport
                            && streamingExecutor != null
                            && index > highestSeenToolIndex)
                        {
                            for (var prev = 0; prev <= highestSeenToolIndex; prev++)
                            {
                                if (earlyDispatchedIndices.Contains(prev)) continue;
                                if (!toolCallBuilders.TryGetValue(prev, out var prevBuilder)) continue;
                                TryDispatchReadyBuilder(prev, prevBuilder, requireObjectJson: true, streamingExecutor, earlyDispatchedIndices, modelSpan);
                            }
                            highestSeenToolIndex = index;
                        }

                        if (!toolCallBuilders.TryGetValue(index, out var builder))
                        {
                            builder = new ToolCallBuilder
                            {
                                Id = update.ToolCallId ?? string.Empty,
                                FunctionName = update.ToolCallName ?? string.Empty,
                                ThoughtSignature = update.ToolCallThoughtSignature
                            };
                            toolCallBuilders[index] = builder;
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(update.ToolCallId))
                                builder.Id = update.ToolCallId;
                            if (!string.IsNullOrEmpty(update.ToolCallName))
                                builder.FunctionName = update.ToolCallName;
                            if (!string.IsNullOrEmpty(update.ToolCallThoughtSignature))
                                builder.ThoughtSignature = update.ToolCallThoughtSignature;
                        }

                        if (!string.IsNullOrEmpty(update.ToolCallArgumentsDelta))
                        {
                            builder.Arguments.Append(update.ToolCallArgumentsDelta);
                            observer.OnToolCallArgumentsStreaming(builder.FunctionName);
                            if (streamingExecutor != null && earlyDispatchedIndices.Contains(index))
                            {
                                streamingExecutor.OnToolCallDeltaAfterLaunch(index);
                            }
                        }

                        // Responses API 权威单项终结事件：立即可触发只读流式抢跑。
                        if (update.ToolCallCompleted == true
                            && streamingExecutor != null
                            && !earlyDispatchedIndices.Contains(index))
                        {
                            TryDispatchReadyBuilder(index, builder, requireObjectJson: false, streamingExecutor, earlyDispatchedIndices, modelSpan);
                        }
                    }

                    if (update.ToolCallIncomplete == true)
                    {
                        anyIncompleteToolCall = true;
                    }

                    if (update.FinishReason != null)
                    {
                        finishReason = update.FinishReason;
                    }
                }
            }

            executionTimeline?.End(modelSpan, attemptFailure != null ? ExecutionTimelineState.Failed
                : finishReason == TransportFinishReason.Error ? ExecutionTimelineState.Failed
                : finishReason is null or TransportFinishReason.Incomplete or TransportFinishReason.Length ? ExecutionTimelineState.Incomplete
                : ExecutionTimelineState.Succeeded);

            if (attemptFailure != null && streamingExecutor != null)
            {
                await streamingExecutor.AbortSpeculativeAsync();
            }

            if (attemptFailure == null)
            {
                var orderedCalls = toolCallBuilders
                    .OrderBy(pair => pair.Key)
                    .Select(pair =>
                    {
                        var b = pair.Value;
                        var id = string.IsNullOrEmpty(b.Id) ? $"call_{Guid.NewGuid():N}" : b.Id;
                        return new ToolCallInfo(id, b.FunctionName, b.Arguments.ToString(), b.ThoughtSignature);
                    })
                    .ToList();

                return new ModelRoundResult
                {
                    AssistantContent = assistantContent.ToString(),
                    ReasoningContent = assistantReasoning.Length > 0 ? assistantReasoning.ToString() : null,
                    ToolCalls = orderedCalls,
                    FinishReason = finishReason,
                    Usage = usage,
                    ReasoningTokens = reasoningTokens,
                    InputModalityUsage = inputModalityUsage,
                    AnyIncompleteToolCall = anyIncompleteToolCall,
                    CompletedModelSpan = modelSpan
                };
            }

            var classification = _errorClassifier.Classify(attemptFailure);
            if (classification.Category == ProviderErrorCategory.ContextOverflow
                && !visibleTextEmitted
                && canAttemptOverflowRecovery)
            {
                return new ModelRoundResult
                {
                    OverflowRecoveryRequested = true,
                    OverflowFailure = attemptFailure,
                    OverflowClassification = classification
                };
            }

            if (canAttemptToolImageFallback
                && !visibleTextEmitted
                && (classification.Category == ProviderErrorCategory.UnsupportedModality
                    || VisionFallbackHelper.IsLikelyImageInputFailure(attemptFailure)))
            {
                return new ModelRoundResult
                {
                    ImageInputRejectionRecoveryRequested = true,
                    OverflowFailure = attemptFailure,
                    OverflowClassification = classification
                };
            }

            var retryOptions = request.GetRetryOptions();
            var retryDelay = !policy.EnableStreamRetries
                             || visibleTextEmitted
                             || !IsRetryableStreamFailure(classification.Category, streamStarted)
                ? null
                : retryOptions.ResolveDelay(retryCount, retryWaited);

            if (retryDelay is not { } delay)
            {
                if (stream != null && policy.ThrowOnStreamFailure)
                {
                    if (retryCount > 0) throw new ProviderRetriesExhaustedException(retryCount, attemptFailure);
                    ExceptionDispatchInfo.Capture(attemptFailure).Throw();
                }

                var failureText = request.FormatApiError != null
                    ? request.FormatApiError(classification, runtime)
                    : classification.SafeProviderMessage;
                Log.Error(attemptFailure, "API call failed: {Error}", failureText);
                var failure = new ChatTurnFailure(failureText, classification.Category);
                observer.OnProviderError(failure);
                return new ModelRoundResult
                {
                    TerminalFailure = true,
                    Failure = failure,
                    DiagnosticText = $"[API 错误: {failureText}]"
                };
            }

            retryCount++;
            retryWaited += delay;
            Log.Warning(
                attemptFailure,
                "ProviderStreamRetry RequestId={RequestId} Attempt={Attempt}/{MaxAttempts} Category={Category} DelayMs={DelayMs}",
                apiRequestId, retryCount, retryOptions.EffectiveMaxAttempts, classification.Category, (int)delay.TotalMilliseconds);
            observer.OnProviderRetry(new ProviderRetryNotice(
                retryCount, retryOptions.EffectiveMaxAttempts, delay, classification.Category));

            var retrySpan = executionTimeline?.Begin(
                ExecutionTimelineLane.System,
                ExecutionTimelineKind.RetryWait,
                "retry_wait",
                modelSpan) ?? 0;
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            finally
            {
                executionTimeline?.End(retrySpan,
                    cancellationToken.IsCancellationRequested
                        ? ExecutionTimelineState.Cancelled
                        : ExecutionTimelineState.Succeeded);
            }
        }
    }

    private static bool TryDispatchReadyBuilder(
        int index,
        ToolCallBuilder builder,
        bool requireObjectJson,
        StreamingToolExecutor streamingExecutor,
        HashSet<int> dispatched,
        long modelSpan)
    {
        if (string.IsNullOrWhiteSpace(builder.Id) || string.IsNullOrWhiteSpace(builder.FunctionName))
            return false;

        var args = builder.Arguments.ToString();
        if (requireObjectJson && !IsCompleteJsonObject(args))
            return false;

        dispatched.Add(index);
        streamingExecutor.OnToolCallReady(index, new ToolCallInfo(builder.Id, builder.FunctionName, args, builder.ThoughtSignature), modelSpan);
        return true;
    }

    private static bool IsCompleteJsonObject(string args)
    {
        if (string.IsNullOrWhiteSpace(args)) return true;
        try
        {
            using var doc = JsonDocument.Parse(args);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class ToolCallBuilder
    {
        public string Id { get; set; } = string.Empty;
        public string FunctionName { get; set; } = string.Empty;
        public string? ThoughtSignature { get; set; }
        public StringBuilder Arguments { get; } = new();
    }
}
