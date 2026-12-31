#pragma warning disable OPENAI001
using Athena.UI.Models;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.AgentLoop;

/// <summary>
/// 回合前上下文预算治理器：统一负责锚点恢复、Layer-1 单调旧工具结果清理（microcompact）、
/// Layer-2 事务性全量压缩、请求重建与逐轮 <c>max_output_tokens</c> 计算。
/// 主对话使用完整两层；子代理等无压缩管线调用方可仅启用 Layer-1 零成本清理。
/// </summary>
public sealed class ContextBudgetOrchestrator
{
    private readonly ICompressionPlanner? _compressionPlanner;
    private readonly ICompressionCandidateGenerator? _compressionCandidateGenerator;
    private readonly ICompressionValidator? _compressionValidator;

    public ContextBudgetOrchestrator(
        ICompressionPlanner? compressionPlanner = null,
        ICompressionCandidateGenerator? compressionCandidateGenerator = null,
        ICompressionValidator? compressionValidator = null)
    {
        _compressionPlanner = compressionPlanner;
        _compressionCandidateGenerator = compressionCandidateGenerator;
        _compressionValidator = compressionValidator;
    }

    /// <summary>大上下文（≥120K 阈值）执行 Layer-1 清理的最低净回收字符门槛，防止击穿大 KV 缓存仅换回微小空间。</summary>
    public const long DefaultMinClearingSavingsChars = 36_000;

    /// <summary>一次 Layer-1 软清理后的滞回冷却步进（token），避免连续数轮反复重写前缀。</summary>
    public const long DefaultClearingHysteresisStepTokens = 32_000;

    /// <summary>长程探索单回合触发深度收敛的最小循环轮次与再次触发冷却轮次。</summary>
    public const int LongHorizonRoundThreshold = 50;
    public const int LongHorizonCooldownRounds = 30;
    public const long LongHorizonMaxTokenFloor = 120_000;

    public sealed class SessionState
    {
        public long? MeasuredTokens { get; set; }
        public bool AnchorSeedAttempted { get; set; }
        public HashSet<string> NotCompressibleMaterials { get; } = new(StringComparer.Ordinal);
        public bool CompressionPipelineWarningRaised { get; set; }
        public bool CompressionWarningRaised { get; set; }
        public long NextClearingFloorTokens { get; set; }
        public int LastCompactionIteration { get; set; }
        /// <summary>用户在本回合已点击「跳过压缩」：抑制后续主动自动压缩空转，仍允许真正的 ContextOverflow 反应式自救。</summary>
        public bool CompressionSkippedByUserInTurn { get; set; }
        /// <summary>软清理发现 0 条可清结果时的工具结果字符水位下界（未达标前免重复扫描与日志刷屏）。</summary>
        public long SoftClearingBackoffUntilToolResultChars { get; set; }
        /// <summary>软清理因净收益不足跳过时的工具载荷字符水位下界（未达标前免重复扫描与日志刷屏）。</summary>
        public long SoftClearingBackoffUntilToolPayloadChars { get; set; }
    }

    internal static long ResolveMinClearingSavingsChars(long compressionThresholdTokens)
    {
        if (compressionThresholdTokens <= 0) return 0;
        var scaled = (compressionThresholdTokens / 10) * 3;
        return Math.Clamp(scaled, 256L, DefaultMinClearingSavingsChars);
    }

    internal static long ResolveClearingHysteresisStepTokens(long compressionThresholdTokens)
        => Math.Clamp(compressionThresholdTokens / 5, 500L, DefaultClearingHysteresisStepTokens);

    internal static long ResolveLongHorizonTokenFloor(long compressionThresholdTokens)
    {
        if (compressionThresholdTokens <= 0) return 0;
        var threeQuarters = (compressionThresholdTokens / 4) * 3;
        return Math.Min(threeQuarters, LongHorizonMaxTokenFloor);
    }

    public readonly record struct RoundBudgetResult(
        List<OpenAI.Chat.ChatMessage> Messages,
        PreparedChatRequest? Prepared,
        int SentPrefixCount,
        int RequestOutputTokens,
        bool RequestWasRebuilt,
        bool UnresolvedOverflow);

