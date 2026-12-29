using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;

internal static class GlauxMemoryTests
{
    public static async Task TestCjkBm25AndKeywordRecallWithMetadataFiltersAsync()
    {
        using var env = new GlauxCoreTests.TempGlauxEnv();
        var store = new GlauxThreadStore(env.Db);
        // 未配 Embedding 服务：自动优雅降级为 CJK-BM25 + 精确关键词
        using var index = new GlauxMemoryIndexService(env.Db, store, env.Logger, embeddingService: null);

        var t0 = DateTimeOffset.UtcNow.AddDays(-20);
        await Append(store, "user", "Smart-Bidding-Tool 项目 83 解析报错是因为扫描表格超过单次页数上限。", t0, "{\"workspaceId\":\"ws-bid\"}", GlauxTriggerSource.UserChat);
        await Append(store, "assistant", "已记录，分支 fix/project-83-paging 修复了分页合并，并保留了苏ICP备16000727号页脚。", t0.AddMinutes(1), "{\"workspaceId\":\"ws-bid\"}", GlauxTriggerSource.UserChat);

        var t1 = DateTimeOffset.UtcNow.AddDays(-2);
        await Append(store, "user", "Tender-Intel-Skill 下午 15:25 那轮有两条标讯遇到 QUOTA_EXCEEDED。", t1, "{\"workspaceId\":\"ws-tender\"}", GlauxTriggerSource.ProactiveExploration);
        await Append(store, "assistant", "已复核配额记录，明天 09:25 前会自动检查一次。", t1.AddMinutes(1), "{\"workspaceId\":\"ws-tender\"}", GlauxTriggerSource.ProactiveExploration);

        var indexed = await index.IndexPendingAsync();
        Assert(indexed >= 2, $"Expected at least 2 indexed chunks, got {indexed}");

        // 1) 中文子词 BM25 命中（验证 CJK bigram 分词有效，不是整句匹配）
        var cjkHits = await index.RecallAsync("页脚备案");
        Assert(cjkHits.Count >= 1 && cjkHits[0].Snippet.Contains("苏ICP备16000727号"), "CJK bigram BM25 recall failed on '页脚备案'.");
        Assert(cjkHits[0].RetrievalMode == "bm25+keyword", "Without embedding service, mode must degrade to bm25+keyword.");

        // 2) 带特殊符号的精确关键词命中
        var exactHits = await index.RecallAsync("fix/project-83-paging", mode: "keyword");
        Assert(exactHits.Count == 1 && exactHits[0].WorkspaceId == "ws-bid", "Exact keyword recall failed for branch name.");

        // 3) 按工作区与时间窗口过滤
        var recentOnly = await index.RecallAsync("标讯配额", sinceUtc: DateTimeOffset.UtcNow.AddDays(-5), workspaceId: "ws-tender");
        Assert(recentOnly.Count == 1 && recentOnly[0].TriggerSource == GlauxTriggerSource.ProactiveExploration, "Workspace + time filter mismatch.");

        var wrongWs = await index.RecallAsync("项目 83", workspaceId: "ws-tender");
        Assert(wrongWs.Count == 0, "Workspace filter leaked cross-workspace chunk.");
    }

    public static async Task TestHybridVectorSemanticRecallAsync()
    {
        using var env = new GlauxCoreTests.TempGlauxEnv();
        var store = new GlauxThreadStore(env.Db);
        var fakeEmbed = new FakeSemanticEmbeddingService();
        using var index = new GlauxMemoryIndexService(env.Db, store, env.Logger, fakeEmbed);

        await Append(store, "user", "周末想吃火锅，最好是番茄鸳鸯锅。", DateTimeOffset.UtcNow.AddDays(-10));
        await Append(store, "assistant", "记下了，你偏爱清淡番茄汤底。", DateTimeOffset.UtcNow.AddDays(-10).AddMinutes(1));
        await Append(store, "user", "明天上线前把数据库连接池调大到 32。", DateTimeOffset.UtcNow.AddDays(-1));
        await Append(store, "assistant", "好的，会核对 PostgreSQL 生产配置。", DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(1));

        await index.IndexPendingAsync();

        // 查询词完全不含“火锅/番茄”，仅靠语义向量命中
        var hits = await index.RecallAsync("dinner soup preference");
        Assert(hits.Count >= 1, "Semantic vector recall returned no hits.");
        Assert(hits[0].Snippet.Contains("番茄"), $"Expected semantic food chunk first, got: {hits[0].Snippet}");
        Assert(hits[0].RetrievalMode.Contains("vector", StringComparison.OrdinalIgnoreCase), $"Expected vector mode, got: {hits[0].RetrievalMode}");
    }

