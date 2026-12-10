using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Models.SideChat;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;

namespace Athena.UI.Services.SideChat;

/// <summary>
/// 侧边询问（Side Chat）基底快照构建器（纯静态、确定性、无 UI 依赖）。
/// <para>
/// 核心职责：
/// 1) 当主对话处于空闲态时，输出与主对话逐条逐字节一致的 <see cref="ConversationContext"/>（最大化 Prompt Cache 命中）；
/// 2) 当主对话正在流式输出或工具调用尚未全部返回时，过滤半成品流式气泡并裁断到最近一个完整的
///    <c>assistant(tool_calls) + 全部匹配 tool</c> 协议边界，保证 API 绝不因悬空 <c>tool_call_id</c> 报 400。
/// </para>
/// </summary>
public static class SideChatSnapshotBuilder
{
    public static SideChatBaseSnapshot BuildProtocolSafeSnapshot(SideChatSnapshotSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var context = new ConversationContext
        {
            ConversationId = string.IsNullOrWhiteSpace(source.ConversationId)
                ? Guid.NewGuid().ToString("N")
                : source.ConversationId,
            Revision = source.Revision,
            WorkspaceId = source.WorkspaceId,
            WorkspaceDirectoryPath = source.WorkspaceDirectoryPath,
            WorkspaceKnowledgeFilePath = source.WorkspaceKnowledgeFilePath,
            WorkspaceKnowledgeState = source.WorkspaceKnowledgeState,
            ScheduledInstruction = source.ScheduledInstruction
        };
        context.SetSummary(string.IsNullOrWhiteSpace(source.Summary) ? null : source.Summary);

        var truncatedIncompleteTail = false;
        var candidates = new List<SideChatSnapshotMessage>(source.Messages.Count);

        foreach (var msg in source.Messages)
        {
            if (msg.IsCompressed)
            {
                if (msg.Role == "user" && !msg.IsHidden)
                    context.RecordApprovalUserRequest(msg.Content);
                continue;
            }

            if (msg.Role == "assistant" && msg.IsInFlight)
            {
                truncatedIncompleteTail = true;
                continue;
            }

            if (msg.Role == "assistant"
                && string.IsNullOrEmpty(msg.Content)
                && string.IsNullOrEmpty(msg.ToolCallsJson)
                && string.IsNullOrEmpty(msg.ReasoningContent)
                && (msg.Attachments == null || msg.Attachments.Count == 0)
                && string.IsNullOrEmpty(msg.OutputAudioReferenceId))
            {
                continue;
            }

            candidates.Add(msg);
        }

        var accepted = FilterToProtocolValidPrefix(candidates, ref truncatedIncompleteTail);
        foreach (var msg in accepted)
        {
            AppendMessage(context, msg);
        }

        var survivingIds = context.Messages.Select(m => m.Id).ToList();
        context.ClearedToolResultIds = ToolResultClearing.Prune(source.ClearedToolResultIds, survivingIds);
        context.TurnWireAppendices = TurnWireAppendixBuilder.Prune(source.TurnWireAppendices, survivingIds);

        var lastCompletedId = accepted.Count > 0 ? accepted[^1].Id : null;
        return new SideChatBaseSnapshot(
            Context: context,
            ConversationId: context.ConversationId,
            AnchorRevision: source.Revision,
            AnchorCompletedMessageCount: accepted.Count,
            AnchorLastCompletedMessageId: lastCompletedId,
            TruncatedIncompleteTail: truncatedIncompleteTail);
    }

    /// <summary>
    /// 使用与 <see cref="BuildProtocolSafeSnapshot"/> 完全一致的协议边界规则计算当前主对话进度指纹，
    /// 避免在主对话流式/工具中途发起侧聊时立刻误报“快照已过期”。
    /// </summary>
    public static (long Revision, int CompletedCount, string? LastCompletedId) ComputeProgressFingerprint(
        long revision,
        IReadOnlyList<SideChatSnapshotMessage> messages)
    {
        var truncated = false;
        var candidates = new List<SideChatSnapshotMessage>(messages.Count);
        foreach (var msg in messages)
        {
            if (msg.IsCompressed) continue;
            if (msg.Role == "assistant" && msg.IsInFlight) continue;
            if (msg.Role == "assistant"
                && string.IsNullOrEmpty(msg.Content)
                && string.IsNullOrEmpty(msg.ToolCallsJson)
                && string.IsNullOrEmpty(msg.ReasoningContent)
                && (msg.Attachments == null || msg.Attachments.Count == 0)
                && string.IsNullOrEmpty(msg.OutputAudioReferenceId))
            {
                continue;
            }
            candidates.Add(msg);
        }

        var accepted = FilterToProtocolValidPrefix(candidates, ref truncated);
        return (revision, accepted.Count, accepted.Count > 0 ? accepted[^1].Id : null);
    }

