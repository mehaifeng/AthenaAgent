using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 可逆回收站实现：默认保留 30 天（跟随 <see cref="GlauxConfig.RecycleBinRetentionDays"/> 动态可配），
/// 支持会话 JSON、工作区注册及附属知识目录快照的无损还原与到期自动清理。
/// </summary>
public sealed class GlauxRecycleBin : IGlauxRecycleBin
{
    private readonly GlauxDatabase _db;
    private readonly IPlatformPathService _paths;
    private readonly IConfigService _configService;
    private readonly ILogger _logger;

    public event EventHandler? RecycleBinChanged;

    public GlauxRecycleBin(
        GlauxDatabase db,
        IPlatformPathService paths,
        IConfigService configService,
        ILogger logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = logger.ForContext<GlauxRecycleBin>();
    }

    public async Task<GlauxRecycleItem> AddAsync(
        GlauxRecycleKind kind,
        string originalId,
        string displayTitle,
        string? workspaceId,
        GlauxTriggerSource deletedBySource,
        string reason,
        string payloadJson,
        string? sourceAuxiliaryDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalId);
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var retentionDays = Math.Clamp(
            _configService.Load().Glaux?.RecycleBinRetentionDays ?? GlauxConfig.DefaultRecycleBinRetentionDays,
            GlauxConfig.MinRecycleBinRetentionDays,
            GlauxConfig.MaxRecycleBinRetentionDays);
        var expiresAt = now.AddDays(retentionDays);

        string? auxSnapshotDir = null;
        if (!string.IsNullOrWhiteSpace(sourceAuxiliaryDirectory) && Directory.Exists(sourceAuxiliaryDirectory))
        {
            auxSnapshotDir = Path.Combine(_paths.GetGlauxRecycleArtifactsDirectory(), id);
            await Task.Run(() => CopyDirectoryRecursive(sourceAuxiliaryDirectory, auxSnapshotDir), cancellationToken)
                .ConfigureAwait(false);
        }

        var item = new GlauxRecycleItem(
            Id: id,
            Kind: kind,
            OriginalId: originalId,
            DisplayTitle: string.IsNullOrWhiteSpace(displayTitle) ? originalId : displayTitle,
            WorkspaceId: workspaceId,
            DeletedBySource: deletedBySource,
            Reason: reason ?? string.Empty,
            PayloadJson: payloadJson ?? string.Empty,
            AuxiliaryPayloadPath: auxSnapshotDir,
            DeletedAtUtc: now,
            ExpiresAtUtc: expiresAt,
            RestoredAtUtc: null);

