using System;
using System.Collections.Generic;

namespace Athena.UI.Models.SideChat;

/// <summary>
/// 主对话单条消息的纯领域只读投影（无 Avalonia / ViewModel 依赖），
/// 用于在侧边询问发起时构造协议合法的上下文快照。
/// </summary>
public sealed record SideChatSnapshotMessage(
    string Id,
    string Role,
    string Content,
    DateTime Timestamp,
    string? ToolCallsJson = null,
    string? ReasoningContent = null,
    string? ToolCallId = null,
    string? OutputAudioReferenceId = null,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    bool IsHidden = false,
    bool IsCompressed = false,
    bool IsInFlight = false);

/// <summary>
/// 构造侧边询问基底快照所需的完整主对话输入（纯领域 DTO）。
/// </summary>
public sealed record SideChatSnapshotSource(
    string ConversationId,
    long Revision,
    string? Summary,
    string? WorkspaceId,
    string? WorkspaceDirectoryPath,
    string? WorkspaceKnowledgeFilePath,
    SessionWorkspaceKnowledgeState? WorkspaceKnowledgeState,
    string? ScheduledInstruction,
    IReadOnlyList<string> ClearedToolResultIds,
    IReadOnlyDictionary<string, string> TurnWireAppendices,
    IReadOnlyList<SideChatSnapshotMessage> Messages);

/// <summary>
/// 侧边询问锚定的不可变基底快照：包含协议合法的 <see cref="ConversationContext"/> 副本与过期判定锚点。
/// </summary>
public sealed record SideChatBaseSnapshot(
    ConversationContext Context,
    string ConversationId,
    long AnchorRevision,
    int AnchorCompletedMessageCount,
    string? AnchorLastCompletedMessageId,
    bool TruncatedIncompleteTail);
