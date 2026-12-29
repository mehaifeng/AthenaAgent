using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 永续单对话行级存储与冷章节归档服务。</summary>
public interface IGlauxThreadStore
{
    event EventHandler? ThreadChanged;

    Task<GlauxMessageRecord> AppendMessageAsync(GlauxMessageRecord message, CancellationToken cancellationToken = default);
    Task UpdateMessageAsync(GlauxMessageRecord message, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxMessageRecord>> GetRecentMessagesAsync(int limit = 120, long? beforeSeqId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxMessageRecord>> GetActiveContextMessagesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxMessageRecord>> GetMessageSliceBySeqAsync(long startSeqId, long endSeqId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxMessageRecord>> GetUnindexedMessagesAsync(long afterSeqId, int limit = 200, CancellationToken cancellationToken = default);
    Task MarkToolResultsClearedAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default);
    Task SealChapterAsync(GlauxChapterRecord chapter, IReadOnlyList<long> sealedSeqIds, string newRollingSummary, CancellationToken cancellationToken = default);
    Task<string?> GetRollingSummaryAsync(CancellationToken cancellationToken = default);
    Task SetRollingSummaryAsync(string? summary, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxChapterRecord>> GetChaptersAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task<string?> GetStateValueAsync(string key, CancellationToken cancellationToken = default);
    Task SetStateValueAsync(string key, string value, CancellationToken cancellationToken = default);
    Task<long> GetLatestSeqIdAsync(CancellationToken cancellationToken = default);
}

/// <summary>Glaux 内部操作记录服务（用于排查与习惯识别）。</summary>
public interface IGlauxAuditLedger
{
    event EventHandler? AuditChanged;

    Task<GlauxAuditEntry> RecordAsync(GlauxAuditEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxAuditEntry>> QueryAsync(
        GlauxTriggerSource? source = null,
        int limit = 100,
        long? beforeSeqId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Glaux 轻备忘、一次性提醒、语境映射与个人记忆存储。</summary>
public interface IGlauxNoteStore
{
    event EventHandler? NotesChanged;

    Task<GlauxNoteRecord> UpsertAsync(GlauxNoteRecord note, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxNoteRecord>> ListAsync(
        GlauxNoteKind? kind = null,
        string? workspaceId = null,
        bool includeCompleted = false,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxNoteRecord>> GetDueRemindersAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken = default);
    Task<bool> MarkCompletedAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> MarkFiredAsync(string id, CancellationToken cancellationToken = default);
    Task<GlauxNoteRecord?> DeleteAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>Glaux 原始永续对话的三路混合回忆索引（向量 + 中文适配 BM25 FTS5 + 精确关键词与元数据过滤）。</summary>
public interface IGlauxMemoryIndexService
{
    Task<int> IndexPendingAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GlauxMemoryRecallHit>> RecallAsync(
        string query,
        DateTimeOffset? sinceUtc = null,
        DateTimeOffset? untilUtc = null,
        string? workspaceId = null,
        GlauxTriggerSource? source = null,
        string mode = "hybrid",
        int limit = 8,
        CancellationToken cancellationToken = default);
}

/// <summary>Glaux 永续单对话滑动热尾压缩与冷章节封存结果。</summary>
public sealed record GlauxCompactionOutcome(
    bool Compacted,
    string? ChapterId,
    int SealedMessageCount,
    int RetainedTailMessageCount,
    int ClearedToolResultCount,
    string? NewRollingSummary,
    string? Reason);

/// <summary>Glaux 永续单对话专属压缩协调器：保留滑动热尾、封存冷章节、同步索引原文。</summary>
public interface IGlauxCompactionCoordinator
{
    Task<int> ClearOldToolResultsAsync(int keepRecentRounds, int minToolResultChars = 1500, CancellationToken cancellationToken = default);

    Task<GlauxCompactionOutcome> CompactIfNeededAsync(
        long preCompressionTokens,
        Func<string?, IReadOnlyList<GlauxMessageRecord>, CancellationToken, Task<string>> summarizeAsync,
        string? focusHint = null,
        int? keepTailRoundsOverride = null,
        CancellationToken cancellationToken = default);
}
