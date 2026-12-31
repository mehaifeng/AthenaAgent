#pragma warning disable OPENAI001
using Athena.UI.Models;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.AgentLoop;

/// <summary>
/// 单轮流式工具调度与执行器（完整替代流后批执行器 ToolRoundExecutor）：
/// - 在 SSE 响应流尚未完全结束时，对从 index=0 起的连续无写副作用只读调用提前派发（流式抢跑）；
/// - 遇到写操作、敏感终端命令、人机澄清通道（ask_user）或 Steer 信号立即立起写屏障，绝不跨写重排；
/// - Automatic 模式下并发调用审批模型，人工弹窗由 <see cref="OrderedApprovalPromptGate"/> 延迟至流完好后按原序串行弹出，
///   绝不用本地只读分类绕过或覆盖审批模型裁决；
/// - 若模型流截断（Length / ToolCallIncomplete / 非法 JSON）或中途断流，取消并有界排空全部只读预执行，零副作用、零过时弹窗；
/// - 所有结果一律在隐藏 assistant(tool_calls) 消息发出后按原始提交序 0..N-1 回填，并在用户中断配对修复时保留所有已完成或优雅中断返回的部分进展结果。
/// </summary>
public sealed class StreamingToolExecutor : IAsyncDisposable
{
    private static readonly TimeSpan SpeculativeDrainTimeout = TimeSpan.FromSeconds(2);

    public const int MaxVisualOutputsPerRound = 8;

    private readonly AgentLoopRequest _request;
    private readonly int _iteration;
    private readonly string? _delegatedTask;
    private readonly RepeatedToolFailureGuard _repeatedToolFailures;
    private readonly ExecutionTimelineCollector? _executionTimeline;
    private readonly IAgentLoopObserver _observer;
    private readonly bool _visualFallbackActive;
    private readonly CancellationTokenSource _speculativeCts;
    private readonly OrderedApprovalPromptGate _promptGate;
    private readonly bool _earlyDispatchEnabled;
    private readonly int _maxParallel;
    private readonly Dictionary<int, ToolCallInfo> _pendingReady = new();
    private readonly Dictionary<int, EarlySlot> _earlySlots = new();
    private readonly ConcurrentDictionary<string, FunctionResult> _finishedPreserved = new(StringComparer.Ordinal);
    private readonly List<ToolVisualOutput> _roundVisualOutputs = new();
    private int _nextExpectedEarlyIndex;
    private bool _barrierHit;
    private bool _aborted;
    private bool _disposed;

    public StreamingToolExecutor(
        AgentLoopRequest request,
        int iteration,
        string? delegatedTask,
        RepeatedToolFailureGuard repeatedToolFailures,
        ExecutionTimelineCollector? executionTimeline,
        IAgentLoopObserver observer,
        CancellationToken turnCancellationToken,
        bool visualFallbackActive = false)
    {
        _request = request;
        _iteration = iteration;
        _delegatedTask = delegatedTask;
        _repeatedToolFailures = repeatedToolFailures;
        _executionTimeline = executionTimeline;
        _observer = observer;
        _visualFallbackActive = visualFallbackActive;
        _maxParallel = Math.Max(1, request.GetMaxParallelToolCalls());
        _earlyDispatchEnabled = request.Policy.EnableStreamingEarlyDispatch
                                && request.Runtime.FunctionCallingEnabled
                                && _maxParallel > 1;
        _speculativeCts = CancellationTokenSource.CreateLinkedTokenSource(turnCancellationToken);
        _promptGate = new OrderedApprovalPromptGate(
            _maxParallel,
            startStreamReleased: !_earlyDispatchEnabled,
            shouldSkipBeforePrompt: index => index > 0 && _request.BoundaryInjector?.HasPendingSkipSignal() == true);
    }

    /// <summary>本轮已提前启动的流式只读调用数（供诊断与测试断言）。</summary>
    public int EarlyLaunchedCount => _earlySlots.Count;

