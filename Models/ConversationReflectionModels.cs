using System;
using System.Collections.Generic;

namespace Athena.UI.Models;

/// <summary>后台异步对话反思例程的持久化状态与水位线（保存于 AthenaData/reflection_state.json）。</summary>
public sealed class ConversationReflectionState
{
    public DateTimeOffset? LastRunUtc { get; set; }
    public bool LastSuccess { get; set; }
    public string LastSummary { get; set; } = string.Empty;
    public int TotalRuns { get; set; }
    public int UnreflectedTurnsSinceLastRun { get; set; }

    /// <summary>已反思过的会话水位线（HistoryId -> 已反思的最高 Revision），避免重复消费 Token。</summary>
    public Dictionary<string, long> ReflectedRevisions { get; set; } = new(StringComparer.Ordinal);
}