        await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO glaux_recycle_bin
                    (id, kind, original_id, display_title, workspace_id, deleted_by_source, reason,
                     payload_json, auxiliary_payload_path, deleted_at_utc, expires_at_utc, restored_at_utc)
                VALUES
                    ($id, $kind, $orig, $title, $ws, $src, $reason, $payload, $aux, $del, $exp, NULL)
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$kind", (int)item.Kind);
            cmd.Parameters.AddWithValue("$orig", item.OriginalId);
            cmd.Parameters.AddWithValue("$title", item.DisplayTitle);
            cmd.Parameters.AddWithValue("$ws", (object?)item.WorkspaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$src", (int)item.DeletedBySource);
            cmd.Parameters.AddWithValue("$reason", item.Reason);
            cmd.Parameters.AddWithValue("$payload", item.PayloadJson);
            cmd.Parameters.AddWithValue("$aux", (object?)item.AuxiliaryPayloadPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$del", item.DeletedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$exp", item.ExpiresAtUtc.ToString("O"));
            cmd.ExecuteNonQuery();
        }, cancellationToken).ConfigureAwait(false);

        RecycleBinChanged?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public Task<IReadOnlyList<GlauxRecycleItem>> ListAsync(
        GlauxRecycleKind? kind = null,
        bool includeRestored = false,
        CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync<IReadOnlyList<GlauxRecycleItem>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            var conds = new List<string>();
            if (!includeRestored) conds.Add("restored_at_utc IS NULL");
            if (kind.HasValue)
            {
                conds.Add("kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)kind.Value);
            }
            var where = conds.Count > 0 ? $"WHERE {string.Join(" AND ", conds)}" : string.Empty;
            cmd.CommandText = $"""
                SELECT id, kind, original_id, display_title, workspace_id, deleted_by_source, reason,
                       payload_json, auxiliary_payload_path, deleted_at_utc, expires_at_utc, restored_at_utc
                FROM glaux_recycle_bin
                {where}
                ORDER BY deleted_at_utc DESC
                LIMIT 300
                """;
            var list = new List<GlauxRecycleItem>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadItem(r));
            return list;
        }, cancellationToken);
    }

    public Task<GlauxRecycleItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        return _db.RunReadAsync<GlauxRecycleItem?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, kind, original_id, display_title, workspace_id, deleted_by_source, reason,
                       payload_json, auxiliary_payload_path, deleted_at_utc, expires_at_utc, restored_at_utc
                FROM glaux_recycle_bin
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadItem(r) : null;
        }, cancellationToken);
    }

    public async Task<bool> MarkRestoredAsync(string id, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var updated = await _db.RunWriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE glaux_recycle_bin SET restored_at_utc = $ts WHERE id = $id AND restored_at_utc IS NULL";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ts", now.ToString("O"));
            return cmd.ExecuteNonQuery() > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (updated) RecycleBinChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset? nowUtc = null, CancellationToken cancellationToken = default)
    {
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O");
        var expired = await _db.RunWriteAsync(conn =>
        {
            var victims = new List<(string Id, string? AuxPath)>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT id, auxiliary_payload_path FROM glaux_recycle_bin WHERE expires_at_utc <= $cutoff";
                sel.Parameters.AddWithValue("$cutoff", cutoff);
                using var r = sel.ExecuteReader();
                while (r.Read()) victims.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
            }
            if (victims.Count == 0) return victims;

            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM glaux_recycle_bin WHERE expires_at_utc <= $cutoff";
            del.Parameters.AddWithValue("$cutoff", cutoff);
            del.ExecuteNonQuery();
            return victims;
        }, cancellationToken).ConfigureAwait(false);

        foreach (var (_, aux) in expired)
        {
            TryDeleteAuxDirectory(aux);
        }

        if (expired.Count > 0)
        {
            _logger.Information("Purged {Count} expired Glaux recycle bin item(s)", expired.Count);
            RecycleBinChanged?.Invoke(this, EventArgs.Empty);
        }
        return expired.Count;
    }

    public async Task<bool> PermanentlyDeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var auxPath = await _db.RunWriteAsync(conn =>
        {
            string? aux = null;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT auxiliary_payload_path FROM glaux_recycle_bin WHERE id = $id";
                sel.Parameters.AddWithValue("$id", id);
                var obj = sel.ExecuteScalar();
                if (obj is string s) aux = s;
            }
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM glaux_recycle_bin WHERE id = $id";
            del.Parameters.AddWithValue("$id", id);
            return del.ExecuteNonQuery() > 0 ? (true, aux) : (false, (string?)null);
        }, cancellationToken).ConfigureAwait(false);

        if (!auxPath.Item1) return false;
        TryDeleteAuxDirectory(auxPath.Item2);
        RecycleBinChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void TryDeleteAuxDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to clean Glaux recycle bin artifact directory {Path}", path);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    private static GlauxRecycleItem ReadItem(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        Id: r.GetString(0),
        Kind: (GlauxRecycleKind)r.GetInt32(1),
        OriginalId: r.GetString(2),
        DisplayTitle: r.GetString(3),
        WorkspaceId: r.IsDBNull(4) ? null : r.GetString(4),
        DeletedBySource: (GlauxTriggerSource)r.GetInt32(5),
        Reason: r.GetString(6),
        PayloadJson: r.GetString(7),
        AuxiliaryPayloadPath: r.IsDBNull(8) ? null : r.GetString(8),
        DeletedAtUtc: DateTimeOffset.Parse(r.GetString(9)),
        ExpiresAtUtc: DateTimeOffset.Parse(r.GetString(10)),
        RestoredAtUtc: r.IsDBNull(11) ? null : DateTimeOffset.Parse(r.GetString(11)));
}