    public async Task<RoundBudgetResult> PrepareRoundAsync(
        AgentLoopRequest request,
        SessionState state,
        List<OpenAI.Chat.ChatMessage> messages,
        IReadOnlyList<OpenAI.Chat.ChatMessage> rebuildTail,
        string apiRequestId,
        bool forcedByOverflow,
        IAgentLoopObserver observer,
        CancellationToken cancellationToken,
        int iteration = 1)
    {
        var runtime = request.Runtime;
        var context = request.Context;
        var policy = request.Policy;

        var preparedForDecision = request.PrepareRequest?.Invoke(messages, apiRequestId);
        var requestWasRebuilt = false;
        var compressionOutcomeReported = false;
        var compressionSkippedByUser = false;

        // 冷启动、回溯、分支、切换会话之后的首轮：从已落盘账本恢复仍然有效的最新测量。
        if (state.MeasuredTokens == null && !state.AnchorSeedAttempted && preparedForDecision != null)
        {
            state.AnchorSeedAttempted = true;
            var seed = ContextAnchorLedger.SelectLatestValid(
                context.Anchors,
                context.Messages,
                preparedForDecision.Identity.ModelProfileKey,
                preparedForDecision.Identity.FixedOverheadFingerprint);
            if (seed != null)
            {
                state.MeasuredTokens = seed.InputTokens + seed.OutputTokens;
                Log.Information(
                    "ContextAnchorRestored ConversationId={ConversationId} PrefixMessages={PrefixMessages} InputTokens={InputTokens} OutputTokens={OutputTokens}",
                    context.ConversationId, seed.PrefixMessageCount, seed.InputTokens, seed.OutputTokens);
            }
        }

        var currentTokens = state.MeasuredTokens ?? 0;
        var hardThreshold = runtime.ContextPolicy.CompressionThresholdTokens;
        var softThreshold = runtime.ContextPolicy.EffectiveToolResultClearingThresholdTokens;
        Log.Debug(
            "ContextBudgetDecision RequestId={RequestId} Iteration={Iteration} Measured={Measured} SoftThreshold={SoftThreshold} HardThreshold={HardThreshold} NextClearingFloor={NextFloor}",
            apiRequestId, iteration, state.MeasuredTokens, softThreshold, hardThreshold, state.NextClearingFloorTokens);

        // 主对话（EnableCompaction=true）关闭 AutoCompress 时，Layer-1 清理与 Layer-2 压缩一并关闭，
        // 避免在用户关闭自动压缩时静默改写请求或吞掉超限错误；子代理保留独立 Layer-1 清理。
        var canReduce = policy.EnableCompaction
            ? runtime.ContextPolicy.AutoCompress
            : (policy.EnableToolResultClearing && runtime.ContextPolicy.ToolResultClearingEnabled);

        var hasMeasured = state.MeasuredTokens != null;
        var proactiveCompactionSuppressedByUserSkip = !forcedByOverflow
            && (state.CompressionSkippedByUserInTurn || request.SkipCompressionToken.IsCancellationRequested);
        if (proactiveCompactionSuppressedByUserSkip && !state.CompressionSkippedByUserInTurn)
        {
            state.CompressionSkippedByUserInTurn = true;
            state.LastCompactionIteration = iteration;
            observer.OnCompressionProgress(CompressionProgress.Skipped());
            Log.Information("Tool-loop compression skipped by the user; suppressing further proactive auto-compaction for this turn");
        }

        var hardTrigger = forcedByOverflow || (hasMeasured && currentTokens > hardThreshold);
        var longHorizonFloor = ResolveLongHorizonTokenFloor(hardThreshold);
        var longHorizonTrigger = policy.EnableCompaction
                                 && runtime.ContextPolicy.AutoCompress
                                 && !proactiveCompactionSuppressedByUserSkip
                                 && hasMeasured
                                 && iteration >= LongHorizonRoundThreshold
                                 && (iteration - state.LastCompactionIteration) >= LongHorizonCooldownRounds
                                 && longHorizonFloor > 0
                                 && currentTokens >= longHorizonFloor;
        var softTrigger = hasMeasured
                          && !hardTrigger
                          && !longHorizonTrigger
                          && currentTokens > softThreshold
                          && currentTokens >= state.NextClearingFloorTokens;

        // 软清理退避：若前一次软触发已证明当前工具结果不足以跨过保留区或最低净收益门槛，
        // 在工具载荷字符真正累积到理论可能达标的水位前不再空转扫描与刷日志。
        long activeToolResultChars = 0;
        long activeToolPayloadChars = 0;
        if (softTrigger && (state.SoftClearingBackoffUntilToolResultChars > 0 || state.SoftClearingBackoffUntilToolPayloadChars > 0))
        {
            (activeToolResultChars, activeToolPayloadChars) = MeasureActiveToolChars(context.Messages, context.ClearedToolResultIds);
            if ((state.SoftClearingBackoffUntilToolResultChars > 0 && activeToolResultChars < state.SoftClearingBackoffUntilToolResultChars)
                || (state.SoftClearingBackoffUntilToolPayloadChars > 0 && activeToolPayloadChars < state.SoftClearingBackoffUntilToolPayloadChars))
            {
                softTrigger = false;
            }
        }

        if (canReduce && (hardTrigger || longHorizonTrigger || softTrigger))
        {
            if (forcedByOverflow)
                Log.Warning("The provider reported a context overflow; clearing or compacting once before resending");
            else if (hardTrigger)
                Log.Information("Tool-loop token budget exceeded hard threshold ({Tokens} > {Threshold}, measured)",
                    currentTokens, hardThreshold);
            else if (longHorizonTrigger)
                Log.Information("Long-horizon round-depth convergence triggered (iteration={Iteration}, tokens={Tokens} >= {Floor})",
                    iteration, currentTokens, longHorizonFloor);
            else
                Log.Debug("Tool-loop token budget exceeded soft clearing threshold ({Tokens} > {SoftThreshold}, measured)",
                    currentTokens, softThreshold);

            // 第 1 层：工具结果清理 + 历史大入参折叠（零模型成本，受最低净收益闸门保护，避免高代价击穿 KV 缓存）。
            var clearingEnabled = policy.EnableToolResultClearing && runtime.ContextPolicy.ToolResultClearingEnabled;
            var candidateCleared = clearingEnabled
                ? ToolResultClearing.SelectNewlyClearable(
                    context.Messages, context.ClearedToolResultIds, runtime.ContextPolicy.KeepRecentToolResultChars)
                : [];
            var reclaimableChars = candidateCleared.Count > 0
                ? ToolResultClearing.MeasureReclaimableChars(context.Messages, candidateCleared)
                : 0;
            var minSavingsChars = ResolveMinClearingSavingsChars(hardThreshold);
            var canCompact = policy.EnableCompaction && runtime.ContextPolicy.AutoCompress;
            var skipClearingForDirectCompaction = canCompact
                                                  && !proactiveCompactionSuppressedByUserSkip
                                                  && (hardTrigger || longHorizonTrigger)
                                                  && !forcedByOverflow
                                                  && reclaimableChars < minSavingsChars;
            var allowClearing = candidateCleared.Count > 0
                                && !skipClearingForDirectCompaction
                                && (reclaimableChars >= minSavingsChars
                                    || forcedByOverflow
                                    || (!canCompact && hardTrigger));

            var newlyCleared = allowClearing ? candidateCleared : [];
            var clearedThisPass = newlyCleared.Count > 0;
            if (clearedThisPass)
            {
                state.SoftClearingBackoffUntilToolResultChars = 0;
                state.SoftClearingBackoffUntilToolPayloadChars = 0;
                context.ClearedToolResultIds = ToolResultClearing.Merge(context.ClearedToolResultIds, newlyCleared);
                if (request.HasToolResultsClearedListener)
                    observer.OnToolResultsCleared(newlyCleared);
                else
                    Log.Debug("Tool results were cleared for this request only: the caller registered no onToolResultsCleared listener");
                Log.Information(
                    "ToolResultsCleared ConversationId={ConversationId} NewlyCleared={NewlyCleared} TotalCleared={TotalCleared} ReclaimableChars={ReclaimableChars} KeepChars={KeepChars}",
                    context.ConversationId, newlyCleared.Count, context.ClearedToolResultIds.Count,
                    reclaimableChars, runtime.ContextPolicy.KeepRecentToolResultChars);
            }
            else if (softTrigger)
            {
                if (activeToolPayloadChars == 0 && activeToolResultChars == 0)
                    (activeToolResultChars, activeToolPayloadChars) = MeasureActiveToolChars(context.Messages, context.ClearedToolResultIds);

                if (candidateCleared.Count == 0)
                {
                    state.SoftClearingBackoffUntilToolResultChars = Math.Max(
                        runtime.ContextPolicy.KeepRecentToolResultChars,
                        activeToolResultChars + 1);
                    state.SoftClearingBackoffUntilToolPayloadChars = 0;
                }
                else
                {
                    state.SoftClearingBackoffUntilToolResultChars = 0;
                    state.SoftClearingBackoffUntilToolPayloadChars = activeToolPayloadChars + Math.Max(1L, minSavingsChars - reclaimableChars);
                    Log.Debug(
                        "Soft Layer-1 clearing skipped to preserve KV cache: ReclaimableChars={ReclaimableChars} < MinSavingsChars={MinSavings}; deferring until tool payload reaches {BackoffChars} chars",
                        reclaimableChars, minSavingsChars, state.SoftClearingBackoffUntilToolPayloadChars);
                }
            }

            var compactionNeeded = canCompact
                                   && !proactiveCompactionSuppressedByUserSkip
                                   && (hardTrigger || longHorizonTrigger)
                                   && (forcedByOverflow || !clearedThisPass || context.CompactionDueAfterClearing);
            if (clearedThisPass && !compactionNeeded)
                context.PostClearingMeasurePending = true;

            var compressionDebounced = false;
            if (!compactionNeeded)
            {
                // 仅清理：在下方重建请求。
            }
            else if (!forcedByOverflow && context.AutoCompactionFloorTokens > 0 && currentTokens < context.AutoCompactionFloorTokens)
            {
                compressionDebounced = true;
                Log.Debug(
                    "Tool-loop compression debounced: {Tokens} is below the re-compression floor {Floor}",
                    currentTokens, context.AutoCompactionFloorTokens);
            }
            else if (preparedForDecision != null
                     && runtime.CompressionPolicySnapshot != null
                     && _compressionPlanner != null
                     && _compressionCandidateGenerator != null
                     && _compressionValidator != null
                     && request.HasExternalCompressionCommitter)
            {
                var tempMessages = context.Messages.Select(message => new Models.ChatMessage
                {
                    Id = message.Id,
                    Role = message.Role,
                    Content = message.Content,
                    Timestamp = message.Timestamp,
                    ToolCallId = message.ToolCallId,
                    ToolCallsJson = message.ToolCallsJson,
                    ReasoningContent = message.ReasoningContent,
                    OutputAudioReferenceId = message.OutputAudioReferenceId,
                    Attachments = new System.Collections.ObjectModel.ObservableCollection<ChatAttachment>(
                        message.Attachments.Select(ConversationPersistenceHelper.CloneAttachment)),
                    IsCompressed = false
                }).ToList();

                context.CompactionDueAfterClearing = false;
                context.PostClearingMeasurePending = false;
                var runtimeState = request.GetRuntimeStateSnapshot?.Invoke();
                var planResult = _compressionPlanner.CreatePlan(new CompressionPlanRequest(
                    context.ConversationId ?? string.Empty,
                    context.Revision,
                    preparedForDecision.ContextFingerprint,
                    CompressionTriggerMode.Auto,
                    context.Summary,
                    tempMessages,
                    currentTokens,
                    runtime.ContextPolicy.SummaryMaxTokens,
                    runtime.ContextPolicy,
                    runtime.CompressionPolicySnapshot.Policy,
                    ClearedToolResultIds: context.ClearedToolResultIds,
                    RuntimeState: runtimeState));
                var materialKey = planResult.Plan == null
                    ? null
                    : ComputeCompressionMaterialKey(planResult.Plan, runtime);
                var materialAlreadyRejected = materialKey != null && state.NotCompressibleMaterials.Contains(materialKey);

                if (planResult.Plan == null)
                {
                    Log.Information("Tool-loop compression not planned: {Reason}", planResult.Reason);
                }
                else if (materialAlreadyRejected)
                {
                    Log.Debug("Tool-loop compression skipped: this material was already rejected in the current turn");
                }
                else
                {
                    CompressionGenerationResult generated;
                    // 若是反应式 ContextOverflow 自救，不被之前主动压缩已取消的 SkipCompressionToken 立即掐断。
                    var effectiveSkipToken = forcedByOverflow && state.CompressionSkippedByUserInTurn
                        ? CancellationToken.None
                        : request.SkipCompressionToken;
                    using (var compressionCts = CancellationTokenSource.CreateLinkedTokenSource(
                               cancellationToken, effectiveSkipToken))
                    {
                        try
                        {
                            generated = await _compressionCandidateGenerator.GenerateAsync(
                                planResult.Plan, compressionCts.Token, observer.OnCompressionProgress);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            compressionSkippedByUser = true;
                            state.CompressionSkippedByUserInTurn = true;
                            state.LastCompactionIteration = iteration;
                            generated = CompressionGenerationResult.NotCompressible("Compression was skipped by the user.");
                        }
                    }

                    if (compressionSkippedByUser)
                    {
                        Log.Information("Tool-loop compression skipped by the user; suppressing further proactive auto-compaction for this turn");
                        compressionOutcomeReported = true;
                        observer.OnCompressionProgress(CompressionProgress.Skipped());
                    }
                    else if (generated.Candidate == null)
                    {
                        Log.Warning("Tool-loop compression produced no candidate ({Status}): {Error}",
                            generated.Status, generated.Error);
                    }
                    else
                    {
                        var validation = _compressionValidator.Validate(planResult.Plan, generated.Candidate, cancellationToken);
                        if (validation.IsValid)
                        {
                            var transition = new CompressionTransition(
                                planResult.Plan.PlanId,
                                generated.Candidate.CandidateId,
                                context.ConversationId ?? string.Empty,
                                context.Revision,
                                planResult.Plan.BaseContextFingerprint,
                                CompressionTriggerMode.Auto,
                                planResult.Plan.CompressMessageIds,
                                context.Summary,
                                generated.Candidate.Summary,
                                generated.Candidate.CompressionModelFingerprint,
                                generated.Candidate.PromptVersion,
                                currentTokens,
                                0,
                                generated.Candidate.UsedLocalFallback,
                                generated.Candidate.SummaryTokens);
                            var commitTask = observer.OnCompressionTransitionAsync(transition, cancellationToken);
                            var commit = commitTask == null ? null : await commitTask;
                            if (commit is { IsCommitted: true })
                            {
                                context.SetSummary(transition.SummaryAfter);
                                if (!context.RemoveMessagesById(transition.MessageIds))
                                    throw new InvalidOperationException("Committed compression IDs were missing from the request context.");
                                context.Revision = commit.Revision;
                                context.ClearedToolResultIds = ToolResultClearing.Prune(
                                    context.ClearedToolResultIds, context.Messages.Select(message => message.Id));
                                context.PostCompactionMeasurePending = true;
                                context.AutoCompactionFloorTokens = 0;
                                state.LastCompactionIteration = iteration;
                                state.NextClearingFloorTokens = 0;
                                state.SoftClearingBackoffUntilToolResultChars = 0;
                                state.SoftClearingBackoffUntilToolPayloadChars = 0;
                                messages = request.RebuildMessages();
                                messages.AddRange(rebuildTail);
                                requestWasRebuilt = true;
                                state.MeasuredTokens = null;
                                observer.OnContextWarning(string.Empty);
                                compressionOutcomeReported = true;
                                observer.OnCompressionProgress(CompressionProgress.Committed(
                                    transition.MessageIds.Count,
                                    transition.PreCompressionTokens,
                                    transition.PostCompressionTokens,
                                    transition.SummaryTokens));
                                Log.Information("Tool-loop transactional compression committed; removed {Count} messages by ID", transition.MessageIds.Count);
                            }
                            else
                            {
                                Log.Warning("Tool-loop compression commit failed and request context is unchanged: {Error}", commit?.Error ?? "Compression committer is unavailable.");
                            }
                        }
                        else
                        {
                            Log.Warning("Tool-loop compression candidate validation failed without modifying state: {Error}", validation.Error);
                        }
                    }
                }

                if (materialKey != null && !materialAlreadyRejected && !requestWasRebuilt)
                    state.NotCompressibleMaterials.Add(materialKey);
            }
            else if (!state.CompressionPipelineWarningRaised)
            {
                state.CompressionPipelineWarningRaised = true;
                Log.Warning("Tool-loop compression pipeline is unavailable; the request keeps the original context");
            }

            if (compactionNeeded && !requestWasRebuilt && !compressionOutcomeReported && !compressionDebounced)
            {
                compressionOutcomeReported = true;
                observer.OnCompressionProgress(CompressionProgress.Failed());
            }

            if (compactionNeeded && !requestWasRebuilt && !state.CompressionWarningRaised && !compressionSkippedByUser && !compressionDebounced)
            {
                state.CompressionWarningRaised = true;
                var warning = Localize(
                    request,
                    "Chat.Context.CompressionUnavailable",
                    "Automatic context compression did not succeed. This reply continues with the context unchanged.");
                observer.OnContextWarning(warning);
            }

            if (clearedThisPass && !requestWasRebuilt)
            {
                messages = request.RebuildMessages();
                messages.AddRange(rebuildTail);
                requestWasRebuilt = true;
                state.MeasuredTokens = null;
                if (!compactionNeeded) observer.OnContextWarning(string.Empty);
            }
        }

        if (forcedByOverflow && !requestWasRebuilt)
        {
            return new RoundBudgetResult(messages, preparedForDecision, context.Messages.Count, 0, false, UnresolvedOverflow: true);
        }

        var prepared = !requestWasRebuilt
            ? preparedForDecision
            : request.PrepareRequest?.Invoke(messages, apiRequestId);
        var sentPrefixCount = context.Messages.Count;

        var latestAnchorTokens = context.Anchors is { Count: > 0 }
            ? Math.Max(0L, context.Anchors[^1].InputTokens + context.Anchors[^1].OutputTokens)
            : 0L;
        var outputInputBasis = state.MeasuredTokens ?? latestAnchorTokens;
        var requestOutputTokens = ClampToInt32(
            runtime.ContextPolicy.ResolveRequestOutputTokens(outputInputBasis));
        Log.Debug(
            "RequestOutputBudget RequestId={RequestId} MaxOutputTokens={MaxOutput} Reserve={Reserve} Ceiling={Ceiling} InputBasis={InputBasis}",
            apiRequestId, requestOutputTokens, runtime.ContextPolicy.OutputReserveTokens,
            runtime.ContextPolicy.MaxOutputCeilingTokens, outputInputBasis);

        return new RoundBudgetResult(messages, prepared, sentPrefixCount, requestOutputTokens, requestWasRebuilt, UnresolvedOverflow: false);
    }

