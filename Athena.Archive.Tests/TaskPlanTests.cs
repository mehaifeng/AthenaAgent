using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.TaskPlan;
using Serilog;

partial class Program
{
    static Task TestTaskPlanNormalizationAndDisplayAsync()
    {
        // 1) 空列表、超上限、空标题、非法状态必须拒绝
        AssertFalse(TaskPlanNormalizer.TryBuildSteps([], null, out _, out _, out var errEmpty) && errEmpty == null,
            "空步骤数组必须被拒绝");
        AssertFalse(TaskPlanNormalizer.TryBuildSteps(null, null, out _, out _, out _),
            "null 步骤数组必须被拒绝");

        var tooMany = Enumerable.Range(1, TaskPlanNormalizer.MaxSteps + 1)
            .Select(i => new TaskStepInput { Title = $"步骤 {i}", Status = "pending" })
            .ToArray();
        AssertFalse(TaskPlanNormalizer.TryBuildSteps(tooMany, null, out _, out _, out _),
            "超过 12 条步骤必须被拒绝");

        AssertFalse(TaskPlanNormalizer.TryBuildSteps(
            [new TaskStepInput { Title = "   ", Status = "pending" }], null, out _, out _, out _),
            "空白步骤标题必须被拒绝");

        AssertFalse(TaskPlanNormalizer.TryBuildSteps(
            [new TaskStepInput { Title = "合法步骤", Status = "unknown_state" }], null, out _, out _, out _),
            "非法状态值必须被拒绝");

        AssertFalse(TaskPlanNormalizer.TryBuildSteps(
            [new TaskStepInput { Title = new string('x', TaskPlanNormalizer.MaxStepTitleLength + 1), Status = "pending" }],
            null, out _, out _, out _),
            "超长步骤标题必须被拒绝");

        AssertFalse(TaskPlanNormalizer.TryBuildSteps(
            [new TaskStepInput { Title = "合法步骤", Status = "pending" }],
            new string('t', TaskPlanNormalizer.MaxTitleLength + 1), out _, out _, out _),
            "超长总标题必须被拒绝");

        // 2) 合法归一化、空白折叠、别名兼容与长备注安全截断
        var longNote = new string('备', TaskPlanNormalizer.MaxStepDetailLength + 25);
        var inputs = new[]
        {
            new TaskStepInput { Title = "  读取   现有模块  ", Status = "completed", Detail = "已读取 3 个文件" },
            new TaskStepInput
            {
                Title = "搭建\n步骤看板",
                Status = "in-progress",
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["note"] = JsonDocument.Parse($"\"{longNote}\"").RootElement.Clone()
                }
            },
            new TaskStepInput { Title = "跳过旧路径", Status = "skipped", Detail = "无需修改" },
            new TaskStepInput { Title = "回归测试", Status = "failed", Detail = "编译失败" },
            new TaskStepInput { Title = "整理文档", Status = "pending" }
        };

        AssertTrue(TaskPlanNormalizer.TryBuildSteps(inputs, "  多步改造   计划 ", out var normTitle, out var normSteps, out var buildErr),
            $"合法步骤列表应归一化成功，但报错：{buildErr}");
        AssertEqual("多步改造 计划", normTitle, "总标题应折叠多余空白");
        AssertEqual(5, normSteps.Count, "应保留 5 个步骤");
        AssertEqual(1, normSteps[0].Index, "步骤序号应从 1 开始");
        AssertEqual("读取 现有模块", normSteps[0].Title, "步骤标题应折叠空白");
        AssertEqual(TaskStepStatus.Done, normSteps[0].Status, "completed 应归一化为 Done");
        AssertEqual(TaskStepStatus.InProgress, normSteps[1].Status, "in-progress 应归一化为 InProgress");
        AssertEqual("搭建 步骤看板", normSteps[1].Title, "步骤标题中的换行应折叠为空格");
        AssertTrue(normSteps[1].Detail != null && normSteps[1].Detail!.Length == TaskPlanNormalizer.MaxStepDetailLength && normSteps[1].Detail!.EndsWith('…'),
            "超长备注应截断至上限并保留省略号");
        AssertEqual(TaskStepStatus.Skipped, normSteps[2].Status, "skipped 应归一化为 Skipped");
        AssertEqual(TaskStepStatus.Failed, normSteps[3].Status, "failed 应归一化为 Failed");
        AssertEqual(TaskStepStatus.Pending, normSteps[4].Status, "pending 应归一化为 Pending");

