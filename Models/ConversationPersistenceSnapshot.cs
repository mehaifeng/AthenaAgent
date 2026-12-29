using System;
using System.Collections.Generic;

namespace Athena.UI.Models;

/// <summary>
/// 会话持久化的统一不可变投影。所有保存路径必须从同一次捕获中取得消息、摘要、
/// 压缩记录、Fork 身份和 Revision，避免分别挑字段形成半状态。
/// </summary>
public class ConversationPersistenceSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string ConversationId { get; set; } = Guid.NewGuid().ToString("N");

    public string? HistoryId { get; set; }

    public long Revision { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>标题来自用户显式命名；落盘后决定恢复会话时是否禁用静默标题生成。</summary>
    public bool TitleIsUserDefined { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public string? ContextSummary { get; set; }

    public string? OrphanedLegacySummary { get; set; }

    public List<CompressionCheckpointRecord> CompressionHistory { get; set; } = new();

    /// <summary>供应商回报的真实用量锚点；回溯/分支/重开会话时据此复用精确测量。</summary>
    public List<ContextAnchorRecord> Anchors { get; set; } = new();

    /// <summary>
    /// 自动压缩的防抖状态。压缩/清理刚提交、还在等第一次实测的那段时间里，这几个值决定下一轮
    /// 要不要再压一次；丢了它们，重启后第一次超阈值会在没有门槛的情况下立刻再压一轮，白烧一次调用。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long AutoCompactionFloorTokens { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PostCompactionMeasurePending { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PostClearingMeasurePending { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactionDueAfterClearing { get; set; }

    /// <summary>
    /// 已被「工具结果清理」换成占位说明的工具消息 ID（只增不减）。它是会话状态而不是消息字段，
    /// 所以不放在 <c>ChatMessage</c> 上、也就不碰消息持久化白名单；null 表示从未清理过。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ClearedToolResultIds { get; set; }

    /// <summary>
    /// 绑定在目标 user 消息 ID 上的不可变请求侧附录（/plan 等模式指令、$skill 引导、workspace.md 增量、@引用与 MCP 块）。
    /// 会话级状态，不进 <c>ChatMessage</c> 字段白名单；null 表示无附录，落盘时整字段省掉。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? TurnWireAppendices { get; set; }

    /// <summary>
    /// 会话级固定的工作区知识基线与最近投递哈希；null 表示尚未固定或未绑定工作区，落盘时整字段省掉。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SessionWorkspaceKnowledgeState? WorkspaceKnowledgeState { get; set; }

    /// <summary>会话所属模式（不可变）；null 仅用于兼容老快照反序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppMode? SessionMode { get; set; }

    /// <summary>会话级动态追加的上下文挂载集合；为空时不写出。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<SessionContextMount>? MountedContexts { get; set; }

    /// <summary>漫游模式锁定的个人画像基线（UserProfile.md）；null 时不写出。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SessionUserProfileState? UserProfileState { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LastDeliveredMountDigest { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LastDeliveredRuntimeStateDigest { get; set; }

    /// <summary>
    /// 上次的用量显示状态（供应商回报的 usage）；重启后打开会话直接显示它。会话状态，不进 <c>ChatMessage</c>；
    /// null 表示从未收到过 usage，整个字段不写出。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ConversationUsageRecord? Usage { get; set; }

    public string? ForkedFromConversationId { get; set; }

    public string? ForkedFromHistoryId { get; set; }

    public string? ForkedAtMessageId { get; set; }

    /// <summary>创建本会话的 cron 任务 ID（仅定时触发的会话携带；null 表示普通会话）。</summary>
    public string? CreatedByCronTaskId { get; set; }

    /// <summary>对应的那一次 cron 运行 ID，用于从任务运行记录跳回这个会话。</summary>
    public string? CronTaskRunId { get; set; }

    /// <summary>该次 cron 触发的计划时刻（UTC）。手动运行为 null。</summary>
    public DateTimeOffset? ScheduledFiredAt { get; set; }

    public List<ChatMessage> Messages { get; set; } = new();

    public ImageGenerationSessionSnapshot? ImageSession { get; set; }

    public string? WorkspaceId { get; set; }

    public string Draft { get; set; } = string.Empty;

    public bool IsPinned { get; set; }

    public string RuntimeStatus { get; set; } = "idle";

    /// <summary>Glaux 操作标记（会话级元数据，不进 ChatMessage 白名单）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GlauxConversationMetadata? GlauxMetadata { get; set; }
}

/// <summary>可持久化的压缩检查点；消息以稳定 ID 引用。</summary>
public sealed class CompressionCheckpointRecord
{
    public string CompressionId { get; set; } = Guid.NewGuid().ToString("N");

    public long AppliedRevision { get; set; }

    public List<string> MessageIds { get; set; } = new();

    public string? SummaryBefore { get; set; }

    public string? SummaryAfter { get; set; }

    public string SummaryAfterHash { get; set; } = string.Empty;

    public CompressionTriggerMode Mode { get; set; } = CompressionTriggerMode.Manual;

    public string CompressionModelFingerprint { get; set; } = string.Empty;

    public int PromptVersion { get; set; } = 1;

    public long PreCompressionTokens { get; set; }

    public long PostCompressionTokens { get; set; }

    /// <summary>摘要的 token 大小（压缩模型最终输出的实测 output tokens）；0 表示供应商未报。压缩后新内容的精确下界。</summary>
    public long SummaryTokens { get; set; }

    public bool UsedLocalFallback { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
