using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 全量操作账本与每日后台自主静默探索预算实现。
/// </summary>
public sealed class GlauxAuditLedger : IGlauxAuditLedger
{
    private const int MaxPreviewChars = 400;
    private readonly GlauxDatabase _db;

    public event EventHandler? AuditChanged;

    public GlauxAuditLedger(GlauxDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<GlauxAuditEntry> RecordAsync(GlauxAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id;
        var ts = entry.TimestampUtc == default ? DateTimeOffset.UtcNow : entry.TimestampUtc.ToUniversalTime();
        var argsPrev = Truncate(entry.ArgumentsPreview, MaxPreviewChars);
        var resPrev = Truncate(entry.ResultSummary, MaxPreviewChars);

        var seqId = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_audit_log
                    (id, timestamp_utc, trigger_source, action_type, tool_name, target_type, target_id,
                     summary, arguments_preview, result_summary, succeeded, duration_ms, recycle_bin_id, is_undone)
                VALUES
                    ($id, $ts, $src, $act, $tool, $ttype, $tid, $sum, $args, $res, $ok, $dur, $rec, $undone);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ts", ts.ToString("O"));
            cmd.Parameters.AddWithValue("$src", (int)entry.TriggerSource);
            cmd.Parameters.AddWithValue("$act", entry.ActionType ?? "tool_call");
            cmd.Parameters.AddWithValue("$tool", (object?)entry.ToolName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ttype", (object?)entry.TargetType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)entry.TargetId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sum", entry.Summary ?? string.Empty);
            cmd.Parameters.AddWithValue("$args", (object?)argsPrev ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$res", (object?)resPrev ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ok", entry.Succeeded ? 1 : 0);
            cmd.Parameters.AddWithValue("$dur", Math.Max(0, entry.DurationMs));
            cmd.Parameters.AddWithValue("$rec", (object?)entry.RecycleBinId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$undone", entry.IsUndone ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }, cancellationToken).ConfigureAwait(false);

        var saved = entry with
        {
            Id = id,
            SeqId = seqId,
            TimestampUtc = ts,
            ArgumentsPreview = argsPrev,
            ResultSummary = resPrev
        };
        AuditChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public Task<IReadOnlyList<GlauxAuditEntry>> QueryAsync(
        GlauxTriggerSource? source = null,
        int limit = 100,
        long? beforeSeqId = null,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 500);
        return _db.RunReadAsync<IReadOnlyList<GlauxAuditEntry>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            var conds = new List<string>();
            if (source.HasValue)
            {
                conds.Add("trigger_source = $src");
                cmd.Parameters.AddWithValue("$src", (int)source.Value);
            }
            if (beforeSeqId.HasValue)
            {
                conds.Add("seq_id < $before");
                cmd.Parameters.AddWithValue("$before", beforeSeqId.Value);
            }
            var where = conds.Count > 0 ? $"WHERE {string.Join(" AND ", conds)}" : string.Empty;
            cmd.CommandText = $"""
                SELECT id, seq_id, timestamp_utc, trigger_source, action_type, tool_name, target_type, target_id,
                       summary, arguments_preview, result_summary, succeeded, duration_ms, recycle_bin_id, is_undone
                FROM glaux_audit_log
                {where}
                ORDER BY seq_id DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", bounded);

            var list = new List<GlauxAuditEntry>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new GlauxAuditEntry(
                    Id: r.GetString(0),
                    SeqId: r.GetInt64(1),
                    TimestampUtc: DateTimeOffset.Parse(r.GetString(2)),
                    TriggerSource: (GlauxTriggerSource)r.GetInt32(3),
                    ActionType: r.GetString(4),
                    ToolName: r.IsDBNull(5) ? null : r.GetString(5),
                    TargetType: r.IsDBNull(6) ? null : r.GetString(6),
                    TargetId: r.IsDBNull(7) ? null : r.GetString(7),
                    Summary: r.GetString(8),
                    ArgumentsPreview: r.IsDBNull(9) ? null : r.GetString(9),
                    ResultSummary: r.IsDBNull(10) ? null : r.GetString(10),
                    Succeeded: r.GetInt32(11) != 0,
                    DurationMs: r.GetInt64(12),
                    RecycleBinId: r.IsDBNull(13) ? null : r.GetString(13),
                    IsUndone: r.GetInt32(14) != 0));
            }
            return list;
        }, cancellationToken);
    }

    public async Task<bool> MarkUndoneAsync(string auditId, CancellationToken cancellationToken = default)
    {
        var updated = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE glaux_audit_log SET is_undone = 1 WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", auditId);
            return cmd.ExecuteNonQuery() > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (updated) AuditChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public async Task<bool> MarkUndoneByRecycleIdAsync(string recycleBinId, CancellationToken cancellationToken = default)
    {
        var updated = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE glaux_audit_log SET is_undone = 1 WHERE recycle_bin_id = $rec";
            cmd.Parameters.AddWithValue("$rec", recycleBinId);
            return cmd.ExecuteNonQuery() > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (updated) AuditChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public Task<GlauxDailyBudgetUsage> GetDailyBudgetUsageAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        var key = date.ToString("yyyy-MM-dd");
        return _db.RunReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT autonomous_runs, autonomous_tokens, updated_at_utc FROM glaux_daily_budget WHERE date_key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                return new GlauxDailyBudgetUsage(
                    DateKey: key,
                    AutonomousRuns: r.GetInt32(0),
                    AutonomousTokens: r.GetInt64(1),
                    UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(2)));
            }
            return new GlauxDailyBudgetUsage(key, 0, 0, DateTimeOffset.UtcNow);
        }, cancellationToken);
    }

    public async Task<GlauxDailyBudgetUsage> IncrementDailyBudgetUsageAsync(
        DateOnly date,
        int runsDelta,
        long tokensDelta,
        CancellationToken cancellationToken = default)
    {
        var key = date.ToString("yyyy-MM-dd");
        var now = DateTimeOffset.UtcNow;
        var usage = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_daily_budget (date_key, autonomous_runs, autonomous_tokens, updated_at_utc)
                VALUES ($k, $r, $t, $ts)
                ON CONFLICT(date_key) DO UPDATE SET
                    autonomous_runs = MAX(0, glaux_daily_budget.autonomous_runs + excluded.autonomous_runs),
                    autonomous_tokens = MAX(0, glaux_daily_budget.autonomous_tokens + excluded.autonomous_tokens),
                    updated_at_utc = excluded.updated_at_utc;
                SELECT autonomous_runs, autonomous_tokens, updated_at_utc FROM glaux_daily_budget WHERE date_key = $k;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$r", Math.Max(0, runsDelta));
            cmd.Parameters.AddWithValue("$t", Math.Max(0, tokensDelta));
            cmd.Parameters.AddWithValue("$ts", now.ToString("O"));
            using var r = cmd.ExecuteReader();
            r.Read();
            return new GlauxDailyBudgetUsage(key, r.GetInt32(0), r.GetInt64(1), DateTimeOffset.Parse(r.GetString(2)));
        }, cancellationToken).ConfigureAwait(false);
        AuditChanged?.Invoke(this, EventArgs.Empty);
        return usage;
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