    /// <summary>本工具轮是否成功调用过 <c>update_steps</c>。</summary>
    public bool CalledTaskPlanUpdate { get; private set; }

    /// <summary>本工具轮是否存在非 Steer 跳过的失败工具调用。</summary>
    public bool HadToolFailure { get; private set; }

    /// <summary>本工具轮由只读/图片工具产出的纯内存视觉载荷（最多 <see cref="MaxVisualOutputsPerRound"/> 张）。</summary>
    public IReadOnlyList<ToolVisualOutput> RoundVisualOutputs => _roundVisualOutputs;

    /// <summary>本工具轮超过单轮视觉上限而未注入的图片数量。</summary>
    public int TruncatedVisualOutputCount { get; private set; }

    /// <summary>在 SSE 流解析期间，某个工具调用参数已完整到达时调用。</summary>
    public void OnToolCallReady(int index, ToolCallInfo call, long modelSpanId)
    {
        if (!_earlyDispatchEnabled || _barrierHit || _aborted || index < _nextExpectedEarlyIndex)
        {
            return;
        }

        _pendingReady[index] = call;
        DrainConsecutiveReady(modelSpanId);
    }

    /// <summary>
    /// 针对非标准交错输出 delta 的 Chat Completions 端点：若某个已提前派发的序号后续又收到增量，
    /// 立即取消并丢弃该只读预执行槽位、拉起屏障，流结束后按最终完整参数重跑。
    /// </summary>
    public void OnToolCallDeltaAfterLaunch(int index)
    {
        _pendingReady.Remove(index);
        if (!_earlySlots.TryGetValue(index, out var slot) || slot.Invalidated)
        {
            return;
        }

        Log.Debug("Cancelling speculative read-only tool call at index {Index} ({Name}) due to subsequent interleaved argument delta",
            index, slot.FunctionName);
        _barrierHit = true;
        slot.Invalidated = true;
        slot.Cts.Cancel();
        _promptGate.EnsureSlotReleased(index);
        _executionTimeline?.End(slot.TimelineSpanId, ExecutionTimelineState.Cancelled);
    }

    /// <summary>流中断、溢出重试或参数截断时，取消并有界排空全部只读预执行，绝不弹出审批窗、不污染失败计数。</summary>
    public async Task AbortSpeculativeAsync()
    {
        if (_aborted) return;
        _aborted = true;
        _barrierHit = true;
        _pendingReady.Clear();
        _promptGate.MarkStreamAborted();
        _speculativeCts.Cancel();

        if (_earlySlots.Count == 0) return;

        var tasks = _earlySlots.Values.Select(s => s.Task).ToArray();
        try
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(SpeculativeDrainTimeout)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Speculative tool drain observed expected cancellation/error");
        }

