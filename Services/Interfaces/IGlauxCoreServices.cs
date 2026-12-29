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

/// <summary>Glaux 全量操作账本与每日自主静默探索预算账本。</summary>
public interface IGlauxAuditLedger
{
    event EventHandler? AuditChanged;

    Task<GlauxAuditEntry> RecordAsync(GlauxAuditEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxAuditEntry>> QueryAsync(
        GlauxTriggerSource? source = null,
        int limit = 100,
        long? beforeSeqId = null,
        CancellationToken cancellationToken = default);
    Task<bool> MarkUndoneAsync(string auditId, CancellationToken cancellationToken = default);
    Task<bool> MarkUndoneByRecycleIdAsync(string recycleBinId, CancellationToken cancellationToken = default);
    Task<GlauxDailyBudgetUsage> GetDailyBudgetUsageAsync(DateOnly date, CancellationToken cancellationToken = default);
    Task<GlauxDailyBudgetUsage> IncrementDailyBudgetUsageAsync(
        DateOnly date,
        int runsDelta,
        long tokensDelta,
        CancellationToken cancellationToken = default);
}

/// <summary>Glaux 可逆回收站（默认 30 天，可配置）。</summary>
public interface IGlauxRecycleBin
{
    event EventHandler? RecycleBinChanged;

    Task<GlauxRecycleItem> AddAsync(
        GlauxRecycleKind kind,
        string originalId,
        string displayTitle,
        string? workspaceId,
        GlauxTriggerSource deletedBySource,
        string reason,
        string payloadJson,
        string? sourceAuxiliaryDirectory = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GlauxRecycleItem>> ListAsync(
        GlauxRecycleKind? kind = null,
        bool includeRestored = false,
        CancellationToken cancellationToken = default);

    Task<GlauxRecycleItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> MarkRestoredAsync(string id, CancellationToken cancellationToken = default);
    Task<int> PurgeExpiredAsync(DateTimeOffset? nowUtc = null, CancellationToken cancellationToken = default);
    Task<bool> PermanentlyDeleteAsync(string id, CancellationToken cancellationToken = default);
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