    public static void ObserveUsage(
        EffectiveRequestRuntimeSnapshot runtime,
        ConversationContext context,
        SessionState state,
        PreparedChatRequest? prepared,
        int sentPrefixCount,
        TokenUsageSnapshot reportedUsage,
        long reasoningTokens,
        ProviderInputModalityUsage? inputModalityUsage,
        string apiRequestId,
        int iteration,
        IAgentLoopObserver observer)
    {
        var cached = reportedUsage.CachedInputTokens;
        Log.Information(
            "Usage {Model}: input {Input} (cached {Cached}), output {Output} (reasoning {Reasoning}), total {Total} tokens (iteration {Iteration})",
            runtime.MainModel.Model,
            reportedUsage.InputTokens, cached,
            reportedUsage.OutputTokens, reasoningTokens,
            reportedUsage.TotalTokens, iteration);

        var observedInput = reportedUsage.InputTokens;
        if (observedInput > 0)
        {
            state.MeasuredTokens = observedInput + reportedUsage.OutputTokens;
            if (prepared != null)
            {
                var anchorRecord = new ContextAnchorRecord
                {
                    PrefixMessageCount = sentPrefixCount,
                    PrefixDigest = ContextAnchorLedger.ComputePrefixDigest(context.Messages, sentPrefixCount),
                    InputTokens = observedInput,
                    CachedInputTokens = reportedUsage.CachedInputTokens,
                    OutputTokens = reportedUsage.OutputTokens,
                    ProfileKey = prepared.Identity.ModelProfileKey,
                    FixedOverheadFingerprint = prepared.Identity.FixedOverheadFingerprint,
                    Revision = context.Revision,
                    ObservedAtUtc = DateTimeOffset.UtcNow
                };
                context.Anchors = ContextAnchorLedger.Append(context.Anchors, anchorRecord);
                observer.OnAnchorObserved(anchorRecord);
            }

            if (context.PostClearingMeasurePending)
            {
                context.PostClearingMeasurePending = false;
                var hysteresisStep = ResolveClearingHysteresisStepTokens(runtime.ContextPolicy.CompressionThresholdTokens);
                state.NextClearingFloorTokens = state.MeasuredTokens.Value + hysteresisStep;
                if (state.MeasuredTokens > runtime.ContextPolicy.CompressionThresholdTokens)
                {
                    context.CompactionDueAfterClearing = true;
                    Log.Information(
                        "The first measured usage after clearing is {Measured} tokens, still above the {Threshold} threshold; the next reduction compacts",
                        state.MeasuredTokens, runtime.ContextPolicy.CompressionThresholdTokens);
                }
            }

            if (context.PostCompactionMeasurePending)
            {
                context.PostCompactionMeasurePending = false;
                var thresholdTokens = runtime.ContextPolicy.CompressionThresholdTokens;
                if (state.MeasuredTokens >= thresholdTokens)
                {
                    context.AutoCompactionFloorTokens = state.MeasuredTokens.Value + thresholdTokens / 4;
                    Log.Warning(
                        "Compression committed but the first measured usage after it is {Measured} tokens, not below the {Threshold} threshold; the next automatic compression waits until usage reaches {Floor}",
                        state.MeasuredTokens, thresholdTokens, context.AutoCompactionFloorTokens);
                }
            }
        }

        Log.Debug(
            "UsageModalities RequestId={RequestId} Text={TextTokens} Image={ImageTokens} Audio={AudioTokens}",
            apiRequestId,
            inputModalityUsage?.TextTokens,
            inputModalityUsage?.ImageTokens,
            inputModalityUsage?.AudioTokens);
    }

