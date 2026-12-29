using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Serilog;

internal static class GlauxCoreTests
{
    public static async Task TestThreadStorePaginationAndChapterSealingAsync()
    {
        using var env = new TempGlauxEnv();
        var store = new GlauxThreadStore(env.Db);

        var appended = new List<GlauxMessageRecord>();
        for (var i = 1; i <= 12; i++)
        {
            var role = i % 2 == 1 ? "user" : "assistant";
            var kind = i % 2 == 1 ? GlauxMessageKind.User : GlauxMessageKind.Assistant;
            var rec = await store.AppendMessageAsync(new GlauxMessageRecord(
                SeqId: 0,
                Id: $"m{i}",
                Role: role,
                Kind: kind,
                TriggerSource: GlauxTriggerSource.UserChat,
                Content: $"Message #{i}",
                ToolCallId: null,
                ToolCallsJson: null,
                ReasoningContent: null,
                MetadataJson: null,
                TimestampUtc: DateTimeOffset.UtcNow.AddMinutes(i),
                ChapterId: null,
                IsClearedToolResult: false));
            appended.Add(rec);
        }

        Assert(appended.Count == 12 && appended[0].SeqId == 1 && appended[^1].SeqId == 12, "Sequential SeqId assignment failed.");

        // 倒序分页：先取最新 5 条，再取更早 5 条
        var page1 = await store.GetRecentMessagesAsync(limit: 5);
        Assert(page1.Count == 5 && page1[0].Id == "m8" && page1[^1].Id == "m12", "First page reverse pagination mismatch.");
        var page2 = await store.GetRecentMessagesAsync(limit: 5, beforeSeqId: page1[0].SeqId);
        Assert(page2.Count == 5 && page2[0].Id == "m3" && page2[^1].Id == "m7", "Second page reverse pagination mismatch.");

        // 封存前 8 条进入冷章节，保留最近 4 条作为活跃热尾
        var chapter = new GlauxChapterRecord(
            ChapterId: "chap-1",
            StartSeqId: appended[0].SeqId,
            EndSeqId: appended[7].SeqId,
            MessageCount: 8,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Summary: "Archived chapter 1 summary",
            PreCompressionTokens: 42_000,
            FocusHint: null);
        await store.SealChapterAsync(chapter, appended.Take(8).Select(m => m.SeqId).ToArray(), "Rolling summary v1");

        var active = await store.GetActiveContextMessagesAsync();
        Assert(active.Count == 4 && active[0].Id == "m9" && active[^1].Id == "m12", "Hot tail preservation after chapter sealing failed.");

        var summary = await store.GetRollingSummaryAsync();
        Assert(summary == "Rolling summary v1", "Rolling summary not persisted atomically.");

        // 原始已封存消息依然可按 SeqId 范围逐字精读
        var slice = await store.GetMessageSliceBySeqAsync(2, 5);
        Assert(slice.Count == 4 && slice[0].Content == "Message #2" && slice[0].ChapterId == "chap-1", "Cold chapter verbatim slice failed.");
    }

