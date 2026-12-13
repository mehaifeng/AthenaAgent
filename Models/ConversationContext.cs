using System;
using System.Collections.Generic;
using System.Linq;
using Athena.UI.Models.Composer;

namespace Athena.UI.Models;

/// <summary>
/// 对话上下文管理
/// </summary>
public class ConversationContext
{
    private readonly List<ContextMessage> _messages = new();
    private string? _summary;
    private readonly List<string> _approvalUserRequests = new(2);
    internal IReadOnlyList<string> ApprovalUserRequests => _approvalUserRequests;
    internal string? ScheduledInstruction { get; set; }

    /// <summary>
    /// 本回合的工具权限策略（不落盘、Reset 时清空、Clone 时保留）。
    /// /plan、/ask、/review 设为 <see cref="TurnToolPolicy.ReadOnlyWithClarification"/>，
    /// 由 <c>ToolApprovalService</c> 审批闸门与目录执行路径在运行期硬拦截写入与副作用调用，
    /// 同时保持 <c>tools</c> 声明与 <c>SystemChatMessage</c> 前缀恒定以保护跨回合 KV 缓存。
    /// </summary>
    internal TurnToolPolicy TurnToolPolicy { get; set; } = TurnToolPolicy.Default;

    /// <summary>
    /// 绑定在目标 user 消息 ID 上的不可变请求侧附录（/plan 等模式指令、退出过渡提示、
    /// $skill 显式引导、workspace.md 增量、@file/@diff/@kb/@mcp 与 /mcp 不可信扩展块）。
    /// 会话级状态：<see cref="Clear"/> 不清，<see cref="Reset"/> 清空，<see cref="Clone"/> 深拷贝；
    /// 绝不污染可见气泡、SystemChatMessage 或 ApprovalUserRequests。
    /// </summary>
    public Dictionary<string, string> TurnWireAppendices { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 会话级固定的工作区知识基线与最近投递哈希。锁定后本会话的 <c>SystemChatMessage</c>
    /// 始终使用固定基线，不再因中途修改 <c>workspace.md</c> 而击穿历史缓存；变更改由新回合尾部增量投递。
    /// <see cref="Clear"/> 不清，<see cref="Reset"/> 置 null，<see cref="Clone"/> 保留。
    /// </summary>
    public SessionWorkspaceKnowledgeState? WorkspaceKnowledgeState { get; set; }

    /// <summary>
    /// 会话所属运行模式（不可变）：<see cref="AppMode.Peripatos"/>（漫游）或 <see cref="AppMode.Ergasterion"/>（工坊）。
    /// </summary>
    public AppMode SessionMode { get; set; } = AppMode.Ergasterion;

    /// <summary>
    /// 本会话动态追加的上下文挂载集合（目录、文件、知识库专题、MCP 资源）。
    /// 会话级状态：<see cref="Clear"/> 不清，<see cref="Reset"/> 清空，<see cref="Clone"/> 深拷贝。
    /// </summary>
    public List<SessionContextMount> MountedContexts { get; set; } = new();

    /// <summary>
    /// 会话级锁定的个人画像基线（UserProfile.md）与最近投递哈希（仅漫游模式使用）。
    /// </summary>
    public SessionUserProfileState? UserProfileState { get; set; }

    /// <summary>上一次向模型投递时的动态挂载列表摘要（用于检测变更并仅在下轮尾发增量）。</summary>
    public string? LastDeliveredMountDigest { get; set; }

    /// <summary>上一次向模型投递时的易变运行状态摘要（审批模式/MCP/挂载等变化时按需增量更新）。</summary>
    public string? LastDeliveredRuntimeStateDigest { get; set; }

    internal void RecordApprovalUserRequest(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        if (_approvalUserRequests.Count == 2) _approvalUserRequests.RemoveAt(0);
        _approvalUserRequests.Add(content);
    }

    public string ConversationId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>创建本次请求快照时对应的会话持久化修订号。</summary>
    public long Revision { get; set; }

    /// <summary>当前工作区 ID（null 表示未绑定工作区）</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>当前工作区目录路径（注入 system prompt）</summary>
    public string? WorkspaceDirectoryPath { get; set; }

    /// <summary>系统管理的工作区知识文件绝对路径（注入 system prompt）</summary>
    public string? WorkspaceKnowledgeFilePath { get; set; }

    /// <summary>
    /// 本会话已观测到的真实用量锚点（按前缀长度升序）。它不是消息状态，因此 <see cref="Clear"/>
    /// 不清空它——UpdateConversationContext 会反复重建消息列表，但测量结果必须跨重建存活。
    /// </summary>
    public List<ContextAnchorRecord> Anchors { get; set; } = new();

    /// <summary>
    /// 已被「工具结果清理」换成占位说明的工具消息 ID。与 <see cref="Anchors"/> 一样是会话状态而非消息状态：
    /// <see cref="Clear"/> 不清它，<see cref="Reset"/> 才清。请求投影按它把旧工具结果换成占位文本。
    /// </summary>
    public List<string> ClearedToolResultIds { get; set; } = new();

    /// <summary>
    /// 自动全量压缩的防抖门槛。提交后第一次实测若仍达到阈值，就等用量达到「该实测值 + 阈值的 1/4」
    /// 才再次自动压缩。0 表示没有门槛。随会话快照保存，<see cref="Reset"/> 清零。
    /// </summary>
    public long AutoCompactionFloorTokens { get; set; }

    /// <summary>
    /// 刚提交过压缩、还在等第一次实测。压缩后的用量只有下一次响应的 usage 才知道（本地不估算），
    /// 到那时若仍达到阈值，就设置 <see cref="AutoCompactionFloorTokens"/>。随会话快照保存。
    /// </summary>
    public bool PostCompactionMeasurePending { get; set; }

    /// <summary>
    /// 刚做过一次工具结果清理、还在等第一次实测。到那时若用量仍高于阈值，说明光清理压不下来，
    /// 置 <see cref="CompactionDueAfterClearing"/>。随会话快照保存，<see cref="Reset"/> 清零。
    /// </summary>
    public bool PostClearingMeasurePending { get; set; }

    /// <summary>
    /// 清理之后的第一次实测仍高于阈值：下一次超阈值时直接进入全量压缩，不再因为「又有新的可清项」而只做清理。
    /// 工具密集的长任务每一轮都会把更早的结果挤出保留区，若可清项总是优先，压缩就永远轮不到，
    /// 而工具参数、正文、推理这些清理碰不到的内容会一路涨到供应商报超限。随会话快照保存。
    /// </summary>
    public bool CompactionDueAfterClearing { get; set; }

    public void SetSummary(string? summary)
    {
        _summary = summary;
    }

    public string? Summary => _summary;

    public IReadOnlyList<ContextMessage> Messages => _messages.AsReadOnly();

    public void AddUserMessage(
        string content,
        DateTime? timestamp = null,
        IEnumerable<ChatAttachment>? attachments = null,
        string? id = null,
        bool isUserAuthored = true)
    {
        if (isUserAuthored) RecordApprovalUserRequest(content);
        _messages.Add(new ContextMessage
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
            Role = "user",
            Content = content,
            Timestamp = timestamp ?? DateTime.Now,
            Attachments = attachments?.Select(CloneAttachment).ToList() ?? new List<ChatAttachment>()
        });
    }

