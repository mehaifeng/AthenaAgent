using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.ViewModels;

partial class Program
{
    static Task TestPromptQueueEligibilityRulesAsync()
    {
        // Plain text, prices ($100), emails, comments, and multi-segment paths are all steerable.
        AssertTrue(PromptSteerEligibility.Evaluate("只改后端接口，别动测试", null, null, false).CanSteer,
            "普通中文引导文本应允许 Steer");
        AssertTrue(PromptSteerEligibility.Evaluate("预算控制在 $100 或 $3.14 内", null, null, false).CanSteer,
            "纯数字金额 ($100 / $3.14) 不得误判为 $skill 标签");
        AssertTrue(PromptSteerEligibility.Evaluate("通知 alice@example.com 查看 /home/user/demo.txt", null, null, false).CanSteer,
            "邮箱与正文中文件路径应允许 Steer");
        AssertTrue(PromptSteerEligibility.Evaluate("/home/user/demo.txt 改成只读", null, null, false).CanSteer,
            "行首多段文件系统路径不得误判为斜杠命令");
        AssertTrue(PromptSteerEligibility.Evaluate("// 临时注释说明", null, null, false).CanSteer,
            "双斜杠注释不得误判为斜杠命令");

        // Empty text is not steerable.
        AssertTrue(!PromptSteerEligibility.Evaluate("   ", null, null, false).CanSteer,
            "空白文本不得允许 Steer");

        // Attachments block Steer.
        var attachBlocked = PromptSteerEligibility.Evaluate("看图", null, null, hasPendingAttachments: true);
        AssertTrue(!attachBlocked.CanSteer && attachBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Attachments",
            "含附件输入必须禁止 Steer");

        // Turn mode chip blocks Steer.
        var modeChip = new ComposerChipItem("mode:plan", ComposerChipKind.TurnMode, "/plan", "Plan", "AthenaIconPlanMode", "plan");
        var modeBlocked = PromptSteerEligibility.Evaluate("先出方案", modeChip, null, false);
        AssertTrue(!modeBlocked.CanSteer && modeBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Mode",
            "挂载模式芯片必须禁止 Steer");

        // Context / skill / MCP chips block Steer.
        var refChip = new ComposerChipItem("file:a", ComposerChipKind.WorkspaceFile, "@Program.cs", "Program.cs", "AthenaIconDocument", "Program.cs");
        var chipBlocked = PromptSteerEligibility.Evaluate("检查这里", null, [refChip], false);
        AssertTrue(!chipBlocked.CanSteer && chipBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Chips",
            "挂载引用/技能芯片必须禁止 Steer");

        // Leading slash commands, hidden commands, and inline $skill tokens block Steer.
        var slashBlocked = PromptSteerEligibility.Evaluate("/plan 先分析", null, null, false);
        AssertTrue(!slashBlocked.CanSteer && slashBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Command",
            "行首 /plan 必须禁止 Steer");

        var hiddenBlocked = PromptSteerEligibility.Evaluate("#GAMEMODE ON#", null, null, false);
        AssertTrue(!hiddenBlocked.CanSteer && hiddenBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Command",
            "隐藏本地指令必须禁止 Steer");

        var skillBlocked = PromptSteerEligibility.Evaluate("请用 $pptx 生成幻灯片", null, null, false);
        AssertTrue(!skillBlocked.CanSteer && skillBlocked.ReasonLocKey == "Chat.Queue.SteerBlocked.Command",
            "内联 $pptx 技能标签必须禁止 Steer");

        return Task.CompletedTask;
    }

