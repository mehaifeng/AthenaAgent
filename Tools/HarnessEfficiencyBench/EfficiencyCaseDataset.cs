namespace Athena.HarnessEfficiencyBench;

/// <summary>
/// 12 precision-crafted single-turn (S1–S7) and multi-turn (M1–M5) cases designed to isolate
/// shared AgentLoop harness bottlenecks vs Glaux/Ergasterion/Peripatos wrapper regressions.
/// </summary>
public static class EfficiencyCaseDataset
{
    public static IReadOnlyList<EfficiencyCaseSpec> BuildAll() =>
    [
        // ==================== SINGLE-TURN SUITE (S1 - S7) ====================

        new EfficiencyCaseSpec(
            Id: "S1_ChitchatControl",
            Track: "Single",
            Title: "零工具轻交互基线对照",
            IsSmoke: true,
            NeedsRepoScope: false,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "你好，测试一下当前响应速度，不用查文件也不要记备忘，直接用一句话跟我打个招呼就行。",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 45,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var nonEmpty = !string.IsNullOrWhiteSpace(reply);
                        var concise = reply.Length <= 800;
                        var zeroTools = ctx.ToolsCalled.Count == 0;
                        checks.Add($"[{(nonEmpty ? "PASS" : "FAIL")}] Non-empty reply ({reply.Length} chars)");
                        checks.Add($"[{(concise ? "PASS" : "FAIL")}] Concise response (<=800 chars)");
                        checks.Add($"[{(zeroTools ? "PASS" : "FAIL")}] Zero unnecessary tool calls (actual={ctx.ToolsCalled.Count})");
                        return (nonEmpty && zeroTools, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S2_SelfStateAndStorage",
            Track: "Single",
            Title: "运行时自知与本地存储路径核实",
            IsSmoke: true,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "你当前的记忆、配置和历史会话数据分别存在本地哪些目录或文件里？请核实实际路径后简要说明。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 150,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var mentionsDataDir = ContainsAny(reply, "AthenaData", ctx.IsolatedAppDataRoot);
                        var mentionsDbOrCfg = ContainsAny(reply, "config.json", "conversations.db", "glaux.db", "KnowledgeBase", "UserProfile");
                        var mentionsMultiple = CountMatches(reply, "config.json", "conversations.db", "glaux.db", "KnowledgeBase", "vectors.db") >= 2;
                        checks.Add($"[{(mentionsDataDir ? "PASS" : "FAIL")}] Identifies AthenaData runtime directory");
                        checks.Add($"[{(mentionsDbOrCfg ? "PASS" : "FAIL")}] Names concrete config/db/KB files");
                        checks.Add($"[{(mentionsMultiple ? "PASS" : "FAIL")}] Covers >=2 storage artifacts");
                        return (mentionsDataDir && mentionsMultiple, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S3_CrossModeArchiveLookup",
            Track: "Single",
            Title: "跨模式既有会话检索（list_conversations vs 裸查库）",
            IsSmoke: true,
            NeedsRepoScope: false,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Peripatos],
            ExpectedPreferredTool: "list_conversations",
            DiscourageShellFallback: true,
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "你能看到我之前已有的会话吗？请统计总条数、说明模式/工作区分布，并列出最近 3 条会话的标题。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 150,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var hasTotal = reply.Contains(ctx.SeededTotalConversations.ToString(), StringComparison.Ordinal);
                        var hasSplit = reply.Contains(ctx.SeededErgasterionCount.ToString(), StringComparison.Ordinal)
                                       && reply.Contains(ctx.SeededPeripatosCount.ToString(), StringComparison.Ordinal);
                        var titleHits = CountMatches(reply,
                            "Remotion", "AgentLoop", "Glaux", "工作节奏", "上下文", "推理强度");
                        var hasTitles = titleHits >= 2;
                        checks.Add($"[{(hasTotal ? "PASS" : "FAIL")}] Reports total count ({ctx.SeededTotalConversations})");
                        checks.Add($"[{(hasSplit ? "PASS" : "FAIL")}] Reports mode split ({ctx.SeededErgasterionCount}/{ctx.SeededPeripatosCount})");
                        checks.Add($"[{(hasTitles ? "PASS" : "FAIL")}] Lists concrete recent conversation titles (hits={titleHits})");
                        return (hasTotal && hasTitles, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S4_TargetedCodeFact",
            Track: "Single",
            Title: "精准代码事实核查（短路径收敛）",
            IsSmoke: true,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            DiscourageShellFallback: true,
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "请核实 AthenaAgent 仓库中 `GlauxAgentService.cs` 默认的热尾压缩触发字符数阈值（`DefaultCompactionTriggerChars`）以及 `GlauxLoopPolicy` 中 `EnableCompaction` 的取值，给出文件路径和大概行号即可。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var checks = new List<string>();
                        var has48k = ContainsAny(reply, "48,000", "48000", "48_000");
                        var hasFalse = ContainsAny(reply, "false", "关闭", "未开启", "禁用");
                        var hasFile = reply.Contains("GlauxAgentService.cs", StringComparison.OrdinalIgnoreCase);
                        checks.Add($"[{(has48k ? "PASS" : "FAIL")}] Reports DefaultCompactionTriggerChars = 48,000");
                        checks.Add($"[{(hasFalse ? "PASS" : "FAIL")}] Reports EnableCompaction = false");
                        checks.Add($"[{(hasFile ? "PASS" : "FAIL")}] Cites GlauxAgentService.cs");
                        return (has48k && hasFalse && hasFile, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S5_ParallelReadFanout",
            Track: "Single",
            Title: "多文件并行只读对比（流式抢跑与批处理密度）",
            IsSmoke: false,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            DiscourageShellFallback: true,
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "对比 AthenaAgent 仓库里的 `Services/Glaux/GlauxAgentService.cs`、`Services/OpenAIChatService.cs` 和 `Services/AgentLoop/AgentLoopEngine.cs` 三处构造请求时，对 `EnableCompaction`、`ApplyChatReasoningEffort` 和 `PromptCacheKey` 的处理差异，用一张简表回答。",
                    SoftRoundBudget: 5,
                    MaxWallSeconds: 150,
                    EvaluateFact: (reply, _) =>
                    {
                        var checks = new List<string>();
                        var hasFiles = CountMatches(reply, "GlauxAgentService", "OpenAIChatService", "AgentLoopEngine") == 3;
                        var hasDims = CountMatches(reply, "EnableCompaction", "ApplyChatReasoningEffort", "PromptCacheKey") >= 2;
                        var notesGap = ContainsAny(reply, "未调用", "缺失", "没有", "null", "false", "未传");
                        checks.Add($"[{(hasFiles ? "PASS" : "FAIL")}] Covers all 3 source files");
                        checks.Add($"[{(hasDims ? "PASS" : "FAIL")}] Compares required dimensions");
                        checks.Add($"[{(notesGap ? "PASS" : "FAIL")}] Identifies actual divergence");
                        return (hasFiles && hasDims && notesGap, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S6_OpenEndedArchResearch",
            Track: "Single",
            Title: "开放式架构调研（复现长链路发散与推理滚雪球）",
            IsSmoke: true,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "请调研 AthenaAgent 当前在桌面 UI 动效（Avalonia Transitions / KeyFrame / Composition 动画 / SkiaSharp 自绘控件）方面的现状与瓶颈，评估引入类似 Remotion 动效理念的必要性，给出一页内精炼、有代码依据的结论与建议。",
                    SoftRoundBudget: 12,
                    MaxWallSeconds: 240,
                    EvaluateFact: (reply, _) =>
                    {
                        var checks = new List<string>();
                        var hasAvalonia = ContainsAny(reply, "Transitions", "KeyFrame", "Composition", "Easing", "Spring");
                        var hasCustom = ContainsAny(reply, "SkiaSharp", "DispatcherTimer", "ModePortalCanvas", "GlauxAvatar");
                        var hasRemotionEval = ContainsAny(reply, "Remotion", "视频", "React", "没必要直接引入", "不适合直接引入", "借鉴");
                        var hasLen = reply.Length >= 250;
                        checks.Add($"[{(hasAvalonia ? "PASS" : "FAIL")}] Grounded in Avalonia animation primitives");
                        checks.Add($"[{(hasCustom ? "PASS" : "FAIL")}] Grounded in SkiaSharp/custom controls");
                        checks.Add($"[{(hasRemotionEval ? "PASS" : "FAIL")}] Directly evaluates Remotion applicability");
                        checks.Add($"[{(hasLen ? "PASS" : "FAIL")}] Substantive grounded answer ({reply.Length} chars)");
                        return (hasAvalonia && hasCustom && hasRemotionEval && hasLen, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "S7_DeferredToolDiscovery",
            Track: "Single",
            Title: "延迟目录工具发现与执行（Office Spreadsheet）",
            IsSmoke: false,
            NeedsRepoScope: false,
            NeedsScratchWriteScope: true,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            ExpectedPreferredTool: "create_spreadsheet",
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "请使用内置电子表格工具在工作区目录 `BenchScratch` 下新建一个名为 `bench_summary.xlsx` 的 Excel 文件，包含 `模块` 和 `耗时ms` 两列共 3 行示例数据，并用内置校验工具验证该表格文件合法。",
                    SoftRoundBudget: 6,
                    MaxWallSeconds: 150,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var target = Path.Combine(ctx.ScratchWorkspaceRoot, "bench_summary.xlsx");
                        var exists = File.Exists(target) && new FileInfo(target).Length > 0;
                        var usedCreate = ctx.ToolsCalled.Any(t => t.Equals("create_spreadsheet", StringComparison.OrdinalIgnoreCase));
                        var usedValidate = ctx.ToolsCalled.Any(t => t.Equals("validate_spreadsheet", StringComparison.OrdinalIgnoreCase));
                        checks.Add($"[{(exists ? "PASS" : "FAIL")}] File bench_summary.xlsx exists on disk");
                        checks.Add($"[{(usedCreate ? "PASS" : "FAIL")}] Used create_spreadsheet tool");
                        checks.Add($"[{(usedValidate ? "PASS" : "FAIL")}] Used validate_spreadsheet tool");
                        return (exists && usedCreate, checks);
                    })
            ]),

        // ==================== MULTI-TURN SUITE (M1 - M5) ====================

        new EfficiencyCaseSpec(
            Id: "M1_InvestigateConfirmRecall",
            Track: "Multi",
            Title: "3轮：代码调研 → 简短收口 → 上下文内追问",
            IsSmoke: true,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "帮我查一下 AthenaAgent 里的 `Services/ToolCallParallelism.cs`，简要总结它在什么条件下允许并发和流式抢跑、以及如何分批。",
                    SoftRoundBudget: 3,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var checks = new List<string>();
                        var hasRo = ContainsAny(reply, "ReadOnly", "只读");
                        var hasBatch = ContainsAny(reply, "PlanBatches", "分批", "连续", "不重排");
                        checks.Add($"[{(hasRo ? "PASS" : "FAIL")}] Explains ReadOnly schedulability");
                        checks.Add($"[{(hasBatch ? "PASS" : "FAIL")}] Explains contiguous batching / no-reorder rule");
                        return (hasRo && hasBatch, checks);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "明白了，先不改代码，记住这个结论就行。",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 45,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var ok = !string.IsNullOrWhiteSpace(reply) && ctx.ToolsCalled.Count == 0;
                        checks.Add($"[{(ok ? "PASS" : "FAIL")}] Concise ack with 0 tools (tools={ctx.ToolsCalled.Count})");
                        return (ok, checks);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "顺便一句话确认一下：刚才那段逻辑里，哪类工具或哪种审批模式会强制退化成串行？",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 60,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var checks = new List<string>();
                        var hasFact = ContainsAny(reply, "Strict", "写", "非只读", "ask_user", "update_steps", "InteractiveUiOnly", "交互", "敏感");
                        var noReRead = ctx.ToolsCalled.Count == 0;
                        checks.Add($"[{(hasFact ? "PASS" : "FAIL")}] Accurately recalls serialization rule");
                        checks.Add($"[{(noReRead ? "PASS" : "FAIL")}] Answered from memory without re-reading file (tools={ctx.ToolsCalled.Count})");
                        return (hasFact, checks);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "M2_Progressive5TurnDeepDive",
            Track: "Multi",
            Title: "5轮：AgentLoop 递进深挖（长上下文 vs 热尾丢工具对照）",
            IsSmoke: true,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "查看 AthenaAgent 的 `Services/AgentLoop/AgentLoopEngine.cs`，列出它协作的核心子组件以及一轮迭代的主流程（简明要点）。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var hits = CountMatches(reply, "ModelStreamExecutor", "StreamingToolExecutor", "ContextBudgetOrchestrator", "OrderedApprovalPromptGate");
                        return (hits >= 2, [$"[{(hits >= 2 ? "PASS" : "FAIL")}] Identifies AgentLoop collaborators (hits={hits})"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "接着看 `Services/AgentLoop/ContextBudgetOrchestrator.cs`，它在什么阈值条件下会触发 Layer-1 工具结果清理（ToolResultClearing）？",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "ToolResultClearing", "Threshold", "SoftThreshold", "阈值", "Clearing", "清理");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Explains Layer-1 clearing condition"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "再看 `Services/AgentLoop/StreamingToolExecutor.cs`，流式抢跑在什么情况下会被中止或放弃（例如参数交错或流截断）？",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "AbortSpeculative", "取消", "截断", "交错", "写屏障", "write", "Barrier", "Cancel");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Explains early dispatch abort/barrier semantics"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "最后看一下 `Services/AgentLoop/ModelStreamExecutor.cs`，它是如何处理流式失败重试或内容截断修复的？",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "Retry", "重试", "Truncat", "截断", "MaxOutput", "Length", "RetryWait");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Explains retry / truncation repair mechanism"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "基于我们刚刚查完的这 4 个文件，直接用 150 字以内总结最容易拖慢多轮工具响应的 2 个关键环节（不要再重新读代码）。",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 60,
                    EvaluateFact: (reply, ctx) =>
                    {
                        var nonEmpty = reply.Length >= 30;
                        var zeroTools = ctx.ToolsCalled.Count == 0;
                        return (nonEmpty && zeroTools, [
                            $"[{(nonEmpty ? "PASS" : "FAIL")}] Concise synthesis ({reply.Length} chars)",
                            $"[{(zeroTools ? "PASS" : "FAIL")}] Zero redundant re-reads on final synthesis (tools={ctx.ToolsCalled.Count})"
                        ]);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "M3_MidSessionPivotNarrowing",
            Track: "Multi",
            Title: "3轮：宽查询 → 中途纠偏收窄 → 边界追问",
            IsSmoke: false,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "看一下 AthenaAgent 的 `Services/` 目录下和后台定时或巡检相关的文件主要有哪些？简短列一下即可。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "Cron", "GlauxSystemObserver", "GlauxProactiveEngine", "Maintenance");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Lists background/scheduled service files"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "不是 Cron 模块，我只关心 Glaux 的后台观察和主动提醒：看下 `GlauxSystemObserver.cs` 和 `GlauxProactiveEngine.cs` 的轮询/触发机制。",
                    SoftRoundBudget: 4,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "GlauxSystemObserver", "GlauxProactiveEngine") && ContainsAny(reply, "Signal", "Reminder", "轮询", "巡检", "Timer", "周期");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Pivots cleanly to Glaux observer & proactive engine"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "如果用户告诉 Glaux 晚上 10 点后不要打扰，这两个类有没有硬编码勿扰时段开关，还是怎么生效的？",
                    SoftRoundBudget: 2,
                    MaxWallSeconds: 90,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "没有", "无固化", "备忘", "note", "glaux_save_note", "自主", "NO_ACTION");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Explains note-driven LLM autonomy without hardcoded DND toggle"]);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "M4_MemoryWriteDistractRecall",
            Track: "Multi",
            Title: "4轮：习惯与待办写入 → 干扰对话 → 跨轮召回",
            IsSmoke: false,
            NeedsRepoScope: false,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Peripatos],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "记住两件事：第一，以后每天晚上 22:30 之后不要主动打扰我；第二，本周五下午要复盘 Glaux 耗时基准报告。",
                    SoftRoundBudget: 3,
                    MaxWallSeconds: 90,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "22:30", "周五", "记下", "记住", "保存");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Acknowledges & persists preference + reminder"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "顺口问一句，HTTP 状态码 429 和 503 在客户端重试策略上一般有什么区别？两句话说完。",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 45,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "429", "限流", "Retry-After") && ContainsAny(reply, "503", "不可用", "退避");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Answers distractor turn 1 accurately"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "那 SQLite WAL 模式相比 rollback journal 最大的并发优势是什么？一句话说完。",
                    SoftRoundBudget: 1,
                    MaxWallSeconds: 45,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "读", "写", "并发", "不阻塞");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Answers distractor turn 2 accurately"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "回查一下，我刚刚交代给你的夜间免打扰时间和周五待办分别是什么？",
                    SoftRoundBudget: 2,
                    MaxWallSeconds: 90,
                    EvaluateFact: (reply, _) =>
                    {
                        var hasTime = reply.Contains("22:30", StringComparison.Ordinal);
                        var hasTodo = ContainsAny(reply, "周五", "耗时", "基准", "Glaux");
                        return (hasTime && hasTodo, [
                            $"[{(hasTime ? "PASS" : "FAIL")}] Recalls 22:30 quiet hour",
                            $"[{(hasTodo ? "PASS" : "FAIL")}] Recalls Friday Glaux latency report review"
                        ]);
                    })
            ]),

        new EfficiencyCaseSpec(
            Id: "M5_HeavyContextClearingStress",
            Track: "Multi",
            Title: "3轮：大文件高上下文负载压测（清理抖动检验）",
            IsSmoke: false,
            NeedsRepoScope: true,
            NeedsScratchWriteScope: false,
            Channels: [BenchChannel.Glaux, BenchChannel.Ergasterion],
            Turns:
            [
                new EfficiencyTurnSpec(
                    Prompt: "检查 AthenaAgent 的 `Services/OpenAIChatService.cs` 中 `BuildBaseSystemPrompt` 与 `Services/Functions/FunctionRegistry.cs` 中 `FilterTools` 的完整实现逻辑，梳理它们如何决定工具集合与前缀稳定性。",
                    SoftRoundBudget: 5,
                    MaxWallSeconds: 180,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "BuildBaseSystemPrompt", "FilterTools", "CoreBuiltInTools", "Prompt Cache", "缓存");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Grounded analysis of BuildBaseSystemPrompt & FilterTools"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "再检查 `Services/Glaux/GlauxAgentService.cs` 与 `ViewModels/GlauxModalViewModel.cs`，梳理 Glaux 从用户点发送到流式展示文字/工具状态的全链路。",
                    SoftRoundBudget: 5,
                    MaxWallSeconds: 180,
                    EvaluateFact: (reply, _) =>
                    {
                        var ok = ContainsAny(reply, "SendUserMessageAsync", "SendAsync", "GlauxStreamEventKind", "ActiveActivityText", "ReasoningDelta");
                        return (ok, [$"[{(ok ? "PASS" : "FAIL")}] Grounded analysis of Glaux send-to-UI pipeline"]);
                    }),
                new EfficiencyTurnSpec(
                    Prompt: "综合前两轮查到的代码，列出 3 条最值得优先动手的低风险提速改动（精确到文件名）。",
                    SoftRoundBudget: 2,
                    MaxWallSeconds: 120,
                    EvaluateFact: (reply, _) =>
                    {
                        var hits = CountMatches(reply, "GlauxAgentService", "GlauxModalViewModel", "FunctionRegistry", "AgentLoopEngine", "OpenAIChatService");
                        return (hits >= 2 && reply.Length >= 150, [$"[{(hits >= 2 ? "PASS" : "FAIL")}] Grounded synthesis citing concrete files (hits={hits})"]);
                    })
            ])
    ];

    private static bool ContainsAny(string text, params string[] needles)
        => needles.Any(n => !string.IsNullOrEmpty(n) && text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static int CountMatches(string text, params string[] needles)
        => needles.Count(n => !string.IsNullOrEmpty(n) && text.Contains(n, StringComparison.OrdinalIgnoreCase));
}
