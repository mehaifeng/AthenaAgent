using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 轻备忘、一次性提醒、语境映射与个人记忆条目存储实现。
/// </summary>
public sealed class GlauxNoteStore : IGlauxNoteStore
{
    private readonly GlauxDatabase _db;

    public event EventHandler? NotesChanged;

    public GlauxNoteStore(GlauxDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<GlauxNoteRecord> UpsertAsync(GlauxNoteRecord note, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        var id = string.IsNullOrWhiteSpace(note.Id) ? Guid.NewGuid().ToString("N") : note.Id;
        var now = DateTimeOffset.UtcNow;
        var created = note.CreatedAtUtc == default ? now : note.CreatedAtUtc.ToUniversalTime();
        var saved = note with { Id = id, CreatedAtUtc = created, UpdatedAtUtc = now };

        await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_notes
                    (id, kind, content, workspace_id, due_at_utc, source, created_at_utc, updated_at_utc, completed_at_utc, is_fired)
                VALUES
                    ($id, $kind, $content, $ws, $due, $src, $created, $updated, $completed, $fired)
                ON CONFLICT(id) DO UPDATE SET
                    kind = excluded.kind,
                    content = excluded.content,
                    workspace_id = excluded.workspace_id,
                    due_at_utc = excluded.due_at_utc,
                    source = excluded.source,
                    updated_at_utc = excluded.updated_at_utc,
                    completed_at_utc = excluded.completed_at_utc,
                    is_fired = excluded.is_fired
                """;
            cmd.Parameters.AddWithValue("$id", saved.Id);
            cmd.Parameters.AddWithValue("$kind", (int)saved.Kind);
            cmd.Parameters.AddWithValue("$content", saved.Content ?? string.Empty);
            cmd.Parameters.AddWithValue("$ws", (object?)saved.WorkspaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$due", saved.DueAtUtc.HasValue ? saved.DueAtUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$src", saved.Source ?? string.Empty);
            cmd.Parameters.AddWithValue("$created", saved.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$updated", saved.UpdatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$completed", saved.CompletedAtUtc.HasValue ? saved.CompletedAtUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$fired", saved.IsFired ? 1 : 0);
            cmd.ExecuteNonQuery();
        }, cancellationToken).ConfigureAwait(false);

        NotesChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public Task<IReadOnlyList<GlauxNoteRecord>> ListAsync(
        GlauxNoteKind? kind = null,
        string? workspaceId = null,
        bool includeCompleted = false,
        CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync<IReadOnlyList<GlauxNoteRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            var conds = new List<string>();
            if (kind.HasValue)
            {
                conds.Add("kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)kind.Value);
            }
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                conds.Add("workspace_id = $ws");
                cmd.Parameters.AddWithValue("$ws", workspaceId.Trim());
            }
            if (!includeCompleted)
            {
                conds.Add("completed_at_utc IS NULL");
            }
            var where = conds.Count > 0 ? $"WHERE {string.Join(" AND ", conds)}" : string.Empty;
            cmd.CommandText = $"""
                SELECT id, kind, content, workspace_id, due_at_utc, source, created_at_utc, updated_at_utc, completed_at_utc, is_fired
                FROM glaux_notes
                {where}
                ORDER BY updated_at_utc DESC
                LIMIT 300
                """;
            var list = new List<GlauxNoteRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadNote(r));
            return list;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<GlauxNoteRecord>> GetDueRemindersAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        var cutoff = nowUtc.ToUniversalTime().ToString("O");
        return _db.RunReadAsync<IReadOnlyList<GlauxNoteRecord>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, kind, content, workspace_id, due_at_utc, source, created_at_utc, updated_at_utc, completed_at_utc, is_fired
                FROM glaux_notes
                WHERE kind = $kind AND is_fired = 0 AND completed_at_utc IS NULL
                  AND due_at_utc IS NOT NULL AND due_at_utc <= $cutoff
                ORDER BY due_at_utc ASC
                """;
            cmd.Parameters.AddWithValue("$kind", (int)GlauxNoteKind.Reminder);
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            var list = new List<GlauxNoteRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadNote(r));
            return list;
        }, cancellationToken);
    }

    public async Task<bool> MarkCompletedAsync(string id, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var updated = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE glaux_notes SET completed_at_utc = $ts, updated_at_utc = $ts WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ts", now);
            return cmd.ExecuteNonQuery() > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (updated) NotesChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public async Task<bool> MarkFiredAsync(string id, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var updated = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE glaux_notes SET is_fired = 1, updated_at_utc = $ts WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ts", now);
            return cmd.ExecuteNonQuery() > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (updated) NotesChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public async Task<GlauxNoteRecord?> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var removed = await _db.RunWriteAsync(conn =>
        {
            GlauxNoteRecord? found = null;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = """
                    SELECT id, kind, content, workspace_id, due_at_utc, source, created_at_utc, updated_at_utc, completed_at_utc, is_fired
                    FROM glaux_notes WHERE id = $id
                    """;
                sel.Parameters.AddWithValue("$id", id);
                using var r = sel.ExecuteReader();
                if (r.Read()) found = ReadNote(r);
            }
            if (found == null) return null;
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM glaux_notes WHERE id = $id";
            del.Parameters.AddWithValue("$id", id);
            del.ExecuteNonQuery();
            return found;
        }, cancellationToken).ConfigureAwait(false);
        if (removed != null) NotesChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    private static GlauxNoteRecord ReadNote(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        Id: r.GetString(0),
        Kind: (GlauxNoteKind)r.GetInt32(1),
        Content: r.GetString(2),
        WorkspaceId: r.IsDBNull(3) ? null : r.GetString(3),
        DueAtUtc: r.IsDBNull(4) ? null : DateTimeOffset.Parse(r.GetString(4)),
        Source: r.GetString(5),
        CreatedAtUtc: DateTimeOffset.Parse(r.GetString(6)),
        UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(7)),
        CompletedAtUtc: r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8)),
        IsFired: r.GetInt32(9) != 0);
}
