using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Models;

/// <summary>Directory entry for the conversation tree. Opening the payload is explicit.</summary>
public sealed record ArchivedConversation(string Id, string ConversationId, string? WorkspaceId, string Summary,
    DateTime UpdatedAt, bool IsPinned, string RuntimeStatus, string? ForkedFromConversationId,
    string? ForkedFromHistoryId, string? CreatedByCronTaskId, string? CronTaskRunId,
    Func<ConversationHistoryItem> Read)
{
    public AppMode SessionMode { get; init; } = AppModeExtensions.ResolveEffectiveSessionMode(null, WorkspaceId);
    public IReadOnlyList<string>? MountedDirectoryPaths { get; init; }
    public bool IsOperatedByGlaux { get; init; }
    public string? GlauxLastOperationNote { get; init; }
    internal bool OwnsReadMessages { get; init; }
    internal ConversationHistoryItem? Prepared { get; init; }
    public static ArchivedConversation FromHistory(ConversationHistoryItem item) => new(
        item.Id, item.ConversationId, item.WorkspaceId, item.Summary, item.UpdatedAt, item.IsPinned,
        item.RuntimeStatus, item.ForkedFromConversationId, item.ForkedFromHistoryId,
        item.CreatedByCronTaskId, item.CronTaskRunId, () => item)
    {
        SessionMode = item.EffectiveSessionMode,
        MountedDirectoryPaths = ExtractDirectoryPaths(item.MountedContexts),
        IsOperatedByGlaux = item.IsOperatedByGlaux,
        GlauxLastOperationNote = item.GlauxMetadata?.LastOperationNote,
        Prepared = item
    };

    private static IReadOnlyList<string>? ExtractDirectoryPaths(IReadOnlyList<SessionContextMount>? mounts)
    {
        if (mounts == null || mounts.Count == 0) return null;
        var paths = mounts
            .Where(m => m.Kind == SessionContextMountKind.Directory)
            .Select(m => string.IsNullOrWhiteSpace(m.TargetPathOrUri) ? m.Label?.Trim() : m.TargetPathOrUri.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return paths.Count == 0 ? null : paths;
    }
}
