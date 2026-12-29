using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Microsoft.Data.Sqlite;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 永续单对话行级存储与冷章节归档实现。
/// 每条消息 O(1) 单行追加，打开界面仅加载热段，上滑按 seq_id 倒序懒加载。
/// </summary>
public sealed class GlauxThreadStore : IGlauxThreadStore
{
    private const string RollingSummaryKey = "rolling_summary";
    private readonly GlauxDatabase _db;

    public event EventHandler? ThreadChanged;

    public GlauxThreadStore(GlauxDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<GlauxMessageRecord> AppendMessageAsync(GlauxMessageRecord message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var id = string.IsNullOrWhiteSpace(message.Id) ? Guid.NewGuid().ToString("N") : message.Id;
        var ts = message.TimestampUtc == default ? DateTimeOffset.UtcNow : message.TimestampUtc.ToUniversalTime();

        var assignedSeq = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_messages
                    (id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                     reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result)
                VALUES
                    ($id, $role, $kind, $source, $content, $toolCallId, $toolCallsJson,
                     $reasoning, $meta, $ts, $chapterId, $cleared);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$role", message.Role ?? string.Empty);
            cmd.Parameters.AddWithValue("$kind", (int)message.Kind);
            cmd.Parameters.AddWithValue("$source", (int)message.TriggerSource);
            cmd.Parameters.AddWithValue("$content", message.Content ?? string.Empty);
            cmd.Parameters.AddWithValue("$toolCallId", (object?)message.ToolCallId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$toolCallsJson", (object?)message.ToolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reasoning", (object?)message.ReasoningContent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$meta", (object?)message.MetadataJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", ts.ToString("O"));
            cmd.Parameters.AddWithValue("$chapterId", (object?)message.ChapterId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cleared", message.IsClearedToolResult ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }, cancellationToken).ConfigureAwait(false);

        var saved = message with { SeqId = assignedSeq, Id = id, TimestampUtc = ts };
        ThreadChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public async Task UpdateMessageAsync(GlauxMessageRecord message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE glaux_messages
                SET content = $content,
                    tool_calls_json = $toolCallsJson,
                    reasoning_content = $reasoning,
                    metadata_json = $meta,
                    is_cleared_tool_result = $cleared
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", message.Id);
            cmd.Parameters.AddWithValue("$content", message.Content ?? string.Empty);
            cmd.Parameters.AddWithValue("$toolCallsJson", (object?)message.ToolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reasoning", (object?)message.ReasoningContent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$meta", (object?)message.MetadataJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cleared", message.IsClearedToolResult ? 1 : 0);
            cmd.ExecuteNonQuery();
        }, cancellationToken).ConfigureAwait(false);
        ThreadChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<GlauxMessageRecord>> GetRecentMessagesAsync(
        int limit = 120,
        long? beforeSeqId = null,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 500);
        return _db.RunReadAsync<IReadOnlyList<GlauxMessageRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (beforeSeqId.HasValue)
            {
                cmd.CommandText = """
                    SELECT seq_id, id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                           reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result
                    FROM glaux_messages
                    WHERE seq_id < $before
                    ORDER BY seq_id DESC
                    LIMIT $limit
                    """;
                cmd.Parameters.AddWithValue("$before", beforeSeqId.Value);
            }
            else
            {
                cmd.CommandText = """
                    SELECT seq_id, id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                           reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result
                    FROM glaux_messages
                    ORDER BY seq_id DESC
                    LIMIT $limit
                    """;
            }
            cmd.Parameters.AddWithValue("$limit", bounded);
            var list = ReadMessages(cmd);
            list.Reverse(); // 按时间升序返回给调用方与 UI
            return list;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<GlauxMessageRecord>> GetActiveContextMessagesAsync(CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync<IReadOnlyList<GlauxMessageRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT seq_id, id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                       reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result
                FROM glaux_messages
                WHERE chapter_id IS NULL
                ORDER BY seq_id ASC
                """;
            return ReadMessages(cmd);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<GlauxMessageRecord>> GetMessageSliceBySeqAsync(
        long startSeqId,
        long endSeqId,
        CancellationToken cancellationToken = default)
    {
        var lo = Math.Min(startSeqId, endSeqId);
        var hi = Math.Max(startSeqId, endSeqId);
        return _db.RunReadAsync<IReadOnlyList<GlauxMessageRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT seq_id, id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                       reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result
                FROM glaux_messages
                WHERE seq_id >= $lo AND seq_id <= $hi
                ORDER BY seq_id ASC
                LIMIT 200
                """;
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            return ReadMessages(cmd);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<GlauxMessageRecord>> GetUnindexedMessagesAsync(
        long afterSeqId,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 1000);
        return _db.RunReadAsync<IReadOnlyList<GlauxMessageRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT seq_id, id, role, kind, trigger_source, content, tool_call_id, tool_calls_json,
                       reasoning_content, metadata_json, timestamp_utc, chapter_id, is_cleared_tool_result
                FROM glaux_messages
                WHERE seq_id > $after
                ORDER BY seq_id ASC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$after", afterSeqId);
            cmd.Parameters.AddWithValue("$limit", bounded);
            return ReadMessages(cmd);
        }, cancellationToken);
    }

    public Task MarkToolResultsClearedAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default)
    {
        if (messageIds == null || messageIds.Count == 0) return Task.CompletedTask;
        return _db.RunWriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE glaux_messages SET is_cleared_tool_result = 1 WHERE id = $id";
            var p = cmd.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in messageIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                p.Value = id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }, cancellationToken);
    }

    public async Task SealChapterAsync(
        GlauxChapterRecord chapter,
        IReadOnlyList<long> sealedSeqIds,
        string newRollingSummary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        await _db.RunWriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO glaux_chapters
                        (chapter_id, start_seq_id, end_seq_id, message_count, created_at_utc, summary, pre_compression_tokens, focus_hint)
                    VALUES
                        ($cid, $start, $end, $cnt, $ts, $sum, $pre, $hint)
                    """;
                ins.Parameters.AddWithValue("$cid", chapter.ChapterId);
                ins.Parameters.AddWithValue("$start", chapter.StartSeqId);
                ins.Parameters.AddWithValue("$end", chapter.EndSeqId);
                ins.Parameters.AddWithValue("$cnt", chapter.MessageCount);
                ins.Parameters.AddWithValue("$ts", chapter.CreatedAtUtc.ToUniversalTime().ToString("O"));
                ins.Parameters.AddWithValue("$sum", chapter.Summary ?? string.Empty);
                ins.Parameters.AddWithValue("$pre", chapter.PreCompressionTokens);
                ins.Parameters.AddWithValue("$hint", (object?)chapter.FocusHint ?? DBNull.Value);
                ins.ExecuteNonQuery();
            }

            if (sealedSeqIds is { Count: > 0 })
            {
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE glaux_messages SET chapter_id = $cid WHERE seq_id = $seq AND chapter_id IS NULL";
                upd.Parameters.AddWithValue("$cid", chapter.ChapterId);
                var pSeq = upd.Parameters.Add("$seq", SqliteType.Integer);
                foreach (var seq in sealedSeqIds)
                {
                    pSeq.Value = seq;
                    upd.ExecuteNonQuery();
                }
            }

            using (var st = conn.CreateCommand())
            {
                st.Transaction = tx;
                st.CommandText = """
                    INSERT INTO glaux_state (key, value) VALUES ($k, $v)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value
                    """;
                st.Parameters.AddWithValue("$k", RollingSummaryKey);
                st.Parameters.AddWithValue("$v", newRollingSummary ?? string.Empty);
                st.ExecuteNonQuery();
            }

            tx.Commit();
        }, cancellationToken).ConfigureAwait(false);
        ThreadChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<string?> GetRollingSummaryAsync(CancellationToken cancellationToken = default)
        => GetStateValueAsync(RollingSummaryKey, cancellationToken);

    public Task SetRollingSummaryAsync(string? summary, CancellationToken cancellationToken = default)
        => SetStateValueAsync(RollingSummaryKey, summary ?? string.Empty, cancellationToken);

    public Task<IReadOnlyList<GlauxChapterRecord>> GetChaptersAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 200);
        return _db.RunReadAsync<IReadOnlyList<GlauxChapterRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chapter_id, start_seq_id, end_seq_id, message_count, created_at_utc, summary, pre_compression_tokens, focus_hint
                FROM glaux_chapters
                ORDER BY end_seq_id DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", bounded);
            var list = new List<GlauxChapterRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new GlauxChapterRecord(
                    ChapterId: r.GetString(0),
                    StartSeqId: r.GetInt64(1),
                    EndSeqId: r.GetInt64(2),
                    MessageCount: r.GetInt32(3),
                    CreatedAtUtc: DateTimeOffset.Parse(r.GetString(4)),
                    Summary: r.GetString(5),
                    PreCompressionTokens: r.GetInt64(6),
                    FocusHint: r.IsDBNull(7) ? null : r.GetString(7)));
            }
            return list;
        }, cancellationToken);
    }

    public Task<string?> GetStateValueAsync(string key, CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync<string?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM glaux_state WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            var obj = cmd.ExecuteScalar();
            return obj is string s && !string.IsNullOrEmpty(s) ? s : null;
        }, cancellationToken);
    }

    public Task SetStateValueAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        return _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_state (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value ?? string.Empty);
            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }

    public Task<long> GetLatestSeqIdAsync(CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(seq_id), 0) FROM glaux_messages";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }, cancellationToken);
    }

    private static List<GlauxMessageRecord> ReadMessages(SqliteCommand cmd)
    {
        var list = new List<GlauxMessageRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new GlauxMessageRecord(
                SeqId: r.GetInt64(0),
                Id: r.GetString(1),
                Role: r.GetString(2),
                Kind: (GlauxMessageKind)r.GetInt32(3),
                TriggerSource: (GlauxTriggerSource)r.GetInt32(4),
                Content: r.GetString(5),
                ToolCallId: r.IsDBNull(6) ? null : r.GetString(6),
                ToolCallsJson: r.IsDBNull(7) ? null : r.GetString(7),
                ReasoningContent: r.IsDBNull(8) ? null : r.GetString(8),
                MetadataJson: r.IsDBNull(9) ? null : r.GetString(9),
                TimestampUtc: DateTimeOffset.Parse(r.GetString(10)),
                ChapterId: r.IsDBNull(11) ? null : r.GetString(11),
                IsClearedToolResult: r.GetInt32(12) != 0));
        }
        return list;
    }
}
