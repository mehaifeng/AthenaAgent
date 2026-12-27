using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

/// <summary>单个任务步骤的生命周期状态。</summary>
public enum TaskStepStatus
{
    Pending,
    InProgress,
    Done,
    Skipped,
    Failed
}

/// <summary>会话级多步任务看板的整体运行态（纯内存，不落盘）。</summary>
public enum TaskPlanRunState
{
    Active,
    Paused,
    Completed
}

/// <summary><c>update_steps</c> 工具入参中的单个步骤项。</summary>
public sealed class TaskStepInput
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    // 兼容模型偶发输出 snake_case / 别名字段（如 note / description）。
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    internal string? ResolveDetail()
    {
        if (!string.IsNullOrWhiteSpace(Detail)) return Detail;
        if (ExtensionData == null) return null;
        foreach (var (key, value) in ExtensionData)
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            var canonical = key.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            if (canonical is "detail" or "note" or "notes" or "summary" or "description")
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        return null;
    }
}

/// <summary>归一化后的不可变步骤条目（1-based 序号）。</summary>
public sealed record TaskStepItem(
    int Index,
    string Title,
    TaskStepStatus Status,
    string? Detail);

/// <summary>会话级不可变步骤看板快照。</summary>
public sealed record TaskPlanSnapshot(
    string ConversationId,
    string? Title,
    IReadOnlyList<TaskStepItem> Steps,
    TaskPlanRunState RunState,
    DateTimeOffset UpdatedAtUtc,
    int Version)
{
    public int TotalCount => Steps.Count;
    public int DoneCount => Steps.Count(s => s.Status == TaskStepStatus.Done);
    public int SkippedCount => Steps.Count(s => s.Status == TaskStepStatus.Skipped);
    public int InProgressCount => Steps.Count(s => s.Status == TaskStepStatus.InProgress);
    public int FailedCount => Steps.Count(s => s.Status == TaskStepStatus.Failed);
    public int PendingCount => Steps.Count(s => s.Status == TaskStepStatus.Pending);

    /// <summary>已收尾计数（已完成 + 已跳过），用于进度条与计数显示。</summary>
    public int ResolvedCount => DoneCount + SkippedCount;

    public bool IsAllCompleted => Steps.Count > 0
        && Steps.All(s => s.Status is TaskStepStatus.Done or TaskStepStatus.Skipped);

    public bool HasFailed => FailedCount > 0;

    public TaskStepItem? ActiveStep => Steps.FirstOrDefault(s => s.Status == TaskStepStatus.InProgress);

    public TaskStepItem? FirstFailedStep => Steps.FirstOrDefault(s => s.Status == TaskStepStatus.Failed);

    public TaskStepItem? FirstPendingStep => Steps.FirstOrDefault(s => s.Status == TaskStepStatus.Pending);
}

/// <summary>步骤看板状态变更事件参数（服务层零 UI 类型依赖）。</summary>
public sealed class TaskPlanChangedEventArgs(string conversationId, TaskPlanSnapshot? snapshot) : EventArgs
{
    public string ConversationId { get; } = conversationId;
    public TaskPlanSnapshot? Snapshot { get; } = snapshot;
}

/// <summary>
/// <c>update_steps</c> 入参校验、文本归一化与摘要格式化（无 UI 依赖）。
/// </summary>
public static class TaskPlanNormalizer
{
    public const int MinSteps = 1;
    public const int MaxSteps = 12;
    public const int MaxTitleLength = 60;
    public const int MaxStepTitleLength = 80;
    public const int MaxStepDetailLength = 160;

