using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 永续原始对话回忆引擎：
/// - 增量将 <c>glaux_messages</c> 按完整回合切片写入 <c>glaux_memory_chunks</c> 与 <c>glaux_fts</c>；
/// - 三路召回：稠密余弦向量 + FTS5 BM25（CJK bigram 适配）+ 精确子串关键词，支持时间/工作区/来源过滤；
/// - RRF 融合 + 轻度时间衰减加权；无 Embedding 模型时自动无报错退化为 BM25 + 关键词。
/// </summary>
public sealed class GlauxMemoryIndexService : IGlauxMemoryIndexService, IDisposable
{
    private const string LastIndexedSeqKey = "memory_index_last_seq_id";
    private const double RrfK = 60.0;
    private const int MaxChunkChars = 900;
    private const int CandidatePerChannel = 30;
    private const double MinDenseSimilarity = 0.28;

    private readonly GlauxDatabase _db;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IEmbeddingService? _embeddingService;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    public GlauxMemoryIndexService(
        GlauxDatabase db,
        IGlauxThreadStore threadStore,
        ILogger logger,
        IEmbeddingService? embeddingService = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _logger = logger.ForContext<GlauxMemoryIndexService>();
        _embeddingService = embeddingService;
    }

    public async Task<int> IndexPendingAsync(CancellationToken cancellationToken = default)
    {
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rawWatermark = await _threadStore.GetStateValueAsync(LastIndexedSeqKey, cancellationToken).ConfigureAwait(false);
            var afterSeq = long.TryParse(rawWatermark, out var parsed) ? parsed : 0L;
            var totalIndexed = 0;

            while (true)
            {
                var batch = await _threadStore.GetUnindexedMessagesAsync(afterSeq, 200, cancellationToken).ConfigureAwait(false);
                if (batch.Count == 0) break;

                var chunks = BuildTurnChunks(batch);
                var embeddingsOn = _embeddingService is { IsConfigured: true };
                var enriched = new List<GlauxMemoryChunk>(chunks.Count);

                foreach (var chunk in chunks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    float[]? vec = null;
                    if (embeddingsOn)
                    {
                        try
                        {
                            vec = await _embeddingService!.GenerateEmbeddingAsync(chunk.ContentText).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(ex, "Glaux memory embedding failed for chunk {ChunkId}; keeping BM25/keyword index", chunk.ChunkId);
                        }
                    }
                    enriched.Add(chunk with { Embedding = vec });
                }

                var newWatermark = batch[^1].SeqId;
                await _db.RunWriteAsync(conn =>
                {
                    using var tx = conn.BeginTransaction();
                    foreach (var c in enriched)
                    {
                        using (var delFts = conn.CreateCommand())
                        {
                            delFts.Transaction = tx;
                            delFts.CommandText = "DELETE FROM glaux_fts WHERE chunk_id = $cid";
                            delFts.Parameters.AddWithValue("$cid", c.ChunkId);
                            delFts.ExecuteNonQuery();
                        }

                        using (var ins = conn.CreateCommand())
                        {
                            ins.Transaction = tx;
                            ins.CommandText = """
                                INSERT INTO glaux_memory_chunks
                                    (chunk_id, start_seq_id, end_seq_id, chapter_id, workspace_id, trigger_source,
                                     timestamp_utc, content_text, cjk_tokens, embedding, embed_model)
                                VALUES
                                    ($cid, $s, $e, $ch, $ws, $src, $ts, $txt, $cjk, $emb, $model)
                                ON CONFLICT(chunk_id) DO UPDATE SET
                                    end_seq_id = excluded.end_seq_id,
                                    chapter_id = excluded.chapter_id,
                                    workspace_id = excluded.workspace_id,
                                    content_text = excluded.content_text,
                                    cjk_tokens = excluded.cjk_tokens,
                                    embedding = COALESCE(excluded.embedding, glaux_memory_chunks.embedding)
                                """;
                            ins.Parameters.AddWithValue("$cid", c.ChunkId);
                            ins.Parameters.AddWithValue("$s", c.StartSeqId);
                            ins.Parameters.AddWithValue("$e", c.EndSeqId);
                            ins.Parameters.AddWithValue("$ch", (object?)c.ChapterId ?? DBNull.Value);
                            ins.Parameters.AddWithValue("$ws", (object?)c.WorkspaceId ?? DBNull.Value);
                            ins.Parameters.AddWithValue("$src", (int)c.TriggerSource);
                            ins.Parameters.AddWithValue("$ts", c.TimestampUtc.ToUniversalTime().ToString("O"));
                            ins.Parameters.AddWithValue("$txt", c.ContentText);
                            ins.Parameters.AddWithValue("$cjk", c.CjkTokens);
                            ins.Parameters.AddWithValue("$emb", c.Embedding != null ? SerializeFloats(c.Embedding) : (object)DBNull.Value);
                            ins.Parameters.AddWithValue("$model", c.Embedding != null ? "configured" : (object)DBNull.Value);
                            ins.ExecuteNonQuery();
                        }

                        using (var fts = conn.CreateCommand())
                        {
                            fts.Transaction = tx;
                            fts.CommandText = "INSERT INTO glaux_fts (chunk_id, content_text, cjk_tokens) VALUES ($cid, $txt, $cjk)";
                            fts.Parameters.AddWithValue("$cid", c.ChunkId);
                            fts.Parameters.AddWithValue("$txt", c.ContentText);
                            fts.Parameters.AddWithValue("$cjk", c.CjkTokens);
                            fts.ExecuteNonQuery();
                        }
                    }

                    using (var wm = conn.CreateCommand())
                    {
                        wm.Transaction = tx;
                        wm.CommandText = """
                            INSERT INTO glaux_state (key, value) VALUES ($k, $v)
                            ON CONFLICT(key) DO UPDATE SET value = excluded.value
                            """;
                        wm.Parameters.AddWithValue("$k", LastIndexedSeqKey);
                        wm.Parameters.AddWithValue("$v", newWatermark.ToString());
                        wm.ExecuteNonQuery();
                    }
                    tx.Commit();
                }, cancellationToken).ConfigureAwait(false);

                totalIndexed += enriched.Count;
                afterSeq = newWatermark;
                if (batch.Count < 200) break;
            }

            return totalIndexed;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task<IReadOnlyList<GlauxMemoryRecallHit>> RecallAsync(
        string query,
        DateTimeOffset? sinceUtc = null,
        DateTimeOffset? untilUtc = null,
        string? workspaceId = null,
        GlauxTriggerSource? source = null,
        string mode = "hybrid",
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        // 查询前增量补齐最新消息索引，保证刚聊完的内容立即可被回忆。
        await IndexPendingAsync(cancellationToken).ConfigureAwait(false);

        var trimmed = query.Trim();
        var boundedLimit = Math.Clamp(limit, 1, 25);
        var normalizedMode = (mode ?? "hybrid").Trim().ToLowerInvariant();
        var useDense = normalizedMode != "keyword" && _embeddingService is { IsConfigured: true };
        var useSparse = normalizedMode != "vector";

        float[]? queryVec = null;
        if (useDense)
        {
            try
            {
                queryVec = await _embeddingService!.GenerateEmbeddingAsync(trimmed).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Glaux recall query embedding failed; degrading to BM25+keyword");
            }
        }

        var loaded = await _db.RunReadAsync(conn =>
        {
            var chunks = LoadFilteredChunks(conn, sinceUtc, untilUtc, workspaceId, source);
            var byId = chunks.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
            var bm25Order = useSparse ? QueryFtsRankedIds(conn, trimmed, byId.Keys) : new List<string>();
            return (Chunks: chunks, ById: byId, Bm25Ids: bm25Order);
        }, cancellationToken).ConfigureAwait(false);

        if (loaded.Chunks.Count == 0) return [];

        var rrf = new Dictionary<string, double>(StringComparer.Ordinal);

        // 1) 稠密语义向量召回
        var denseCount = 0;
        if (queryVec != null && _embeddingService != null)
        {
            var denseHits = loaded.Chunks
                .Where(c => c.Embedding != null && c.Embedding.Length == queryVec.Length)
                .Select(c => (c.ChunkId, Sim: (double)_embeddingService.CosineSimilarity(queryVec, c.Embedding!)))
                .Where(x => !double.IsNaN(x.Sim) && x.Sim >= MinDenseSimilarity)
                .OrderByDescending(x => x.Sim)
                .Take(CandidatePerChannel)
                .ToList();
            denseCount = denseHits.Count;
            for (var i = 0; i < denseHits.Count; i++)
            {
                var id = denseHits[i].ChunkId;
                rrf[id] = rrf.GetValueOrDefault(id) + 1.0 / (RrfK + i + 1);
            }
        }

        // 2) 稀疏 FTS5 BM25（CJK bigram + ASCII）召回
        if (useSparse)
        {
            for (var i = 0; i < loaded.Bm25Ids.Count; i++)
            {
                var id = loaded.Bm25Ids[i];
                rrf[id] = rrf.GetValueOrDefault(id) + 1.0 / (RrfK + i + 1);
            }

            // 3) 精确子串关键词通道（兜底带标点/路径/报错码的字面检索）
            var exactHits = loaded.Chunks
                .Where(c => c.ContentText.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.TimestampUtc)
                .Take(CandidatePerChannel)
                .ToList();
            for (var i = 0; i < exactHits.Count; i++)
            {
                var id = exactHits[i].ChunkId;
                rrf[id] = rrf.GetValueOrDefault(id) + 1.25 / (RrfK + i + 1);
            }
        }

        if (rrf.Count == 0) return [];

        var now = DateTimeOffset.UtcNow;
        var retrievalMode = queryVec != null && denseCount > 0
            ? (useSparse ? "hybrid(vector+bm25+keyword)" : "vector")
            : "bm25+keyword";

        return rrf
            .Select(kv =>
            {
                var chunk = loaded.ById[kv.Key];
                var ageDays = Math.Max(0.0, (now - chunk.TimestampUtc).TotalDays);
                var recencyBoost = 1.0 + 0.15 * Math.Exp(-ageDays / 30.0);
                var score = Math.Round(kv.Value * recencyBoost, 6);
                return new GlauxMemoryRecallHit(
                    ChunkId: chunk.ChunkId,
                    StartSeqId: chunk.StartSeqId,
                    EndSeqId: chunk.EndSeqId,
                    ChapterId: chunk.ChapterId,
                    WorkspaceId: chunk.WorkspaceId,
                    TriggerSource: chunk.TriggerSource,
                    TimestampUtc: chunk.TimestampUtc,
                    Snippet: BuildSnippet(chunk.ContentText, trimmed, 360),
                    Score: score,
                    RetrievalMode: retrievalMode);
            })
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.EndSeqId)
            .Take(boundedLimit)
            .ToArray();
    }

