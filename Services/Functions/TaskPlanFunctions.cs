using System;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// <c>update_steps</c> 工具实现：在交互式主对话的输入框上方停靠区展示与实时更新多步任务清单。
/// 纯内存 UI 进度通道，无文件系统、终端或网络副作用；对非交互路径（子代理、定时任务、侧边询问、知识库维护）硬拒绝。
/// </summary>
public sealed class TaskPlanFunctions
{
    public const string ToolName = "update_steps";

    public const string Description =
        "Displays and updates a live, docked multi-step checklist directly above the user's chat composer so the user can track progress on complex tasks. " +
        "Use ONLY when executing a genuinely multi-step task (3 to 12 distinct ordered steps such as an approved plan, multi-file refactor, or multi-stage investigation). " +
        "Skip for simple 1-2 step requests, casual chat, or pure questions—never invent filler steps. " +
        "Always send the FULL ordered list on every call (each call replaces the previous list). " +
        "Mark active step(s) 'in_progress' (multiple may be 'in_progress' during parallel work), and the rest 'pending', 'done', 'skipped', or 'failed'. " +
        "Update in the same round as the step's first tool call so it adds zero extra round latency, and mark all steps terminal ('done'/'skipped'/'failed') before your final reply. " +
        "Only available in interactive user conversations.";

    private readonly ITaskPlanService _taskPlanService;
    private readonly IConversationSessionAccessor _sessionAccessor;
    private readonly ILogger _logger;

    public TaskPlanFunctions(
        ITaskPlanService taskPlanService,
        IConversationSessionAccessor sessionAccessor,
        ILogger logger)
    {
        _taskPlanService = taskPlanService ?? throw new ArgumentNullException(nameof(taskPlanService));
        _sessionAccessor = sessionAccessor ?? throw new ArgumentNullException(nameof(sessionAccessor));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<TaskPlanFunctions>();
    }

    public Task<FunctionResult> UpdateStepsAsync(TaskStepInput[] steps, string? title = null)
    {
        var execMode = ToolApprovalContext.CurrentMode;
        var allowed = execMode == ToolApprovalContext.ExecutionMode.Interactive
            || (execMode == ToolApprovalContext.ExecutionMode.GlauxAutonomous
                && ToolApprovalContext.CurrentGlauxSource == GlauxTriggerSource.UserChat);
        if (!allowed)
        {
            _logger.Warning("update_steps rejected outside interactive mode: ExecMode={ExecMode}", execMode);
            return Task.FromResult(new FunctionResult
            {
                Success = false,
                ErrorCode = "task_plan_unavailable",
                Message = $"update_steps is only available in an interactive user conversation (current mode: {execMode}). Continue the task without calling update_steps."
            });
        }

        var conversationId = _sessionAccessor.CurrentConversationId;
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            _logger.Warning("update_steps rejected because CurrentConversationId is unavailable");
            return Task.FromResult(new FunctionResult
            {
                Success = false,
                ErrorCode = "task_plan_unavailable",
                Message = "No active conversation scope is available for update_steps."
            });
        }

        if (!TaskPlanNormalizer.TryBuildSteps(steps, title, out var normalizedTitle, out var normalizedSteps, out var error))
        {
            return Task.FromResult(FunctionResult.FailureResult(error ?? "Invalid task steps."));
        }

        var snapshot = _taskPlanService.UpdatePlan(conversationId, normalizedSteps, normalizedTitle);

        return Task.FromResult(FunctionResult.SuccessResult(
            TaskPlanNormalizer.FormatResultSummary(snapshot),
            new
            {
                total = snapshot.TotalCount,
                done = snapshot.DoneCount,
                inProgress = snapshot.InProgressCount,
                pending = snapshot.PendingCount,
                skipped = snapshot.SkippedCount,
                failed = snapshot.FailedCount,
                completed = snapshot.IsAllCompleted
            }));
    }
}