    public static bool TryParseStatus(string? raw, out TaskStepStatus status)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            status = default;
            return false;
        }

        switch (raw.Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant())
        {
            case "pending":
            case "todo":
                status = TaskStepStatus.Pending;
                return true;
            case "in_progress":
            case "inprogress":
            case "running":
            case "active":
                status = TaskStepStatus.InProgress;
                return true;
            case "done":
            case "completed":
            case "complete":
                status = TaskStepStatus.Done;
                return true;
            case "skipped":
            case "skip":
                status = TaskStepStatus.Skipped;
                return true;
            case "failed":
            case "error":
                status = TaskStepStatus.Failed;
                return true;
            default:
                status = default;
                return false;
        }
    }

    public static bool TryBuildSteps(
        TaskStepInput[]? rawSteps,
        string? rawTitle,
        out string? normalizedTitle,
        out IReadOnlyList<TaskStepItem> normalizedSteps,
        out string? error)
    {
        normalizedTitle = null;
        normalizedSteps = [];
        error = null;

        if (rawSteps == null || rawSteps.Length < MinSteps || rawSteps.Length > MaxSteps)
        {
            error = $"update_steps requires between {MinSteps} and {MaxSteps} steps.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            var title = CollapseWhitespace(rawTitle);
            if (title.Length > MaxTitleLength)
            {
                error = $"title must contain at most {MaxTitleLength} characters.";
                return false;
            }
            normalizedTitle = title;
        }

        var list = new List<TaskStepItem>(rawSteps.Length);
        for (int i = 0; i < rawSteps.Length; i++)
        {
            var item = rawSteps[i];
            if (item == null)
            {
                error = $"Step #{i + 1} cannot be null.";
                return false;
            }

            var stepTitle = CollapseWhitespace(item.Title ?? string.Empty);
            if (stepTitle.Length == 0)
            {
                error = $"Step #{i + 1} must have a non-empty title.";
                return false;
            }
            if (stepTitle.Length > MaxStepTitleLength)
            {
                error = $"Step #{i + 1} title must contain at most {MaxStepTitleLength} characters.";
                return false;
            }

            if (!TryParseStatus(item.Status, out var status))
            {
                error = $"Step #{i + 1} has invalid status '{item.Status}'. Expected one of: pending, in_progress, done, skipped, failed.";
                return false;
            }

            string? detail = null;
            var rawDetail = item.ResolveDetail();
            if (!string.IsNullOrWhiteSpace(rawDetail))
            {
                detail = CollapseWhitespace(rawDetail);
                if (detail.Length > MaxStepDetailLength)
                {
                    detail = detail[..(MaxStepDetailLength - 1)].TrimEnd() + "…";
                }
            }

            list.Add(new TaskStepItem(i + 1, stepTitle, status, detail));
        }

        normalizedSteps = list;
        return true;
    }

    public static string FormatResultSummary(TaskPlanSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.IsAllCompleted)
        {
            return $"Task plan completed ({snapshot.ResolvedCount}/{snapshot.TotalCount} steps).";
        }
        if (snapshot.ActiveStep is { } active)
        {
            return $"Task plan updated ({snapshot.ResolvedCount}/{snapshot.TotalCount} done; in progress: #{active.Index} {active.Title}).";
        }
        if (snapshot.FirstFailedStep is { } failed)
        {
            return $"Task plan updated ({snapshot.ResolvedCount}/{snapshot.TotalCount} done; failed: #{failed.Index} {failed.Title}).";
        }
        return $"Task plan updated ({snapshot.ResolvedCount}/{snapshot.TotalCount} done of {snapshot.TotalCount} steps).";
    }

    private static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var span = text.AsSpan().Trim();
        var buffer = new char[span.Length];
        int write = 0;
        bool prevSpace = false;
        for (int i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    buffer[write++] = ' ';
                    prevSpace = true;
                }
            }
            else
            {
                buffer[write++] = ch;
                prevSpace = false;
            }
        }
        return new string(buffer, 0, write);
    }
}

/// <summary>
/// 多步任务看板的上下文状态格式化与指纹计算（零 UI 依赖）：
/// 分别服务于跨回合尾部附录（<c>&lt;task_plan_state&gt;</c>）、压缩附录（<c>[runtime_state]</c>）与回合内防漂移提醒（<c>&lt;task_plan_reminder&gt;</c>）。
/// </summary>
public static class TaskPlanContextFormatter
{
    public const int MidTurnDriftReminderRounds = 3;

    public static string ComputeDigest(TaskPlanSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.TotalCount == 0)
            return string.Empty;

