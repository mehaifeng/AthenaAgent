using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 专属 SQLite WAL 数据库底座（<c>AthenaData/Glaux/glaux.db</c>）。
/// 所有 Glaux 存储服务（永续对话、冷章节、混合回忆索引、轻备忘、全量操作账本、可逆回收站、每日预算）
/// 共用同一连接串与写闸门，绝不污染普通 <c>conversations.db</c> 与 Rule-2 消息白名单。
/// </summary>
public sealed class GlauxDatabase : IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ILogger _logger;
    private bool _disposed;

    public string DatabasePath { get; }
    public string ConnectionString { get; }

    public GlauxDatabase(IPlatformPathService platformPathService, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(platformPathService);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger.ForContext<GlauxDatabase>();
        var glauxDir = platformPathService.GetGlauxDirectory();
        Directory.CreateDirectory(glauxDir);
        DatabasePath = platformPathService.GetGlauxDatabaseFilePath();
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    public SqliteConnection OpenConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public async Task<T> RunWriteAsync<T>(Func<SqliteConnection, T> action, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var conn = OpenConnection();
                return action(conn);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RunWriteAsync(Action<SqliteConnection> action, CancellationToken cancellationToken = default)
    {
        await RunWriteAsync(conn =>
        {
            action(conn);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<T> RunReadAsync<T>(Func<SqliteConnection, T> action, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            using var conn = OpenConnection();
            return action(conn);
        }, cancellationToken);
    }

    private void InitializeSchema()
    {
        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS glaux_messages (
                seq_id INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                role TEXT NOT NULL,
                kind INTEGER NOT NULL,
                trigger_source INTEGER NOT NULL,
                content TEXT NOT NULL,
                tool_call_id TEXT NULL,
                tool_calls_json TEXT NULL,
                reasoning_content TEXT NULL,
                metadata_json TEXT NULL,
                timestamp_utc TEXT NOT NULL,
                chapter_id TEXT NULL,
                is_cleared_tool_result INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_messages_chapter_seq
                ON glaux_messages(chapter_id, seq_id);
            CREATE INDEX IF NOT EXISTS ix_glaux_messages_ts
                ON glaux_messages(timestamp_utc DESC);

            CREATE TABLE IF NOT EXISTS glaux_chapters (
                chapter_id TEXT PRIMARY KEY,
                start_seq_id INTEGER NOT NULL,
                end_seq_id INTEGER NOT NULL,
                message_count INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                summary TEXT NOT NULL,
                pre_compression_tokens INTEGER NOT NULL DEFAULT 0,
                focus_hint TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_chapters_seq
                ON glaux_chapters(end_seq_id DESC);

            CREATE TABLE IF NOT EXISTS glaux_state (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS glaux_notes (
                id TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                content TEXT NOT NULL,
                workspace_id TEXT NULL,
                due_at_utc TEXT NULL,
                source TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NULL,
                is_fired INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_notes_kind_due
                ON glaux_notes(kind, is_fired, due_at_utc);

            CREATE TABLE IF NOT EXISTS glaux_audit_log (
                seq_id INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                timestamp_utc TEXT NOT NULL,
                trigger_source INTEGER NOT NULL,
                action_type TEXT NOT NULL,
                tool_name TEXT NULL,
                target_type TEXT NULL,
                target_id TEXT NULL,
                summary TEXT NOT NULL,
                arguments_preview TEXT NULL,
                result_summary TEXT NULL,
                succeeded INTEGER NOT NULL DEFAULT 1,
                duration_ms INTEGER NOT NULL DEFAULT 0,
                recycle_bin_id TEXT NULL,
                is_undone INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_audit_ts
                ON glaux_audit_log(seq_id DESC);
            CREATE INDEX IF NOT EXISTS ix_glaux_audit_recycle
                ON glaux_audit_log(recycle_bin_id);

            CREATE TABLE IF NOT EXISTS glaux_recycle_bin (
                id TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                original_id TEXT NOT NULL,
                display_title TEXT NOT NULL,
                workspace_id TEXT NULL,
                deleted_by_source INTEGER NOT NULL,
                reason TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                auxiliary_payload_path TEXT NULL,
                deleted_at_utc TEXT NOT NULL,
                expires_at_utc TEXT NOT NULL,
                restored_at_utc TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_recycle_expires
                ON glaux_recycle_bin(restored_at_utc, expires_at_utc);

            CREATE TABLE IF NOT EXISTS glaux_daily_budget (
                date_key TEXT PRIMARY KEY,
                autonomous_runs INTEGER NOT NULL DEFAULT 0,
                autonomous_tokens INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS glaux_memory_chunks (
                chunk_id TEXT PRIMARY KEY,
                start_seq_id INTEGER NOT NULL,
                end_seq_id INTEGER NOT NULL,
                chapter_id TEXT NULL,
                workspace_id TEXT NULL,
                trigger_source INTEGER NOT NULL,
                timestamp_utc TEXT NOT NULL,
                content_text TEXT NOT NULL,
                cjk_tokens TEXT NOT NULL,
                embedding BLOB NULL,
                embed_model TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_glaux_chunks_seq
                ON glaux_memory_chunks(end_seq_id DESC);
            CREATE INDEX IF NOT EXISTS ix_glaux_chunks_ws_ts
                ON glaux_memory_chunks(workspace_id, timestamp_utc DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS glaux_fts USING fts5(
                chunk_id UNINDEXED,
                content_text,
                cjk_tokens,
                tokenize = 'unicode61'
            );
            """;
        cmd.ExecuteNonQuery();
        _logger.Information("Glaux SQLite database initialized at {Path}", DatabasePath);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeGate.Dispose();
    }
}
