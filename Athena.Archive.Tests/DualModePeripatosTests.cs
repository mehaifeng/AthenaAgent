using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Serilog;

partial class Program
{
    static async Task TestDualModePortalGateAsync()
    {
        // Default config keeps Game Mode (Polis) hidden; toggling is config.json-only.
        var defaultCfg = new AppConfig();
        AssertFalse(defaultCfg.GameModeEnabled, "默认配置必须隐藏游戏模式（GameModeEnabled=false）");

        var hiddenPolis = new AppConfig { GameModeEnabled = false, ActiveAppMode = AppMode.Polis };
        AppConfigNormalizer.NormalizeAppMode(hiddenPolis);
        AssertEqual(AppMode.Ergasterion, hiddenPolis.ActiveAppMode,
            "GameModeEnabled=false 时残留的 Polis 模式必须回落到 Ergasterion");

        var enabledPolis = new AppConfig { GameModeEnabled = true, ActiveAppMode = AppMode.Polis };
        AppConfigNormalizer.NormalizeAppMode(enabledPolis);
        AssertEqual(AppMode.Polis, enabledPolis.ActiveAppMode,
            "config.json 显式开启 GameModeEnabled=true 时应允许保留 Polis 模式");

        var invalidMode = new AppConfig { GameModeEnabled = true, ActiveAppMode = (AppMode)99 };
        AppConfigNormalizer.NormalizeAppMode(invalidMode);
        AssertEqual(AppMode.Ergasterion, invalidMode.ActiveAppMode,
            "非法 ActiveAppMode 枚举值必须归位到 Ergasterion");

        // ConfigService round-trip: config.json persists gameModeEnabled and clamps Polis when disabled.
        var cfgRoot = Path.Combine(Path.GetTempPath(), $"athena-gamemode-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cfgRoot);
        try
        {
            var paths = new TestPlatformPathService(cfgRoot);
            var svc = new ConfigService(paths);
            await svc.SaveAsync(new AppConfig());
            var rawJson = await File.ReadAllTextAsync(svc.ConfigFilePath);
            AssertTrue(rawJson.Contains("\"gameModeEnabled\": false", StringComparison.Ordinal),
                "默认落盘的 config.json 应写出 gameModeEnabled: false 便于手动编辑");

            await File.WriteAllTextAsync(svc.ConfigFilePath,
                "{\"configSchemaVersion\":8,\"gameModeEnabled\":false,\"activeAppMode\":2}");
            var loadedDisabled = new ConfigService(paths).Load();
            AssertFalse(loadedDisabled.GameModeEnabled, "gameModeEnabled=false 应正确读取");
            AssertEqual(AppMode.Ergasterion, loadedDisabled.ActiveAppMode,
                "gameModeEnabled=false 时即使 config.json 写 activeAppMode=2 也必须回落到 Ergasterion");

            await File.WriteAllTextAsync(svc.ConfigFilePath,
                "{\"configSchemaVersion\":8,\"gameModeEnabled\":true,\"activeAppMode\":2}");
            var loadedEnabled = new ConfigService(paths).Load();
            AssertTrue(loadedEnabled.GameModeEnabled, "手动在 config.json 设 gameModeEnabled=true 应生效");
            AssertEqual(AppMode.Polis, loadedEnabled.ActiveAppMode,
                "gameModeEnabled=true 时应允许加载 activeAppMode=Polis");
        }
        finally
        {
            try { Directory.Delete(cfgRoot, recursive: true); } catch { }
        }

        // Fresh or upgraded config without ModePortalCompleted triggers portal once.
        var fresh = new AppConfig { OnboardingCompleted = true, ModePortalCompleted = false };
        AssertTrue(ModePortalGate.ShouldShowPortal(fresh, forceOverride: false),
            "ModePortalCompleted=false 时应触发一次模式选择门廊");

        // Onboarding not completed yet -> do not show mode portal prematurely.
        var beforeOnboarding = new AppConfig { OnboardingCompleted = false, ModePortalCompleted = false };
        AssertFalse(ModePortalGate.ShouldShowPortal(beforeOnboarding, forceOverride: false),
            "首次引导未完成前不应弹出模式门廊");

        // Already manually selected -> skip portal on subsequent launches.
        var completed = new AppConfig { OnboardingCompleted = true, ModePortalCompleted = true, ActiveAppMode = AppMode.Peripatos };
        AssertFalse(ModePortalGate.ShouldShowPortal(completed, forceOverride: false),
            "用户已手动选择过模式后不应再次触发门廊");

        // Dev force override always opens portal.
        AssertTrue(ModePortalGate.ShouldShowPortal(completed, forceOverride: true),
            "显式调试覆盖应强制打开门廊");

        // Automatic portal theme resolution: persisted config wins; otherwise follow system theme.
        AssertTrue(ModePortalGate.ResolvePortalIsLightTheme(new AppConfig { Theme = "Light" }, hasPersistedConfig: true, systemPrefersLight: false),
            "已有配置为浅色时，门廊必须跟随主应用浅色主题");
        AssertFalse(ModePortalGate.ResolvePortalIsLightTheme(new AppConfig { Theme = "Dark" }, hasPersistedConfig: true, systemPrefersLight: true),
            "已有配置为深色时，门廊必须跟随主应用深色主题");
        AssertTrue(ModePortalGate.ResolvePortalIsLightTheme(new AppConfig { Theme = "Dark" }, hasPersistedConfig: false, systemPrefersLight: true),
            "尚无配置文件时，门廊必须跟随浅色系统主题");
        AssertFalse(ModePortalGate.ResolvePortalIsLightTheme(new AppConfig { Theme = "Light" }, hasPersistedConfig: false, systemPrefersLight: false),
            "尚无配置文件时，门廊必须跟随深色系统主题");

        // Theme-color bridging: portal resolves exact Canvas / Surface / Accent for active ColorScheme.
        var solarizedDark = ModePortalGate.ResolvePortalTheme(
            new AppConfig { Theme = "Dark", ColorScheme = "Solarized" },
            hasPersistedConfig: true,
            systemPrefersLight: true);
        AssertFalse(solarizedDark.IsLight, "Solarized 深色配置应解析为深色门廊");
        AssertEqual(Avalonia.Media.Color.Parse("#002B36"), solarizedDark.Canvas, "Solarized 深色应匹配主窗口 Canvas 主题色");
        AssertEqual(Avalonia.Media.Color.Parse("#073642"), solarizedDark.Surface, "Solarized 深色应匹配主窗口 Surface 主题色");
        AssertEqual(Avalonia.Media.Color.Parse("#8DD2DB"), solarizedDark.Accent, "Solarized 深色应匹配主窗口 Accent 强调色");

        var forestLight = ModePortalGate.ResolvePortalTheme(
            new AppConfig { Theme = "Light", ColorScheme = "Forest" },
            hasPersistedConfig: true,
            systemPrefersLight: false);
        AssertTrue(forestLight.IsLight, "Forest 浅色配置应解析为浅色门廊");
        AssertEqual(Avalonia.Media.Color.Parse("#F5F9F3"), forestLight.Canvas, "Forest 浅色应匹配主窗口 Canvas 主题色");
        AssertEqual(Avalonia.Media.Color.Parse("#EAF2E7"), forestLight.Surface, "Forest 浅色应匹配主窗口 Surface 主题色");
        AssertEqual(Avalonia.Media.Color.Parse("#326646"), forestLight.Accent, "Forest 浅色应匹配主窗口 Accent 强调色");
    }

    static async Task TestDualModeArchiveMigrationAndIsolationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-dualmode-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TestPlatformPathService(root);
            var dbPath = Path.Combine(paths.GetAppDataDirectory(), "conversations.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            var legacyGlobalId = Guid.NewGuid().ToString();
            var legacyWsId = Guid.NewGuid().ToString();
            var peripatosRichId = Guid.NewGuid().ToString();

            // Seed a legacy schema database WITHOUT session_mode column:
            // row 1 has NULL workspace_id (must migrate to Peripatos),
            // row 2 has workspace_id='ws-1' (must migrate to Ergasterion).
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE conversations (
                        id TEXT PRIMARY KEY,
                        conversation_id TEXT NOT NULL,
                        workspace_id TEXT NULL,
                        parent_conversation_id TEXT NULL,
                        title TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        revision INTEGER NOT NULL DEFAULT 0,
                        payload_hash TEXT NULL,
                        payload TEXT NOT NULL
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();

                var pGlobal = JsonSerializer.Serialize(new
                {
                    id = legacyGlobalId,
                    conversationId = "conv-legacy-global",
                    summary = "老版无工作区对话",
                    revision = 1,
                    messages = new[] { new { role = "user", content = "旧的无工作区消息" } }
                });
                var pWs = JsonSerializer.Serialize(new
                {
                    id = legacyWsId,
                    conversationId = "conv-legacy-ws",
                    workspaceId = "ws-1",
                    summary = "老版工坊项目对话",
                    revision = 1,
                    messages = new[] { new { role = "user", content = "工坊项目代码评审" } }
                });

                await using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO conversations
                        (id, conversation_id, workspace_id, parent_conversation_id, title, created_at, updated_at, revision, payload_hash, payload)
                    VALUES
                        ($id1, 'conv-legacy-global', NULL, NULL, '老版无工作区对话', '2026-10-01T10:00:00', '2026-10-01T10:05:00', 1, NULL, $p1),
                        ($id2, 'conv-legacy-ws', 'ws-1', NULL, '老版工坊项目对话', '2026-10-02T10:00:00', '2026-10-02T10:05:00', 1, NULL, $p2);
                    """;
                ins.Parameters.AddWithValue("$id1", legacyGlobalId);
                ins.Parameters.AddWithValue("$p1", pGlobal);
                ins.Parameters.AddWithValue("$id2", legacyWsId);
                ins.Parameters.AddWithValue("$p2", pWs);
                await ins.ExecuteNonQueryAsync();
            }

            using var store = new ConversationArchiveStore(paths, Log.Logger);
            IConversationDirectory dirInterface = store;
            var directory = await dirInterface.ReadDirectoryAsync();
            var legacyGlobal = directory.First(d => d.Id == legacyGlobalId);
            var legacyWs = directory.First(d => d.Id == legacyWsId);

            AssertEqual(AppMode.Peripatos, legacyGlobal.SessionMode,
                "老版本无工作区会话（workspace_id IS NULL）必须自动归入 Peripatos（漫游模式）");
            AssertEqual(AppMode.Ergasterion, legacyWs.SessionMode,
                "老版本有工作区会话必须归入 Ergasterion（工坊模式）");

            // Attempt to save legacy-global with Ergasterion mode: DB ON CONFLICT must preserve immutable session_mode!
            var loaded = await store.LoadByIdAsync(legacyGlobalId);
            AssertTrue(loaded != null, "应能完整读取迁移后的历史记录");
            loaded!.SessionMode = AppMode.Ergasterion;
            loaded.Revision += 1;
            loaded.Summary = "更新后的标题";
            await store.SaveAsync(loaded);

            var afterUpdate = (await dirInterface.ReadDirectoryAsync()).First(d => d.Id == legacyGlobalId);
            AssertEqual(AppMode.Peripatos, afterUpdate.SessionMode,
                "已落盘的 session_mode 必须保持不可变，禁止模式互转");
            AssertEqual("更新后的标题", afterUpdate.Summary, "标题更新应正常落库");

            // Cross-mode QueryDirectoryAsync filtering
            var peripatosOnly = await store.QueryDirectoryAsync(mode: AppMode.Peripatos, workspaceId: null, keyword: null, sinceUtc: null, limit: 20);
            var ergasterionOnly = await store.QueryDirectoryAsync(mode: AppMode.Ergasterion, workspaceId: null, keyword: null, sinceUtc: null, limit: 20);
            var allModes = await store.QueryDirectoryAsync(mode: null, workspaceId: null, keyword: null, sinceUtc: null, limit: 20);
            AssertEqual(1, peripatosOnly.Count, "按 Peripatos 过滤应仅返回 1 条");
            AssertEqual(1, ergasterionOnly.Count, "按 Ergasterion 过滤应仅返回 1 条");
            AssertEqual(2, allModes.Count, "不过滤模式时应能跨模式看到全部 2 条");

            // MountedContexts & UserProfileState round-trip persistence
            var peripatosItem = new ConversationHistoryItem
            {
                Id = peripatosRichId,
                ConversationId = "conv-peripatos-rich",
                Summary = "跨目录调研",
                SessionMode = AppMode.Peripatos,
                MountedContexts =
                [
                    new SessionContextMount("m1", SessionContextMountKind.Directory, "Docs", "/tmp/docs")
                ],
                UserProfileState = new SessionUserProfileState("concise style", "abc123"),
                LastDeliveredMountDigest = "mount-hash",
                LastDeliveredRuntimeStateDigest = "rt-hash",
                Messages = [new ChatMessage { Role = "user", Content = "调研两份文档的差异" }]
            };
            await store.SaveAsync(peripatosItem);
            var restored = await store.LoadByIdAsync(peripatosRichId);
            AssertTrue(restored != null, "新建漫游会话应持久化成功");
            AssertEqual(AppMode.Peripatos, restored!.EffectiveSessionMode, "恢复后应为 Peripatos");
            AssertEqual(1, restored.MountedContexts?.Count ?? 0, "MountedContexts 应完整持久化与恢复");
            AssertEqual("/tmp/docs", restored.MountedContexts![0].TargetPathOrUri, "挂载路径应一致");
            AssertEqual("concise style", restored.UserProfileState?.PinnedContent, "UserProfileState 基线应恢复");
            AssertEqual("mount-hash", restored.LastDeliveredMountDigest, "挂载投递摘要应恢复");
            AssertEqual("rt-hash", restored.LastDeliveredRuntimeStateDigest, "运行态投递摘要应恢复");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static async Task TestDualModeConversationHistoryFunctionsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-dualmode-histfn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TestPlatformPathService(root);
            using var store = new ConversationArchiveStore(paths, Log.Logger);
            var ergId = Guid.NewGuid().ToString();
            var periId = Guid.NewGuid().ToString();
            await store.SaveAsync(new ConversationHistoryItem
            {
                Id = ergId,
                ConversationId = "c-erg",
                WorkspaceId = "ws-alpha",
                Summary = "Alpha 架构改造",
                SessionMode = AppMode.Ergasterion,
                ContextSummary = "完成了路由重构并确认采用 PostgreSQL。",
                Messages =
                [
                    new ChatMessage { Role = "user", Content = "我们用什么数据库？" },
                    new ChatMessage
                    {
                        Role = "assistant",
                        Content = "建议采用 PostgreSQL 以支持事务与 JSONB。",
                        ToolCallsJson = "[{\"FunctionName\":\"read_system_file\",\"Arguments\":\"{\\\"path\\\":\\\"big\\\"}\"}]"
                    },
                    new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = "call_1",
                        Content = new string('X', 5000) + "RAW_TOOL_OUTPUT_SECRET"
                    }
                ]
            });
            await store.SaveAsync(new ConversationHistoryItem
            {
                Id = periId,
                ConversationId = "c-peri",
                Summary = "个人年度复盘",
                SessionMode = AppMode.Peripatos,
                Messages =
                [
                    new ChatMessage { Role = "user", Content = "帮我梳理今年最满意的三个决策" },
                    new ChatMessage { Role = "assistant", Content = "核心结论：坚持架构最小化。" }
                ]
            });

            var fn = new ConversationHistoryFunctions(store, Log.Logger);

            // 1) list_conversations across all modes (omit mode for both)
            var listAll = await fn.ListConversationsAsync(mode: null, workspaceId: null, query: null, sinceDays: null, limit: 20);
            AssertTrue(listAll.Success, "list_conversations(all) 应成功");
            var listJson = JsonSerializer.Serialize(listAll.Data);
            AssertTrue(listJson.Contains(ergId, StringComparison.Ordinal) && listJson.Contains(periId, StringComparison.Ordinal),
                "跨模式列表应同时包含工坊与漫游会话");

            var listPeripatos = await fn.ListConversationsAsync(mode: "peripatos", workspaceId: null, query: null, sinceDays: null, limit: 20);
            var listPeriJson = JsonSerializer.Serialize(listPeripatos.Data);
            AssertTrue(listPeriJson.Contains(periId, StringComparison.Ordinal) && !listPeriJson.Contains(ergId, StringComparison.Ordinal),
                "mode=peripatos 过滤应只返回漫游会话");

            // 2) search_conversations across modes
            var search = await fn.SearchConversationsAsync("PostgreSQL", mode: null, workspaceId: null, limit: 10);
            AssertTrue(search.Success, "search_conversations 应成功");
            var searchJson = JsonSerializer.Serialize(search.Data);
            AssertTrue(searchJson.Contains(ergId, StringComparison.Ordinal),
                "search_conversations 应命中工坊会话正文中的 PostgreSQL");

            // 3) read_conversation returns clean user/assistant messages, strips raw tool role output, keeps tool names
            var read = await fn.ReadConversationAsync(ergId, offset: 0, limit: 20, includeToolNamesOnly: true);
            AssertTrue(read.Success, "read_conversation 应成功");
            var readJson = JsonSerializer.Serialize(read.Data);
            AssertTrue(readJson.Contains("PostgreSQL", StringComparison.Ordinal), "read_conversation 应返回清洗后的正文");
            AssertTrue(readJson.Contains("read_system_file", StringComparison.Ordinal), "read_conversation 应保留工具名");
            AssertFalse(readJson.Contains("RAW_TOOL_OUTPUT_SECRET", StringComparison.Ordinal),
                "read_conversation 必须剔除冗长的原始 tool 消息体以防撑爆上下文");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static async Task TestDualModeUserProfileRuntimeStateAndAppendicesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-dualmode-prof-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TestPlatformPathService(root);
            var configService = new ConfigService(paths);
            var profileSvc = new UserProfileService(paths, configService, Log.Logger);

            // Empty default template should not bloat system prompt until user/Athena fills real content.
            profileSvc.EnsureProfileFileExists();
            AssertTrue(File.Exists(profileSvc.ProfileFilePath), "EnsureProfileFileExists 应创建 UserProfile.md 模板");
            AssertTrue(profileSvc.IsUserProfileFile(profileSvc.ProfileFilePath), "IsUserProfileFile 应准确识别托管路径");
            AssertEqual<string?>(null, profileSvc.BuildUserProfileContext(6000),
                "空模板（无实质内容）不应注入无效样板到 System Prompt");

            // Write real user preferences and verify extraction + hash + budget truncation
            await File.WriteAllTextAsync(profileSvc.ProfileFilePath,
                "# User Profile\n\n## Personality & Communication Style\n- 偏好简洁直接、有证据支撑的回复。\n\n## Working Habits\n- 喜欢先给方案再动手。");
            var content = profileSvc.BuildUserProfileContext(6000);
            AssertTrue(content != null && content.Contains("偏好简洁直接", StringComparison.Ordinal),
                "有实质内容时 BuildUserProfileContext 应返回画像正文");
            var hash1 = profileSvc.ComputeContentHash(content);
            var truncated = profileSvc.BuildUserProfileContext(40);
            AssertTrue(truncated != null && truncated.Length <= 120, "超字符预算时应安全截断");

            // RuntimeSelfStateBuilder static vs volatile + mounts delta
            var staticPeri = RuntimeSelfStateBuilder.BuildStaticModeIdentity(AppMode.Peripatos, true, true, true, false, profileSvc.ProfileFilePath);
            AssertTrue(staticPeri.Contains("Peripatos", StringComparison.Ordinal) && staticPeri.Contains("list_conversations", StringComparison.Ordinal),
                "漫游模式静态自知段应包含 Peripatos 与跨会话检索说明");
            var staticErg = RuntimeSelfStateBuilder.BuildStaticModeIdentity(AppMode.Ergasterion, true, false, false, false);
            AssertTrue(staticErg.Contains("Ergasterion", StringComparison.Ordinal) && !staticErg.Contains("list_conversations", StringComparison.Ordinal),
                "工坊模式静态自知段应标明 Ergasterion");

            var (rt1, d1) = RuntimeSelfStateBuilder.BuildVolatileRuntimeState(ToolApprovalMode.Balanced, ["mcp-git"], 0, true);
            var (rt2, d2) = RuntimeSelfStateBuilder.BuildVolatileRuntimeState(ToolApprovalMode.Automatic, ["mcp-git"], 1, true);
            AssertTrue(d1 != d2 && rt2.Contains("Automatic", StringComparison.Ordinal),
                "审批模式或后台任务变化时运行态摘要应改变以触发尾部增量投递");

            var mounts = new[] { new SessionContextMount("1", SessionContextMountKind.Directory, "Notes", "/tmp/notes") };
            var mountDelta = RuntimeSelfStateBuilder.BuildSessionContextMountsDelta(mounts);
            AssertTrue(mountDelta.Contains("/tmp/notes", StringComparison.Ordinal), "挂载增量文本应列出目标目录");

            var appendix = TurnWireAppendixBuilder.Build(
                userProfileUpdated: true,
                updatedUserProfile: content,
                sessionContextDelta: mountDelta,
                runtimeStateDelta: rt2);
            AssertTrue(appendix != null
                       && appendix.Contains(TurnWireAppendixBuilder.UserProfileUpdatedOpenTag, StringComparison.Ordinal)
                       && appendix.Contains(TurnWireAppendixBuilder.SessionContextUpdatedOpenTag, StringComparison.Ordinal)
                       && appendix.Contains(TurnWireAppendixBuilder.RuntimeStateUpdatedOpenTag, StringComparison.Ordinal),
                "TurnWireAppendixBuilder 应按稳定标签输出个人画像、挂载与运行态尾部增量块");
            AssertTrue(!string.IsNullOrEmpty(hash1), "内容哈希不应为空");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static async Task TestDualModeDynamicMountsMentionAndApprovalScopeAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-dualmode-mount-{Guid.NewGuid():N}");
        var dirA = Path.Combine(root, "alpha");
        var dirB = Path.Combine(root, "beta");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        await File.WriteAllTextAsync(Path.Combine(dirA, "guide.md"), "# Guide A");
        await File.WriteAllTextAsync(Path.Combine(dirB, "notes.txt"), "Notes B");

        try
        {
            // 1) Multi-dir WorkspaceMentionIndexService + @/ local path browse with 0 workspace
            using var index = new WorkspaceMentionIndexService(Log.Logger);
            var combined = await index.GetEntriesForScopesAsync([dirA, dirB], CancellationToken.None);
            AssertTrue(combined.Any(e => e.RelativePath.Contains("guide.md", StringComparison.Ordinal))
                       && combined.Any(e => e.RelativePath.Contains("notes.txt", StringComparison.Ordinal)),
                "无工作区时 GetEntriesForScopesAsync 应合并所有动态挂载目录的文件条目");

            var browsed = await index.BrowseLocalPathAsync(root + Path.DirectorySeparatorChar, sensitiveLocations: null, CancellationToken.None);
            AssertTrue(browsed.Any(e => e.IsDirectory && e.FullPath.EndsWith("alpha", StringComparison.Ordinal))
                       && browsed.Any(e => e.IsDirectory && e.FullPath.EndsWith("beta", StringComparison.Ordinal)),
                "BrowseLocalPathAsync 应在 0 挂载状态下直接浏览本地目录路径");

            // 2) Built-in /mount and /unmount command parsing
            AssertTrue(ComposerBuiltInCommands.FindByToken("mount") is { AllowWhileSending: true },
                "/mount 命令应注册且支持流式期间执行");
            AssertTrue(ComposerBuiltInCommands.FindByToken("cd") is { Id: ComposerBuiltInCommands.MountId },
                "/cd 应作为 /mount 别名");
            AssertTrue(ComposerBuiltInCommands.FindByToken("unmount") is { AllowWhileSending: true },
                "/unmount 命令应注册");

            // 3) ToolApprovalContext multi-directory ActiveScopeDirectories + ApprovalReviewEvidence
            using (ToolApprovalContext.EnterInteractive(
                delegatedTask: "对比两个挂载目录",
                workspaceDirectory: null,
                isReadOnlyTurn: false,
                activeScopeDirectories: [dirA, dirB],
                sessionMode: AppMode.Peripatos))
            {
                AssertEqual(AppMode.Peripatos, ToolApprovalContext.CurrentSessionMode, "审批上下文应携带 Peripatos 模式");
                AssertEqual(2, ToolApprovalContext.CurrentActiveScopeDirectories.Count, "审批上下文应携带全部 2 个动态挂载目录");

                var req = new ToolApprovalRequest
                {
                    FunctionName = "create_or_update_skill",
                    ArgumentsJson = "{\"slug\":\"weekly-report\"}",
                    Risk = ToolRisk.Sensitive,
                    Summary = "create_or_update_skill(weekly-report)",
                    PrettyArguments = "{\"slug\":\"weekly-report\"}",
                    ApprovalKey = "create_or_update_skill"
                };
                var evidence = ApprovalReviewEvidence.CreatePayload(req);
                AssertTrue(evidence.Contains("Peripatos", StringComparison.Ordinal)
                           && evidence.Contains(dirA, StringComparison.Ordinal)
                           && evidence.Contains(dirB, StringComparison.Ordinal),
                    "ApprovalReviewEvidence 应向审批裁决器显式呈现 session_mode 与所有动态焦点目录");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static Task TestDualModeRiskCatalogReflectionAndLocaleParityAsync()
    {
        var sensitive = SensitiveLocations.From(new FileSystemPolicyConfig(), configFilePath: null);

        // 1) Risk classification invariants
        AssertEqual(ToolRisk.ReadOnly, ToolRiskClassifier.Classify("list_conversations", "{}", sensitive).Risk, "list_conversations 必须为 ReadOnly");
        AssertEqual(ToolRisk.ReadOnly, ToolRiskClassifier.Classify("search_conversations", "{}", sensitive).Risk, "search_conversations 必须为 ReadOnly");
        AssertEqual(ToolRisk.ReadOnly, ToolRiskClassifier.Classify("read_conversation", "{}", sensitive).Risk, "read_conversation 必须为 ReadOnly");
        AssertEqual(ToolRisk.Sensitive, ToolRiskClassifier.Classify("create_or_update_skill", "{}", sensitive).Risk, "create_or_update_skill 必须为 Sensitive");
        AssertTrue(ToolRiskClassifier.IsNeverUnattended("create_or_update_skill"), "create_or_update_skill 必须严禁在无人值守模式下运行");
        AssertFalse(ToolRiskClassifier.IsAllowedInReadOnlyTurn("create_or_update_skill", "{}"), "/plan 只读回合必须硬拒绝 create_or_update_skill");
        AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn("search_conversations", "{}"), "/plan 只读回合应放行只读跨会话检索");

        // 2) Deferred catalog discoverability
        AssertTrue(ToolCatalogFunctions.DeferredBuiltInMetadata.ContainsKey("list_conversations")
                   && ToolCatalogFunctions.DeferredBuiltInMetadata.ContainsKey("search_conversations")
                   && ToolCatalogFunctions.DeferredBuiltInMetadata.ContainsKey("read_conversation")
                   && ToolCatalogFunctions.DeferredBuiltInMetadata.ContainsKey("create_or_update_skill"),
            "新增 4 个工具必须全部注册到统一 DeferredBuiltInMetadata 目录");

        // 3) Reflection TrustedRoutineGrant boundary (no terminal, no delete, no skill creation, confined to KnowledgeBase)
        var kbRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "kb-root"));
        var grant = ConversationReflectionRunner.CreateGrant(kbRoot);
        AssertEqual(kbRoot, grant.ConfinementRoot, "反思例程写边界必须锁死在 KnowledgeBase 根目录");
        AssertTrue(grant.Allows("read_conversation") && grant.Allows("modify_system_file"),
            "反思例程应允许只读会话检索与知识库内写入");
        AssertFalse(grant.Allows("execute_terminal_command"), "反思例程绝不可拥有终端工具");
        AssertFalse(grant.Allows("delete_system_file"), "反思例程绝不可拥有删除文件工具");
        AssertFalse(grant.Allows("create_or_update_skill"), "反思例程绝不可在后台偷偷创建 Skill");

        // 4) zh-CN & en-US locale parity for ModePortal.* and AppMode.* keys
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var zhPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml");
        var enPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml");
        if (File.Exists(zhPath) && File.Exists(enPath))
        {
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var zhKeys = XDocument.Load(zhPath).Descendants()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => k != null && (k.StartsWith("ModePortal.", StringComparison.Ordinal) || k.StartsWith("AppMode.", StringComparison.Ordinal)))
                .ToHashSet(StringComparer.Ordinal);
            var enKeys = XDocument.Load(enPath).Descendants()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => k != null && (k.StartsWith("ModePortal.", StringComparison.Ordinal) || k.StartsWith("AppMode.", StringComparison.Ordinal)))
                .ToHashSet(StringComparer.Ordinal);
            AssertTrue(zhKeys.Count >= 12 && zhKeys.SetEquals(enKeys),
                $"ModePortal.*/AppMode.* 中英词条必须严格一一对齐（zh={zhKeys.Count}, en={enKeys.Count}）");
            AssertFalse(zhKeys.Contains("ModePortal.ToggleTheme") || zhKeys.Contains("ModePortal.BottomHint"),
                "门廊独立主题切换与底部切换提示词条应已移除");
        }

        return Task.CompletedTask;
    }
}
