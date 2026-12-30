using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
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

    public static async Task TestAuditLedgerCompanionPromptAndWireTimestampsAsync()
    {
        using var env = new TempGlauxEnv();
        var audit = new GlauxAuditLedger(env.Db);

        // 1) 精简配置归一化（不再存在回收站与预算字段）
        var cfg = env.ConfigService.Load();
        AppConfigNormalizer.NormalizeGlaux(cfg);
        Assert(cfg.Glaux.WakeUpGapMinutes == GlauxConfig.DefaultWakeUpGapMinutes, "Default WakeUpGapMinutes mismatch.");
        Assert(cfg.Glaux.SlidingTailRounds == 8, "Default SlidingTailRounds mismatch.");

        // 2) 精简内部操作记录写入与查询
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
            ResultSummary: "Workspace registration removed",
            Succeeded: true,
            DurationMs: 12));
        var logs = await audit.QueryAsync();
        Assert(logs.Count == 1 && logs[0].Id == entry.Id && logs[0].ToolName == "glaux_delete_workspace",
            "Audit ledger query mismatch.");

        // 3) 校验陪伴型小鸮 System Prompt 及无迭代轮次上限策略
        Assert(GlauxAgentService.ConfiguredMaxIterations == null,
            $"Glaux loop policy must have no iteration/tool round cap (got {GlauxAgentService.ConfiguredMaxIterations}).");
        var chatPrompt = GlauxAgentService.BuildStaticSystemPromptPrefix(isSilentExploration: false);
        Assert(chatPrompt.Contains("可爱", StringComparison.Ordinal)
               && chatPrompt.Contains("活泼", StringComparison.Ordinal)
               && chatPrompt.Contains("睿智", StringComparison.Ordinal)
               && chatPrompt.Contains("勇敢", StringComparison.Ordinal)
               && chatPrompt.Contains("小鸮", StringComparison.Ordinal),
            "Companion owl personality traits must be present in Glaux System Prompt.");
        Assert(!chatPrompt.Contains("glaux_restore_recycled", StringComparison.Ordinal),
            "Removed tool glaux_restore_recycled must not appear in Glaux System Prompt.");
        Assert(chatPrompt.Contains("glaux_dispatch_sessions", StringComparison.Ordinal),
            "Glaux user-chat static prompt must retain workspace delegation guidance.");
        Assert(!chatPrompt.Contains("update_steps", StringComparison.Ordinal)
               && !chatPrompt.Contains("# Progress Visibility & Long-Running Commands", StringComparison.Ordinal),
            "Glaux user-chat static prompt must omit workbench TaskPlanPolicy and ProgressNarrationPolicy.");

        var silentPrompt = GlauxAgentService.BuildStaticSystemPromptPrefix(isSilentExploration: true);
        Assert(silentPrompt.Contains("[NO_ACTION]", StringComparison.Ordinal),
            "Silent exploration prompt must retain [NO_ACTION] instruction.");
        Assert(!silentPrompt.Contains("# Progress Visibility & Long-Running Commands", StringComparison.Ordinal)
               && !silentPrompt.Contains("update_steps", StringComparison.Ordinal),
            "Silent exploration prompt must omit interactive TaskPlanPolicy and ProgressNarrationPolicy.");

        // 3b) 校验 GlauxActivityFormatter 人话动作 + 目标 + 实时计时（零英文 snake_case 函数名泄漏）
        Assert(GlauxActivityFormatter.FormatRunningAction("execute_terminal_command", "{\"command\":\"bash Scripts/release.sh --version 1.14.0\"}", isEnglish: false) == "正在运行 release.sh",
            "execute_terminal_command must format with script basename.");
        Assert(GlauxActivityFormatter.FormatRunningAction("read_system_file", "{\"path\":\"/Users/demo/Views/GlauxModalView.axaml\"}", isEnglish: false) == "正在查看 GlauxModalView.axaml",
            "read_system_file must format with file basename only.");
        Assert(GlauxActivityFormatter.FormatRunningAction("search_in_directory", "{\"pattern\":\"GlauxAgentService\"}", isEnglish: false) == "正在搜索「GlauxAgentService」",
            "search_in_directory must format with quoted pattern.");
        Assert(GlauxActivityFormatter.FormatRunningAction("invoke_tool", "{\"name\":\"list_conversations\",\"arguments\":{}}", isEnglish: false) == "正在查看历史会话",
            "invoke_tool must unwrap inner tool before formatting.");
        Assert(GlauxActivityFormatter.FormatRunningAction("mcp__github__list_issues", "{}", isEnglish: false) == "正在调用 github 扩展",
            "MCP tools must format cleanly by server name.");
        var unknownAction = GlauxActivityFormatter.FormatRunningAction("some_future_internal_tool", "{}", isEnglish: false);
        Assert(unknownAction == "正在处理相关操作" && !unknownAction.Contains("some_future_internal_tool", StringComparison.Ordinal),
            $"Unknown tools must never leak raw snake_case (got: {unknownAction}).");
        Assert(GlauxActivityFormatter.FormatWithElapsed("正在思考…", TimeSpan.FromMilliseconds(400)) == "正在思考…",
            "Sub-second elapsed time must not flash 0s.");
        Assert(GlauxActivityFormatter.FormatWithElapsed("正在思考…", TimeSpan.FromSeconds(4)) == "正在思考 · 4s",
            "Elapsed >= 1s must trim ellipsis and append compact timer.");
        Assert(GlauxActivityFormatter.FormatWithElapsed("正在运行 release.sh", TimeSpan.FromSeconds(68)) == "正在运行 release.sh · 1m 08s",
            "Elapsed >= 60s must format as minutes and seconds.");
        Assert(GlauxActivityFormatter.FormatWithElapsed("正在查看 Program.cs", TimeSpan.FromSeconds(5), parallelCount: 3) == "正在查看 Program.cs 等 3 项 · 5s",
            "Parallel running tools must show concise count alongside live elapsed timer.");
        var persistedSummary = GlauxActivityFormatter.FormatPersistedToolSummary(
            "[{\"ToolName\":\"execute_terminal_command\"},{\"ToolName\":\"execute_terminal_command\"},{\"ToolName\":\"execute_terminal_command\"}]",
            isEnglish: false);
        Assert(persistedSummary == "已完成：运行命令（共 3 步）",
            $"Persisted summary must translate to plain language with accurate count (got: {persistedSummary}).");

        // 4) 校验发送给模型的用户消息自动携带标准发送时间戳前缀（无需向存储注入人工分隔消息）
        var t1 = new DateTimeOffset(2026, 12, 29, 9, 15, 0, TimeSpan.FromHours(8));
        var t2 = t1.AddHours(3);
        var records = new[]
        {
            new GlauxMessageRecord(1, "u1", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "早安小鸮", null, null, null, null, t1, null, false),
            new GlauxMessageRecord(2, "a1", "assistant", GlauxMessageKind.Assistant, GlauxTriggerSource.UserChat, "早安！", null, null, null, null, t1.AddSeconds(5), null, false),
            new GlauxMessageRecord(3, "u2", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "中午帮我看下构建", null, null, null, null, t2, null, false),
        };
        var ctx = GlauxAgentService.BuildConversationContextFromHotWindow(records);
        var wire = GlauxAgentService.BuildGlauxWireMessages(chatPrompt, ctx, new ChatCompletionsTransport());
        Assert(wire.Count == 4, $"Expected 1 system + 3 chat messages, got {wire.Count}");
        var u1Text = string.Concat(((UserChatMessage)wire[1]).Content.Select(p => p.Text));
        var u2Text = string.Concat(((UserChatMessage)wire[3]).Content.Select(p => p.Text));
        Assert(u1Text.StartsWith("[消息元数据] 发送时间：", StringComparison.Ordinal) && u1Text.Contains("早安小鸮", StringComparison.Ordinal),
            $"Wire user message 1 must carry timestamp prefix, got: {u1Text}");
        Assert(u2Text.StartsWith("[消息元数据] 发送时间：", StringComparison.Ordinal) && u2Text.Contains("中午帮我看下构建", StringComparison.Ordinal),
            $"Wire user message 2 must carry timestamp prefix, got: {u2Text}");

        // 5) 校验附件元数据序列化、热尾还原及多模态/参考清单发包协议（含纯附件消息与历史缺失图片兜底）
        var pngPath = Path.Combine(env.TempRoot, "sample.png");
        await File.WriteAllBytesAsync(pngPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var docPath = Path.Combine(env.TempRoot, "spec.pdf");
        await File.WriteAllTextAsync(docPath, "dummy pdf");
        var missingPngPath = Path.Combine(env.TempRoot, "deleted.png");

        var attachments = new List<ChatAttachment>
        {
            new() { Id = "att-img", Kind = AttachmentKind.Image, FileName = "sample.png", StoredPath = pngPath, MimeType = "image/png", SizeBytes = 8 },
            new() { Id = "att-doc", Kind = AttachmentKind.Unknown, FileName = "spec.pdf", StoredPath = docPath, MimeType = "application/octet-stream", SizeBytes = 9 },
            new() { Id = "att-missing", Kind = AttachmentKind.Image, FileName = "deleted.png", StoredPath = missingPngPath, MimeType = "image/png", SizeBytes = 12 }
        };
        var metaJson = GlauxMessageMetadata.SerializeAttachments(attachments);
        Assert(!string.IsNullOrWhiteSpace(metaJson), "Attachment metadata must serialize.");
        var parsed = GlauxMessageMetadata.ParseAttachments(metaJson);
        Assert(parsed.Count == 3 && parsed[0].FileName == "sample.png" && parsed[1].FileName == "spec.pdf",
            $"Expected 3 round-tripped attachments, got {parsed.Count}");

        var attRecord = new GlauxMessageRecord(
            4, "u-att", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat,
            string.Empty, null, null, null, metaJson, t2.AddMinutes(5), null, false);
        var attCtx = GlauxAgentService.BuildConversationContextFromHotWindow([attRecord]);
        Assert(attCtx.Messages.Count == 1 && attCtx.Messages[0].Attachments.Count == 3,
            "Hot window restoration must attach parsed attachments onto ContextMessage.");

        var attWire = GlauxAgentService.BuildGlauxWireMessages(chatPrompt, attCtx, new ChatCompletionsTransport());
        var attUserMsg = (UserChatMessage)attWire[1];
        var attText = string.Concat(attUserMsg.Content.Where(p => p.Kind == ChatMessageContentPartKind.Text).Select(p => p.Text));
        var imageParts = attUserMsg.Content.Where(p => p.Kind == ChatMessageContentPartKind.Image).ToList();
        Assert(attText.Contains("<attachments>", StringComparison.Ordinal)
               && attText.Contains("sample.png", StringComparison.Ordinal)
               && attText.Contains("spec.pdf", StringComparison.Ordinal)
               && attText.Contains(docPath.Replace("\\", "\\\\"), StringComparison.Ordinal),
            $"Wire message must include <attachments> manifest with paths, got: {attText}");
        Assert(imageParts.Count == 1,
            $"Existing image must emit 1 image part while missing historical image skips gracefully (got {imageParts.Count}).");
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

        // 2) 完成首次确认后：用户对话与后台自主探索均直接放行，永不暂停、无需弹窗
        cfg.Glaux.FullAutonomyConfirmed = true;
        await env.ConfigService.SaveAsync(cfg);

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.ProactiveExploration, "静默巡检并清理"))
        {
            var allowed = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"git status\"}", CancellationToken.None);
            Assert(allowed.Approved, "Confirmed GlauxAutonomous should always allow proactive execution without prompting.");

            // ask_user 与非对话触发的 update_steps 必须拒绝，防止静默巡检弹窗或污染 Glaux 任务条
            var askDenied = await approval.EvaluateAsync("ask_user", "{}", CancellationToken.None);
            Assert(!askDenied.Approved, "ask_user must remain denied in GlauxAutonomous ProactiveExploration.");
            var planDenied = await approval.EvaluateAsync("update_steps", "{\"steps\":[{\"title\":\"a\",\"status\":\"in_progress\"}]}", CancellationToken.None);
            Assert(!planDenied.Approved, "update_steps must remain denied in GlauxAutonomous ProactiveExploration.");
        }

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.ScheduledTask, "定时巡检"))
        {
            var schedPlanDenied = await approval.EvaluateAsync("update_steps", "{\"steps\":[{\"title\":\"a\",\"status\":\"in_progress\"}]}", CancellationToken.None);
            Assert(!schedPlanDenied.Approved, "update_steps must remain denied in GlauxAutonomous ScheduledTask.");
        }

        using (ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat))
        {
            var chatAllow = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"ls\"}", CancellationToken.None);
            Assert(chatAllow.Approved, "Confirmed GlauxAutonomous must allow UserChat tool calls.");

            var chatPlanDenied = await approval.EvaluateAsync("update_steps", "{\"steps\":[{\"title\":\"发布检查\",\"status\":\"in_progress\"}]}", CancellationToken.None);
            Assert(!chatPlanDenied.Approved, "update_steps must remain denied in GlauxAutonomous UserChat.");

            var chatAskDenied = await approval.EvaluateAsync("ask_user", "{}", CancellationToken.None);
            Assert(!chatAskDenied.Approved, "ask_user must remain denied in GlauxAutonomous UserChat.");
        }

        // 3) 底层 FileSystemService 依然保护 config.json 不被破坏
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

    public static async Task TestGlauxKvCachePinningAndRuntimePathsAsync()
    {
        using var env = new TempGlauxEnv();

        // 1) RuntimeSelfStateBuilder 静态运行时路径块：三模式自知且保持 Ergasterion 隔离边界
        var storage = RuntimeStoragePaths.FromPlatformPaths(env.Paths, includeGlauxDatabase: true);
        Assert(storage != null && storage.ConversationsDatabasePath!.EndsWith("conversations.db", StringComparison.Ordinal)
               && storage.GlauxDatabasePath!.EndsWith("glaux.db", StringComparison.Ordinal),
            "RuntimeStoragePaths.FromPlatformPaths must populate AthenaData, conversations.db, and glaux.db.");

        var ergIdentity = RuntimeSelfStateBuilder.BuildStaticModeIdentity(
            AppMode.Ergasterion, true, false, true, false, userProfilePath: null, storagePaths: storage);
        Assert(ergIdentity.Contains(env.TempRoot, StringComparison.Ordinal)
               && ergIdentity.Contains("conversations.db", StringComparison.Ordinal)
               && !ergIdentity.Contains("list_conversations", StringComparison.Ordinal),
            "Ergasterion static identity must include runtime paths while preserving session-isolation text.");

        var periIdentity = RuntimeSelfStateBuilder.BuildStaticModeIdentity(
            AppMode.Peripatos, true, true, true, false, userProfilePath: Path.Combine(env.TempRoot, "user_profile.md"), storagePaths: storage);
        Assert(periIdentity.Contains("list_conversations", StringComparison.Ordinal)
               && periIdentity.Contains("conversations.db", StringComparison.Ordinal)
               && periIdentity.Contains("user_profile.md", StringComparison.Ordinal),
            "Peripatos static identity must include archive tools, user_profile.md, and runtime paths.");

        // 2) GlauxAgentService 主对话 SystemChatMessage 按纪元锁定，保存笔记与更新工作区时间戳绝不击穿顶部前缀缓存
        var threadStore = new GlauxThreadStore(env.Db);
        var auditLedger = new GlauxAuditLedger(env.Db);
        var noteStore = new GlauxNoteStore(env.Db);
        using var memIndex = new GlauxMemoryIndexService(env.Db, threadStore, env.Logger, embeddingService: null);
        var compaction = new GlauxCompactionCoordinator(threadStore, memIndex, env.ConfigService, env.Logger);
        var wsService = new WorkspaceService(env.Paths, env.Logger);
        var wsBetaDir = Path.Combine(env.TempRoot, "beta");
        var wsAlphaDir = Path.Combine(env.TempRoot, "alpha");
        Directory.CreateDirectory(wsBetaDir);
        Directory.CreateDirectory(wsAlphaDir);
        var wsBeta = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "BetaProj", DirectoryPath = wsBetaDir };
        var wsAlpha = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "AlphaProj", DirectoryPath = wsAlphaDir };
        await wsService.SaveAsync(wsBeta);
        await wsService.SaveAsync(wsAlpha);

        var registry = new StubFunctionRegistry();
        using var glaux = new GlauxAgentService(
            env.ConfigService,
            registry,
            threadStore,
            auditLedger,
            noteStore,
            compaction,
            memIndex,
            new AgentLoopEngine(),
            env.Logger,
            workspaceService: wsService,
            platformPathService: env.Paths);

        var t0 = DateTimeOffset.UtcNow;
        var u1 = new GlauxMessageRecord(1, "u1", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "Turn 1", null, null, null, null, t0, null, false);
        var (sys1, app1) = await glaux.PrepareMainTurnPromptAndWireAppendixAsync(null, u1.Id, [u1], CancellationToken.None);
        Assert(sys1.Contains(env.TempRoot, StringComparison.Ordinal)
               && sys1.Contains("glaux.db", StringComparison.Ordinal)
               && sys1.Contains("conversations.db", StringComparison.Ordinal)
               && sys1.Contains("list_conversations", StringComparison.Ordinal)
               && sys1.Contains("explorer", StringComparison.Ordinal),
            "Glaux pinned system prompt must expose static runtime paths, archive tools, and explorer guidance.");
        Assert(!sys1.Contains("## Today", StringComparison.Ordinal)
               && !sys1.Contains("## Active Glaux Notes", StringComparison.Ordinal),
            "Glaux pinned main system prompt must omit volatile ## Today and ## Active Glaux Notes.");
        var alphaIdx = sys1.IndexOf("AlphaProj", StringComparison.Ordinal);
        var betaIdx = sys1.IndexOf("BetaProj", StringComparison.Ordinal);
        Assert(alphaIdx > 0 && betaIdx > alphaIdx, "Workspaces in Glaux pinned prompt must be deterministically sorted by name.");
        Assert(app1.Count == 0, "Turn 1 with zero active notes must attach no wire appendix.");

        // 模拟 Turn 2 中途调用 glaux_save_note 且触碰 Beta 工作区时间戳
        var savedNote = await noteStore.UpsertAsync(new GlauxNoteRecord(
            Id: "note-1",
            Kind: GlauxNoteKind.Reminder,
            Content: "明天九点复核发布日志",
            WorkspaceId: null,
            DueAtUtc: t0.AddHours(12),
            Source: "user",
            CreatedAtUtc: t0.AddMinutes(4),
            UpdatedAtUtc: t0.AddMinutes(4),
            CompletedAtUtc: null,
            IsFired: false));
        wsBeta.LastOperatedByGlauxAtUtc = t0.AddMinutes(5);
        await wsService.SaveAsync(wsBeta);

        var a1 = new GlauxMessageRecord(2, "a1", "assistant", GlauxMessageKind.Assistant, GlauxTriggerSource.UserChat, "好的", null, null, null, null, t0.AddSeconds(3), null, false);
        var u2 = new GlauxMessageRecord(3, "u2", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "Turn 2", null, null, null, null, t0.AddMinutes(6), null, false);
        var (sys2, app2) = await glaux.PrepareMainTurnPromptAndWireAppendixAsync(null, u2.Id, [u1, a1, u2], CancellationToken.None);
        Assert(string.Equals(sys1, sys2, StringComparison.Ordinal),
            "Saving a Glaux note and touching workspace LastOperatedByGlauxAtUtc must NOT mutate a single byte of SystemChatMessage.");
        Assert(!app2.ContainsKey(u1.Id) && app2.TryGetValue(u2.Id, out var u2App)
               && u2App.Contains("<glaux_notes_state>", StringComparison.Ordinal)
               && u2App.Contains("明天九点复核发布日志", StringComparison.Ordinal),
            "Turn 2 wire appendix must deliver the new note delta on u2 while keeping u1 byte-identical.");

        // Turn 3 无新增笔记：System 仍恒定，u2 保留原增量块，u3 不重复投递
        var u3 = new GlauxMessageRecord(4, "u3", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "Turn 3", null, null, null, null, t0.AddMinutes(7), null, false);
        var (sys3, app3) = await glaux.PrepareMainTurnPromptAndWireAppendixAsync(null, u3.Id, [u1, a1, u2, u3], CancellationToken.None);
        Assert(string.Equals(sys1, sys3, StringComparison.Ordinal), "Turn 3 SystemChatMessage must stay byte-identical.");
        Assert(app3.ContainsKey(u2.Id) && !app3.ContainsKey(u3.Id), "Turn 3 with unchanged notes must keep u2 appendix intact and avoid duplicate injection on u3.");

        // 校验 BuildGlauxWireMessages 把增量正确附着在对应用户消息尾部
        var wireCtx = GlauxAgentService.BuildConversationContextFromHotWindow([u1, a1, u2, u3]);
        var wireMsgs = GlauxAgentService.BuildGlauxWireMessages(sys3, wireCtx, new ChatCompletionsTransport(), app3);
        var wireU1 = string.Concat(((UserChatMessage)wireMsgs[1]).Content.Select(p => p.Text));
        var wireU2 = string.Concat(((UserChatMessage)wireMsgs[3]).Content.Select(p => p.Text));
        var wireU3 = string.Concat(((UserChatMessage)wireMsgs[4]).Content.Select(p => p.Text));
        Assert(!wireU1.Contains("<glaux_notes_state>", StringComparison.Ordinal)
               && wireU2.Contains("<glaux_notes_state>", StringComparison.Ordinal)
               && !wireU3.Contains("<glaux_notes_state>", StringComparison.Ordinal),
            "BuildGlauxWireMessages must attach wire appendices strictly to their recorded user turn IDs.");

        // 删除笔记后 Turn 4 收到清空增量，且 SystemChatMessage 依然纹丝不动
        await noteStore.DeleteAsync(savedNote.Id);
        var u4 = new GlauxMessageRecord(5, "u4", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "Turn 4", null, null, null, null, t0.AddMinutes(8), null, false);
        var (sys4, app4) = await glaux.PrepareMainTurnPromptAndWireAppendixAsync(null, u4.Id, [u1, a1, u2, u3, u4], CancellationToken.None);
        Assert(string.Equals(sys1, sys4, StringComparison.Ordinal), "Completing/deleting notes must still keep SystemChatMessage byte-identical.");
        Assert(app4.TryGetValue(u4.Id, out var u4App) && u4App.Contains("cleared or completed", StringComparison.Ordinal),
            "Clearing all active notes must emit a cleared delta on the next user turn.");

        // 滚动摘要纪元切换后刷新 SystemChatMessage
        var u5 = new GlauxMessageRecord(6, "u5", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, "Turn 5", null, null, null, null, t0.AddMinutes(9), null, false);
        var (sys5, _) = await glaux.PrepareMainTurnPromptAndWireAppendixAsync("Epoch 2 rolling summary", u5.Id, [u5], CancellationToken.None);
        Assert(!string.Equals(sys1, sys5, StringComparison.Ordinal) && sys5.Contains("Epoch 2 rolling summary", StringComparison.Ordinal),
            "Rolling summary change must start a fresh epoch with updated summary.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"GlauxCoreTests assertion failed: {message}");
    }

    private sealed class StubFunctionRegistry : IFunctionRegistry
    {
        public bool HasFunctions => false;
        public IEnumerable<object> GetToolDefinitions() => Array.Empty<object>();
        public IEnumerable<object> GetToolDefinitions(IEnumerable<string> toolNames) => Array.Empty<object>();
        public Task<FunctionResult> ExecuteAsync(string functionName, string argumentsJson)
            => Task.FromResult(FunctionResult.FailureResult("stub"));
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