    internal static string ComputeCompressionMaterialKey(
        CompressionPlan plan,
        EffectiveRequestRuntimeSnapshot runtime)
    {
        var material = string.Join(
            '\u001f',
            plan.PromptVersion.ToString(),
            runtime.ExecutionPolicyIdentity.ProviderId,
            runtime.ExecutionPolicyIdentity.ExternalModelId,
            string.Join('\u001e', plan.CompressMessageIds));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static (long ActiveToolResultChars, long ActiveToolPayloadChars) MeasureActiveToolChars(
        IReadOnlyList<ContextMessage> messages,
        IReadOnlyCollection<string>? alreadyCleared)
    {
        HashSet<string>? cleared = alreadyCleared is { Count: > 0 }
            ? new HashSet<string>(alreadyCleared, StringComparer.Ordinal)
            : null;
        long resultChars = 0;
        long payloadChars = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (string.Equals(m.Role, "tool", StringComparison.Ordinal))
            {
                if (cleared != null && !string.IsNullOrEmpty(m.Id) && cleared.Contains(m.Id))
                    continue;
                var len = m.Content?.Length ?? 0;
                resultChars += len;
                payloadChars += len;
            }
            else if (string.Equals(m.Role, "assistant", StringComparison.Ordinal)
                     && !string.IsNullOrEmpty(m.ToolCallsJson)
                     && m.ToolCallsJson.Length >= ToolResultClearing.LargeArgumentFoldMinChars)
            {
                payloadChars += m.ToolCallsJson.Length;
            }
        }
        return (resultChars, payloadChars);
    }

    private static int ClampToInt32(long value)
        => value <= 0 ? 0 : value >= int.MaxValue ? int.MaxValue : (int)value;

    private static string Localize(AgentLoopRequest request, string key, string fallback)
        => request.GetLocalized?.Invoke(key, fallback) ?? fallback;
}
