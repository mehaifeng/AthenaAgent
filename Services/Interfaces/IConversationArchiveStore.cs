using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>跨模式只读会话归档目录项（用于漫游模式检索工具与后台反思例程）。</summary>
public sealed record ConversationDirectorySummary(
    string HistoryId,
    string ConversationId,
    AppMode SessionMode,
    string? WorkspaceId,
    string Title,
    DateTime UpdatedAt,
    bool IsPinned,
    long Revision);

/// <summary>跨模式只读会话检索命中片段。</summary>
public sealed record ConversationSearchSnippet(
    string HistoryId,
    string ConversationId,
    AppMode SessionMode,
    string? WorkspaceId,
    string Title,
    DateTime UpdatedAt,
    string MatchRole,
    string Snippet);

public interface IConversationArchiveStore
{
    Task<List<ConversationHistoryItem>> LoadAllAsync();
    Task<ConversationHistoryItem?> LoadByIdAsync(string id);
    Task SaveAsync(ConversationHistoryItem item);

    /// <summary>
    /// 普通保存通道：落库并返回真正写入的 revision。与 <see cref="SaveAsync"/> 的差别只在
    /// 「同 revision、不同 payload」——那是流式就地追加造成的正常漂移，顺延一个 revision 写入，
    /// 而不是当成写入者冲突抛出。真正的过期写入（incoming 小于 stored）仍然抛出。
    /// </summary>
    Task<long> SaveLatestAsync(ConversationHistoryItem item);
    Task DeleteAsync(string id);
}

/// <summary>只读跨模式会话查询接口（不触发任何写锁或完整 JSON 反序列化列表）。</summary>
public interface IConversationArchiveReader
{
    Task<IReadOnlyList<ConversationDirectorySummary>> QueryDirectoryAsync(
        AppMode? mode = null,
        string? workspaceId = null,
        string? keyword = null,
        DateTimeOffset? sinceUtc = null,
        int limit = 20,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConversationSearchSnippet>> SearchSnippetsAsync(
        string query,
        AppMode? mode = null,
        string? workspaceId = null,
        int limit = 10,
        CancellationToken cancellationToken = default);

    Task<ConversationHistoryItem?> LoadConversationAsync(string historyId, CancellationToken cancellationToken = default);
}

internal interface IConversationDirectory
{
    Task<List<ArchivedConversation>> ReadDirectoryAsync();
    HashSet<string> FindByContent(IReadOnlySet<string> historyIds, System.Func<string, bool> matchesText, System.Threading.CancellationToken cancellation);
}

public interface IConversationDraftStore
{
    void Save(ConversationDraftSnapshot snapshot);
    ConversationDraftSnapshot? Load();
    void Delete();
}
