using System;
using System.Collections.Generic;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.TaskPlan;

/// <summary>
/// 会话级纯内存多步任务步骤看板管理器：
/// 按 conversationId 隔离存储，线程安全，变更时发出不可变快照供 UI 投影。
/// </summary>
public sealed class TaskPlanService : ITaskPlanService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskPlanSnapshot> _plans = new(StringComparer.Ordinal);
    private readonly ILogger _logger;

    public TaskPlanService(ILogger? logger = null)
    {
        _logger = (logger ?? Log.Logger).ForContext<TaskPlanService>();
    }

    public event EventHandler<TaskPlanChangedEventArgs>? PlanChanged;

    public TaskPlanSnapshot UpdatePlan(
        string conversationId,
        IReadOnlyList<TaskStepItem> steps,
        string? title = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            throw new ArgumentException("Conversation ID is required.", nameof(conversationId));
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count < TaskPlanNormalizer.MinSteps || steps.Count > TaskPlanNormalizer.MaxSteps)
            throw new ArgumentOutOfRangeException(nameof(steps), $"Steps count must be between {TaskPlanNormalizer.MinSteps} and {TaskPlanNormalizer.MaxSteps}.");

        var key = conversationId.Trim();
        var copiedSteps = new TaskStepItem[steps.Count];
        for (int i = 0; i < steps.Count; i++)
        {
            copiedSteps[i] = steps[i] with { Index = i + 1 };
        }

        var allCompleted = true;
        for (int i = 0; i < copiedSteps.Length; i++)
        {
            if (copiedSteps[i].Status is not (TaskStepStatus.Done or TaskStepStatus.Skipped))
            {
                allCompleted = false;
                break;
            }
        }

        TaskPlanSnapshot snapshot;
        lock (_gate)
        {
            var nextVersion = _plans.TryGetValue(key, out var existing) ? existing.Version + 1 : 1;
            var effectiveTitle = !string.IsNullOrWhiteSpace(title)
                ? title.Trim()
                : (existing?.RunState == TaskPlanRunState.Active ? existing.Title : null);

            snapshot = new TaskPlanSnapshot(
                ConversationId: key,
                Title: effectiveTitle,
                Steps: copiedSteps,
                RunState: allCompleted ? TaskPlanRunState.Completed : TaskPlanRunState.Active,
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                Version: nextVersion);

            _plans[key] = snapshot;
        }

        _logger.Debug(
            "Task plan updated: ConversationId={ConversationId}, Version={Version}, Steps={Total}, Resolved={Resolved}, State={State}",
            key, snapshot.Version, snapshot.TotalCount, snapshot.ResolvedCount, snapshot.RunState);

        RaisePlanChanged(key, snapshot);
        return snapshot;
    }

    public TaskPlanSnapshot? GetPlan(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        var key = conversationId.Trim();
        lock (_gate)
        {
            return _plans.TryGetValue(key, out var snapshot) ? snapshot : null;
        }
    }

    public TaskPlanSnapshot? MarkTurnEnded(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        var key = conversationId.Trim();
        TaskPlanSnapshot? updated = null;

        lock (_gate)
        {
            if (!_plans.TryGetValue(key, out var existing))
                return null;

            var targetState = existing.IsAllCompleted
                ? TaskPlanRunState.Completed
                : TaskPlanRunState.Paused;

            if (existing.RunState == targetState)
                return existing;

            updated = existing with
            {
                RunState = targetState,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Version = existing.Version + 1
            };
            _plans[key] = updated;
        }

        _logger.Debug(
            "Task plan turn-end state transition: ConversationId={ConversationId}, State={State}",
            key, updated.RunState);
        RaisePlanChanged(key, updated);
        return updated;
    }

    public bool ClearCompletedPlan(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        var key = conversationId.Trim();

        lock (_gate)
        {
            if (!_plans.TryGetValue(key, out var existing) || existing.RunState != TaskPlanRunState.Completed)
                return false;

            _plans.Remove(key);
        }

        _logger.Debug("Cleared completed task plan for new turn: ConversationId={ConversationId}", key);
        RaisePlanChanged(key, null);
        return true;
    }

    public bool ClearPlan(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        var key = conversationId.Trim();

        lock (_gate)
        {
            if (!_plans.Remove(key))
                return false;
        }

        _logger.Debug("Task plan cleared: ConversationId={ConversationId}", key);
        RaisePlanChanged(key, null);
        return true;
    }

    private void RaisePlanChanged(string conversationId, TaskPlanSnapshot? snapshot)
    {
        try
        {
            PlanChanged?.Invoke(this, new TaskPlanChangedEventArgs(conversationId, snapshot));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "TaskPlanChanged subscriber threw for conversation {ConversationId}", conversationId);
        }
    }
}
