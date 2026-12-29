using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// Glaux 专属永续回忆与轻备忘工具集（仅在 <see cref="ToolApprovalContext.ExecutionMode.GlauxAutonomous"/> 下可见）：
/// - glaux_recall_history：三路混合回忆（向量 + 中文 BM25 + 精确关键词 + 时间/工作区过滤）；
/// - glaux_read_history_slice：按 seq_id 区间精读被封存的原始对话前后文；
/// - glaux_save_note / glaux_list_notes / glaux_manage_note：管理一次性提醒、项目挂念、语境映射与个人记忆。
/// </summary>
public sealed class GlauxMemoryFunctions
{
    private readonly IGlauxMemoryIndexService _memoryIndex;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxNoteStore _noteStore;
    private readonly IGlauxRecycleBin _recycleBin;
    private readonly IGlauxAuditLedger _auditLedger;
    private readonly ILogger _logger;

    public GlauxMemoryFunctions(
        IGlauxMemoryIndexService memoryIndex,
        IGlauxThreadStore threadStore,
        IGlauxNoteStore noteStore,
        IGlauxRecycleBin recycleBin,
        IGlauxAuditLedger auditLedger,
        ILogger logger)
    {
        _memoryIndex = memoryIndex ?? throw new ArgumentNullException(nameof(memoryIndex));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _recycleBin = recycleBin ?? throw new ArgumentNullException(nameof(recycleBin));
        _auditLedger = auditLedger ?? throw new ArgumentNullException(nameof(auditLedger));
        _logger = logger.ForContext<GlauxMemoryFunctions>();
    }

