using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;

internal static class GlauxOrchestrationTests
{
    public static async Task TestIntentWorkspaceResolutionAsync()
    {
        using var env = new GlauxCoreTests.TempGlauxEnv();
        var wsService = new WorkspaceService(env.Paths, env.Logger);
        using var archive = new ConversationArchiveStore(env.Paths, env.Logger);
        var notes = new GlauxNoteStore(env.Db);
        var audit = new GlauxAuditLedger(env.Db);
        var orch = new GlauxSessionOrchestrator(wsService, archive, archive, notes, audit, env.Logger);

        var dirBid = Path.Combine(env.TempRoot, "Smart-Bidding-Tool");
        var dirTender = Path.Combine(env.TempRoot, "Tender-Intel-Skill");
        Directory.CreateDirectory(dirBid);
        Directory.CreateDirectory(dirTender);

        var wsBid = new WorkspaceProfile { Id = Guid.NewGuid().ToString("N"), Name = "Smart-Bidding-Tool", DirectoryPath = dirBid };
        var wsTender = new WorkspaceProfile { Id = Guid.NewGuid().ToString("N"), Name = "Tender-Intel-Skill", DirectoryPath = dirTender };
        await wsService.SaveAsync(wsBid);
        await wsService.SaveAsync(wsTender);

        var kbDir = env.Paths.GetWorkspaceKnowledgeDirectory(wsBid.Id);
        Directory.CreateDirectory(kbDir);
        await File.WriteAllTextAsync(Path.Combine(kbDir, "workspace.md"), "# HOB 投标助手\n负责评分表跨页复核、项目83解析、备案页脚维护。");

        await notes.UpsertAsync(new GlauxNoteRecord(
            string.Empty, GlauxNoteKind.ContextMapping, "标讯采集、飞书台账、QUOTA 配额对应 Tender-Intel-Skill",
            wsTender.Id, null, "test", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false));

        var r1 = await orch.ResolveWorkspaceForIntentAsync("看下项目83的评分表为什么解析失败");
        Assert(r1.RecommendedMode == AppMode.Ergasterion && r1.RecommendedWorkspaceId == wsBid.Id,
            $"Expected ws-bid, got {r1.RecommendedMode}/{r1.RecommendedWorkspaceId}");

        var r2 = await orch.ResolveWorkspaceForIntentAsync("查一下今天下午的标讯采集配额异常");
        Assert(r2.RecommendedMode == AppMode.Ergasterion && r2.RecommendedWorkspaceId == wsTender.Id,
            $"Expected ws-tender, got {r2.RecommendedMode}/{r2.RecommendedWorkspaceId}");

        var r3 = await orch.ResolveWorkspaceForIntentAsync("帮我把这周的工作写成一篇 300 字以内的周报总结");
        Assert(r3.RecommendedMode == AppMode.Peripatos && r3.RecommendedWorkspaceId == null,
            $"Expected Peripatos for generic weekly report, got {r3.RecommendedMode}/{r3.RecommendedWorkspaceId}");
    }