    static Task TestPromptQueueOrderingPauseAndDemoteAsync()
    {
        var resumeCalls = 0;
        var queue = new PendingPromptQueueViewModel((_, fallback) => fallback, onResumeRequested: () => resumeCalls++);
        queue.SetHostSending(true);

        // 1) Normal FIFO queueing.
        var r1 = queue.TryEnqueue("第一条排队", null, null, requestSteer: false);
        var r2 = queue.TryEnqueue("第二条排队", null, null, requestSteer: false);
        AssertTrue(r1.Accepted && r1.EffectiveState == QueuedPromptState.Queued, "第一条应以 Queued 入队");
        AssertTrue(r2.Accepted && r2.EffectiveState == QueuedPromptState.Queued, "第二条应以 Queued 入队");
        AssertTrue(queue.Count == 2 && queue.HasItems && !queue.HasPendingSteer(), "队列应含 2 条普通项且无 Steer");

        // 2) Direct Steer inserts before Queued items while maintaining Steer FIFO.
        var s1 = queue.TryEnqueue("引导一", null, null, requestSteer: true);
        var s2 = queue.TryEnqueue("引导二", null, null, requestSteer: true);
        AssertTrue(s1.Accepted && s1.EffectiveState == QueuedPromptState.SteerPending, "引导一应为 SteerPending");
        AssertTrue(s2.Accepted && s2.EffectiveState == QueuedPromptState.SteerPending, "引导二应为 SteerPending");
        AssertTrue(queue.Items.Select(i => i.RawInputText).SequenceEqual(["引导一", "引导二", "第一条排队", "第二条排队"]),
            "Steer 项应置顶并保持内部 FIFO 顺序");
        AssertTrue(queue.HasPendingSteer(), "HasPendingSteer 应返回 true");

        // 3) Non-steerable request gracefully degrades to Queued.
        var modeChip = new ComposerChipItem("mode:plan", ComposerChipKind.TurnMode, "/plan", "Plan", "AthenaIconPlanMode", "plan");
        var degraded = queue.TryEnqueue("只读分析", modeChip, null, requestSteer: true);
        AssertTrue(degraded.Accepted && degraded.DegradedToQueue && degraded.EffectiveState == QueuedPromptState.Queued,
            "含模式芯片的 Steer 请求应自动降级为 Queued");

        // 4) Race guard: once TryDequeueSteer pops s1, demote/remove/edit on s1 is rejected.
        var poppedSteer = queue.TryDequeueSteer(removeFromCollection: false);
        AssertTrue(poppedSteer?.Content == "引导一", "TryDequeueSteer 应按 FIFO 返回引导一");
        var s1Vm = queue.Items[0];
        AssertTrue(!queue.DemoteToQueue(s1Vm), "已被工具边界取走的 Steer 不得再退回普通队列");
        AssertTrue(!queue.RemoveItem(s1Vm), "已被工具边界取走的 Steer 不得再被 RemoveItem 误删");
        AssertTrue(queue.TryTakeForEdit(s1Vm.Id) is null, "已被工具边界取走的 Steer 不得被撤回编辑");
        queue.RemoveConsumedSteerById(poppedSteer!.Id);
        AssertTrue(queue.Count == 4, "RemoveConsumedSteerById 应幂等移除已消费行");

        // 5) Demoting an unconsumed Steer moves it to the first Queued slot.
        var s2Vm = queue.Items[0];
        AssertTrue(queue.DemoteToQueue(s2Vm) && !s2Vm.IsSteerPending && !queue.HasPendingSteer(),
            "未消费的引导二应可退回普通队列");

        // 6) Promoting an existing Queued row moves it to top.
        var secondNormal = queue.Items.Single(i => i.RawInputText == "第二条排队");
        AssertTrue(queue.PromoteToSteer(secondNormal) && queue.Items[0].RawInputText == "第二条排队" && queue.HasPendingSteer(),
            "提升普通排队项应置顶并进入 SteerPending");

        // 7) Pause demotes SteerPending back to Queued while preserving front priority order.
        queue.Pause(PromptQueuePauseReason.Interrupted);
        AssertTrue(queue.IsPaused && queue.PauseReason == PromptQueuePauseReason.Interrupted, "Pause 应标记暂停原因");
        AssertTrue(!queue.HasPendingSteer() && !queue.Items[0].IsSteerPending && queue.Items[0].RawInputText == "第二条排队",
            "暂停时应降级 SteerPending 为 Queued 且保留队首顺序");
        AssertTrue(queue.TryDequeueNextForTurn() is null, "暂停态不得自动出队");

        // 8) Resume clears pause and triggers callback.
        queue.Resume();
        AssertTrue(!queue.IsPaused && queue.PauseReason == PromptQueuePauseReason.None && resumeCalls == 1,
            "Resume 应解除暂停并触发回调");

        // 9) Recall last item (↑ shortcut), dequeue head, and RequeueAtHead on resolution error.
        var recalled = queue.TryTakeForEdit(null);
        AssertTrue(recalled?.RawInputText == "只读分析" && recalled.ActiveModeChip?.TargetKey == "plan",
            "TryTakeForEdit(null) 应取回末尾项并保留模式芯片");
        var head = queue.TryDequeueNextForTurn();
        AssertTrue(head?.RawInputText == "第二条排队", "TryDequeueNextForTurn 应按队首取出");
        queue.RequeueAtHead(head!);
        AssertTrue(queue.Items[0].RawInputText == "第二条排队", "RequeueAtHead 应放回队首");

        // 10) Capacity cap (MaxItems = 20).
        queue.Clear();
        for (var i = 0; i < PendingPromptQueueViewModel.MaxItems; i++)
        {
            AssertTrue(queue.TryEnqueue($"msg-{i}", null, null, false).Accepted, $"第 {i + 1} 条应成功入队");
        }
        var overflow = queue.TryEnqueue("overflow", null, null, false);
        AssertTrue(!overflow.Accepted && overflow.IsError && !string.IsNullOrWhiteSpace(overflow.FeedbackMessage),
            "超出 20 条上限必须拒绝并返回错误提示");

        // 11) Removing the last item while paused automatically clears IsPaused.
        queue.Clear();
        queue.TryEnqueue("only-one", null, null, false);
        queue.Pause(PromptQueuePauseReason.Failed);
        AssertTrue(queue.RemoveItem(queue.Items[0]) && !queue.IsPaused && queue.PauseReason == PromptQueuePauseReason.None,
            "删除最后一条待发消息应自动复位暂停状态");

        return Task.CompletedTask;
    }

