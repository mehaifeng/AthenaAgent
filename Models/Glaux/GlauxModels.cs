using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

/// <summary>Glaux 一次行为或消息的触发来源。</summary>
public enum GlauxTriggerSource
{
    UserChat = 0,
    ProactiveExploration = 1,
    ScheduledTask = 2,
    SystemEvent = 4
}

/// <summary>Glaux 永续时间线上的消息类型。</summary>
public enum GlauxMessageKind
{
    User = 0,
    Assistant = 1,
    Tool = 2,
    ProactiveCard = 3,
    SystemEventCard = 5
}

/// <summary>Glaux 轻备忘与记忆条目种类（供 LLM 自主维护用户偏好、提醒与业务映射）。</summary>
public enum GlauxNoteKind
{
    /// <summary>一次性到点提醒。</summary>
    Reminder = 0,
    /// <summary>短期挂念 / 待办事项（可关联工作区）。</summary>
    PendingTask = 1,
    /// <summary>业务简称到工作区/项目/资源的语境映射。</summary>
    ContextMapping = 2,
    /// <summary>Glaux 记下的个人偏好、作息约定或习惯条。</summary>
    Memory = 3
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

/// <summary>Glaux 后台操作记录条目（仅供内部习惯识别与排查，不暴露回收站概念）。</summary>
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
    long DurationMs);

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

    /// <summary>由 Glaux 发起/续跑时写入的用户侧消息 ID 列表（用于恢复「Glaux」角色气泡，不触碰 Rule-2 ChatMessage 白名单）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DispatchedMessageIds { get; set; }

    public GlauxConversationMetadata Clone(IEnumerable<string>? survivingMessageIds = null)
    {
        List<string>? ids = null;
        if (DispatchedMessageIds is { Count: > 0 })
        {
            if (survivingMessageIds == null)
            {
                ids = new List<string>(DispatchedMessageIds);
            }
            else
            {
                var allowed = survivingMessageIds as HashSet<string>
                              ?? new HashSet<string>(survivingMessageIds, StringComparer.Ordinal);
                var filtered = DispatchedMessageIds.Where(allowed.Contains).Distinct(StringComparer.Ordinal).ToList();
                if (filtered.Count > 0) ids = filtered;
            }
        }

        return new GlauxConversationMetadata
        {
            OperatedByGlaux = OperatedByGlaux,
            FirstOperatedAtUtc = FirstOperatedAtUtc,
            LastOperatedAtUtc = LastOperatedAtUtc,
            LastOperationKind = LastOperationKind,
            LastOperationNote = LastOperationNote,
            DispatchedMessageIds = ids
        };
    }
}

/// <summary>
/// Glaux 消息 <see cref="GlauxMessageRecord.MetadataJson"/> 附件元数据编解码辅助，
/// 复用 <see cref="ChatAttachment"/> 持久化结构而不引入额外表结构变更。
/// </summary>
public static class GlauxMessageMetadata
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string? SerializeAttachments(IReadOnlyList<ChatAttachment>? attachments)
    {
        if (attachments == null || attachments.Count == 0) return null;
        return JsonSerializer.Serialize(
            new Payload { Attachments = attachments.ToList() },
            JsonOptions);
    }

    public static List<ChatAttachment> ParseAttachments(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return [];
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(metadataJson, JsonOptions);
            if (payload?.Attachments is { Count: > 0 } items)
            {
                return items;
            }
        }
        catch
        {
            // 非附件结构的元信息（如主动卡片自定义键）直接跳过。
        }
        return [];
    }

    private sealed class Payload
    {
        public List<ChatAttachment>? Attachments { get; set; }
    }
}
