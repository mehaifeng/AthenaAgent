using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Athena.UI.Models;

namespace Athena.UI.Services.Composer;

/// <summary>
/// 构造并维护绑定在目标 user 消息 ID 上的不可变请求侧附录（<c>TurnWireAppendices</c>）。
/// <para>
/// 设计目的：把所有单回合易变内容（/plan、/ask、/review 模式指令与退出过渡、$skill 显式引导、
/// workspace.md 增量更新、@file/@diff/@kb/@mcp 与 /mcp 不可信扩展块）统一留在消息流尾部，
/// 彻底避免改动前部的 <c>tools</c> 与 <c>SystemChatMessage</c>，并在后续回合保持原消息字节不变以维持 KV 缓存。
/// </para>
/// </summary>
public static class TurnWireAppendixBuilder
{
    public const string TurnModeOpenTag = "<turn_mode scope=\"this_turn_only\">";
    public const string TurnModeCloseTag = "</turn_mode>";
    public const string TurnModeTransitionOpenTag = "<turn_mode_transition>";
    public const string TurnModeTransitionCloseTag = "</turn_mode_transition>";
    public const string ExplicitSkillsOpenTag = "<explicit_skills scope=\"this_turn_only\">";
    public const string ExplicitSkillsCloseTag = "</explicit_skills>";
    public const string WorkspaceKnowledgeUpdatedOpenTag = "<workspace_knowledge_updated>";
    public const string WorkspaceKnowledgeUpdatedCloseTag = "</workspace_knowledge_updated>";
    public const string UserProfileUpdatedOpenTag = "<user_profile_updated>";
    public const string UserProfileUpdatedCloseTag = "</user_profile_updated>";
    public const string SessionContextUpdatedOpenTag = "<session_context_updated>";
    public const string SessionContextUpdatedCloseTag = "</session_context_updated>";
    public const string RuntimeStateUpdatedOpenTag = "<runtime_state_updated>";
    public const string RuntimeStateUpdatedCloseTag = "</runtime_state_updated>";
    public const string TaskPlanStateOpenTag = "<task_plan_state>";
    public const string TaskPlanStateCloseTag = "</task_plan_state>";
    public const string SideChatModeOpenTag = "<side_chat_mode scope=\"side_chat_session\">";
    public const string SideChatModeCloseTag = "</side_chat_mode>";

    /// <summary>按稳定顺序拼装本回合目标 user 消息的请求侧附录；全部为空时返回 null。</summary>
    public static string? Build(
        string? activeTurnDirective = null,
        bool previousTurnWasReadOnly = false,
        IReadOnlyList<string>? explicitSkillNames = null,
        bool enableSkills = true,
        bool workspaceKnowledgeUpdated = false,
        string? updatedWorkspaceKnowledge = null,
        string? activeTurnUserAppendix = null,
        bool userProfileUpdated = false,
        string? updatedUserProfile = null,
        string? sessionContextDelta = null,
        string? runtimeStateDelta = null,
        string? taskPlanStateDelta = null)
    {
        var blocks = new List<string>(6);

        if (!string.IsNullOrWhiteSpace(activeTurnDirective))
        {
            blocks.Add($"{TurnModeOpenTag}\n{activeTurnDirective.Trim()}\n{TurnModeCloseTag}");
        }
        else if (previousTurnWasReadOnly)
        {
            blocks.Add($"{TurnModeTransitionOpenTag}\n{PromptTemplates.ReadOnlyModeExitNotice}\n{TurnModeTransitionCloseTag}");
        }

        if (enableSkills && explicitSkillNames is { Count: > 0 })
        {
            var skillsDirective = PromptTemplates.BuildExplicitSkillsDirective(explicitSkillNames);
            if (!string.IsNullOrWhiteSpace(skillsDirective))
            {
                blocks.Add($"{ExplicitSkillsOpenTag}\n{skillsDirective.Trim()}\n{ExplicitSkillsCloseTag}");
            }
        }

        if (workspaceKnowledgeUpdated)
        {
            var body = string.IsNullOrWhiteSpace(updatedWorkspaceKnowledge)
                ? "The workspace knowledge file was cleared or removed since the session baseline in the system prompt. Do not rely on stale entries from that baseline."
                : "The workspace knowledge file has been updated since the session baseline in the system prompt. Treat the content below as the latest workspace knowledge:\n\n"
                  + updatedWorkspaceKnowledge.Trim();
            blocks.Add($"{WorkspaceKnowledgeUpdatedOpenTag}\n{body}\n{WorkspaceKnowledgeUpdatedCloseTag}");
        }

        if (userProfileUpdated)
        {
            var body = string.IsNullOrWhiteSpace(updatedUserProfile)
                ? "The user profile (UserProfile.md) was cleared since the session baseline in the system prompt."
                : "The user profile (UserProfile.md) has been updated since the session baseline in the system prompt. Treat the profile below as the latest user personality, habits, and preferences:\n\n"
                  + updatedUserProfile.Trim();
            blocks.Add($"{UserProfileUpdatedOpenTag}\n{body}\n{UserProfileUpdatedCloseTag}");
        }

        if (!string.IsNullOrWhiteSpace(sessionContextDelta))
        {
            blocks.Add($"{SessionContextUpdatedOpenTag}\n{sessionContextDelta.Trim()}\n{SessionContextUpdatedCloseTag}");
        }

        if (!string.IsNullOrWhiteSpace(runtimeStateDelta))
        {
            blocks.Add($"{RuntimeStateUpdatedOpenTag}\n{runtimeStateDelta.Trim()}\n{RuntimeStateUpdatedCloseTag}");
        }

        if (!string.IsNullOrWhiteSpace(taskPlanStateDelta))
        {
            blocks.Add($"{TaskPlanStateOpenTag}\n{taskPlanStateDelta.Trim()}\n{TaskPlanStateCloseTag}");
        }

        if (!string.IsNullOrWhiteSpace(activeTurnUserAppendix))
        {
            blocks.Add(activeTurnUserAppendix.Trim());
        }

        return blocks.Count == 0 ? null : string.Join("\n\n", blocks);
    }