    public static async Task TestRecycleBinRetentionAndAuditBudgetAsync()
    {
        using var env = new TempGlauxEnv();
        var bin = new GlauxRecycleBin(env.Db, env.Paths, env.ConfigService, env.Logger);
        var audit = new GlauxAuditLedger(env.Db);

        // 验证默认配置：30 天回收站、12 次/天、1,000,000 tokens/天
        var cfg = env.ConfigService.Load();
        AppConfigNormalizer.NormalizeGlaux(cfg);
        Assert(cfg.Glaux.RecycleBinRetentionDays == 30, "Default RecycleBinRetentionDays must be 30.");
        Assert(cfg.Glaux.MaxDailyAutonomousRuns == 12, "Default MaxDailyAutonomousRuns must be 12.");
        Assert(cfg.Glaux.MaxDailyAutonomousTokens == 1_000_000L, "Default MaxDailyAutonomousTokens must be 1,000,000.");

        // 写入带附属目录快照的工作区软删条目（配置为 7 天）
        cfg.Glaux.RecycleBinRetentionDays = 7;
        await env.ConfigService.SaveAsync(cfg);
        var fakeAux = Path.Combine(env.TempRoot, "ws-knowledge");
        Directory.CreateDirectory(fakeAux);
        File.WriteAllText(Path.Combine(fakeAux, "notes.md"), "workspace notes");

        var item = await bin.AddAsync(
            GlauxRecycleKind.Workspace,
            "ws-1",
            "Smart-Bidding-Tool",
            "ws-1",
            GlauxTriggerSource.UserChat,
            "清理旧项目",
            "{\"id\":\"ws-1\"}",
            sourceAuxiliaryDirectory: fakeAux);

        var retentionSpan = item.ExpiresAtUtc - item.DeletedAtUtc;
        Assert(Math.Abs(retentionSpan.TotalDays - 7) < 0.01, "Custom retention days not applied.");
        Assert(!string.IsNullOrWhiteSpace(item.AuxiliaryPayloadPath)
               && File.Exists(Path.Combine(item.AuxiliaryPayloadPath!, "notes.md")), "Auxiliary directory snapshot missing.");

        var entry = await audit.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: GlauxTriggerSource.UserChat,
            ActionType: "delete_workspace",
            ToolName: "glaux_delete_workspace",
            TargetType: "workspace",
            TargetId: "ws-1",
            Summary: "移除项目 Smart-Bidding-Tool",
            ArgumentsPreview: "{\"workspaceId\":\"ws-1\"}",
            ResultSummary: "Moved to recycle bin",
            Succeeded: true,
            DurationMs: 12,
            RecycleBinId: item.Id,
            IsUndone: false));

        // 标记还原并同步账本撤销态
        Assert(await bin.MarkRestoredAsync(item.Id), "MarkRestoredAsync should succeed.");
        Assert(await audit.MarkUndoneByRecycleIdAsync(item.Id), "MarkUndoneByRecycleIdAsync should succeed.");
        var activeItems = await bin.ListAsync();
        Assert(activeItems.Count == 0, "Restored item should not appear in active list.");
        var logs = await audit.QueryAsync();
        Assert(logs.Count == 1 && logs[0].IsUndone && logs[0].Id == entry.Id, "Audit entry should be marked undone.");

        // 过期清理会连同附属目录一并删除
        var purged = await bin.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(8));
        Assert(purged == 1, "Expired recycle item should be purged.");
        Assert(!Directory.Exists(item.AuxiliaryPayloadPath!), "Expired auxiliary directory should be cleaned up.");

        // 每日自主探索次数与 Token 预算累加
        var today = DateOnly.FromDateTime(DateTime.Now);
        var u1 = await audit.IncrementDailyBudgetUsageAsync(today, 1, 25_000);
        var u2 = await audit.IncrementDailyBudgetUsageAsync(today, 2, 75_000);
        Assert(u1.AutonomousRuns == 1 && u2.AutonomousRuns == 3 && u2.AutonomousTokens == 100_000, "Daily budget accounting mismatch.");
    }

    public static async Task TestGlauxAutonomousApprovalGateAsync()
    {
        using var env = new TempGlauxEnv();
        var cfg = env.ConfigService.Load();
        cfg.ToolApprovalMode = ToolApprovalMode.Strict; // 即使全局 Strict，Glaux 确认后依然完全运行
        cfg.Glaux.FullAutonomyConfirmed = false;
        await env.ConfigService.SaveAsync(cfg);

        var approval = new ToolApprovalService(env.ConfigService, prompter: null, env.Logger);

        // 1) 首次入场未确认前：fail-closed 拒绝
        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat, "删掉临时文件"))
        {
            var denied = await approval.EvaluateAsync("delete_system_file", "{\"path\":\"/tmp/a.txt\"}", CancellationToken.None);
            Assert(!denied.Approved, "GlauxAutonomous must deny before FullAutonomyConfirmed is true.");
        }

        // 2) 完成首次确认后：用户对话与后台自主探索均直接放行，无需弹窗
        cfg.Glaux.FullAutonomyConfirmed = true;
        cfg.Glaux.AutonomousPaused = false;
        await env.ConfigService.SaveAsync(cfg);

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.ProactiveExploration, "静默巡检并清理"))
        {
            var allowed = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"git status\"}", CancellationToken.None);
            Assert(allowed.Approved, "Confirmed GlauxAutonomous should allow proactive execution without prompting.");

            // ask_user / update_steps 仍禁止在非主交互区弹窗，防止卡死在模态窗后方
            var askDenied = await approval.EvaluateAsync("ask_user", "{}", CancellationToken.None);
            Assert(!askDenied.Approved, "ask_user must remain denied in GlauxAutonomous.");
        }

        // 3) 开启一键暂停后：后台自主探索立刻阻断，但用户主动对话仍放行
        cfg.Glaux.AutonomousPaused = true;
        await env.ConfigService.SaveAsync(cfg);

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.ProactiveExploration))
        {
            var pausedDeny = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"ls\"}", CancellationToken.None);
            Assert(!pausedDeny.Approved, "AutonomousPaused must block ProactiveExploration calls.");
        }
        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat))
        {
            var chatAllow = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"ls\"}", CancellationToken.None);
            Assert(chatAllow.Approved, "AutonomousPaused must not block explicit UserChat calls.");
        }

        // 4) 底层 FileSystemService 依然保护 config.json 不被破坏
        var fs = new FileSystemService(env.ConfigService, env.Paths, env.Logger);
        var configWriteBlocked = false;
        try
        {
            var written = await fs.WriteFileAsync(env.Paths.GetConfigFilePath(), "{\"corrupt\":true}");
            configWriteBlocked = !written;
        }
        catch (UnauthorizedAccessException)
        {
            configWriteBlocked = true;
        }
        Assert(configWriteBlocked, "FileSystemService self-preservation for config.json must hold under Glaux.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"GlauxCoreTests assertion failed: {message}");
    }

    internal sealed class TempGlauxEnv : IDisposable
    {
        public string TempRoot { get; }
        public IPlatformPathService Paths { get; }
        public IConfigService ConfigService { get; }
        public ILogger Logger { get; }
        public GlauxDatabase Db { get; }

        public TempGlauxEnv()
        {
            TempRoot = Path.Combine(Path.GetTempPath(), $"athena-glaux-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempRoot);
            Logger = new LoggerConfiguration().MinimumLevel.Fatal().CreateLogger();
            Paths = new TempPaths(TempRoot);
            ConfigService = new StubConfigService(Paths.GetConfigFilePath());
            Db = new GlauxDatabase(Paths, Logger);
        }

        public void Dispose()
        {
            Db.Dispose();
            try
            {
                if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup in tests.
            }
        }

        private sealed class TempPaths(string root) : IPlatformPathService
        {
            public string GetAppDataDirectory() => root;
            public string GetConfigFilePath() => Path.Combine(root, "config.json");
            public string GetLogDirectory() => Path.Combine(root, "Logs");
            public string GetKnowledgeBaseDirectory() => Path.Combine(root, "KnowledgeBase");
            public string GetHistoryDirectory() => Path.Combine(root, "history");
            public string GetPendingArchiveDirectory() => Path.Combine(root, "PendingArchives");
            public string GetAttachmentDirectory() => Path.Combine(root, "Attachments");
            public string GetImageGenerationSessionDirectory() => Path.Combine(root, "ImageGenerationSessions");
            public string GetCronTasksFilePath() => Path.Combine(root, "cron_tasks.json");
            public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled_tasks.json");
            public string GetVectorStoreFilePath() => Path.Combine(GetKnowledgeBaseDirectory(), "vectors.db");
            public string GetWorkspacesDirectory() => Path.Combine(root, "Workspaces");
            public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(GetWorkspacesDirectory(), workspaceId, "knowledge");
        }

        private sealed class StubConfigService(string configPath) : IConfigService
        {
            private AppConfig _config = new();
            public string ConfigFilePath => configPath;
            public event EventHandler<AppConfig>? ConfigChanged;
            public AppConfig Load() => _config;
            public void Save(AppConfig config)
            {
                _config = config;
                ConfigChanged?.Invoke(this, config);
            }
            public Task<AppConfig> LoadAsync() => Task.FromResult(_config);
            public Task SaveAsync(AppConfig config)
            {
                Save(config);
                return Task.CompletedTask;
            }
            public string ExportConfig() => string.Empty;
            public bool ImportConfig(string json) => true;
            public void ResetToDefaults() => _config = new AppConfig();
        }
    }
}
