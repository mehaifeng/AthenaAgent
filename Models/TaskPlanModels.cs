using System;
using System.Collections.Generic;
using System.Linq;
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