    public void AddAssistantMessage(
        string content,
        string? toolCallsJson = null,
        string? reasoningContent = null,
        IEnumerable<ChatAttachment>? attachments = null,
        string? outputAudioReferenceId = null,
        string? id = null)
    {
        _messages.Add(new ContextMessage
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
            Role = "assistant",
            Content = content,
            ToolCallsJson = toolCallsJson,
            ReasoningContent = reasoningContent,
            OutputAudioReferenceId = outputAudioReferenceId,
            Attachments = attachments?.Select(CloneAttachment).ToList() ?? new List<ChatAttachment>()
        });
    }

    public void AddToolMessage(string content, string? toolCallId = null, string? id = null)
    {
        _messages.Add(new ContextMessage
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
            Role = "tool",
            Content = content,
            ToolCallId = toolCallId
        });
    }

    public void AddSystemMessage(string content, string? id = null)
    {
        _messages.Add(new ContextMessage
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
            Role = "system",
            Content = content
        });
    }

    public void Clear()
    {
        _messages.Clear();
        _approvalUserRequests.Clear();
    }

    public bool RemoveMessagesById(IReadOnlyCollection<string> messageIds)
    {
        if (messageIds.Count == 0) return false;
        var ids = new HashSet<string>(messageIds, StringComparer.Ordinal);
        if (ids.Count != messageIds.Count || ids.Any(id => _messages.All(message => message.Id != id)))
            return false;
        _messages.RemoveAll(message => ids.Contains(message.Id));
        return true;
    }

    public void Reset()
    {
        Clear();
        ScheduledInstruction = null;
        TurnToolPolicy = TurnToolPolicy.Default;
        TurnWireAppendices = new Dictionary<string, string>(StringComparer.Ordinal);
        WorkspaceKnowledgeState = null;
        MountedContexts = new List<SessionContextMount>();
        UserProfileState = null;
        LastDeliveredMountDigest = null;
        LastDeliveredRuntimeStateDigest = null;
        _summary = null;
        Anchors = new List<ContextAnchorRecord>();
        ClearedToolResultIds = new List<string>();
        AutoCompactionFloorTokens = 0;
        PostCompactionMeasurePending = false;
        PostClearingMeasurePending = false;
        CompactionDueAfterClearing = false;
    }

    public ConversationContext Clone()
    {
        var clone = new ConversationContext
        {
            ConversationId = ConversationId,
            Revision = Revision,
            WorkspaceId = WorkspaceId,
            SessionMode = SessionMode,
            MountedContexts = MountedContexts.Select(m => m with { }).ToList(),
            UserProfileState = UserProfileState,
            LastDeliveredMountDigest = LastDeliveredMountDigest,
            LastDeliveredRuntimeStateDigest = LastDeliveredRuntimeStateDigest,
            ScheduledInstruction = ScheduledInstruction,
            TurnToolPolicy = TurnToolPolicy,
            TurnWireAppendices = new Dictionary<string, string>(TurnWireAppendices, StringComparer.Ordinal),
            WorkspaceKnowledgeState = WorkspaceKnowledgeState,
            WorkspaceDirectoryPath = WorkspaceDirectoryPath,
            WorkspaceKnowledgeFilePath = WorkspaceKnowledgeFilePath,
            Anchors = new List<ContextAnchorRecord>(Anchors),
            ClearedToolResultIds = new List<string>(ClearedToolResultIds),
            AutoCompactionFloorTokens = AutoCompactionFloorTokens,
            PostCompactionMeasurePending = PostCompactionMeasurePending,
            PostClearingMeasurePending = PostClearingMeasurePending,
            CompactionDueAfterClearing = CompactionDueAfterClearing
        };

        clone.SetSummary(_summary);
        clone._approvalUserRequests.AddRange(_approvalUserRequests);

        foreach (var message in _messages)
        {
            switch (message.Role)
            {
                case "user":
                    clone.AddUserMessage(message.Content, message.Timestamp, message.Attachments, message.Id, isUserAuthored: false);
                    break;
                case "assistant":
                    clone.AddAssistantMessage(
                        message.Content,
                        message.ToolCallsJson,
                        message.ReasoningContent,
                        message.Attachments,
                        message.OutputAudioReferenceId,
                        message.Id);
                    break;
                case "tool":
                    clone.AddToolMessage(message.Content, message.ToolCallId, message.Id);
                    break;
                case "system":
                    clone.AddSystemMessage(message.Content, message.Id);
                    break;
            }
        }

        return clone;
    }

    private static ChatAttachment CloneAttachment(ChatAttachment attachment)
    {
        return new ChatAttachment
        {
            Id = attachment.Id,
            Kind = attachment.Kind,
            FileName = attachment.FileName,
            StoredPath = attachment.StoredPath,
            MimeType = attachment.MimeType,
            SizeBytes = attachment.SizeBytes,
            Width = attachment.Width,
            Height = attachment.Height,
            CreatedAt = attachment.CreatedAt,
            FileCreatedAt = attachment.FileCreatedAt,
            FileModifiedAt = attachment.FileModifiedAt,
            Duration = attachment.Duration,
        };
    }
}

public class ContextMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? ToolCallId { get; set; }
    public string? ToolCallsJson { get; set; }
    public string? ReasoningContent { get; set; }
    public string? OutputAudioReferenceId { get; set; }
    public DateTime Timestamp { get; set; }
    public List<ChatAttachment> Attachments { get; set; } = new();
}

/// <summary>
/// 会话级固定的工作区知识基线与最近投递内容哈希（用于保护 SystemChatMessage 前缀缓存）。
/// <see cref="WorkspaceId"/> 非空即表示已锁定基线（即便 <see cref="PinnedContent"/> 为 null，也代表首轮基线为空，
/// 防止后续新建 workspace.md 突然改写 SystemChatMessage）。
/// </summary>
public sealed record SessionWorkspaceKnowledgeState(
    string WorkspaceId,
    string? PinnedContent,
    string LastDeliveredHash);