        // 3) ToolCallDisplay 图标、单行摘要与干净结果预览
        AssertEqual("AthenaIconTaskSteps", ToolCallDisplay.IconKey("update_steps"),
            "update_steps 应绑定专用语义图标键");
        var summary = ToolCallDisplay.Summarize("update_steps", """
            {
              "title": "重构计划",
              "steps": [
                { "title": "排查入口", "status": "done" },
                { "title": "实现看板", "status": "in_progress" },
                { "title": "补充测试", "status": "pending" }
              ]
            }
            """);
        AssertTrue(summary.Contains("1/3", StringComparison.Ordinal) && summary.Contains("实现看板", StringComparison.Ordinal),
            $"update_steps 摘要应包含进度与当前步骤：{summary}");

        var resultJson = FunctionResult.SuccessResult(
            "Task plan updated (1/3 done; in progress: #2 实现看板).",
            new { total = 3, done = 1, inProgress = 1 }).ToJson();
        var (ok, preview) = ToolCallDisplay.ParseResult("update_steps", resultJson);
        AssertTrue(ok, "update_steps 结果应解析为成功");
        AssertTrue(preview.Contains("1/3 done", StringComparison.Ordinal) && !preview.Contains("\"inProgress\"", StringComparison.Ordinal),
            $"update_steps 结果预览应仅展示可读摘要而不贴原始 JSON：{preview}");