    static Task TestDoubleEscapeStopStateMachineAsync()
    {
        long now = 1000;
        var machine = new DoubleEscapeStopStateMachine(TimeSpan.FromMilliseconds(1500), () => now);

        AssertTrue(!machine.IsArmed, "初始应处于未预备态");
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Armed && machine.IsArmed,
            "第一次按下 Esc 应进入预备态");

        // OS key-repeat while still holding the first Esc must be ignored.
        now += 400;
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Ignored && machine.IsArmed,
            "未收到 KeyUp 前的重复 KeyDown 不得误触发停止");

        // Release and press again inside 1500ms window -> Confirmed.
        machine.OnEscapeKeyUp();
        now += 600; // total 1000ms <= 1500ms
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Confirmed && !machine.IsArmed,
            "窗口内松开后第二次按下 Esc 应确认停止并立即复位");

        // Expiry past 1500ms window re-arms instead of confirming.
        machine.OnEscapeKeyUp();
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Armed, "重新首次按下应进入预备态");
        machine.OnEscapeKeyUp();
        now += 1501;
        AssertTrue(!machine.IsArmed, "超过 1500ms 后 IsArmed 应为 false");
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Armed, "超时后再次按下应重新预备而非直接停止");

        // Disarm clears both arm timestamp and awaiting-keyup guard.
        machine.Disarm();
        AssertTrue(!machine.IsArmed, "Disarm 后应立即解除预备态");
        AssertTrue(machine.OnEscapeKeyDown() == DoubleEscapeOutcome.Armed, "Disarm 后再按应重新预备");

        return Task.CompletedTask;
    }

    static Task TestActiveTurnUserAppendixMessageIdBindingAsync()
    {
        var ctx = new ConversationContext
        {
            ActiveTurnUserAppendix = "<referenced_paths>a.cs</referenced_paths>",
            ActiveTurnUserAppendixMessageId = "msg-origin-1"
        };

        var cloned = ctx.Clone();
        AssertTrue(cloned.ActiveTurnUserAppendixMessageId == "msg-origin-1",
            "Clone 必须保留 ActiveTurnUserAppendixMessageId");
        AssertTrue(cloned.ActiveTurnUserAppendix == ctx.ActiveTurnUserAppendix,
            "Clone 必须保留 ActiveTurnUserAppendix");

        ctx.Reset();
        AssertTrue(ctx.ActiveTurnUserAppendixMessageId is null && ctx.ActiveTurnUserAppendix is null,
            "Reset 必须清空 ActiveTurnUserAppendixMessageId 与 ActiveTurnUserAppendix");
        AssertTrue(cloned.ActiveTurnUserAppendixMessageId == "msg-origin-1",
            "Reset 原上下文不得影响已克隆的请求快照");

        return Task.CompletedTask;
    }

    static Task TestLocaleParityForQueueKeysAsync()
    {
        var repoRoot = FindRepoRootForLocaleCheck();
        var zhKeys = ReadLocaleKeys(Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml"));
        var enKeys = ReadLocaleKeys(Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml"));

        var onlyInZh = zhKeys.Except(enKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var onlyInEn = enKeys.Except(zhKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        AssertTrue(onlyInZh.Length == 0 && onlyInEn.Length == 0,
            $"双语本地化键不一致：仅 zh-CN=[{string.Join(", ", onlyInZh)}]，仅 en-US=[{string.Join(", ", onlyInEn)}]");

        string[] requiredKeys =
        [
            "Chat.BtnStopWithEsc",
            "Chat.Stop.EscAgainHint",
            "Chat.Queue.AddTooltip",
            "Chat.Queue.SteerTooltip",
            "Chat.Queue.HeaderActive",
            "Chat.Queue.HeaderPausedInterrupted",
            "Chat.Queue.HeaderPausedFailed",
            "Chat.Queue.HeaderPausedError",
            "Chat.Queue.HeaderPausedManual",
            "Chat.Queue.SteerBadge",
            "Chat.Queue.Resume",
            "Chat.Queue.Pause",
            "Chat.Queue.Clear",
            "Chat.Queue.LimitReached",
            "Chat.Queue.RecallRequiresEmptyInput",
            "Chat.Queue.DegradedToQueue",
            "Chat.Queue.SteerWaitingInteraction"
        ];
        foreach (var key in requiredKeys)
        {
            AssertTrue(zhKeys.Contains(key) && enKeys.Contains(key), $"缺少必需本地化键：{key}");
        }

        return Task.CompletedTask;
    }

    private static string FindRepoRootForLocaleCheck()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Athena.UI.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Athena.UI.sln from test base directory.");
    }

    private static HashSet<string> ReadLocaleKeys(string path)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(path);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in doc.Root!.Elements())
        {
            var key = el.Attribute(x + "Key")?.Value;
            if (!string.IsNullOrEmpty(key)) keys.Add(key);
        }
        return keys;
    }
}
