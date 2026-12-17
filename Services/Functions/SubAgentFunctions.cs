using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.Services.Functions;

/// <summary>dispatch_subagents 工具的实现：支持同步并发等待与非阻塞后台子代理批次派发。</summary>
public class SubAgentFunctions
{
    private readonly ISubAgentOrchestrator _orchestrator;
    private readonly ILogger _logger;
    private readonly IBackgroundJobService? _backgroundJobs;
    private readonly IConversationSessionAccessor? _sessionAccessor;

    public SubAgentFunctions(
        ISubAgentOrchestrator orchestrator,
        ILogger logger,
        IBackgroundJobService? backgroundJobs = null,
        IConversationSessionAccessor? sessionAccessor = null)
    {
        _orchestrator = orchestrator;
        _logger = logger.ForContext<SubAgentFunctions>();
        _backgroundJobs = backgroundJobs;
        _sessionAccessor = sessionAccessor;
    }

    public async Task<FunctionResult> DispatchSubagentsAsync(SubAgentTaskInput[] tasks, bool background = false)
    {
        var minTasks = background ? 1 : 2;
        if (tasks == null || tasks.Length < minTasks)
        {
            return FunctionResult.FailureResult(background
                ? "dispatch_subagents requires at least 1 task when background=true."
                : "dispatch_subagents requires at least 2 independent tasks in blocking mode; complete a single task directly or pass background=true.");
        }
        if (tasks.Length > 8)
            return FunctionResult.FailureResult("dispatch_subagents accepts at most 8 tasks per batch.");
        if (tasks.Any(task => string.IsNullOrWhiteSpace(task.Title) || string.IsNullOrWhiteSpace(task.Instruction)))
            return FunctionResult.FailureResult("Every sub-agent task requires a non-empty title and instruction.");

        if (background)
        {
            if (_backgroundJobs == null)
            {
                return FunctionResult.FailureResult("Background job service is not available; omit background=true to run synchronously.");
            }

            var conversationId = _sessionAccessor?.CurrentConversationId ?? string.Empty;
            var workspaceId = _sessionAccessor?.CurrentWorkspaceId;
            var inheritedTask = ToolApprovalContext.CurrentDelegatedTask;
            var inheritedWorkspaceDir = ToolApprovalContext.CurrentWorkspaceDirectory;
            var inheritedReadOnly = ToolApprovalContext.CurrentIsReadOnlyTurn;
            var title = tasks.Length == 1
                ? $"SubAgent: {tasks[0].Title}"
                : $"SubAgents ({tasks.Length}): {string.Join(", ", tasks.Take(3).Select(t => t.Title))}";

            try
            {
                var snapshot = _backgroundJobs.StartJob(
                    conversationId,
                    BackgroundJobKind.SubAgentBatch,
                    title,
                    async (sink, jobCt) =>
                    {
                        using var convScope = _sessionAccessor?.Enter(conversationId);
                        using var wsScope = _sessionAccessor?.EnterWorkspace(workspaceId);
                        using var approvalScope = ToolApprovalContext.EnterNonInteractive(
                            title,
                            inheritedTask,
                            inheritedWorkspaceDir,
                            inheritedReadOnly);

                        var combined = await _orchestrator.DispatchBatchAsync(tasks, jobCt).ConfigureAwait(false);
                        sink.AppendOutput(combined);
                        var summary = combined.Length <= 2000 ? combined : combined[..2000] + "\n…(truncated; use manage_background_jobs status for tail)";
                        if (jobCt.IsCancellationRequested)
                        {
                            return new BackgroundJobCompletion(
                                BackgroundJobState.Cancelled,
                                "Background sub-agent batch was cancelled. Partial findings:\n" + summary);
                        }
                        var allFailed = combined.Contains("— FAILED ---", StringComparison.Ordinal)
                                        && !combined.Contains("— OK ---", StringComparison.Ordinal);
                        return new BackgroundJobCompletion(
                            allFailed ? BackgroundJobState.Failed : BackgroundJobState.Succeeded,
                            summary);
                    });

                _logger.Information("dispatch_subagents started in background: JobId={JobId}, Count={Count}", snapshot.JobId, tasks.Length);
                return FunctionResult.SuccessResult(
                    $"Started {tasks.Length} background sub-agent task(s) (jobId={snapshot.JobId}). Continue any independent work, or end your reply with no tool calls to wait reactively — you will be automatically resumed with <background_job_completed> when finished (do not poll status in a loop).",
                    new
                    {
                        jobId = snapshot.JobId,
                        status = "running",
                        count = tasks.Length,
                        tasks = tasks.Select(t => new { title = t.Title, agentType = t.AgentType }).ToArray()
                    });
            }
            catch (InvalidOperationException ex)
            {
                return FunctionResult.FailureResult(ex.Message);
            }
        }

        // 同步模式：取消令牌经 AsyncLocal 由主对话循环传入，让"停止"能终止整批子代理并保留已完成/部分结果。
        var token = ToolExecutionContext.CurrentCancellationToken;
        _logger.Information("dispatch_subagents invoked synchronously with {Count} task(s)", tasks.Length);

        var syncCombined = await _orchestrator.DispatchBatchAsync(tasks, token);
        if (token.IsCancellationRequested)
        {
            return FunctionResult.FailureResult(
                "Sub-agent batch was interrupted by user. Completed and partial progress gathered before stopping is preserved below.\n\n" + syncCombined,
                new
                {
                    partialProgress = true,
                    stopReason = "user_stopped",
                    results = syncCombined
                });
        }

        return FunctionResult.SuccessResult(syncCombined);
    }
}