    public static async Task TestParallelDispatchChainingAndDirectDeleteAsync()
    {
        using var env = new GlauxCoreTests.TempGlauxEnv();
        var wsService = new WorkspaceService(env.Paths, env.Logger);
        using var archive = new ConversationArchiveStore(env.Paths, env.Logger);
        var notes = new GlauxNoteStore(env.Db);
        var audit = new GlauxAuditLedger(env.Db);
        var orch = new GlauxSessionOrchestrator(wsService, archive, archive, notes, audit, env.Logger);
        var host = new FakeGlauxHost(archive);
        orch.AttachHost(host);
        var funcs = new GlauxOrchestrationFunctions(orch, env.Logger);

        var srcDir = Path.Combine(env.TempRoot, "MyRepo");
        Directory.CreateDirectory(srcDir);
        var sourceCodeFile = Path.Combine(srcDir, "Program.cs");
        await File.WriteAllTextAsync(sourceCodeFile, "// sacred source code");

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat))
        {
            // 1) 新建项目并校验 CreatedByGlaux 标记
            var (createdOk, ws, _) = await orch.CreateWorkspaceAsync("MyRepo", srcDir);
            Assert(createdOk && ws != null && ws.CreatedByGlaux, "CreateWorkspaceAsync failed or missing CreatedByGlaux.");

            // 2) 并行派发 2 个跨模式会话（Ergasterion + Peripatos）并回收结果
            var tasksJson = $$"""
                [
                  {"mode":"ergasterion","workspaceId":"{{ws!.Id}}","title":"分析改动","instruction":"列出未提交文件"},
                  {"mode":"peripatos","title":"整理简报","instruction":"准备业务简报模板"}
                ]
                """;
            var dispatchRes = await funcs.DispatchSessionsAsync(tasksJson, waitForAll: true);
            Assert(dispatchRes.Success && host.CreatedSessions.Count == 2, "Parallel dispatch of 2 cross-mode sessions failed.");

            // 3) 校验归档索引保留 Glaux 操作标记
            var dirEntries = await ((IConversationDirectory)archive).ReadDirectoryAsync();
            Assert(dirEntries.Count == 2 && dirEntries.All(e => e.IsOperatedByGlaux),
                "ConversationArchiveStore directory index must expose IsOperatedByGlaux without reading message JSON.");

            // 4) 直接删除会话（无回收站）
            var targetId = host.CreatedSessions[0].Id;
            var (delSessOk, _) = await orch.DeleteSessionAsync(targetId, "测试清理");
            Assert(delSessOk, "Direct delete session failed.");
            Assert(await archive.LoadConversationAsync(targetId) == null, "Deleted session must be removed from live archive.");

            // 5) 直接移除项目注册 -> 确认磁盘源码绝未被删
            var (delWsOk, _) = await orch.DeleteWorkspaceAsync(ws.Id, "清理项目注册");
            Assert(delWsOk, "Direct delete workspace failed.");
            Assert(File.Exists(sourceCodeFile), "CRITICAL: DeleteWorkspaceAsync must NEVER delete user source files on disk!");
            Assert(await wsService.LoadByIdAsync(ws.Id) == null, "Workspace registration should be removed.");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"GlauxOrchestrationTests assertion failed: {message}");
    }

    private sealed class FakeGlauxHost(ConversationArchiveStore archive) : IGlauxSessionHost
    {
        public List<ConversationHistoryItem> CreatedSessions { get; } = new();

        public async Task<GlauxSessionRunOutcome> CreateAndRunSessionAsync(
            GlauxSessionDispatchSpec spec, bool waitForCompletion, string glauxOperationNote, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid().ToString();
            var convId = Guid.NewGuid().ToString("N");
            var reply = $"Reply for [{spec.Title}]: {spec.Instruction}";
            var item = new ConversationHistoryItem
            {
                Id = id,
                ConversationId = convId,
                SessionMode = spec.TargetMode,
                WorkspaceId = spec.WorkspaceId,
                Summary = spec.Title,
                Revision = 1,
                GlauxMetadata = new GlauxConversationMetadata
                {
                    OperatedByGlaux = true,
                    FirstOperatedAtUtc = DateTimeOffset.UtcNow,
                    LastOperatedAtUtc = DateTimeOffset.UtcNow,
                    LastOperationKind = "created",
                    LastOperationNote = glauxOperationNote
                },
                Messages =
                [
                    new ChatMessage { Role = "user", Content = spec.Instruction },
                    new ChatMessage { Role = "assistant", Content = reply }
                ]
            };
            await archive.SaveLatestAsync(item);
            CreatedSessions.Add(item);
            return new GlauxSessionRunOutcome(true, id, convId, spec.TargetMode, spec.WorkspaceId, spec.Title, reply, [], null);
        }

        public Task<GlauxSessionRunOutcome> ContinueSessionAsync(
            string historyId, string instruction, bool waitForCompletion, string glauxOperationNote, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxSessionRunOutcome(true, historyId, historyId, AppMode.Peripatos, null, "Continued", $"Continued: {instruction}", [], null));

        public Task<bool> MarkSessionOperatedByGlauxAsync(string historyId, string operationKind, string? note, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RemoveSessionFromTreeAsync(string historyId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RefreshWorkspacesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>([]);
    }
}