    /// <summary>判断一条历史用户消息的请求侧附录是否开启过只读回合模式（/plan、/ask、/review）。</summary>
    public static bool HasReadOnlyTurnMode(string? appendix)
        => !string.IsNullOrEmpty(appendix)
           && appendix.Contains(TurnModeOpenTag, StringComparison.Ordinal);

    /// <summary>构造附着在侧边询问首条用户消息尾部的只读探索模式附录（不改动顶部 System Prompt）。</summary>
    public static string BuildSideChatDirective()
        => $"{SideChatModeOpenTag}\n{PromptTemplates.SideChatModeDirective.Trim()}\n{SideChatModeCloseTag}";

    /// <summary>仅保留仍存在于会话消息列表中的条目（回退/分叉截掉的消息随之一并清理）。</summary>
    public static Dictionary<string, string> Prune(
        IReadOnlyDictionary<string, string>? existing,
        IEnumerable<string> validMessageIds)
    {
        ArgumentNullException.ThrowIfNull(validMessageIds);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (existing == null || existing.Count == 0) return result;

        var valid = new HashSet<string>(validMessageIds, StringComparer.Ordinal);
        foreach (var (id, value) in existing)
        {
            if (!string.IsNullOrEmpty(id)
                && valid.Contains(id)
                && !string.IsNullOrWhiteSpace(value))
            {
                result[id] = value;
            }
        }
        return result;
    }

    /// <summary>为快照持久化生成可空副本；空集合返回 null，落盘时由 JsonIgnore 省去整字段。</summary>
    public static Dictionary<string, string>? CaptureForPersistence(
        IReadOnlyDictionary<string, string>? existing,
        IEnumerable<string>? allowedMessageIds = null)
    {
        if (existing == null || existing.Count == 0) return null;

        var filtered = allowedMessageIds == null
            ? existing
                .Where(pair => !string.IsNullOrEmpty(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : Prune(existing, allowedMessageIds);

        return filtered.Count == 0 ? null : filtered;
    }

    /// <summary>计算确定性内容摘要（供压缩计划指纹检测变更）。空集合返回空串。</summary>
    public static string ComputeDigest(IReadOnlyDictionary<string, string>? appendices)
    {
        if (appendices == null || appendices.Count == 0) return string.Empty;
        var ordered = appendices
            .Where(pair => !string.IsNullOrEmpty(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (ordered.Length == 0) return string.Empty;

        var builder = new StringBuilder();
        foreach (var (id, value) in ordered)
        {
            builder.Append(id).Append('\u001f').Append(value).Append('\u001e');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>计算工作区知识文本的稳定哈希，用于判断磁盘内容是否相对上次投递发生了变化。</summary>
    public static string ComputeContentHash(string? content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }
}
