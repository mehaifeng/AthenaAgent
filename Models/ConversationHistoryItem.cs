using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

/// <summary>
/// 对话历史条目
/// </summary>
public class ConversationHistoryItem
{
    public int SchemaVersion { get; set; } = ConversationPersistenceSnapshot.CurrentSchemaVersion;

    /// <summary>会话语义 Revision；存储层只允许更大的 Revision 覆盖。</summary>
    public long Revision { get; set; }

    public string ConversationId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 唯一标识
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// 对话摘要 (对话标题)
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// 标题由用户显式指定（重命名 / 分支命名）。跨重启保留：会话加载时据此关闭静默标题生成，
    /// 否则模型会在下次切换会话时把手动命名覆盖掉。旧库没有这个键，反序列化为 false。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TitleIsUserDefined { get; set; }

    /// <summary>
    /// 上下文压缩摘要 (LLM 压缩后的结果)
    /// </summary>
    public string? ContextSummary { get; set; }

    public string? OrphanedLegacySummary { get; set; }

    public List<CompressionCheckpointRecord> CompressionHistory { get; set; } = new();

    /// <summary>自动压缩的防抖门槛（token）；重启后据此继续生效，不会立刻再压一轮。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long AutoCompactionFloorTokens { get; set; }

    /// <summary>压缩刚提交、还在等第一次实测；为真时收到 usage 后重新评估防抖门槛。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PostCompactionMeasurePending { get; set; }

    /// <summary>工具结果清理后还在等第一次实测。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PostClearingMeasurePending { get; set; }

    /// <summary>清理后实测仍高于阈值，下一次超阈值直接全量压缩。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactionDueAfterClearing { get; set; }

    /// <summary>供应商回报的真实用量锚点；回溯/分支/重开会话时据此复用精确测量。</summary>
    public List<ContextAnchorRecord> Anchors { get; set; } = new();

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

    /// <summary>会话所属模式（不可变）；null 表示老版本归档，按 <see cref="ResolveSessionMode"/> 归类。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppMode? SessionMode { get; set; }

    [JsonIgnore]
    public AppMode EffectiveSessionMode => AppModeExtensions.ResolveEffectiveSessionMode(SessionMode, WorkspaceId);

    /// <summary>会话级动态挂载上下文集合；为空时不写出。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<SessionContextMount>? MountedContexts { get; set; }

    /// <summary>漫游模式锁定的个人画像基线；null 时不写出。</summary>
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

    /// <summary>
    /// 创建时间
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 最后更新时间
    /// </summary>
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 消息数量
    /// </summary>
    public int MessageCount { get; set; }

    /// <summary>
    /// 消息列表
    /// </summary>
    public List<ChatMessage> Messages { get; set; } = new();

    /// <summary>
    /// fork 来源会话 ID（仅分支会话携带；null 表示普通会话）
    /// </summary>
    public string? ForkedFromConversationId { get; set; }

    /// <summary>
    /// fork 来源历史条目 ID（父会话 fork 时尚未归档过则为 null）
    /// </summary>
    public string? ForkedFromHistoryId { get; set; }

    /// <summary>
    /// fork 锚点：父会话中被 fork 的那条 user 消息的 Id
    /// </summary>
    public string? ForkedAtMessageId { get; set; }

    /// <summary>
    /// 创建本会话的 cron 任务 ID（仅定时触发的会话携带；null 表示普通会话）
    /// </summary>
    public string? CreatedByCronTaskId { get; set; }

    /// <summary>
    /// 对应的那一次 cron 运行 ID，用于从任务运行记录跳回这个会话
    /// </summary>
    public string? CronTaskRunId { get; set; }

    /// <summary>
    /// 该次 cron 触发的计划时刻（UTC）；手动运行为 null
    /// </summary>
    public DateTimeOffset? ScheduledFiredAt { get; set; }

    [JsonIgnore]
    public bool IsScheduledRun => !string.IsNullOrWhiteSpace(CreatedByCronTaskId);

    [JsonIgnore]
    public bool IsForked => !string.IsNullOrWhiteSpace(ForkedFromConversationId);

    /// <summary>Glaux 操作标记（会话级元数据，不进 ChatMessage 白名单）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GlauxConversationMetadata? GlauxMetadata { get; set; }

    [JsonIgnore]
    public bool IsOperatedByGlaux => GlauxMetadata?.OperatedByGlaux == true;

    /// <summary>
    /// 显示用的时间文本
    /// </summary>
    public string DisplayTime => UpdatedAt.ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public bool IsArchivePlaceholder { get; set; }

    [JsonIgnore]
    public string? ArchiveStagePath { get; set; }

    [JsonIgnore]
    public string? ArchiveStatusText { get; set; }

    [JsonIgnore]
    public bool HasArchiveStatus => !string.IsNullOrWhiteSpace(ArchiveStatusText);

    [JsonIgnore]
    public bool AreActionsEnabled => !IsArchivePlaceholder;

    /// <summary>
    /// 所属工作区 ID（null 表示未绑定工作区）
    /// </summary>
    public string? WorkspaceId { get; set; }

    /// <summary>持续保存的输入草稿。</summary>
    public string Draft { get; set; } = string.Empty;

    public bool IsPinned { get; set; }

    /// <summary>退出时仍在运行的会话会以 interrupted 恢复，绝不自动重放。</summary>
    public string RuntimeStatus { get; set; } = "idle";
}
