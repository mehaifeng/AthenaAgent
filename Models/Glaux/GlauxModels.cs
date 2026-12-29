using System;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

/// <summary>Glaux 一次行为或消息的触发来源。</summary>
public enum GlauxTriggerSource
{
    UserChat = 0,
    ProactiveExploration = 1,
    ScheduledTask = 2,
    Briefing = 3,
    SystemEvent = 4
}

/// <summary>Glaux 永续时间线上的消息类型。</summary>
public enum GlauxMessageKind
{
    User = 0,
    Assistant = 1,
    Tool = 2,
    ProactiveCard = 3,
    BriefingCard = 4,
    SystemEventCard = 5
}

/// <summary>Glaux 轻备忘与记忆条目种类。</summary>
public enum GlauxNoteKind
{
    /// <summary>一次性到点提醒。</summary>
    Reminder = 0,
    /// <summary>短期挂念 / 待办事项（可关联工作区）。</summary>
    PendingTask = 1,
    /// <summary>业务简称到工作区/项目/资源的语境映射。</summary>
    ContextMapping = 2,
    /// <summary>Glaux 记下的个人偏好或习惯条。</summary>
    Memory = 3
}

/// <summary>Glaux 回收站可还原对象种类。</summary>
public enum GlauxRecycleKind
{
    Conversation = 0,
    Workspace = 1,
    Note = 2,
    CronTask = 3
}

/// <summary>Glaux 永续对话表中的单行消息记录（O(1) 追加写，不入普通 conversations.db）。</summary>
public sealed record GlauxMessageRecord(
    long SeqId,
    string Id,
    string Role,
    GlauxMessageKind Kind,
    GlauxTriggerSource TriggerSource,
    string Content,
    string? ToolCallId,
    string? ToolCallsJson,
    string? ReasoningContent,
    string? MetadataJson,
    DateTimeOffset TimestampUtc,
    string? ChapterId,
    bool IsClearedToolResult);

/// <summary>每次上下文压缩封存的不可变冷归档章节。</summary>
public sealed record GlauxChapterRecord(
    string ChapterId,
    long StartSeqId,
    long EndSeqId,
    int MessageCount,
    DateTimeOffset CreatedAtUtc,
    string Summary,
    long PreCompressionTokens,
    string? FocusHint);

/// <summary>Glaux 随口记下的提醒、待办、语境映射或偏好记忆。</summary>
public sealed record GlauxNoteRecord(
    string Id,
    GlauxNoteKind Kind,
    string Content,
    string? WorkspaceId,
    DateTimeOffset? DueAtUtc,
    string Source,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    bool IsFired);

/// <summary>Glaux 全量操作账本条目。</summary>
public sealed record GlauxAuditEntry(
    string Id,
    long SeqId,
    DateTimeOffset TimestampUtc,
    GlauxTriggerSource TriggerSource,
    string ActionType,
    string? ToolName,
    string? TargetType,
    string? TargetId,
    string Summary,
    string? ArgumentsPreview,
    string? ResultSummary,
    bool Succeeded,
    long DurationMs,
    string? RecycleBinId,
    bool IsUndone);

/// <summary>Glaux 可逆回收站条目（默认保留 30 天，可配置）。</summary>
public sealed record GlauxRecycleItem(
    string Id,
    GlauxRecycleKind Kind,
    string OriginalId,
    string DisplayTitle,
    string? WorkspaceId,
    GlauxTriggerSource DeletedBySource,
    string Reason,
    string PayloadJson,
    string? AuxiliaryPayloadPath,
    DateTimeOffset DeletedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RestoredAtUtc);

/// <summary>后台自主静默探索的每日次数与 Token 用量统计。</summary>
public sealed record GlauxDailyBudgetUsage(
    string DateKey,
    int AutonomousRuns,
    long AutonomousTokens,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Glaux 混合回忆切片（原始消息区间指针 + 向量/BM25 检索文本）。</summary>
public sealed record GlauxMemoryChunk(
    string ChunkId,
    long StartSeqId,
    long EndSeqId,
    string? ChapterId,
    string? WorkspaceId,
    GlauxTriggerSource TriggerSource,
    DateTimeOffset TimestampUtc,
    string ContentText,
    string CjkTokens,
    float[]? Embedding);

/// <summary>Glaux 历史回忆命中条目。</summary>
public sealed record GlauxMemoryRecallHit(
    string ChunkId,
    long StartSeqId,
    long EndSeqId,
    string? ChapterId,
    string? WorkspaceId,
    GlauxTriggerSource TriggerSource,
    DateTimeOffset TimestampUtc,
    string Snippet,
    double Score,
    string RetrievalMode);

/// <summary>
/// 会话级 Glaux 操作标记（挂在 <see cref="ConversationHistoryItem"/> 而非 <see cref="ChatMessage"/>，
/// 不触碰 Rule-2 消息持久化白名单）。
/// </summary>
public sealed class GlauxConversationMetadata
{
    public bool OperatedByGlaux { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FirstOperatedAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastOperatedAtUtc { get; set; }

    /// <summary>最近一次操作类型，如 created / continued / adopted / inspected。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastOperationKind { get; set; }

    /// <summary>最近一次由 Glaux 操作的简要说明（供侧栏悬停提示展示）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastOperationNote { get; set; }
}