    public static async Task TestSlidingTailCompactionAndVerbatimToolRecallAsync()
    {
        using var env = new GlauxCoreTests.TempGlauxEnv();
        var store = new GlauxThreadStore(env.Db);
        using var index = new GlauxMemoryIndexService(env.Db, store, env.Logger, embeddingService: null);
        var compactor = new GlauxCompactionCoordinator(store, index, env.ConfigService, env.Logger);
        var notes = new GlauxNoteStore(env.Db);
        var bin = new GlauxRecycleBin(env.Db, env.Paths, env.ConfigService, env.Logger);
        var audit = new GlauxAuditLedger(env.Db);
        var funcs = new GlauxMemoryFunctions(index, store, notes, bin, audit, env.Logger);

        // 写入 10 轮对话（含一条大体积旧工具输出在早期轮次中）
        for (var round = 1; round <= 10; round++)
        {
            var ts = DateTimeOffset.UtcNow.AddHours(-12 + round);
            var secret = round == 2 ? " [关键口令: ATHENA-ORBIT-42]" : string.Empty;
            await Append(store, "user", $"第 {round} 轮用户需求讨论{secret}", ts);
            if (round == 2)
            {
                await store.AppendMessageAsync(new GlauxMessageRecord(
                    0, $"tool-{round}", "tool", GlauxMessageKind.Tool, GlauxTriggerSource.UserChat,
                    new string('X', 3000), "call_2", null, null, null, ts.AddSeconds(5), null, false));
            }
            await Append(store, "assistant", $"第 {round} 轮 Glaux 结论记录", ts.AddSeconds(10));
        }

        // 执行滑动热尾压缩：保留最近 4 轮（第 7~10 轮），封存第 1~6 轮进入冷章节
        var outcome = await compactor.CompactIfNeededAsync(
            preCompressionTokens: 150_000,
            summarizeAsync: (_, sealedMsgs, _) => Task.FromResult($"摘要覆盖 {sealedMsgs.Count} 条旧消息。"),
            keepTailRoundsOverride: 4);

        Assert(outcome.Compacted, "Compaction should execute when active rounds exceed sliding tail.");
        Assert(outcome.ClearedToolResultCount == 1, $"Expected 1 old bulky tool result cleared, got {outcome.ClearedToolResultCount}.");
        Assert(outcome.RetainedTailMessageCount == 8, $"Expected 4 rounds (8 msgs) retained in hot tail, got {outcome.RetainedTailMessageCount}.");

        var active = await store.GetActiveContextMessagesAsync();
        Assert(active.Count == 8 && active[0].Content.Contains("第 7 轮"), "Hot tail should start cleanly at round 7.");

        // 即使第 2 轮已封存进冷章节，通过 glaux_recall_history + glaux_read_history_slice 仍可 100% 捞回原话
        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat))
        {
            var recallRes = await funcs.RecallHistoryAsync("ATHENA-ORBIT-42");
            Assert(recallRes.Success && recallRes.Message.Contains("Found 1"), $"Recall tool failed: {recallRes.Message}");

            var hits = await index.RecallAsync("ATHENA-ORBIT-42");
            Assert(hits.Count == 1, "Direct index check should find sealed round 2.");

            var sliceRes = await funcs.ReadHistorySliceAsync(hits[0].StartSeqId, before: 1, after: 2);
            Assert(sliceRes.Success && sliceRes.SerializeRaw().Contains("ATHENA-ORBIT-42"), "Verbatim slice read failed on sealed chapter.");

            // 顺带验证轻备忘保存与软删回收站闭环
            var saveNote = await funcs.SaveNoteAsync("reminder", "明天下午三点复查标讯", "ws-tender", DateTimeOffset.UtcNow.AddHours(6).ToString("O"));
            Assert(saveNote.Success, "SaveNoteAsync failed.");
            var listed = await notes.ListAsync(GlauxNoteKind.Reminder);
            Assert(listed.Count == 1, "Saved reminder missing.");
            var delNote = await funcs.ManageNoteAsync(listed[0].Id, "delete", "测试删除");
            Assert(delNote.Success, "Soft-delete note failed.");
            Assert((await bin.ListAsync(GlauxRecycleKind.Note)).Count == 1, "Deleted note must land in GlauxRecycleBin.");
        }
    }

    private static Task<GlauxMessageRecord> Append(
        GlauxThreadStore store,
        string role,
        string content,
        DateTimeOffset ts,
        string? metadataJson = null,
        GlauxTriggerSource source = GlauxTriggerSource.UserChat)
    {
        var kind = role == "user" ? GlauxMessageKind.User : GlauxMessageKind.Assistant;
        return store.AppendMessageAsync(new GlauxMessageRecord(
            0, Guid.NewGuid().ToString("N"), role, kind, source, content,
            null, null, null, metadataJson, ts, null, false));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"GlauxMemoryTests assertion failed: {message}");
    }

    private sealed class FakeSemanticEmbeddingService : IEmbeddingService
    {
        public bool IsConfigured => true;
        public string? ModelId => "fake-semantic-v1";
        public void UpdateConfig(AppConfig config) { }

        public Task<float[]?> GenerateEmbeddingAsync(string text)
        {
            var food = text.Contains("火锅") || text.Contains("番茄") || text.Contains("dinner") || text.Contains("soup") ? 1f : 0f;
            var db = text.Contains("数据库") || text.Contains("PostgreSQL") || text.Contains("上线") ? 1f : 0f;
            return Task.FromResult<float[]?>(new[] { food, db, 0.1f });
        }

        public async Task<List<float[]?>> GenerateEmbeddingsAsync(IEnumerable<string> texts)
        {
            var list = new List<float[]?>();
            foreach (var t in texts) list.Add(await GenerateEmbeddingAsync(t));
            return list;
        }

        public float CosineSimilarity(float[] a, float[] b)
        {
            float dot = 0, na = 0, nb = 0;
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                dot += a[i] * b[i];
                na += a[i] * a[i];
                nb += b[i] * b[i];
            }
            return (na == 0 || nb == 0) ? 0f : dot / (MathF.Sqrt(na) * MathF.Sqrt(nb));
        }

        public Task<(bool Success, string Message)> TestConnectionAsync() => Task.FromResult((true, "ok"));
    }
}
