#pragma warning disable OPENAI001
using Athena.UI.Models;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.AgentLoop;

/// <summary>
/// 单轮工具批次执行器：统一承载重复失败熔断、连续只读批并发、跨代理可选写闸、
/// 步边界 Steer 跳过、ExecutionTimeline 打点与中断配对修复。
/// （Phase 2 将在此基础上扩展流式抢跑与 Automatic 并发审批。）
/// </summary>
public sealed class ToolRoundExecutor
{
    public async Task ExecuteRoundAsync(
        AgentLoopRequest request,
        List<OpenAI.Chat.ChatMessage> messages,
        IReadOnlyList<ToolCallInfo> toolCalls,
        long[] timelineTools,
        string? delegatedTask,
        RepeatedToolFailureGuard repeatedToolFailures,
        ExecutionTimelineCollector? executionTimeline,
        IAgentLoopObserver observer,
        CancellationToken cancellationToken)
    {
        var runtime = request.Runtime;
        var context = request.Context;
        var policy = request.Policy;
        var completedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var finishedPreserved = new ConcurrentDictionary<string, FunctionResult>(StringComparer.Ordinal);
        var attachmentNotifications = new HashSet<string>(StringComparer.Ordinal);

        async Task<FunctionResult> RunOneAsync(ToolCallInfo call, int index)
        {
            var timelineTool = timelineTools[index];
            var argsText = policy.DefaultEmptyArgumentsToEmptyObject && string.IsNullOrEmpty(call.Arguments)
                ? "{}"
                : call.Arguments;

            using var timelineScope = ExecutionTimelineScope.Enter(executionTimeline, timelineTool);
            try
            {
                if (repeatedToolFailures.ShouldBlock(call.FunctionName, argsText))
                {
                    executionTimeline?.RejectQueuedOuterTool(timelineTool);
                    Log.Warning(
                        "Tool {Name} blocked after {Count} identical consecutive failures | args: {Args}",
                        call.FunctionName,
                        repeatedToolFailures.FailureCount(call.FunctionName, argsText),
                        argsText);
                    return FunctionResult.FailureResult(
                        repeatedToolFailures.BuildBlockedMessage(call.FunctionName, argsText));
                }

                executionTimeline?.StartOuterTool(timelineTool);
                observer.OnToolStarting(call with { Arguments = argsText }, index);
                Log.Information("Executing tool: {Name} | args: {Args}", call.FunctionName, argsText);

                var gate = request.GetToolGate?.Invoke(call.FunctionName);
                if (gate != null)
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                FunctionResult toolResult;
                try
                {
                    using var callScope = request.EnterToolScope(new ToolScopeRequest(
                        call with { Arguments = argsText },
                        index,
                        delegatedTask,
                        executionTimeline,
                        timelineTool,
                        cancellationToken));

                    if (request.FunctionRegistry == null)
                    {
                        toolResult = FunctionResult.FailureResult("Function registry is not available.");
                    }
                    else if (policy.SwallowToolExceptions)
                    {
                        try
                        {
                            toolResult = await request.FunctionRegistry.ExecuteAsync(call.FunctionName, argsText);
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
                        toolResult = await request.FunctionRegistry.ExecuteAsync(call.FunctionName, argsText);
                    }
                }
                finally
                {
                    gate?.Release();
                }

                repeatedToolFailures.Record(call.FunctionName, argsText, toolResult.Success, toolResult.Message);

                if (request.PreserveFinishedResultOnInterrupt?.Invoke(call.FunctionName) == true)
                {
                    finishedPreserved[call.Id] = toolResult;
                }

                executionTimeline?.End(timelineTool, cancellationToken.IsCancellationRequested ? ExecutionTimelineState.Cancelled
                    : toolResult.Success ? ExecutionTimelineState.Succeeded
                    : toolResult.ErrorCode == "tool_denied" ? ExecutionTimelineState.Denied : ExecutionTimelineState.Failed);

                return toolResult;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                executionTimeline?.End(timelineTool, ExecutionTimelineState.Cancelled);
                throw;
            }
            catch
            {
                executionTimeline?.End(timelineTool, ExecutionTimelineState.Failed);
                throw;
            }
        }

        try
        {
            var approvalMode = request.GetApprovalMode();
            var sensitiveLocations = request.GetSensitiveLocations();
            var maxParallel = Math.Max(1, request.GetMaxParallelToolCalls());
            var batches = ToolCallParallelism.PlanBatches(
                toolCalls.Count,
                maxParallel,
                i => ToolCallParallelism.IsParallelSafe(toolCalls[i].FunctionName, toolCalls[i].Arguments, approvalMode, sensitiveLocations));

            foreach (var (start, count) in batches)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (start > 0 && request.BoundaryInjector?.HasPendingSkipSignal() == true)
                {
                    for (int skipIndex = start; skipIndex < toolCalls.Count; skipIndex++)
                    {
                        var skippedCall = toolCalls[skipIndex];
                        if (completedToolCallIds.Contains(skippedCall.Id)) continue;

                        var skippedResult = FunctionResult.FailureResult(
                            "Tool call skipped because the user sent a steering message mid-turn. Address the user's new instruction first.");
                        skippedResult.ErrorCode = "tool_skipped_by_steer";
                        var skippedJson = skippedResult.ToJson();
                        var skippedResultId = Guid.NewGuid().ToString("N");

                        executionTimeline?.End(timelineTools[skipIndex], ExecutionTimelineState.NotStarted);
                        observer.OnMessageAdded(new Models.ChatMessage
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

                    Log.Information("Skipped remaining unstarted tool call(s) starting at index {Start} due to pending mid-turn steer", start);
                    break;
                }

                List<FunctionResult> batchResults;
                if (count > 1)
                {
                    var running = new List<Task<FunctionResult>>(count);
                    for (int i = start; i < start + count; i++) running.Add(RunOneAsync(toolCalls[i], i));
                    batchResults = (await Task.WhenAll(running)).ToList();
                }
                else
                {
                    batchResults = [await RunOneAsync(toolCalls[start], start)];
                }

                cancellationToken.ThrowIfCancellationRequested();

                for (int i = 0; i < batchResults.Count; i++)
                {
                    var callIndex = start + i;
                    var toolCall = toolCalls[callIndex];
                    var result = batchResults[i];
                    var resultJson = result.ToJson();

                    Log.Information("Tool {Name} execution completed | result preview: {Result}",
                        toolCall.FunctionName,
                        resultJson.Length > 500 ? resultJson[..500] + "..." : resultJson);

                    observer.OnToolCompleted(toolCall, callIndex, result, resultJson);

                    if (result.GeneratedAttachments.Count > 0 && attachmentNotifications.Add(toolCall.Id))
                    {
                        observer.OnMessageAdded(new Models.ChatMessage
                        {
                            Role = "assistant",
                            Attachments = new ObservableCollection<ChatAttachment>(result.GeneratedAttachments),
                            Timestamp = DateTime.Now
                        });
                    }

                    var toolResultId = Guid.NewGuid().ToString("N");
                    observer.OnMessageAdded(new Models.ChatMessage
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
            }
        }
        catch (Exception)
        {
            // 中断配对修复：保证每个已入上下文的 assistant tool_call 都有对应的 tool 结果。
            try
            {
                foreach (var toolCall in toolCalls)
                {
                    if (completedToolCallIds.Contains(toolCall.Id)) continue;

                    var interruptedResult = finishedPreserved.TryGetValue(toolCall.Id, out var preserved)
                        ? preserved
                        : FunctionResult.FailureResult("Tool execution was interrupted (Stop requested by user).");
                    var interruptedJson = interruptedResult.ToJson();

                    if (interruptedResult.GeneratedAttachments.Count > 0 && attachmentNotifications.Add(toolCall.Id))
                    {
                        observer.OnMessageAdded(new Models.ChatMessage
                        {
                            Role = "assistant",
                            Attachments = new ObservableCollection<ChatAttachment>(interruptedResult.GeneratedAttachments),
                            Timestamp = DateTime.Now
                        });
                    }

                    var toolResultId = Guid.NewGuid().ToString("N");
                    observer.OnMessageAdded(new Models.ChatMessage
                    {
                        Id = toolResultId,
                        Role = "tool",
                        Content = interruptedJson,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.FunctionName,
                        Timestamp = DateTime.Now
                    });

                    runtime.Transport!.AppendToolResult(messages, toolCall.Id, interruptedJson);
                    if (policy.TrackContextMessages)
                    {
                        context.AddToolMessage(interruptedJson, toolCall.Id, toolResultId);
                    }
                }
            }
            catch (Exception repairEx)
            {
                Log.Warning(repairEx, "Failed to repair an interrupted tool round; the conversation context may no longer satisfy tool_calls pairing constraints");
            }
            throw;
        }
    }
}