    private static List<GlauxMemoryChunk> BuildTurnChunks(IReadOnlyList<GlauxMessageRecord> messages)
    {
        var chunks = new List<GlauxMemoryChunk>();
        var sb = new StringBuilder();
        long startSeq = 0;
        long endSeq = 0;
        string? chapterId = null;
        string? workspaceId = null;
        var source = GlauxTriggerSource.UserChat;
        var ts = DateTimeOffset.UtcNow;

        void Flush()
        {
            if (sb.Length == 0 || startSeq <= 0) return;
            var text = sb.ToString().Trim();
            sb.Clear();
            if (string.IsNullOrWhiteSpace(text)) return;
            var cjk = GlauxCjkTokenizer.TokenizeForFts(text);
            chunks.Add(new GlauxMemoryChunk(
                ChunkId: $"chunk-{startSeq}-{endSeq}",
                StartSeqId: startSeq,
                EndSeqId: endSeq,
                ChapterId: chapterId,
                WorkspaceId: workspaceId,
                TriggerSource: source,
                TimestampUtc: ts,
                ContentText: text,
                CjkTokens: cjk,
                Embedding: null));
            startSeq = 0;
            endSeq = 0;
            workspaceId = null;
        }

        foreach (var msg in messages)
        {
            // 跳过原始冗长工具结果载荷，保留所有用户/助手/主动卡片/简报正文
            if (msg.Kind == GlauxMessageKind.Tool || string.Equals(msg.Role, "tool", StringComparison.OrdinalIgnoreCase))
                continue;
            var content = (msg.Content ?? string.Empty).Trim();
            var attachments = GlauxMessageMetadata.ParseAttachments(msg.MetadataJson);
            if (attachments.Count > 0)
            {
                var names = string.Join("、", attachments.Select(a => a.DisplayName));
                content = string.IsNullOrEmpty(content)
                    ? $"[附件：{names}]"
                    : $"{content} [附件：{names}]";
            }
            if (string.IsNullOrEmpty(content)) continue;

            var line = $"[{msg.Role}] {content}";
            var msgWs = TryExtractWorkspaceId(msg.MetadataJson);

            // 跨工作区、跨触发来源、跨章节、跨显著时间间隔（>=20分钟）、新用户轮且已达一定长度、或超长时独立切块
            var metadataChanged = startSeq > 0
                && ((!string.IsNullOrEmpty(msgWs) && !string.IsNullOrEmpty(workspaceId)
                     && !string.Equals(msgWs, workspaceId, StringComparison.Ordinal))
                    || msg.TriggerSource != source
                    || !string.Equals(msg.ChapterId, chapterId, StringComparison.Ordinal)
                    || Math.Abs((msg.TimestampUtc - ts).TotalMinutes) >= 20);
            var startsNewTurn = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) && sb.Length >= 260;
            var exceedsLimit = sb.Length > 0 && sb.Length + line.Length > MaxChunkChars;
            if (metadataChanged || startsNewTurn || exceedsLimit) Flush();

            if (startSeq == 0)
            {
                startSeq = msg.SeqId;
                chapterId = msg.ChapterId;
                source = msg.TriggerSource;
                ts = msg.TimestampUtc;
                workspaceId = msgWs;
            }
            else if (workspaceId == null && msgWs != null)
            {
                workspaceId = msgWs;
            }

            endSeq = msg.SeqId;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(line.Length > 1400 ? line[..1400] + "…" : line);
        }