        var sb = new StringBuilder(256);
        sb.Append(snapshot.RunState).Append('|').Append(snapshot.Title ?? string.Empty).Append('\n');
        foreach (var step in snapshot.Steps)
        {
            sb.Append(step.Index).Append('|')
              .Append(step.Status).Append('|')
              .Append(step.Title).Append('|')
              .Append(step.Detail ?? string.Empty).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>构造附着在用户消息尾部的跨回合状态文本；既无当前看板也无已投递历史时返回 null。</summary>
    public static string? FormatWireState(TaskPlanSnapshot? snapshot, bool hadPreviouslyDeliveredPlan)
    {
        if (snapshot is null || snapshot.TotalCount == 0)
        {
            return hadPreviouslyDeliveredPlan
                ? "The docked task plan was cleared or dismissed by the user (no active plan on screen)."
                : null;
        }

        var sb = new StringBuilder(320);
        var stateLabel = snapshot.RunState switch
        {
            TaskPlanRunState.Completed => "completed",
            TaskPlanRunState.Paused => "paused",
            _ => "active"
        };
        sb.Append($"Current docked task plan visible to the user (state={stateLabel}, {snapshot.ResolvedCount}/{snapshot.TotalCount} done):");
        if (!string.IsNullOrWhiteSpace(snapshot.Title))
        {
            sb.Append('\n').Append("Title: ").Append(snapshot.Title);
        }

        AppendStepsList(sb, snapshot.Steps);
        sb.Append("\nKeep this checklist synchronized with `update_steps` whenever a step progresses, fails/blocks, or finishes.");
        return sb.ToString();
    }

    /// <summary>
    /// 构造写入压缩附录 <c>[runtime_state]</c> 的紧凑条目（固定 2 行：总览 + 全部步骤汇总），
    /// 确保满 12 步任务在 <see cref="Athena.UI.Services.Context.CompressionAppendix.MaxRuntimeStateEntries"/> 上限内也不被截断。
    /// </summary>
    public static IReadOnlyList<string> FormatRuntimeStateEntries(TaskPlanSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.TotalCount == 0)
            return [];

        var header = $"task_plan: state={snapshot.RunState} | progress={snapshot.ResolvedCount}/{snapshot.TotalCount}";
        if (!string.IsNullOrWhiteSpace(snapshot.Title))
            header += $" | title={SanitizeSingleLine(snapshot.Title, 60)}";

        var stepParts = new List<string>(snapshot.TotalCount);
        foreach (var step in snapshot.Steps)
        {
            var item = $"{step.Index}:[{FormatStatusToken(step.Status)}] {SanitizeSingleLine(step.Title, 60)}";
            if (!string.IsNullOrWhiteSpace(step.Detail))
                item += $" ({SanitizeSingleLine(step.Detail, 60)})";
            stepParts.Add(item);
        }

        return [header, "task_plan_steps: " + string.Join("; ", stepParts)];
    }

    /// <summary>构造单回合多轮工具调用后的尾部防漂移提醒（不修改历史消息、不写入归档）。</summary>
    public static string FormatMidTurnReminder(
        TaskPlanSnapshot snapshot,
        bool hadToolFailure,
        int roundsSinceLastPlanUpdate)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sb = new StringBuilder(320);
        sb.AppendLine("<task_plan_reminder>");
        sb.Append($"Live docked task plan on screen ({snapshot.ResolvedCount}/{snapshot.TotalCount} done, state={snapshot.RunState.ToString().ToLowerInvariant()}):");
        if (!string.IsNullOrWhiteSpace(snapshot.Title))
        {
            sb.Append(" [").Append(snapshot.Title).Append(']');
        }

        AppendStepsList(sb, snapshot.Steps);
        sb.Append('\n');
        sb.Append(hadToolFailure
            ? "Note: A tool call failed in the preceding round. If the current step is blocked, failed, or needs re-planning, update the checklist via `update_steps`."
            : $"Note: {roundsSinceLastPlanUpdate} tool rounds have elapsed since the last `update_steps` update. Call `update_steps` if progress has moved forward or before finishing.");
        sb.Append("\n</task_plan_reminder>");
        return sb.ToString();
    }

    private static void AppendStepsList(StringBuilder sb, IReadOnlyList<TaskStepItem> steps)
    {
        foreach (var step in steps)
        {
            sb.Append('\n')
              .Append(step.Index).Append(". [")
              .Append(FormatStatusToken(step.Status)).Append("] ")
              .Append(step.Title);
            if (!string.IsNullOrWhiteSpace(step.Detail))
            {
                sb.Append(" — ").Append(step.Detail);
            }
        }
    }

    private static string FormatStatusToken(TaskStepStatus status) => status switch
    {
        TaskStepStatus.InProgress => "in_progress",
        TaskStepStatus.Done => "done",
        TaskStepStatus.Skipped => "skipped",
        TaskStepStatus.Failed => "failed",
        _ => "pending"
    };

    private static string SanitizeSingleLine(string text, int maxLen)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxLen ? single : single[..(maxLen - 1)].TrimEnd() + "…";
    }
}
