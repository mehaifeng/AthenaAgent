#pragma warning disable OPENAI001
using Athena.UI.Models;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using Serilog.Context;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.AgentLoop;

/// <summary>
/// 统一 Agent Loop 编排引擎：主对话、并发子代理与知识库定期整理共用此状态机。
/// 循环阶段：PrepareBudget → StreamModel (含重试/溢出检测) → ValidateCalls →
/// DispatchTools (含熔断/并发/配对修复) → InjectBoundaryMessages (Steer / 后台完成通知)。
/// </summary>
public sealed class AgentLoopEngine
{
    private readonly ContextBudgetOrchestrator _budgetOrchestrator;
    private readonly ModelStreamExecutor _streamExecutor;

    public AgentLoopEngine(
        ContextBudgetOrchestrator? budgetOrchestrator = null,
        ModelStreamExecutor? streamExecutor = null)
    {
        _budgetOrchestrator = budgetOrchestrator ?? new ContextBudgetOrchestrator();
        _streamExecutor = streamExecutor ?? new ModelStreamExecutor();
    }

    public async Task<AgentLoopOutcome> RunAsync(
        AgentLoopRequest request,
        IAgentLoopObserver? observer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sink = observer ?? NullAgentLoopObserver.Instance;
        var runtime = request.Runtime;
        var context = request.Context;
        var policy = request.Policy;
        var messages = request.Messages;
        var executionTimeline = request.ExecutionTimeline;
        var delegatedTask = request.InitialDelegatedTask;

        using var conversationLogScope = LogContext.PushProperty("ConversationId", context.ConversationId ?? string.Empty);
        using var workspaceLogScope = LogContext.PushProperty("WorkspaceId", context.WorkspaceId ?? string.Empty);

        var budgetState = new ContextBudgetOrchestrator.SessionState();
        var rebuildTail = request.InitialRebuildTail == null
            ? new List<OpenAI.Chat.ChatMessage>()
            : new List<OpenAI.Chat.ChatMessage>(request.InitialRebuildTail);

        var iteration = 0;
        var totalToolCallsExecuted = 0;
        var roundsSinceTaskPlanUpdate = 0;
        var disabledToolCallRetries = 0;
        var truncatedToolCallRetries = 0;
        var contentlessTruncationRetries = 0;
        var overflowRecoveryUsed = false;
        var forceContextReduction = false;
        Exception? overflowFailure = null;
        ProviderErrorClassification? overflowClassification = null;
        var repeatedToolFailures = new RepeatedToolFailureGuard(policy.IdenticalToolFailureLimit);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (policy.MaxIterations is { } maxIterations && iteration >= maxIterations)
            {
                return new AgentLoopOutcome(
                    Succeeded: false,
                    FinalText: string.Empty,
                    FinalReasoning: null,
                    IterationsExecuted: iteration,
                    MaxIterationsReached: true);
            }

            iteration++;
            sink.OnRoundStarting(iteration);
            var apiRequestId = Guid.NewGuid().ToString("N");

            var forcedByOverflow = forceContextReduction;
            forceContextReduction = false;

            var budget = await _budgetOrchestrator.PrepareRoundAsync(
                request, budgetState, messages, rebuildTail, apiRequestId, forcedByOverflow, sink, cancellationToken, iteration);
            messages = budget.Messages;

            if (budget.UnresolvedOverflow)
            {
                var overflowText = request.FormatApiError != null
                    ? request.FormatApiError(overflowClassification!, runtime)
                    : overflowClassification!.SafeProviderMessage;
                Log.Error(overflowFailure, "API call failed and the context could not be reduced: {Error}", overflowText);
                var failure = new ChatTurnFailure(overflowText, overflowClassification!.Category);
                sink.OnProviderError(failure);
                if (policy.EmitDiagnosticTextOnStop)
                {
                    await sink.OnTextDeltaAsync($"[API 错误: {overflowText}]", cancellationToken);
                }
                return new AgentLoopOutcome(false, string.Empty, null, iteration, Failure: failure);
            }

            // 主对话（EnableCompaction=true）严格受 runtime.ContextPolicy.AutoCompress 总开关门控：
            // 关闭自动压缩时绝不静默清理或重发超限请求；子代理（EnableCompaction=false）保留 Layer-1 结果清理。
            var canRecoverOverflow = !overflowRecoveryUsed
                                     && (policy.EnableCompaction
                                         ? runtime.ContextPolicy.AutoCompress
                                         : (policy.EnableToolResultClearing && runtime.ContextPolicy.ToolResultClearingEnabled));

            // Owned for this iteration and unconditionally disposed via await using on every exit path.
#pragma warning disable CA2000
            await using var streamingExecutor = new StreamingToolExecutor(
                request,
                iteration,
                delegatedTask,
                repeatedToolFailures,
                executionTimeline,
                sink,
                cancellationToken);
#pragma warning restore CA2000

            var round = await _streamExecutor.ExecuteRoundAsync(
                request,
                messages,
                apiRequestId,
                iteration,
                budget.RequestOutputTokens,
                canRecoverOverflow,
                executionTimeline,
                sink,
                cancellationToken,
                streamingExecutor);

            if (round.OverflowRecoveryRequested)
            {
                await streamingExecutor.AbortSpeculativeAsync();
                overflowRecoveryUsed = true;
                overflowFailure = round.OverflowFailure;
                overflowClassification = round.OverflowClassification;
                forceContextReduction = true;
                continue;
            }

            if (round.TerminalFailure)
            {
                await streamingExecutor.AbortSpeculativeAsync();
                if (policy.EmitDiagnosticTextOnStop && !string.IsNullOrEmpty(round.DiagnosticText))
                {
                    await sink.OnTextDeltaAsync(round.DiagnosticText, cancellationToken);
                }
                return new AgentLoopOutcome(false, string.Empty, null, iteration, Failure: round.Failure);
            }

            Log.Debug("Streaming response iteration {Iteration}, {Tools} tool calls", iteration, round.ToolCalls.Count);
            if (round.Usage is { } reportedUsage)
            {
                ContextBudgetOrchestrator.ObserveUsage(
                    runtime,
                    context,
                    budgetState,
                    budget.Prepared,
                    budget.SentPrefixCount,
                    reportedUsage,
                    round.ReasoningTokens,
                    round.InputModalityUsage,
                    apiRequestId,
                    iteration,
                    sink);
            }
            else
            {
                Log.Warning("Usage: no usage received in iteration {Iteration} (the provider may not report it in streaming responses)", iteration);
            }

            var toolCalls = round.ToolCalls;
            if (toolCalls.Count > 0 && policy.EnableTruncationRepair)
            {
                var truncatedByLength = round.FinishReason == TransportFinishReason.Length || round.AnyIncompleteToolCall;
                var hasIncomplete = toolCalls.Any(call => !runtime.Transport!.IsToolCallArgumentsComplete(call.Arguments));
                if (truncatedByLength || hasIncomplete)
                {
                    await streamingExecutor.AbortSpeculativeAsync();
                    var reason = truncatedByLength ? "finishReason=Length" : "参数 JSON 不完整";
                    Log.Warning("Streaming-response tool calls appear truncated ({Reason}); dropping {Count} possibly incomplete tool calls: {Names}",
                        reason, toolCalls.Count, string.Join(", ", toolCalls.Select(c => c.FunctionName)));

                    if (truncatedToolCallRetries >= policy.MaxTruncatedToolCallRetries)
                    {
                        Log.Warning("Tool-call arguments remained truncated after {Retries} retries; stopping the reply", truncatedToolCallRetries);
                        var truncatedText = Localize(
                            request,
                            "Chat.Error.ToolArgumentsTruncated",
                            "[Tool call arguments were repeatedly cut off or incomplete after retries. No incomplete calls were executed. Try a larger model output limit or split the task into smaller steps.]");
                        if (policy.EmitDiagnosticTextOnStop)
                        {
                            await sink.OnTextDeltaAsync(truncatedText, cancellationToken);
                        }
                        return new AgentLoopOutcome(
                            Succeeded: false,
                            FinalText: truncatedText,
                            FinalReasoning: round.ReasoningContent,
                            IterationsExecuted: iteration,
                            Failure: new ChatTurnFailure(truncatedText, Category: null));
                    }

                    truncatedToolCallRetries++;
                    var retryInstruction = new UserChatMessage(
                        "[Internal instruction: your previous tool call arguments were truncated (likely due to max token limit) and produced invalid JSON. Try again with shorter arguments. For MCP server setup, prefer mcp_import_json with a compact JSON string.]");
                    rebuildTail.Add(retryInstruction);
                    messages.Add(retryInstruction);
                    continue;
                }
            }

            var hasToolCalls = round.FinishReason == TransportFinishReason.ToolCalls || toolCalls.Count > 0;
            if (!runtime.FunctionCallingEnabled && hasToolCalls)
            {
                await streamingExecutor.AbortSpeculativeAsync();
                Log.Warning("Function Calling is disabled, but the model returned structured tool calls. Retry={Retry}", disabledToolCallRetries);
                if (disabledToolCallRetries == 0)
                {
                    disabledToolCallRetries++;
                    var disabledInstruction = new UserChatMessage(
                        "[Internal instruction: function calling is disabled. Do not call tools. Answer the user's last request in plain text only.]");
                    rebuildTail.Add(disabledInstruction);
                    messages.Add(disabledInstruction);
                    continue;
                }

                const string blockedText = "[错误] 当前已关闭函数调用，但模型仍返回了结构化工具调用。已阻止执行。";
                if (policy.EmitDiagnosticTextOnStop)
                {
                    await sink.OnTextDeltaAsync(blockedText, cancellationToken);
                }
                return new AgentLoopOutcome(false, blockedText, round.ReasoningContent, iteration,
                    Failure: new ChatTurnFailure(blockedText, Category: null));
            }

            if (!hasToolCalls)
            {
                await streamingExecutor.AbortSpeculativeAsync();
                var finalContent = round.AssistantContent;
                var reasoningContent = round.ReasoningContent;

                if (policy.ReportContentlessInterruption
                    && string.IsNullOrWhiteSpace(finalContent)
                    && DescribeContentlessInterruption(request, round.FinishReason) is { } interruption)
                {
                    Log.Warning(
                        "Reply ended before producing any content: FinishReason={FinishReason} ReasoningChars={ReasoningChars} Iteration={Iteration}",
                        round.FinishReason?.ToString() ?? "(none)", reasoningContent?.Length ?? 0, iteration);

                    if (policy.EnableContentlessTruncationRepair
                        && round.FinishReason == TransportFinishReason.Length
                        && contentlessTruncationRetries < policy.MaxContentlessTruncationRetries)
                    {
                        contentlessTruncationRetries++;
                        Log.Information(
                            "Retrying once after a reply was truncated before any content (attempt {Attempt}/{Limit})",
                            contentlessTruncationRetries, policy.MaxContentlessTruncationRetries);
                        var truncatedReplyInstruction = new UserChatMessage(
                            "[Internal instruction: your previous reply hit the output token limit while still reasoning, so it produced no answer at all. Do not re-derive the analysis. Answer the user's request now, directly and concisely, keeping any further thinking to a minimum.]");
                        rebuildTail.Add(truncatedReplyInstruction);
                        messages.Add(truncatedReplyInstruction);
                        continue;
                    }

                    if (reasoningContent != null)
                    {
                        if (policy.TrackContextMessages)
                        {
                            context.AddAssistantMessage(string.Empty, reasoningContent: reasoningContent);
                        }
                        if (policy.EmitFinalReasoningMessage)
                        {
                            sink.OnMessageAdded(new Models.ChatMessage
                            {
                                Role = "assistant",
                                ReasoningContent = reasoningContent,
                                Timestamp = DateTime.Now
                            });
                        }
                    }

                    if (policy.EmitDiagnosticTextOnStop)
                    {
                        await sink.OnTextDeltaAsync(interruption, cancellationToken);
                    }
                    return new AgentLoopOutcome(false, interruption, reasoningContent, iteration,
                        Failure: new ChatTurnFailure(interruption, Category: null));
                }

                var assistantRecorded = false;
                void RecordAssistantReplyOnce()
                {
                    if (assistantRecorded) return;
                    assistantRecorded = true;
                    if (!string.IsNullOrWhiteSpace(finalContent) || reasoningContent != null)
                    {
                        if (policy.TrackContextMessages)
                        {
                            context.AddAssistantMessage(finalContent, reasoningContent: reasoningContent);
                        }
                        if (policy.EmitFinalReasoningMessage && reasoningContent != null)
                        {
                            sink.OnMessageAdded(new Models.ChatMessage
                            {
                                Role = "assistant",
                                ReasoningContent = reasoningContent,
                                Timestamp = DateTime.Now
                            });
                        }
                    }
                }

                // —— 档位 A：无工具调用出口的事件驱动被动唤醒 ——
                // 若模型在发起非守护后台任务后结束本轮，先释放模型槽位挂起等待完成通知（或用户 Steer），
                // 收到后沿既有 BoundaryInjector（IsUserAuthored=false 安全边界）回注并继续下一轮。
                if (policy.EnableBackgroundJobWakeup
                    && !cancellationToken.IsCancellationRequested
                    && request.BoundaryInjector is not null)
                {
                    var wakeupMessages = request.BoundaryInjector.DequeueBoundaryMessages();
                    var waitingNotified = false;
                    try
                    {
                        while (wakeupMessages.Count == 0
                               && !cancellationToken.IsCancellationRequested
                               && request.HasPendingIdleWakeup?.Invoke() == true
                               && request.WaitForIdleWakeupAsync is not null)
                        {
                            RecordAssistantReplyOnce();
                            if (!waitingNotified)
                            {
                                waitingNotified = true;
                                observer?.OnBackgroundJobWaitChanged(true);
                            }

                            var waitSpan = executionTimeline?.Begin(
                                ExecutionTimelineLane.System,
                                ExecutionTimelineKind.ToolQueue,
                                "background_job_wait",
                                round: iteration) ?? 0;
                            bool woke;
                            try
                            {
                                woke = await request.WaitForIdleWakeupAsync(cancellationToken);
                                executionTimeline?.End(waitSpan, ExecutionTimelineState.Succeeded);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                executionTimeline?.End(waitSpan, ExecutionTimelineState.Cancelled);
                                throw;
                            }
                            catch
                            {
                                executionTimeline?.End(waitSpan, ExecutionTimelineState.Failed);
                                throw;
                            }

                            wakeupMessages = request.BoundaryInjector.DequeueBoundaryMessages();
                            if (!woke && wakeupMessages.Count == 0)
                            {
                                break;
                            }
                        }
                    }
                    finally
                    {
                        if (waitingNotified)
                        {
                            observer?.OnBackgroundJobWaitChanged(false);
                        }
                    }

                    if (wakeupMessages.Count > 0)
                    {
                        RecordAssistantReplyOnce();
                        if (!string.IsNullOrWhiteSpace(finalContent))
                        {
                            messages.Add(new AssistantChatMessage(finalContent));
                        }

                        var hadUserSteer = ApplyBoundaryMessages(
                            wakeupMessages,
                            request.BoundaryInjector,
                            policy,
                            context,
                            messages,
                            ref delegatedTask,
                            ref repeatedToolFailures,
                            ref executionTimeline);

                        // 用户 Steer 会切分到新气泡；纯后台唤醒仍在同一可见气泡续写，补空行避免过渡句与结论粘连。
                        if (!hadUserSteer && !string.IsNullOrWhiteSpace(finalContent))
                        {
                            await sink.OnTextDeltaAsync("\n\n", cancellationToken);
                        }

                        Log.Information("Resumed turn reactively after {Count} boundary notification(s) at idle boundary (iteration={Iteration})",
                            wakeupMessages.Count, iteration);
                        continue;
                    }
                }

                RecordAssistantReplyOnce();
                return new AgentLoopOutcome(true, finalContent, reasoningContent, iteration);
            }

            // —— 工具调用轮 ——
            var timelineTools = streamingExecutor.PrepareTimelineSpans(toolCalls, round.CompletedModelSpan);

            Log.Information("Detected {Count} tool call(s) (earlyLaunched={Early})", toolCalls.Count, streamingExecutor.EarlyLaunchedCount);

            var toolCallsJson = JsonSerializer.Serialize(toolCalls);
            var intermediateAssistantId = Guid.NewGuid().ToString("N");
            if (policy.TrackContextMessages)
            {
                context.AddAssistantMessage(
                    round.AssistantContent,
                    toolCallsJson,
                    round.ReasoningContent,
                    id: intermediateAssistantId);
            }

            sink.OnMessageAdded(new Models.ChatMessage
            {
                Id = intermediateAssistantId,
                Role = "assistant",
                Content = round.AssistantContent,
                ToolCallsJson = toolCallsJson,
                ReasoningContent = round.ReasoningContent,
                Timestamp = DateTime.Now
            });

            runtime.Transport!.AppendAssistantWithTools(messages, round.AssistantContent, toolCalls, round.ReasoningContent);

            await streamingExecutor.FinalizeAndExecuteAsync(
                messages,
                toolCalls,
                timelineTools,
                cancellationToken);
            totalToolCallsExecuted += toolCalls.Count;

            // —— 步边界消息注入（用户 Steer 或后台任务完成通知） ——
            var injectedBoundaryMessage = false;
            if (!cancellationToken.IsCancellationRequested && request.BoundaryInjector is not null)
            {
                var boundaryMessages = request.BoundaryInjector.DequeueBoundaryMessages();
                if (boundaryMessages.Count > 0)
                {
                    injectedBoundaryMessage = true;
                    ApplyBoundaryMessages(
                        boundaryMessages,
                        request.BoundaryInjector,
                        policy,
                        context,
                        messages,
                        ref delegatedTask,
                        ref repeatedToolFailures,
                        ref executionTimeline);
                    Log.Information("Injected {Count} boundary message(s) at tool round boundary", boundaryMessages.Count);
                }
            }

            // —— 单回合多步任务看板防漂移提醒（纯尾部瞬态追加，不落盘、不改前缀缓存、不与 Steer/后台通知生成相邻双 user） ——
            var appendedMidTurnReminder = false;
            if (streamingExecutor.CalledTaskPlanUpdate)
            {
                roundsSinceTaskPlanUpdate = 0;
            }
            else if (!cancellationToken.IsCancellationRequested && request.BuildMidTurnTaskPlanReminder is not null)
            {
                roundsSinceTaskPlanUpdate++;
                var shouldRemind = streamingExecutor.HadToolFailure
                                   || roundsSinceTaskPlanUpdate >= TaskPlanContextFormatter.MidTurnDriftReminderRounds;
                if (shouldRemind && !injectedBoundaryMessage)
                {
                    var reminder = request.BuildMidTurnTaskPlanReminder(streamingExecutor.HadToolFailure, roundsSinceTaskPlanUpdate);
                    if (!string.IsNullOrWhiteSpace(reminder))
                    {
                        messages.Add(new UserChatMessage(reminder));
                        roundsSinceTaskPlanUpdate = 0;
                        appendedMidTurnReminder = true;
                    }
                }
            }

            // —— 软探索预算催收尾提醒（用于 explorer 等只读子代理体面收敛交卷，绝不硬掐断） ——
            if (!cancellationToken.IsCancellationRequested
                && !injectedBoundaryMessage
                && !appendedMidTurnReminder
                && request.BuildSoftBudgetReminder is not null)
            {
                var budgetNotice = request.BuildSoftBudgetReminder(iteration, totalToolCallsExecuted);
                if (!string.IsNullOrWhiteSpace(budgetNotice))
                {
                    messages.Add(new UserChatMessage(budgetNotice));
                    Log.Debug("Injected soft exploration budget wrap-up notice at iteration={Iteration}, totalToolCalls={Calls}", iteration, totalToolCallsExecuted);
                }
            }
        }
    }

    private static bool ApplyBoundaryMessages(
        IReadOnlyList<AgentLoopBoundaryMessage> boundaryMessages,
        IBoundaryMessageInjector injector,
        AgentLoopPolicy policy,
        ConversationContext context,
        List<OpenAI.Chat.ChatMessage> messages,
        ref string? delegatedTask,
        ref RepeatedToolFailureGuard repeatedToolFailures,
        ref ExecutionTimeline.ExecutionTimelineCollector? executionTimeline)
    {
        var shouldResetFailureGuard = false;
        var refreshDelegatedTask = false;
        foreach (var boundary in boundaryMessages)
        {
            if (policy.TrackContextMessages)
            {
                context.AddUserMessage(
                    boundary.Content,
                    boundary.Timestamp,
                    id: boundary.Id,
                    isUserAuthored: boundary.IsUserAuthored);
            }

            messages.Add(new UserChatMessage(boundary.WireText ?? boundary.Content));
            if (boundary.IsUserAuthored) refreshDelegatedTask = true;
            if (boundary.ResetFailureGuard) shouldResetFailureGuard = true;

            executionTimeline = injector.OnBoundaryMessageInjected(boundary, executionTimeline);
        }

        if (refreshDelegatedTask)
        {
            delegatedTask = ToolApprovalContext.DescribeTask(context.ApprovalUserRequests);
        }

        if (shouldResetFailureGuard)
        {
            repeatedToolFailures = new RepeatedToolFailureGuard(policy.IdenticalToolFailureLimit);
        }

        return refreshDelegatedTask;
    }

    /// <summary>
    /// 为辅助 Agent 角色（SubAgent / KB Maintenance）构造轻量不可变运行时快照。
    /// 严守仓库约定：辅助角色不发送 temperature（effective.Temperature 为 null）。
    /// </summary>
    public static EffectiveRequestRuntimeSnapshot BuildAuxiliaryRuntimeSnapshot(
        string providerId,
        EffectiveOpenAiModel effective,
        ChatClient chatClient,
        ResponsesClient? responsesClient,
        IReadOnlyList<ChatTool> tools,
        string systemPrompt,
        int timeoutSeconds,
        AppContextPolicy? appContextPolicy = null)
    {
        var useResponses = ResponsesCallHelpers.ShouldUseResponses(effective)
                           && responsesClient != null
                           && !ResponsesUnsupportedRegistry.IsMarked(providerId);
        ICompletionTransport transport = useResponses
            ? ResponsesTransport.Instance
            : ChatCompletionsTransport.Instance;

        var options = new ChatCompletionOptions
        {
            Temperature = (float?)effective.Temperature,
            MaxOutputTokenCount = effective.MaxOutputTokens
        };
        foreach (var tool in tools)
        {
            options.Tools.Add(tool);
        }

        var metadata = new ResolvedModelMetadata(
            ProviderId: providerId,
            ExternalModelId: effective.Model,
            Match: new ModelMatchResult(
                ModelMatchStatus.Unmatched,
                SelectedCatalogModelId: null,
                WinningLayer: null,
                Score: null,
                RunnerUpScore: null,
                Margin: null,
                IsUniqueAtWinningLayer: false,
                Candidates: Array.Empty<ModelMatchCandidate>(),
                HardConflicts: Array.Empty<string>(),
                CatalogRevision: "aux",
                IsDeprecated: false),
            ContextWindowTokens: new ResolvedMetadataValue<long>(1_000_000, MetadataValueSource.ApplicationDefault),
            MaxCompletionTokens: new ResolvedMetadataValue<long?>(effective.MaxOutputTokens, MetadataValueSource.ApplicationDefault),
            SupportsTools: new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ApplicationDefault),
            SupportsReasoning: new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
            SupportsStructuredOutput: new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
            InputModalities: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            OutputModalities: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Warnings: Array.Empty<string>(),
            TokenizerHint: null,
            SupportsResponses: new ResolvedMetadataValue<CapabilitySupport>(
                useResponses ? CapabilitySupport.Supported : CapabilitySupport.Unknown,
                MetadataValueSource.ApplicationDefault));

        var auxThreshold = appContextPolicy?.CustomCompressionThresholdTokens is > 0 and var custom
            ? custom
            : Athena.UI.Services.ModelMetadata.ModelMetadataResolver.UnknownCompressionThresholdTokens;
        var contextPolicy = new ResolvedContextPolicy(
            ModelContextWindowTokens: 1_000_000,
            ContextWindowTokens: 1_000_000,
            OutputReserveTokens: effective.MaxOutputTokens,
            SafetyMarginTokens: 0,
            AvailableInputBudgetTokens: 1_000_000 - effective.MaxOutputTokens,
            CompressionThresholdTokens: auxThreshold,
            AutoCompress: false,
            SummaryMaxTokens: appContextPolicy?.SummaryMaxTokens ?? 4096,
            ToolResultClearingEnabled: appContextPolicy?.ToolResultClearingEnabled ?? true,
            KeepRecentToolResultChars: appContextPolicy?.KeepRecentToolResultChars ?? AppContextPolicy.DefaultKeepRecentToolResultChars,
            ContextWindowSource: ContextPolicyValueSource.ApplicationDefaultAssumption,
            CompressionThresholdSource: ContextPolicyValueSource.AppDefault,
            Warnings: Array.Empty<string>(),
            MaxOutputCeilingTokens: effective.MaxOutputTokens,
            ToolResultClearingThresholdTokens: ModelContextPolicyResolver.ResolveClearingThreshold(auxThreshold));

        var executionIdentity = new OpenAiModelExecutionPolicyIdentity(
            ProviderId: providerId,
            ExternalModelId: effective.Model,
            ProfileRevision: "aux",
            CatalogRevision: "aux",
            EffectiveContextWindow: contextPolicy.ContextWindowTokens,
            EffectiveMaxOutput: effective.MaxOutputTokens,
            RequestFormatVersion: 1,
            Protocol: effective.Protocol);

        return new EffectiveRequestRuntimeSnapshot(
            RequestId: Guid.NewGuid().ToString("N"),
            ChatClient: chatClient,
            MainModel: effective,
            ImageRecognitionModel: null,
            ModelMetadata: metadata,
            ContextPolicy: contextPolicy,
            ExecutionPolicyIdentity: executionIdentity,
            ChatOptions: options,
            ToolDefinitions: tools,
            ToolFingerprint: ComputeToolFingerprint(tools),
            FunctionCallingEnabled: tools.Count > 0,
            BaseSystemPrompt: systemPrompt,
            TimeoutSeconds: timeoutSeconds,
            RequestFormatVersion: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            CompressionPolicySnapshot: null,
            ResponsesClient: responsesClient,
            Transport: transport);
    }

    internal static string ComputeToolFingerprint(IReadOnlyList<ChatTool> tools)
    {
        var material = string.Join('\n', tools
            .OrderBy(tool => tool.FunctionName, StringComparer.Ordinal)
            .Select(tool => string.Join('\u001f',
                tool.FunctionName,
                tool.FunctionDescription ?? string.Empty,
                tool.FunctionParameters?.ToString() ?? string.Empty,
                tool.FunctionSchemaIsStrict)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    /// <summary>从轻量 <see cref="ConversationContext"/> 重建辅助角色消息列表（支持 Layer-1 清理投影）。</summary>
    public static List<OpenAI.Chat.ChatMessage> RebuildSimpleMessages(
        string systemPrompt,
        ConversationContext context,
        ICompletionTransport transport)
    {
        var list = new List<OpenAI.Chat.ChatMessage> { new SystemChatMessage(systemPrompt) };
        var cleared = context.ClearedToolResultIds.Count == 0
            ? null
            : new HashSet<string>(context.ClearedToolResultIds, StringComparer.Ordinal);
        var clearedCallIds = cleared == null
            ? null
            : ToolResultClearing.BuildClearedToolCallIdSet(context.Messages, cleared);
        var toolNames = cleared == null ? null : ToolResultClearing.BuildToolNameIndex(context.Messages);

        foreach (var msg in context.Messages)
        {
            switch (msg.Role)
            {
                case "user":
                    list.Add(new UserChatMessage(msg.Content ?? string.Empty));
                    break;
                case "assistant":
                    if (!string.IsNullOrEmpty(msg.ToolCallsJson))
                    {
                        var calls = JsonSerializer.Deserialize<List<ToolCallInfo>>(msg.ToolCallsJson) ?? [];
                        if (clearedCallIds is { Count: > 0 })
                        {
                            for (var c = 0; c < calls.Count; c++)
                            {
                                var call = calls[c];
                                if (clearedCallIds.Contains(call.Id))
                                {
                                    var foldedArgs = ToolResultClearing.FoldToolCallArguments(call.Arguments);
                                    if (!ReferenceEquals(foldedArgs, call.Arguments))
                                        calls[c] = new ToolCallInfo(call.Id, call.FunctionName, foldedArgs);
                                }
                            }
                        }
                        transport.AppendAssistantWithTools(list, msg.Content ?? string.Empty, calls, msg.ReasoningContent);
                    }
                    else
                    {
                        list.Add(new AssistantChatMessage(msg.Content ?? string.Empty));
                    }
                    break;
                case "tool":
                    var body = cleared != null && cleared.Contains(msg.Id)
                        ? ToolResultClearing.BuildPlaceholder(msg, toolNames!)
                        : msg.Content ?? string.Empty;
                    transport.AppendToolResult(list, msg.ToolCallId ?? string.Empty, body);
                    break;
            }
        }
        return list;
    }

    private static string? DescribeContentlessInterruption(AgentLoopRequest request, TransportFinishReason? finishReason) => finishReason switch
    {
        TransportFinishReason.Error => "[API 错误: 模型响应失败，未返回任何内容]",
        TransportFinishReason.Length => Localize(
            request,
            "Chat.Error.EmptyReplyTruncated",
            "[The reply was cut off before any answer text appeared: the output budget (max_output_tokens) ran out while the model was still thinking, and a retry asking for a direct answer was cut off too. The reasoning above is kept. Say “continue” to try again, or split the task into smaller steps — and if this keeps happening, lower the reasoning effort for this model.]"),
        TransportFinishReason.Incomplete or null => Localize(
            request,
            "Chat.Error.EmptyReplyIncomplete",
            "[This round did not finish normally: the provider returned no answer text and never reported a completed response (content filtering, or the connection dropped mid-stream). Say “continue” to pick it up again.]"),
        _ => null
    };

    private static string Localize(AgentLoopRequest request, string key, string fallback)
        => request.GetLocalized?.Invoke(key, fallback) ?? fallback;
}