        Flush();
        return chunks;
    }

    private static List<GlauxMemoryChunk> LoadFilteredChunks(
        SqliteConnection conn,
        DateTimeOffset? sinceUtc,
        DateTimeOffset? untilUtc,
        string? workspaceId,
        GlauxTriggerSource? source)
    {
        using var cmd = conn.CreateCommand();
        var conds = new List<string>();
        if (sinceUtc.HasValue)
        {
            conds.Add("timestamp_utc >= $since");
            cmd.Parameters.AddWithValue("$since", sinceUtc.Value.ToUniversalTime().ToString("O"));
        }
        if (untilUtc.HasValue)
        {
            conds.Add("timestamp_utc <= $until");
            cmd.Parameters.AddWithValue("$until", untilUtc.Value.ToUniversalTime().ToString("O"));
        }
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            conds.Add("workspace_id = $ws");
            cmd.Parameters.AddWithValue("$ws", workspaceId.Trim());
        }
        if (source.HasValue)
        {
            conds.Add("trigger_source = $src");
            cmd.Parameters.AddWithValue("$src", (int)source.Value);
        }
        var where = conds.Count > 0 ? $"WHERE {string.Join(" AND ", conds)}" : string.Empty;
        cmd.CommandText = $"""
            SELECT chunk_id, start_seq_id, end_seq_id, chapter_id, workspace_id, trigger_source,
                   timestamp_utc, content_text, cjk_tokens, embedding
            FROM glaux_memory_chunks
            {where}
            ORDER BY end_seq_id DESC
            LIMIT 4000
            """;
        var list = new List<GlauxMemoryChunk>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            float[]? emb = null;
            if (!r.IsDBNull(9))
            {
                var bytes = (byte[])r.GetValue(9);
                emb = DeserializeFloats(bytes);
            }
            list.Add(new GlauxMemoryChunk(
                ChunkId: r.GetString(0),
                StartSeqId: r.GetInt64(1),
                EndSeqId: r.GetInt64(2),
                ChapterId: r.IsDBNull(3) ? null : r.GetString(3),
                WorkspaceId: r.IsDBNull(4) ? null : r.GetString(4),
                TriggerSource: (GlauxTriggerSource)r.GetInt32(5),
                TimestampUtc: DateTimeOffset.Parse(r.GetString(6)),
                ContentText: r.GetString(7),
                CjkTokens: r.GetString(8),
                Embedding: emb));
        }
        return list;
    }

    private List<string> QueryFtsRankedIds(SqliteConnection conn, string query, ICollection<string> allowedIds)
    {
        var match = GlauxCjkTokenizer.BuildSafeFtsMatchQuery(query);
        if (string.IsNullOrEmpty(match)) return [];
        var allowed = allowedIds as HashSet<string> ?? new HashSet<string>(allowedIds, StringComparer.Ordinal);
        var hits = new List<string>();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chunk_id
                FROM glaux_fts
                WHERE glaux_fts MATCH $q
                ORDER BY bm25(glaux_fts) ASC
                LIMIT 120
                """;
            cmd.Parameters.AddWithValue("$q", match);
            using var r = cmd.ExecuteReader();
            while (r.Read() && hits.Count < CandidatePerChannel)
            {
                var id = r.GetString(0);
                if (allowed.Contains(id)) hits.Add(id);
            }
        }
        catch (SqliteException ex)
        {
            _logger.Debug(ex, "Glaux FTS5 query skipped for '{Query}'", query);
        }
        return hits;
    }

    private static string? TryExtractWorkspaceId(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("workspaceId", out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                var ws = el.GetString();
                return string.IsNullOrWhiteSpace(ws) ? null : ws.Trim();
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON or unrelated metadata safely.
        }
        return null;
    }

    private static string BuildSnippet(string text, string query, int maxChars)
    {
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (flat.Length <= maxChars) return flat;
        var idx = flat.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            foreach (var term in GlauxCjkTokenizer.ExtractQueryTerms(query))
            {
                idx = flat.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) break;
            }
        }
        if (idx < 0) return flat[..maxChars] + "…";
        var start = Math.Max(0, idx - maxChars / 3);
        var len = Math.Min(maxChars, flat.Length - start);
        return (start > 0 ? "…" : string.Empty) + flat.Substring(start, len) + (start + len < flat.Length ? "…" : string.Empty);
    }

    private static byte[] SerializeFloats(float[] values)
    {
        var bytes = new byte[values.Length * sizeof(float)];
        MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes);
        return bytes;
    }

    private static float[]? DeserializeFloats(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) return null;
        var arr = new float[bytes.Length / sizeof(float)];
        MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).CopyTo(arr);
        return arr;
    }

    public void Dispose() => _indexLock.Dispose();
}