    /// <summary>
    /// 在侧边对话中途被取消后调用：确保工作上下文尾部不含未配对的 <c>tool_calls</c> 或孤立 <c>tool</c> 消息，
    /// 避免下一轮侧边追问触发供应商 400 错误。
    /// </summary>
    public static bool TrimContextToLastValidProtocolBoundary(ConversationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var candidates = context.Messages.Select(m => new SideChatSnapshotMessage(
            Id: m.Id,
            Role: m.Role,
            Content: m.Content,
            Timestamp: m.Timestamp,
            ToolCallsJson: m.ToolCallsJson,
            ReasoningContent: m.ReasoningContent,
            ToolCallId: m.ToolCallId,
            OutputAudioReferenceId: m.OutputAudioReferenceId,
            Attachments: m.Attachments)).ToList();

        var truncated = false;
        var accepted = FilterToProtocolValidPrefix(candidates, ref truncated);
        if (!truncated && accepted.Count == candidates.Count)
            return false;

        var preservedApprovalRequests = context.ApprovalUserRequests.ToList();
        context.Clear();
        foreach (var req in preservedApprovalRequests)
            context.RecordApprovalUserRequest(req);
        foreach (var msg in accepted)
            AppendMessage(context, msg, recordApprovalUserRequest: false);

        var survivingIds = context.Messages.Select(m => m.Id).ToList();
        context.ClearedToolResultIds = ToolResultClearing.Prune(context.ClearedToolResultIds, survivingIds);
        context.TurnWireAppendices = TurnWireAppendixBuilder.Prune(context.TurnWireAppendices, survivingIds);
        return true;
    }

    private static List<SideChatSnapshotMessage> FilterToProtocolValidPrefix(
        IReadOnlyList<SideChatSnapshotMessage> candidates,
        ref bool truncatedIncompleteTail)
    {
        var accepted = new List<SideChatSnapshotMessage>(candidates.Count);
        var i = 0;

        while (i < candidates.Count)
        {
            var msg = candidates[i];
            if (msg.Role == "tool")
            {
                // 孤立工具结果（没有前置匹配 assistant tool_calls），剔除。
                truncatedIncompleteTail = true;
                i++;
                continue;
            }

            if (msg.Role == "assistant" && !string.IsNullOrWhiteSpace(msg.ToolCallsJson))
            {
                if (!TryExtractToolCallIds(msg.ToolCallsJson, out var expectedIds) || expectedIds.Count == 0)
                {
                    truncatedIncompleteTail = true;
                    break;
                }

                var matchedTools = new List<SideChatSnapshotMessage>(expectedIds.Count);
                var matchedIds = new HashSet<string>(StringComparer.Ordinal);
                var j = i + 1;
                while (j < candidates.Count && candidates[j].Role == "tool")
                {
                    var toolMsg = candidates[j];
                    if (!string.IsNullOrEmpty(toolMsg.ToolCallId)
                        && expectedIds.Contains(toolMsg.ToolCallId)
                        && matchedIds.Add(toolMsg.ToolCallId))
                    {
                        matchedTools.Add(toolMsg);
                    }
                    else
                    {
                        // 忽略重复或无关工具 ID，标记已规整。
                        truncatedIncompleteTail = true;
                    }
                    j++;
                }

                if (matchedIds.Count < expectedIds.Count)
                {
                    // 该工具轮次尚未收齐全部 tool_result（主对话仍在执行工具），裁断至本轮之前。
                    truncatedIncompleteTail = true;
                    break;
                }

                accepted.Add(msg);
                accepted.AddRange(matchedTools);
                i = j;
                continue;
            }

            accepted.Add(msg);
            i++;
        }

        return accepted;
    }

    private static bool TryExtractToolCallIds(string toolCallsJson, out HashSet<string> ids)
    {
        ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return false;

                string? id = null;
                foreach (var prop in item.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        id = prop.Value.GetString();
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(id))
                    return false;

                ids.Add(id);
            }

            return ids.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AppendMessage(
        ConversationContext context,
        SideChatSnapshotMessage msg,
        bool recordApprovalUserRequest = true)
    {
        switch (msg.Role)
        {
            case "user":
                context.AddUserMessage(
                    msg.Content,
                    msg.Timestamp,
                    msg.Attachments,
                    msg.Id,
                    isUserAuthored: recordApprovalUserRequest && !msg.IsHidden);
                break;
            case "assistant":
                context.AddAssistantMessage(
                    msg.Content,
                    msg.ToolCallsJson,
                    msg.ReasoningContent,
                    msg.Attachments,
                    msg.OutputAudioReferenceId,
                    msg.Id);
                break;
            case "tool":
                context.AddToolMessage(msg.Content, msg.ToolCallId, msg.Id);
                break;
            case "system":
                context.AddSystemMessage(msg.Content, msg.Id);
                break;
        }
    }
}