        foreach (var slot in _earlySlots.Values)
        {
            _executionTimeline?.End(slot.TimelineSpanId, ExecutionTimelineState.Cancelled);
            slot.Cts.Dispose();
        }
        _earlySlots.Clear();
    }

    /// <summary>为本轮全部最终工具调用生成或复用 <see cref="ExecutionTimelineCollector"/> 跨度 ID。</summary>
    public long[] PrepareTimelineSpans(IReadOnlyList<ToolCallInfo> finalCalls, long completedModelSpan)
    {
        var spans = new long[finalCalls.Count];
        var declaredTools = _request.Runtime.ToolDefinitions;

        for (var i = 0; i < finalCalls.Count; i++)
        {
            var call = finalCalls[i];
            var normalizedArgs = NormalizeArgs(call.Arguments);
            if (_earlySlots.TryGetValue(i, out var slot)
                && !slot.Invalidated
                && string.Equals(slot.FunctionName, call.FunctionName, StringComparison.Ordinal)
                && string.Equals(slot.ArgsText, normalizedArgs, StringComparison.Ordinal))
            {
                slot.Id = call.Id;
                spans[i] = slot.TimelineSpanId;
                continue;
            }

            if (slot != null && !slot.Invalidated)
            {
                slot.Invalidated = true;
                slot.Cts.Cancel();
                _promptGate.EnsureSlotReleased(i);
                _executionTimeline?.End(slot.TimelineSpanId, ExecutionTimelineState.Cancelled);
            }

            var isDeclared = declaredTools.Any(t => string.Equals(t.FunctionName, call.FunctionName, StringComparison.Ordinal));
            spans[i] = _executionTimeline?.QueueOuterTool(
                call.Id,
                call.FunctionName,
                isDeclared,
                _iteration,
                parentId: completedModelSpan == 0 ? null : completedModelSpan) ?? 0;
        }

        return spans;
    }

    /// <summary>模型流完好结束且隐藏 assistant(tool_calls) 已落盘后，收集预执行结果并执行剩余批次。</summary>
    public async Task FinalizeAndExecuteAsync(
        List<OpenAI.Chat.ChatMessage> messages,
        IReadOnlyList<ToolCallInfo> toolCalls,
        long[] timelineTools,
        CancellationToken cancellationToken)
    {
        var runtime = _request.Runtime;
        var context = _request.Context;
        var policy = _request.Policy;
        var completedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var attachmentNotifications = new HashSet<string>(StringComparer.Ordinal);

        // 此时流已完整校验通过，可放行任何正在等待人工确认的 Automatic 预裁决调用（仍严格按 0..N-1 顺序弹窗）。
        _promptGate.ReleaseStreamGate();

        async Task EmitToolResultAsync(
            ToolCallInfo toolCall,
            int callIndex,
            FunctionResult result,
            bool recordObserver,
            bool skipVisualProcessing = false)
        {
            if (ToolRiskClassifier.IsUiProgressChannel(toolCall.FunctionName) && result.Success)
            {
                CalledTaskPlanUpdate = true;
            }
            else if (!result.Success && !string.Equals(result.ErrorCode, "tool_skipped_by_steer", StringComparison.Ordinal))
            {
                HadToolFailure = true;
            }

            // 工具产出本地图片视觉载荷时的路由：
            // - 若主模型已明确不支持图像（或本回合已触发降级），立即在工具结果里调用 ImageRecognition 角色生成文本观察；
            // - 否则留给 AgentLoopEngine 在本轮全部 ToolChatMessage 回填完成后，以双协议兼容的瞬态视觉消息送给主模型。
            if (!skipVisualProcessing && result.Success && result.VisualOutputs.Count > 0)
            {
                if (_visualFallbackActive)
                {
                    var describe = _request.DescribeToolImagesAsync ?? VisionFallbackHelper.DescribeToolVisualOutputsAsync;
                    var description = await describe(_request.Runtime, result.VisualOutputs, cancellationToken).ConfigureAwait(false);
                    var fallbackPayload = string.IsNullOrWhiteSpace(description)
                        ? (object)new
                        {
                            metadata = result.Data,
                            visualInspectionMode = "unavailable",
                            visualFallbackNote = "The main conversation model cannot inspect images directly, and no usable Image Recognition model description was returned. Configure a vision-capable Image recognition model or switch the main model to inspect this image."
                        }
                        : new
                        {
                            metadata = result.Data,
                            visualInspectionMode = "image_recognition_fallback",
                            visualDescription = description
                        };
                    result = FunctionResult.SuccessResult(
                        string.IsNullOrWhiteSpace(description)
                            ? "Image metadata loaded, but visual inspection is unavailable for the current model configuration."
                            : "Image inspected via configured Image Recognition fallback model.",
                        fallbackPayload,
                        result.GeneratedAttachments);
                }
                else
                {
                    foreach (var visual in result.VisualOutputs)
                    {
                        if (_roundVisualOutputs.Count < MaxVisualOutputsPerRound)
                            _roundVisualOutputs.Add(visual);
                        else
                            TruncatedVisualOutputCount++;
                    }
                }
            }

            var resultJson = result.ToJson();
            Log.Information("Tool {Name} execution completed | result preview: {Result}",
                toolCall.FunctionName,
                resultJson.Length > 500 ? resultJson[..500] + "..." : resultJson);

            if (recordObserver)
            {
                _observer.OnToolCompleted(toolCall, callIndex, result, resultJson);
            }

            if (result.GeneratedAttachments.Count > 0 && attachmentNotifications.Add(toolCall.Id))
            {
                _observer.OnMessageAdded(new Models.ChatMessage
                {
                    Role = "assistant",
                    Attachments = new ObservableCollection<ChatAttachment>(result.GeneratedAttachments),
                    Timestamp = DateTime.Now
                });
            }

            var toolResultId = Guid.NewGuid().ToString("N");
            _observer.OnMessageAdded(new Models.ChatMessage
            {
                Id = toolResultId,
                Role = "tool",
                Content = resultJson,
                ToolCallId = toolCall.Id,
                ToolName = toolCall.FunctionName,
                Timestamp = DateTime.Now
            });

            runtime.Transport!.AppendToolResult(messages, toolCall.Id, resultJson);
            if (policy.TrackContextMessages)
            {
                context.AddToolMessage(resultJson, toolCall.Id, toolResultId);
            }
            completedToolCallIds.Add(toolCall.Id);
        }

        void EmitSteerSkipped(int skipIndex)
        {
            var skippedCall = toolCalls[skipIndex];
            if (completedToolCallIds.Contains(skippedCall.Id)) return;

            _promptGate.EnsureSlotReleased(skipIndex);
            var skippedResult = FunctionResult.FailureResult(
                "Tool call skipped because the user sent a steering message mid-turn. Address the user's new instruction first.");
            skippedResult.ErrorCode = "tool_skipped_by_steer";
            var skippedJson = skippedResult.ToJson();
            var skippedResultId = Guid.NewGuid().ToString("N");

            _executionTimeline?.End(timelineTools[skipIndex], ExecutionTimelineState.NotStarted);
            _observer.OnMessageAdded(new Models.ChatMessage
            {
                Id = skippedResultId,
                Role = "tool",
                Content = skippedJson,
                ToolCallId = skippedCall.Id,
                ToolName = skippedCall.FunctionName,
                Timestamp = DateTime.Now
            });

            runtime.Transport!.AppendToolResult(messages, skippedCall.Id, skippedJson);
            if (policy.TrackContextMessages)
            {
                context.AddToolMessage(skippedJson, skippedCall.Id, skippedResultId);
            }
            completedToolCallIds.Add(skippedCall.Id);
        }

        try
        {
            // 1. 收集从 index=0 起的连续有效流式预执行槽位（按原始提交序 0, 1, 2... 写出）。
            var firstUnstarted = 0;
            while (firstUnstarted < toolCalls.Count
                   && _earlySlots.TryGetValue(firstUnstarted, out var slot)
                   && IsMatchingEarlySlot(slot, toolCalls[firstUnstarted]))
            {
                var outcome = await slot.Task;
                cancellationToken.ThrowIfCancellationRequested();

                if (outcome.Exception != null)
                {
                    ExceptionDispatchInfo.Capture(outcome.Exception).Throw();
                }

                if (outcome.SkippedBySteer)
                {
                    EmitSteerSkipped(firstUnstarted);
                    for (var rest = firstUnstarted + 1; rest < toolCalls.Count; rest++)
                    {
                        if (_earlySlots.TryGetValue(rest, out var laterSlot) && !laterSlot.Invalidated)
                        {
                            var laterOutcome = await laterSlot.Task;
                            if (laterOutcome.SkippedBySteer)
                            {
                                EmitSteerSkipped(rest);
                                continue;
                            }
                            if (laterOutcome.Exception != null)
                            {
                                ExceptionDispatchInfo.Capture(laterOutcome.Exception).Throw();
                            }
                            var laterMutated = laterOutcome.Result!.Success
                                && !ToolCallParallelism.IsReadOnlySchedulable(laterSlot.FunctionName, laterSlot.ArgsText, _request.GetSensitiveLocations());
                            _repeatedToolFailures.Record(
                                laterSlot.FunctionName,
                                laterSlot.ArgsText,
                                laterOutcome.Result!.Success,
                                laterOutcome.Result.Message,
                                laterOutcome.Result.ErrorCode,
                                mutatedEnvironment: laterMutated);
                            await EmitToolResultAsync(toolCalls[rest], rest, laterOutcome.Result!, recordObserver: true);
                        }
                        else
                        {
                            EmitSteerSkipped(rest);
                        }
                    }
                    return;
                }

                var result = outcome.Result!;
                _repeatedToolFailures.Record(
                    slot.FunctionName,
                    slot.ArgsText,
                    result.Success,
                    result.Message,
                    result.ErrorCode,
                    mutatedEnvironment: false);
                await EmitToolResultAsync(toolCalls[firstUnstarted], firstUnstarted, result, recordObserver: true);
                firstUnstarted++;
            }

            // 清理任何不在连续前缀内的残余无效/未复用槽位。
            foreach (var pair in _earlySlots.Where(p => p.Key >= firstUnstarted).ToArray())
            {
                if (!pair.Value.Invalidated)
                {
                    pair.Value.Invalidated = true;
                    pair.Value.Cts.Cancel();
                }
                _promptGate.EnsureSlotReleased(pair.Key);
            }

            // 2. 按批次执行剩余调用（沿用不跨写重排 + Automatic 并发模型裁决 + 保序弹窗）。
            if (firstUnstarted < toolCalls.Count)
            {
                var remainingCount = toolCalls.Count - firstUnstarted;
                var approvalMode = _request.GetApprovalMode();
                var sensitiveLocations = _request.GetSensitiveLocations();
                var maxParallel = Math.Max(1, _request.GetMaxParallelToolCalls());
                var batches = ToolCallParallelism.PlanBatches(
                    remainingCount,
                    maxParallel,
                    offset => ToolCallParallelism.IsParallelSafe(
                        toolCalls[firstUnstarted + offset].FunctionName,
                        toolCalls[firstUnstarted + offset].Arguments,
                        approvalMode,
                        sensitiveLocations));

                foreach (var (relStart, count) in batches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var start = firstUnstarted + relStart;

                    if (start > 0 && _request.BoundaryInjector?.HasPendingSkipSignal() == true)
                    {
                        for (var skipIndex = start; skipIndex < toolCalls.Count; skipIndex++)
                        {
                            EmitSteerSkipped(skipIndex);
                        }
                        Log.Information("Skipped remaining unstarted tool call(s) starting at index {Start} due to pending mid-turn steer", start);
                        break;
                    }

                    SlotOutcome[] outcomes;
                    if (count > 1)
                    {
                        var running = new Task<SlotOutcome>[count];
                        for (var i = 0; i < count; i++)
                        {
                            var idx = start + i;
                            var call = toolCalls[idx];
                            running[i] = RunOneSlotAsync(idx, call with { Arguments = NormalizeArgs(call.Arguments) }, timelineTools[idx], cancellationToken, isSpeculative: false);
                        }
                        outcomes = await Task.WhenAll(running);
                    }
                    else
                    {
                        var call = toolCalls[start];
                        outcomes = [await RunOneSlotAsync(start, call with { Arguments = NormalizeArgs(call.Arguments) }, timelineTools[start], cancellationToken, isSpeculative: false)];
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    for (var i = 0; i < outcomes.Length; i++)
                    {
                        var callIndex = start + i;
                        var outcome = outcomes[i];
                        if (outcome.Exception != null)
                        {
                            ExceptionDispatchInfo.Capture(outcome.Exception).Throw();
                        }

                        if (outcome.SkippedBySteer)
                        {
                            EmitSteerSkipped(callIndex);
                            continue;
                        }

                        var toolCall = toolCalls[callIndex];
                        var result = outcome.Result!;
                        if (!outcome.BlockedByFailureGuard)
                        {
                            var normalizedCallArgs = NormalizeArgs(toolCall.Arguments);
                            var mutated = result.Success
                                && !ToolCallParallelism.IsReadOnlySchedulable(toolCall.FunctionName, normalizedCallArgs, sensitiveLocations);
                            _repeatedToolFailures.Record(
                                toolCall.FunctionName,
                                normalizedCallArgs,
                                result.Success,
                                result.Message,
                                result.ErrorCode,
                                mutatedEnvironment: mutated);
                        }
                        await EmitToolResultAsync(toolCall, callIndex, result, recordObserver: true);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 中断配对修复：保证每个已入上下文的 assistant(tool_calls) 都有对应 tool 结果，
            // 并尽量保留所有已完成或优雅中断返回部分进展的真实结果（包括通过 invoke_tool 调用的延迟工具与流式预执行槽位）。
            try
            {
                var matchingEarly = new List<(ToolCallInfo Call, EarlySlot Slot)>();
                for (var i = 0; i < toolCalls.Count; i++)
                {
                    var call = toolCalls[i];
                    if (completedToolCallIds.Contains(call.Id) || _finishedPreserved.ContainsKey(call.Id)) continue;
                    if (_earlySlots.TryGetValue(i, out var earlySlot) && IsMatchingEarlySlot(earlySlot, call))
                    {
                        matchingEarly.Add((call, earlySlot));
                    }
                }

                if (matchingEarly.Count > 0)
                {
                    var pendingEarly = matchingEarly
                        .Where(item => !item.Slot.Task.IsCompleted)
                        .Select(item => item.Slot.Task)
                        .ToArray();
                    if (pendingEarly.Length > 0)
                    {
                        try
                        {
                            await Task.WhenAny(Task.WhenAll(pendingEarly), Task.Delay(SpeculativeDrainTimeout, CancellationToken.None)).ConfigureAwait(false);
                        }
                        catch (Exception drainEx)
                        {
                            Log.Debug(drainEx, "Interrupted early-slot drain observed expected cancellation/error");
                        }
                    }

                    foreach (var (call, earlySlot) in matchingEarly)
                    {
                        if (earlySlot.Task.IsCompletedSuccessfully && earlySlot.Task.Result.Result is { } earlyResult)
                        {
                            _finishedPreserved.TryAdd(call.Id, earlyResult);
                        }
                    }
                }

                foreach (var toolCall in toolCalls)
                {
                    if (completedToolCallIds.Contains(toolCall.Id)) continue;

                    var interruptedResult = _finishedPreserved.TryGetValue(toolCall.Id, out var preserved)
                        ? preserved
                        : FunctionResult.FailureResult("Tool execution was interrupted (Stop requested by user).");
                    await EmitToolResultAsync(toolCall, -1, interruptedResult, recordObserver: false, skipVisualProcessing: true);
                }
            }
            catch (Exception repairEx)
            {
                Log.Warning(repairEx, "Failed to repair an interrupted tool round; the conversation context may no longer satisfy tool_calls pairing constraints");
            }
            throw;
        }
    }

    private void DrainConsecutiveReady(long modelSpanId)
    {
        var approvalMode = _request.GetApprovalMode();
        var sensitiveLocations = _request.GetSensitiveLocations();
        var declaredTools = _request.Runtime.ToolDefinitions;

        while (!_barrierHit && !_aborted && _pendingReady.Remove(_nextExpectedEarlyIndex, out var ready))
        {
            var index = _nextExpectedEarlyIndex;
            var argsText = NormalizeArgs(ready.Arguments);

            if (_request.BoundaryInjector?.HasPendingSkipSignal() == true)
            {
                _barrierHit = true;
                break;
            }

            if (!ToolCallParallelism.IsEarlyStreamDispatchSafe(ready.FunctionName, argsText, approvalMode, sensitiveLocations, _maxParallel))
            {
                _barrierHit = true;
                break;
            }

            if (_repeatedToolFailures.ShouldBlock(ready.FunctionName, argsText))
            {
                // 留给流完好后的常规路径产生拒答标记，避免截断流误记时间线。
                _barrierHit = true;
                break;
            }

            var isDeclared = declaredTools.Any(t => string.Equals(t.FunctionName, ready.FunctionName, StringComparison.Ordinal));
            var spanId = _executionTimeline?.QueueOuterTool(
                ready.Id,
                ready.FunctionName,
                isDeclared,
                _iteration,
                parentId: modelSpanId == 0 ? null : modelSpanId) ?? 0;

            var slotCts = CancellationTokenSource.CreateLinkedTokenSource(_speculativeCts.Token);
            try
            {
                var normalizedCall = ready with { Arguments = argsText };
                Log.Debug("Early-dispatching read-only tool during stream: Index={Index}, Name={Name}", index, ready.FunctionName);
                var task = RunOneSlotAsync(index, normalizedCall, spanId, slotCts.Token, isSpeculative: true);

                _earlySlots[index] = new EarlySlot(index, ready.Id, ready.FunctionName, argsText, spanId, slotCts, task);
                slotCts = null;
                _nextExpectedEarlyIndex++;
            }
            finally
            {
                slotCts?.Dispose();
            }
        }
    }

    private async Task<SlotOutcome> RunOneSlotAsync(
        int index,
        ToolCallInfo call,
        long timelineTool,
        CancellationToken cancellationToken,
        bool isSpeculative)
    {
        var barrier = _promptGate.GetSlot(index);
        using var timelineScope = ExecutionTimelineScope.Enter(_executionTimeline, timelineTool);
        try
        {
            if (_repeatedToolFailures.ShouldBlock(call.FunctionName, call.Arguments))
            {
                barrier.MarkNoPromptNeeded();
                _executionTimeline?.RejectQueuedOuterTool(timelineTool);
                Log.Warning(
                    "Tool {Name} blocked after {Count} consecutive failures | args: {Args}",
                    call.FunctionName,
                    _repeatedToolFailures.GetBlockingFailureCount(call.FunctionName, call.Arguments),
                    call.Arguments);
                var blocked = FunctionResult.FailureResult(
                    _repeatedToolFailures.BuildBlockedMessage(call.FunctionName, call.Arguments));
                return new SlotOutcome(blocked, BlockedByFailureGuard: true, SkippedBySteer: false, Exception: null);
            }

            _executionTimeline?.StartOuterTool(timelineTool);
            _observer.OnToolStarting(call, index);
            Log.Information("Executing tool{Mode}: {Name} | args: {Args}",
                isSpeculative ? " (streaming early)" : string.Empty,
                call.FunctionName,
                call.Arguments);

            var gate = _request.GetToolGate?.Invoke(call.FunctionName);
            if (gate != null)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            FunctionResult toolResult;
            try
            {
                using var callScope = _request.EnterToolScope(new ToolScopeRequest(
                    call,
                    index,
                    _delegatedTask,
                    _executionTimeline,
                    timelineTool,
                    cancellationToken));
                using var toolCallIdScope = ToolExecutionContext.EnterToolCallId(call.Id);
                using var barrierScope = ToolApprovalContext.EnterPromptBarrier(barrier);

                var registry = _request.FunctionRegistry;
                if (registry == null)
                {
                    toolResult = FunctionResult.FailureResult("Function registry is not available.");
                }
                else if (_request.Policy.SwallowToolExceptions)
                {
                    try
                    {
                        // 统一卸载到 ThreadPool 执行，剥离调用方 SynchronizationContext（如 Avalonia UI 线程），
                        // 同时自动继承全部 AsyncLocal 作用域（审批/取消/会话/时间线）；外层 await 仍回到调用方上下文。
                        toolResult = await Task.Run(() => registry.ExecuteAsync(call.FunctionName, call.Arguments));
                    }
                    catch (ApprovalSkippedBySteerException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Tool {Name} threw an exception that was converted to a failure result", call.FunctionName);
                        toolResult = FunctionResult.FailureResult($"工具执行异常: {ex.Message}");
                    }
                }
                else
                {
                    toolResult = await Task.Run(() => registry.ExecuteAsync(call.FunctionName, call.Arguments));
                }
            }
            finally
            {
                gate?.Release();
            }

            // 任何非投机槽位只要产出了真实 FunctionResult（含已完成结果或捕获取消后返回的部分进展），
            // 在中断配对修复时一律保留，避免回退成丢失过程信息的泛化中断文案。
            if (!isSpeculative)
            {
                _finishedPreserved[call.Id] = toolResult;
            }

            _executionTimeline?.End(timelineTool, cancellationToken.IsCancellationRequested ? ExecutionTimelineState.Cancelled
                : toolResult.Success ? ExecutionTimelineState.Succeeded
                : toolResult.ErrorCode == "tool_denied" ? ExecutionTimelineState.Denied : ExecutionTimelineState.Failed);

            return new SlotOutcome(toolResult, BlockedByFailureGuard: false, SkippedBySteer: false, Exception: null);
        }
        catch (ApprovalSkippedBySteerException)
        {
            _executionTimeline?.End(timelineTool, ExecutionTimelineState.NotStarted);
            return new SlotOutcome(null, BlockedByFailureGuard: false, SkippedBySteer: true, Exception: null);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            _executionTimeline?.End(timelineTool, ExecutionTimelineState.Cancelled);
            return new SlotOutcome(null, BlockedByFailureGuard: false, SkippedBySteer: false, Exception: ex);
        }
        catch (Exception ex)
        {
            _executionTimeline?.End(timelineTool, ExecutionTimelineState.Failed);
            return new SlotOutcome(null, BlockedByFailureGuard: false, SkippedBySteer: false, Exception: ex);
        }
        finally
        {
            // 无论真实 Registry 还是测试替身，都保证释放审批排序槽位，永不阻塞后续序号。
            barrier.MarkNoPromptNeeded();
        }
    }

    private bool IsMatchingEarlySlot(EarlySlot slot, ToolCallInfo call)
        => !slot.Invalidated
           && string.Equals(slot.FunctionName, call.FunctionName, StringComparison.Ordinal)
           && string.Equals(slot.ArgsText, NormalizeArgs(call.Arguments), StringComparison.Ordinal);

    private string NormalizeArgs(string arguments)
        => _request.Policy.DefaultEmptyArgumentsToEmptyObject && string.IsNullOrEmpty(arguments)
            ? "{}"
            : arguments;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        var pendingTasks = _earlySlots.Values
            .Where(slot => !slot.Task.IsCompleted)
            .Select(slot => slot.Task)
            .ToArray();
        if (pendingTasks.Length > 0)
        {
            _speculativeCts.Cancel();
            try
            {
                await Task.WhenAny(Task.WhenAll(pendingTasks), Task.Delay(SpeculativeDrainTimeout)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "StreamingToolExecutor dispose drain caught expected cancellation");
            }
        }

        foreach (var slot in _earlySlots.Values)
        {
            slot.Cts.Dispose();
        }
        _earlySlots.Clear();
        _promptGate.Dispose();
        _speculativeCts.Dispose();
    }

    private readonly record struct SlotOutcome(
        FunctionResult? Result,
        bool BlockedByFailureGuard,
        bool SkippedBySteer,
        Exception? Exception);

    private sealed class EarlySlot(
        int index,
        string id,
        string functionName,
        string argsText,
        long timelineSpanId,
        CancellationTokenSource cts,
        Task<SlotOutcome> task)
    {
        public int Index { get; } = index;
        public string Id { get; set; } = id;
        public string FunctionName { get; } = functionName;
        public string ArgsText { get; } = argsText;
        public long TimelineSpanId { get; } = timelineSpanId;
        public CancellationTokenSource Cts { get; } = cts;
        public Task<SlotOutcome> Task { get; } = task;
        public bool Invalidated { get; set; }
    }
}