    public async Task<FunctionResult> RecallHistoryAsync(
        string query,
        int? sinceDays = null,
        string? workspaceId = null,
        string? source = null,
        string mode = "hybrid",
        int limit = 8)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query))
                return FunctionResult.FailureResult("Error: 'query' is required.");

            DateTimeOffset? sinceUtc = sinceDays is > 0
                ? DateTimeOffset.UtcNow.AddDays(-Math.Min(sinceDays.Value, 3650))
                : null;
            GlauxTriggerSource? parsedSource = TryParseSource(source);
            var ct = ToolExecutionContext.CurrentCancellationToken;

            var hits = await _memoryIndex.RecallAsync(
                query.Trim(), sinceUtc, null, workspaceId, parsedSource, mode, Math.Clamp(limit, 1, 20), ct).ConfigureAwait(false);

            var projected = hits.Select(h => new
            {
                chunkId = h.ChunkId,
                startSeqId = h.StartSeqId,
                endSeqId = h.EndSeqId,
                chapterId = h.ChapterId,
                workspaceId = h.WorkspaceId,
                source = h.TriggerSource.ToString(),
                timestamp = h.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                score = h.Score,
                retrievalMode = h.RetrievalMode,
                snippet = h.Snippet
            }).ToArray();

            return FunctionResult.SuccessResult(
                projected.Length == 0
                    ? "No matching history fragments found in Glaux memory."
                    : $"Found {projected.Length} matching history fragment(s). Call glaux_read_history_slice(startSeqId) to inspect full verbatim context.",
                new { count = projected.Length, hits = projected });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Glaux history recall cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_recall_history failed");
            return FunctionResult.FailureResult($"Failed to recall Glaux history: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ReadHistorySliceAsync(
        long startSeqId,
        int before = 3,
        int after = 6)
    {
        try
        {
            if (startSeqId <= 0)
                return FunctionResult.FailureResult("Error: 'startSeqId' must be positive.");

            var lo = Math.Max(1L, startSeqId - Math.Clamp(before, 0, 20));
            var hi = startSeqId + Math.Clamp(after, 0, 40);
            var ct = ToolExecutionContext.CurrentCancellationToken;

            var slice = await _threadStore.GetMessageSliceBySeqAsync(lo, hi, ct).ConfigureAwait(false);
            var projected = slice
                .Where(m => m.Kind != GlauxMessageKind.Tool)
                .Select(m => new
                {
                    seqId = m.SeqId,
                    role = m.Role,
                    kind = m.Kind.ToString(),
                    source = m.TriggerSource.ToString(),
                    timestamp = m.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    chapterId = m.ChapterId,
                    content = m.Content.Length > 2500 ? m.Content[..2500] + "…" : m.Content
                })
                .ToArray();

            return FunctionResult.SuccessResult(
                $"Loaded {projected.Length} verbatim message(s) in seq [{lo}..{hi}].",
                new { startSeqId = lo, endSeqId = hi, count = projected.Length, messages = projected });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_read_history_slice failed");
            return FunctionResult.FailureResult($"Failed to read Glaux history slice: {ex.Message}");
        }
    }

    public async Task<FunctionResult> SaveNoteAsync(
        string kind,
        string content,
        string? workspaceId = null,
        string? dueAtIso = null,
        string? noteId = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(content))
                return FunctionResult.FailureResult("Error: 'content' is required.");

            if (!TryParseNoteKind(kind, out var parsedKind))
                return FunctionResult.FailureResult("Invalid 'kind'. Use 'reminder', 'pending_task', 'context_mapping', or 'memory'.");

            DateTimeOffset? dueAt = null;
            if (!string.IsNullOrWhiteSpace(dueAtIso))
            {
                if (!DateTimeOffset.TryParse(dueAtIso.Trim(), out var parsedDue))
                    return FunctionResult.FailureResult("Invalid 'dueAtIso'. Provide an ISO-8601 date-time string.");
                dueAt = parsedDue.ToUniversalTime();
            }

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var saved = await _noteStore.UpsertAsync(new GlauxNoteRecord(
                Id: noteId ?? string.Empty,
                Kind: parsedKind,
                Content: content.Trim(),
                WorkspaceId: string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim(),
                DueAtUtc: dueAt,
                Source: ToolApprovalContext.CurrentGlauxSource.ToString(),
                CreatedAtUtc: DateTimeOffset.UtcNow,
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                CompletedAtUtc: null,
                IsFired: false), ct).ConfigureAwait(false);

            await _auditLedger.RecordAsync(new GlauxAuditEntry(
                Id: string.Empty,
                SeqId: 0,
                TimestampUtc: DateTimeOffset.UtcNow,
                TriggerSource: ToolApprovalContext.CurrentGlauxSource,
                ActionType: "save_note",
                ToolName: "glaux_save_note",
                TargetType: parsedKind.ToString(),
                TargetId: saved.Id,
                Summary: $"记录{NoteKindLabel(parsedKind)}：{TrimTitle(saved.Content)}",
                ArgumentsPreview: null,
                ResultSummary: "Saved",
                Succeeded: true,
                DurationMs: 0,
                RecycleBinId: null,
                IsUndone: false), ct).ConfigureAwait(false);

            return FunctionResult.SuccessResult($"Saved {parsedKind} note '{saved.Id}'.", new
            {
                id = saved.Id,
                kind = parsedKind.ToString(),
                content = saved.Content,
                workspaceId = saved.WorkspaceId,
                dueAt = saved.DueAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_save_note failed");
            return FunctionResult.FailureResult($"Failed to save note: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ListNotesAsync(
        string? kind = null,
        string? workspaceId = null,
        bool includeCompleted = false)
    {
        try
        {
            GlauxNoteKind? parsedKind = null;
            if (!string.IsNullOrWhiteSpace(kind))
            {
                if (!TryParseNoteKind(kind, out var k))
                    return FunctionResult.FailureResult("Invalid 'kind'. Use 'reminder', 'pending_task', 'context_mapping', or 'memory'.");
                parsedKind = k;
            }

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var items = await _noteStore.ListAsync(parsedKind, workspaceId, includeCompleted, ct).ConfigureAwait(false);
            var projected = items.Select(n => new
            {
                id = n.Id,
                kind = n.Kind.ToString(),
                content = n.Content,
                workspaceId = n.WorkspaceId,
                dueAt = n.DueAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                completed = n.CompletedAtUtc.HasValue,
                isFired = n.IsFired
            }).ToArray();

            return FunctionResult.SuccessResult($"Found {projected.Length} note(s).", new { count = projected.Length, notes = projected });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_list_notes failed");
            return FunctionResult.FailureResult($"Failed to list notes: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ManageNoteAsync(string noteId, string action, string? reason = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(noteId))
                return FunctionResult.FailureResult("Error: 'noteId' is required.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var act = (action ?? string.Empty).Trim().ToLowerInvariant();
            if (act == "complete")
            {
                var ok = await _noteStore.MarkCompletedAsync(noteId.Trim(), ct).ConfigureAwait(false);
                return ok
                    ? FunctionResult.SuccessResult($"Marked note '{noteId}' as completed.")
                    : FunctionResult.FailureResult($"Note '{noteId}' not found.");
            }

            if (act == "delete")
            {
                var removed = await _noteStore.DeleteAsync(noteId.Trim(), ct).ConfigureAwait(false);
                if (removed == null) return FunctionResult.FailureResult($"Note '{noteId}' not found.");

                var recycle = await _recycleBin.AddAsync(
                    GlauxRecycleKind.Note,
                    removed.Id,
                    TrimTitle(removed.Content),
                    removed.WorkspaceId,
                    ToolApprovalContext.CurrentGlauxSource,
                    reason ?? "由 Glaux 删除备忘/记忆",
                    JsonSerializer.Serialize(removed),
                    cancellationToken: ct).ConfigureAwait(false);

                await _auditLedger.RecordAsync(new GlauxAuditEntry(
                    Id: string.Empty,
                    SeqId: 0,
                    TimestampUtc: DateTimeOffset.UtcNow,
                    TriggerSource: ToolApprovalContext.CurrentGlauxSource,
                    ActionType: "delete_note",
                    ToolName: "glaux_manage_note",
                    TargetType: removed.Kind.ToString(),
                    TargetId: removed.Id,
                    Summary: $"删除{NoteKindLabel(removed.Kind)}：{TrimTitle(removed.Content)}",
                    ArgumentsPreview: null,
                    ResultSummary: $"Moved to recycle bin ({recycle.Id})",
                    Succeeded: true,
                    DurationMs: 0,
                    RecycleBinId: recycle.Id,
                    IsUndone: false), ct).ConfigureAwait(false);

                return FunctionResult.SuccessResult($"Moved note '{removed.Id}' to Glaux recycle bin (reversible).", new
                {
                    deletedNoteId = removed.Id,
                    recycleBinId = recycle.Id,
                    expiresAt = recycle.ExpiresAtUtc.ToLocalTime().ToString("yyyy-MM-dd")
                });
            }

            return FunctionResult.FailureResult("Invalid 'action'. Use 'complete' or 'delete'.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_manage_note failed");
            return FunctionResult.FailureResult($"Failed to manage note: {ex.Message}");
        }
    }

    private static GlauxTriggerSource? TryParseSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "user" or "userchat" or "chat" => GlauxTriggerSource.UserChat,
            "proactive" or "exploration" or "proactiveexploration" => GlauxTriggerSource.ProactiveExploration,
            "cron" or "scheduled" or "scheduledtask" => GlauxTriggerSource.ScheduledTask,
            "briefing" => GlauxTriggerSource.Briefing,
            "system" or "systemevent" => GlauxTriggerSource.SystemEvent,
            _ => null
        };
    }

    private static bool TryParseNoteKind(string? raw, out GlauxNoteKind kind)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "reminder": kind = GlauxNoteKind.Reminder; return true;
            case "pending_task":
            case "pendingtask":
            case "todo": kind = GlauxNoteKind.PendingTask; return true;
            case "context_mapping":
            case "contextmapping":
            case "mapping": kind = GlauxNoteKind.ContextMapping; return true;
            case "memory":
            case "preference": kind = GlauxNoteKind.Memory; return true;
            default: kind = GlauxNoteKind.Memory; return false;
        }
    }

    private static string NoteKindLabel(GlauxNoteKind kind) => kind switch
    {
        GlauxNoteKind.Reminder => "提醒",
        GlauxNoteKind.PendingTask => "挂念",
        GlauxNoteKind.ContextMapping => "语境映射",
        _ => "记忆"
    };

    private static string TrimTitle(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 42 ? flat : flat[..42] + "…";
    }
}