        return Task.CompletedTask;
    }

    static Task TestTaskPlanServiceLifecycleAndIsolationAsync()
    {
        var service = new TaskPlanService(Log.Logger);
        var events = new List<TaskPlanChangedEventArgs>();
        service.PlanChanged += (_, e) => events.Add(e);

        var step1 = new TaskStepItem(1, "调研代码", TaskStepStatus.InProgress, "检查主对话");
        var step2 = new TaskStepItem(2, "编写界面", TaskStepStatus.Pending, null);

        var snapA1 = service.UpdatePlan("conv-a", [step1, step2], "方案一改造");
        AssertEqual(1, snapA1.Version, "首次更新版本号应为 1");
        AssertEqual(TaskPlanRunState.Active, snapA1.RunState, "存在未完成步骤时状态应为 Active");
        AssertEqual("方案一改造", snapA1.Title, "应保存自定义总标题");
        AssertTrue(service.GetPlan("conv-b") == null, "其他会话不应看到 conv-a 的看板");

        // 同回合更新不重复传 title 时保留总标题
        var snapA2 = service.UpdatePlan("conv-a", [
            step1 with { Status = TaskStepStatus.Done },
            step2 with { Status = TaskStepStatus.InProgress }
        ]);
        AssertEqual(2, snapA2.Version, "第二次更新版本号应递增");
        AssertEqual("方案一改造", snapA2.Title, "Active 态增量更新未传 title 时应沿用当前总标题");
        AssertEqual(1, snapA2.ResolvedCount, "已完成计数应为 1");

        // 回合中断：Active -> Paused，且 ClearCompletedPlan 不得误删未完成看板
        var paused = service.MarkTurnEnded("conv-a");
        AssertTrue(paused != null && paused.RunState == TaskPlanRunState.Paused,
            "未完成看板在回合结束后必须转为 Paused 以停转动画");
        AssertFalse(service.ClearCompletedPlan("conv-a"),
            "ClearCompletedPlan 不得清除 Paused 态未完成看板");
        AssertTrue(service.GetPlan("conv-a")?.RunState == TaskPlanRunState.Paused,
            "Paused 看板应保持可见供用户续跑或手动关闭");

        // 暂停后若以全新无标题计划重启，不得泄漏旧标题
        var restarted = service.UpdatePlan("conv-a", [
            new TaskStepItem(1, "新任务步骤", TaskStepStatus.Done, null),
            new TaskStepItem(2, "跳过可选步", TaskStepStatus.Skipped, "已满足")
        ]);
        AssertEqual(TaskPlanRunState.Completed, restarted.RunState, "全为 Done/Skipped 时应立即进入 Completed 态");
        AssertTrue(restarted.Title == null, "从非 Active 态开启无标题新计划时不应沿用过期标题");
        AssertEqual(2, restarted.ResolvedCount, "Done + Skipped 均计入已收尾进度");

        // MarkTurnEnded 保持 Completed；ClearCompletedPlan 在新一轮开始时自动清理
        var afterEnd = service.MarkTurnEnded("conv-a");
        AssertEqual(TaskPlanRunState.Completed, afterEnd?.RunState, "已完成看板在 MarkTurnEnded 后保持 Completed");
        AssertTrue(service.ClearCompletedPlan("conv-a"), "ClearCompletedPlan 应清理 Completed 看板");
        AssertTrue(service.GetPlan("conv-a") == null, "清理后快照应为 null");
        AssertTrue(events.Last().Snapshot == null && events.Last().ConversationId == "conv-a",
            "清理时应向订阅方广播 null 快照");

        // 多会话互不干扰与 ClearPlan
        service.UpdatePlan("conv-b", [new TaskStepItem(1, "会话 B 任务", TaskStepStatus.InProgress, null)]);
        AssertTrue(service.GetPlan("conv-b") != null && service.GetPlan("conv-a") == null,
            "conv-b 看板应独立存在");
        AssertTrue(service.ClearPlan("conv-b"), "ClearPlan 应成功移除会话 B 看板");
        AssertFalse(service.ClearPlan("conv-b"), "重复 ClearPlan 应返回 false");

        return Task.CompletedTask;
    }

    static async Task TestTaskPlanApprovalParallelismAndFunctionsBoundariesAsync()
    {
        var locations = SensitiveLocations.From(new FileSystemPolicyConfig(), configFilePath: null);

        AssertTrue(ToolRiskClassifier.IsUiProgressChannel("update_steps"), "update_steps 必须被识别为界面进度通道");
        AssertTrue(ToolRiskClassifier.IsInteractiveUiOnlyTool("update_steps"), "update_steps 必须被识别为仅交互界面工具");
        AssertFalse(ToolRiskClassifier.IsUserInteractionChannel("update_steps"), "update_steps 不应冒充 ask_user 澄清通道");
        AssertEqual(ToolRisk.ReadOnly, ToolRiskClassifier.Classify("update_steps", "{}", locations).Risk,
            "update_steps 静态风险分级应为 ReadOnly");
        AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn("update_steps"),
            "/plan /ask /review 只读回合应允许调用 update_steps");
        AssertFalse(ToolRiskClassifier.IsAllowedInSideChat("update_steps"),
            "SideChat 必须结构性禁止 update_steps");
        AssertFalse(ToolRiskClassifier.IsAllowedInSideChat("invoke_tool", """{"name":"update_steps","arguments":{"steps":[]}}"""),
            "SideChat 经 invoke_tool 调用 update_steps 也必须硬拒绝");
        AssertTrue(ToolCatalogFunctions.IsCoreTool("update_steps"), "update_steps 必须是核心直调工具");
        AssertTrue(ToolCatalogFunctions.IsForbiddenInvokeTarget("update_steps"), "update_steps 不得经 invoke_tool 包装调用");

        // 并发与流式抢跑边界：始终串行且不抢跑，防止流截断闪烁假进度
        var allModes = new[] { ToolApprovalMode.Off, ToolApprovalMode.Balanced, ToolApprovalMode.Strict, ToolApprovalMode.Automatic };
        foreach (var mode in allModes)
        {
            AssertFalse(ToolCallParallelism.IsParallelSafe("update_steps", "{}", mode, locations),
                $"update_steps 在 {mode} 模式下应保持有序串行");
            AssertFalse(ToolCallParallelism.IsEarlyStreamDispatchSafe("update_steps", "{}", mode, locations, maxParallel: 4),
                $"update_steps 在 {mode} 模式下不得流式抢跑");
        }

        var seq = new[] { "read_system_file", "update_steps", "read_system_file" };
        var batches = ToolCallParallelism.PlanBatches(
            seq.Length, 4, i => ToolCallParallelism.IsParallelSafe(seq[i], "{}", ToolApprovalMode.Balanced, locations));
        AssertEqual(3, batches.Count, "[read, update_steps, read] 应拆为 3 个有序批次");

        // 审批闸门：Interactive 全模式（含 Strict / Automatic）直通零弹窗零模型评审；非交互路径全模式（含 Off）硬拒绝
        foreach (var mode in allModes)
        {
            var cfg = new StubComposerConfigService(new AppConfig { ToolApprovalMode = mode });
            var prompter = new FakeApprovalPrompter(ToolApprovalScope.Deny) { ThrowIfCalled = true };
            var evaluator = new AlwaysAllowComposerEvaluator();
            var approval = new ToolApprovalService(cfg, prompter, Log.Logger, aiEvaluator: evaluator);

            using (ToolApprovalContext.EnterInteractive("按步骤完成重构"))
            {
                var decision = await approval.EvaluateAsync("update_steps", """{"steps":[]}""", CancellationToken.None);
                AssertTrue(decision.Approved, $"Interactive + {mode} 下 update_steps 必须直通放行且不弹审批");
            }

            using (ToolApprovalContext.EnterInteractive("只读规划", isReadOnlyTurn: true))
            {
                var roDecision = await approval.EvaluateAsync("update_steps", """{"steps":[]}""", CancellationToken.None);
                AssertTrue(roDecision.Approved, $"Interactive 只读回合 + {mode} 下 update_steps 必须放行");
            }

            var deniedScopes = new (string Name, Func<IDisposable> Enter)[]
            {
                ("subagent", () => ToolApprovalContext.EnterNonInteractive()),
                ("scheduled", () => ToolApprovalContext.EnterScheduled("每晚汇总任务", null)),
                ("side-chat", () => ToolApprovalContext.EnterSideChat("侧边提问")),
                ("trusted", () => ToolApprovalContext.EnterTrusted(new TrustedRoutineGrant("kb", ["read_system_file", "update_steps"], Path.GetTempPath())))
            };
            foreach (var (scopeName, enter) in deniedScopes)
            {
                using var scope = enter();
                var denied = await approval.EvaluateAsync("update_steps", """{"steps":[]}""", CancellationToken.None);
                AssertFalse(denied.Approved, $"非交互路径 {scopeName} 在 {mode} 模式下必须硬性拒绝 update_steps");
            }
        }

        // TaskPlanFunctions 执行边界验证
        var planService = new TaskPlanService(Log.Logger);
        var accessor = new MutableTaskPlanSessionAccessor();
        var functions = new TaskPlanFunctions(planService, accessor, Log.Logger);
        var sampleSteps = new[]
        {
            new TaskStepInput { Title = "定位入口", Status = "done" },
            new TaskStepInput { Title = "编写逻辑", Status = "in_progress", Detail = "处理中" },
            new TaskStepInput { Title = "验证测试", Status = "pending" }
        };

        using (ToolApprovalContext.EnterNonInteractive())
        {
            accessor.CurrentConversationId = "conv-sub";
            var deniedRes = await functions.UpdateStepsAsync(sampleSteps);
            AssertFalse(deniedRes.Success, "非交互执行态下 TaskPlanFunctions 必须拒绝更新");
            AssertEqual("task_plan_unavailable", deniedRes.ErrorCode, "应返回 task_plan_unavailable 错误码");
            AssertTrue(planService.GetPlan("conv-sub") == null, "被拒绝时不得写入看板");
        }

        using (ToolApprovalContext.EnterInteractive("执行多步任务"))
        {
            accessor.CurrentConversationId = null;
            var noConvRes = await functions.UpdateStepsAsync(sampleSteps);
            AssertFalse(noConvRes.Success, "缺少活动会话 ID 时必须返回失败");

            accessor.CurrentConversationId = "conv-main";
            var okRes = await functions.UpdateStepsAsync(sampleSteps, "多步任务测试");
            AssertTrue(okRes.Success, $"交互会话内调用 update_steps 应成功：{okRes.Message}");
            var saved = planService.GetPlan("conv-main");
            AssertTrue(saved != null && saved.TotalCount == 3 && saved.DoneCount == 1 && saved.InProgressCount == 1,
                "看板服务应落地准确的步骤状态");
        }
    }

    private sealed class MutableTaskPlanSessionAccessor : IConversationSessionAccessor
    {
        public string? CurrentConversationId { get; set; }
        public string? CurrentWorkspaceId { get; set; }
        public IDisposable Enter(string? conversationId) => new NoopDisposable();
        public IDisposable EnterWorkspace(string? workspaceId) => new NoopDisposable();
        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
    }

    static Task TestLocaleParityForTaskPlanKeysAsync()
    {
        var repoRoot = FindRepositoryRoot();
        var zhPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml");
        var enPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml");

        static Dictionary<string, string> LoadLocaleStrings(string path)
        {
            var doc = XDocument.Load(path);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            return doc.Descendants()
                .Where(e => e.Name.LocalName == "String" && e.Attribute(x + "Key") != null)
                .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value, StringComparer.Ordinal);
        }

        var zh = LoadLocaleStrings(zhPath);
        var en = LoadLocaleStrings(enPath);

        var requiredKeys = new[]
        {
            "Tool.Name.UpdateSteps",
            "Chat.TaskPlan.HeaderDefault",
            "Chat.TaskPlan.HeaderActiveStep",
            "Chat.TaskPlan.HeaderFailedStep",
            "Chat.TaskPlan.HeaderPausedStep",
            "Chat.TaskPlan.HeaderPaused",
            "Chat.TaskPlan.HeaderCompleted",
            "Chat.TaskPlan.Collapse",
            "Chat.TaskPlan.Expand",
            "Chat.TaskPlan.Dismiss",
            "Chat.TaskPlan.Status.Pending",
            "Chat.TaskPlan.Status.InProgress",
            "Chat.TaskPlan.Status.Paused",
            "Chat.TaskPlan.Status.Done",
            "Chat.TaskPlan.Status.Skipped",
            "Chat.TaskPlan.Status.Failed"
        };

        foreach (var key in requiredKeys)
        {
            AssertTrue(zh.TryGetValue(key, out var zhVal) && !string.IsNullOrWhiteSpace(zhVal),
                $"Locale.zh-CN.axaml 缺少或为空：{key}");
            AssertTrue(en.TryGetValue(key, out var enVal) && !string.IsNullOrWhiteSpace(enVal),
                $"Locale.en-US.axaml 缺少或为空：{key}");
        }

        return Task.CompletedTask;
    }

    static Task TestTaskPlanThreeLayerContextSyncAsync()
    {
        var snap = new TaskPlanSnapshot(
            ConversationId: "conv-sync",
            Title: "同步测试",
            Steps:
            [
                new TaskStepItem(1, "排查入口", TaskStepStatus.Done, null),
                new TaskStepItem(2, "修改逻辑", TaskStepStatus.InProgress, "正在修改 2 个文件"),
                new TaskStepItem(3, "运行测试", TaskStepStatus.Pending, null)
            ],
            RunState: TaskPlanRunState.Paused,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            Version: 2);

        // 1) 跨回合尾部附录：指纹稳定、变更敏感、关闭通知与无历史静默
        AssertEqual(string.Empty, TaskPlanContextFormatter.ComputeDigest(null), "空快照指纹应为空");
        var d1 = TaskPlanContextFormatter.ComputeDigest(snap);
        var d2 = TaskPlanContextFormatter.ComputeDigest(snap with { Version = 99 });
        var d3 = TaskPlanContextFormatter.ComputeDigest(snap with { RunState = TaskPlanRunState.Active });
        AssertTrue(!string.IsNullOrEmpty(d1) && d1 == d2, "仅版本号变化不应改变内容指纹");
        AssertTrue(d1 != d3, "RunState 变化必须改变内容指纹");

        var wireState = TaskPlanContextFormatter.FormatWireState(snap, hadPreviouslyDeliveredPlan: false);
        AssertTrue(wireState != null
            && wireState.Contains("state=paused", StringComparison.Ordinal)
            && wireState.Contains("2. [in_progress] 修改逻辑 — 正在修改 2 个文件", StringComparison.Ordinal),
            $"跨回合状态文本应含当前状态与步骤明细：{wireState}");
        var compiled = TurnWireAppendixBuilder.Build(taskPlanStateDelta: wireState);
        AssertTrue(compiled != null
            && compiled.Contains(TurnWireAppendixBuilder.TaskPlanStateOpenTag, StringComparison.Ordinal)
            && compiled.Contains(TurnWireAppendixBuilder.TaskPlanStateCloseTag, StringComparison.Ordinal),
            $"TurnWireAppendixBuilder 应包裹 <task_plan_state> 标签：{compiled}");

        var dismissed = TaskPlanContextFormatter.FormatWireState(null, hadPreviouslyDeliveredPlan: true);
        AssertTrue(dismissed != null && dismissed.Contains("cleared or dismissed", StringComparison.Ordinal),
            $"用户关闭看板后应产出明确清空提示：{dismissed}");
        AssertTrue(TaskPlanContextFormatter.FormatWireState(null, hadPreviouslyDeliveredPlan: false) == null,
            "既无看板也无历史投递时不应产出任何附录");

        // 2) 上下文压缩 [runtime_state] 保活：确定性条目固定 2 行可经 CompressionAppendix 往返保留
        var runtimeEntries = TaskPlanContextFormatter.FormatRuntimeStateEntries(snap);
        AssertEqual(2, runtimeEntries.Count, "应固定输出 1 条总览 + 1 条步骤汇总（永不触发 MaxRuntimeStateEntries 截断）");
        AssertTrue(runtimeEntries[0].StartsWith("task_plan: state=Paused | progress=1/3", StringComparison.Ordinal),
            $"总览条目格式不符：{runtimeEntries[0]}");
        AssertTrue(runtimeEntries[1].Contains("2:[in_progress] 修改逻辑 (正在修改 2 个文件)", StringComparison.Ordinal),
            $"步骤汇总条目格式不符：{runtimeEntries[1]}");

        var mergedText = CompressionAppendix.Build("压缩摘要正文", [], [], [], runtimeEntries);
        var parsedAppendix = CompressionAppendix.Parse(mergedText);
        AssertTrue(parsedAppendix.RuntimeState != null
            && parsedAppendix.RuntimeState.Any(l => l.Contains("2:[in_progress] 修改逻辑", StringComparison.Ordinal)),
            "CompressionAppendix 往返后必须完整保留 task_plan 步骤条目");

        // 3) Layer-1 工具结果清理：保留最新一条 update_steps 结果，照常清理被覆盖的旧 update_steps 与普通旧工具结果
        var active = new List<ContextMessage>
        {
            new() { Id = "u1", Role = "user", Content = "开始" },
            new()
            {
                Id = "a1", Role = "assistant",
                ToolCallsJson = JsonSerializer.Serialize(new[]
                {
                    new { Id = "c_read_old", FunctionName = "read_system_file", Arguments = "{}" },
                    new { Id = "c_plan_old", FunctionName = "update_steps", Arguments = "{}" }
                })
            },
            new() { Id = "t_read_old", Role = "tool", ToolCallId = "c_read_old", Content = new string('r', 500) },
            new() { Id = "t_plan_old", Role = "tool", ToolCallId = "c_plan_old", Content = "{\"success\":true,\"message\":\"old plan\"}" },
            new()
            {
                Id = "a2", Role = "assistant",
                ToolCallsJson = JsonSerializer.Serialize(new[]
                {
                    new { Id = "c_plan_latest", FunctionName = "update_steps", Arguments = "{}" },
                    new { Id = "c_read_new", FunctionName = "read_system_file", Arguments = "{}" }
                })
            },
            new() { Id = "t_plan_latest", Role = "tool", ToolCallId = "c_plan_latest", Content = "{\"success\":true,\"message\":\"latest plan\"}" },
            new() { Id = "t_read_new", Role = "tool", ToolCallId = "c_read_new", Content = new string('n', 800) }
        };
        var cleared = ToolResultClearing.SelectNewlyClearable(active, alreadyCleared: null, keepRecentChars: 500);
        CollectionAssert(["t_read_old", "t_plan_old"], cleared,
            "Layer-1 清理应保留最新一条 update_steps 结果（t_plan_latest），同时清理更早的旧 update_steps（t_plan_old）与旧普通工具结果");

        // 4) 回合内防漂移/失败提醒文本格式
        var failReminder = TaskPlanContextFormatter.FormatMidTurnReminder(snap with { RunState = TaskPlanRunState.Active }, hadToolFailure: true, roundsSinceLastPlanUpdate: 1);
        AssertTrue(failReminder.Contains("<task_plan_reminder>", StringComparison.Ordinal)
            && failReminder.Contains("tool call failed", StringComparison.Ordinal)
            && failReminder.Contains("2. [in_progress] 修改逻辑", StringComparison.Ordinal),
            $"失败提醒应包含标签、失败说明与最新步骤：{failReminder}");

        var driftReminder = TaskPlanContextFormatter.FormatMidTurnReminder(snap with { RunState = TaskPlanRunState.Active }, hadToolFailure: false, roundsSinceLastPlanUpdate: 3);
        AssertTrue(driftReminder.Contains("3 tool rounds", StringComparison.Ordinal),
            $"多轮防漂移提醒应写明间隔轮数：{driftReminder}");

        return Task.CompletedTask;
    }
}
