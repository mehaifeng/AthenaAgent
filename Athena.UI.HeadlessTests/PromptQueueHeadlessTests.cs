using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Services;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

internal static class PromptQueueHeadlessTests
{
    public static void Run(string? screenshotOutputPath = null)
    {
        VerifyQueueDrainDraftPreservationRecallAndLayout(screenshotOutputPath);
        VerifyDegradeImmediateCommandsAndWaitingHint();
        VerifyDoubleEscStopPauseOnInterruptFailureAndManualSend(screenshotOutputPath);
        VerifyDoubleEscPrioritySessionIsolationAndPetBounds();
        VerifyDualProtocolLoopbackSteerBatchSkipTimelineAndPersistence();
        Console.WriteLine("[PASS] prompt queue, steer & double-Esc stop: FIFO default queue, draft preservation, recall, degrade/immediate commands, pause on stop/failure, double-Esc priority/isolation, virtual-pet bounds, dual-protocol loopback steer + batch skip + delegatedTask refresh + appendix pinning + bubble split/timeline/restore");
    }

    private static void VerifyQueueDrainDraftPreservationRecallAndLayout(string? screenshotOutputPath)
    {
        var root = CreateTempRoot("queue-drain");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);
        File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"), "Console.WriteLine(42);");

        var gateChat = new ControlledQueueChatService();
        var (vm, provider) = BuildHarnessWithChatService(root, workspaceDir, gateChat);
        var localization = provider.GetRequiredService<ILocalizationService>();
        Window? window = null;
        try
        {
            var view = new MainConversationView { DataContext = vm };
            window = new Window { Width = 540, Height = 720, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var inputBox = window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "MessageInputTextBox");
            inputBox.Focus();
            Dispatcher.UIThread.RunJobs();

            // 1) Start Turn 1 (blocks on gateChat.TurnGates[0]).
            var turn1Gate = gateChat.EnqueueTurn("REPLY_1");
            var turn2Gate = gateChat.EnqueueTurn("REPLY_2");
            var turn3Gate = gateChat.EnqueueTurn("REPLY_3_PLAN");

            vm.InputText = "第一轮任务";
            var sendTask = vm.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vm.IsSending && gateChat.StartedInputs.Count == 1, 5000, "第一轮应进入发送态");

            // Empty draft while sending: only Stop button visible, Queue/Steer hidden.
            var queueBtn = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueuePromptButton");
            var steerBtn = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "SteerPromptButton");
            var stopBtn = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "StopResponseButton");
            Check(!queueBtn.IsVisible && !steerBtn.IsVisible && stopBtn.IsVisible,
                "回复进行中且输入为空时，应仅显示停止按钮");

            // 2) Draft Q1 and press bare Enter -> default Queue (not interrupting Turn 1).
            inputBox.Text = "第一条后续排队消息";
            inputBox.CaretIndex = inputBox.Text.Length;
            Dispatcher.UIThread.RunJobs();
            Check(queueBtn.IsVisible && steerBtn.IsVisible && stopBtn.IsVisible,
                "回复进行中且有输入时，应并排显示排队、立即引导与停止按钮");
            AssertIconsResolved(window);

            // Verify narrow-window 540px right toolbar buttons stay inside window bounds without clipping.
            var stopRight = stopBtn.TranslatePoint(new Point(stopBtn.Bounds.Width, 0), window)?.X ?? 9999;
            Check(stopRight <= window.Bounds.Width + 1, $"窄窗口 540px 下停止按钮右边缘不得溢出（{stopRight:F1} > {window.Bounds.Width:F1}）");

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.PromptQueue.Count == 1 && string.IsNullOrEmpty(vm.InputText), 3000, "运行中按 Enter 应默认加入待发队列");
            Check(!vm.PromptQueue.Items[0].IsSteerPending, "默认入队状态应为 Queued");

            // 3) While IsSending == true, /plan must be selectable in slash autocomplete with queued hint.
            inputBox.Text = "/pl";
            inputBox.CaretIndex = 3;
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.Suggestions.Any(s => s.TargetKey == "plan"),
                3000, "回复进行中应仍可选择 /plan 模式准备排队消息");
            var planSuggestion = vm.ComposerCommands.Suggestions.First(s => s.TargetKey == "plan");
            Check(!planSuggestion.IsDisabled, "/plan 模式在回复进行中应可挂载以供排队");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => !vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.ActiveModeChip?.TargetKey == "plan",
                3000, "选中 /plan 后应挂载模式芯片");

            inputBox.Text = "只读规划下一步重构";
            inputBox.CaretIndex = inputBox.Text.Length;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.PromptQueue.Count == 2 && !vm.ComposerCommands.HasActiveModeChip, 3000, "带 /plan 芯片的消息应成功入队");
            Check(!vm.PromptQueue.Items[1].CanSteer, "带 /plan 芯片的排队项必须禁止 Steer");

            // 4) Recall guard: non-empty draft must NOT be overwritten; empty input + Up recalls last item with chip.
            inputBox.Text = "保留中的第三条草稿";
            inputBox.CaretIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Check(!vm.TryRecallQueuedPromptToComposer(null), "输入框非空时不得覆盖草稿");
            Check(vm.InputText == "保留中的第三条草稿" && vm.PromptQueue.Count == 2, "拒绝撤回后草稿与队列应保持完整");

            inputBox.Text = string.Empty;
            inputBox.CaretIndex = 0;
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            PumpUntil(() => vm.PromptQueue.Count == 1 && vm.InputText == "只读规划下一步重构", 3000, "空输入框按 ↑ 应撤回末尾排队项");
            Check(vm.ComposerCommands.ActiveModeChip?.TargetKey == "plan", "撤回编辑必须无损恢复 /plan 模式芯片");

            // Re-enqueue Q2 and set a live draft + arm single Esc for visual capture.
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.PromptQueue.Count == 2, 3000, "重新入队 /plan 消息");
            Check(vm.PromptQueue.PromoteToSteer(vm.PromptQueue.Items[0]), "纯文本排队项应可提升为 SteerPending");
            inputBox.Text = "我正在继续写的第三条草稿";
            inputBox.CaretIndex = inputBox.Text.Length;
            vm.HandleEscapeStopKeyDown();
            Dispatcher.UIThread.RunJobs();

            // Check localization switching (en-US -> zh-CN) and icons in both Light/Dark themes.
            localization.SwitchLanguage("en-US");
            Dispatcher.UIThread.RunJobs();
            Check(vm.PromptQueue.HeaderStatusText.Contains("Queued messages", StringComparison.Ordinal), "切到英文后队列标题应实时更新");
            localization.SwitchLanguage("zh-CN");
            Dispatcher.UIThread.RunJobs();
            Check(vm.PromptQueue.HeaderStatusText.Contains("待发队列", StringComparison.Ordinal), "切回中文后队列标题应恢复");

            window.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            AssertIconsResolved(window);
            SaveCaptureIfRequested(window, screenshotOutputPath, "prompt-queue-active-light.png");

            window.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            AssertIconsResolved(window);
            SaveCaptureIfRequested(window, screenshotOutputPath, "prompt-queue-active-dark.png");

            // Disarm Esc and demote Q1 back to Queued so pure FIFO drain runs cleanly.
            vm.DisarmStopEscape();
            Check(vm.PromptQueue.DemoteToQueue(vm.PromptQueue.Items[0]), "未消费的 Steer 应可退回普通队列");

            // 5) Release turns sequentially -> verify iterative drain and live draft preservation!
            turn1Gate.TrySetResult();
            PumpUntil(() => sendTask.IsCompleted, 5000, "第一轮应完成");
            PumpUntil(() => gateChat.StartedInputs.Count == 2, 5000, "第一轮成功后应自动出队发送 Q1");
            Check(vm.InputText == "我正在继续写的第三条草稿", "自动出队 Q1 绝不得清空用户正在输入的草稿");

            turn2Gate.TrySetResult();
            PumpUntil(() => gateChat.StartedInputs.Count == 3, 5000, "Q1 成功后应自动出队发送 Q2（验证非递归 while 循环）");
            Check(gateChat.StartedPolicies[2] == TurnToolPolicy.ReadOnlyWithClarification, "出队的 /plan 项必须保持只读回合策略");
            Check(vm.InputText == "我正在继续写的第三条草稿", "自动出队 Q2 绝不得清空用户正在输入的草稿");

            turn3Gate.TrySetResult();
            PumpUntil(() => !vm.IsSending && vm.PromptQueue.Count == 0, 5000, "Q2 完成后队列应清空且退出发送态");
            Check(gateChat.StartedInputs.SequenceEqual(["第一轮任务", "第一条后续排队消息", "只读规划下一步重构"]),
                $"出队顺序错误：{string.Join(" -> ", gateChat.StartedInputs)}");
        }
        finally
        {
            localization.SwitchLanguage("zh-CN");
            window?.Close();
            vm.Dispose();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyDegradeImmediateCommandsAndWaitingHint()
    {
        var root = CreateTempRoot("degrade-commands");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);

        var gateChat = new ControlledQueueChatService();
        var (vm, provider) = BuildHarnessWithChatService(root, workspaceDir, gateChat);
        Window? window = null;
        try
        {
            var view = new MainConversationView { DataContext = vm };
            window = new Window { Width = 840, Height = 640, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var inputBox = window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "MessageInputTextBox");
            inputBox.Focus();

            var turn1Gate = gateChat.EnqueueTurn("DONE");
            vm.InputText = "长任务";
            var sendTask = vm.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vm.IsSending, 5000, "应进入发送态");

            // 1) Ctrl+Enter on "/plan foo" degrades gracefully to Queued with info feedback.
            inputBox.Text = "/plan 检查架构";
            inputBox.CaretIndex = inputBox.Text.Length;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            PumpUntil(() => vm.PromptQueue.Count == 1, 3000, "对 /plan 按 Ctrl+Enter 应自动降级入队");
            Check(!vm.PromptQueue.Items[0].IsSteerPending, "降级项状态必须是 Queued");
            Check(vm.ComposerCommands.HasCommandFeedback && !vm.ComposerCommands.CommandFeedbackIsError,
                "降级入队应给出温和提示而非报错");

            // 2) Typing "/inspector" (with autocomplete dismissed) + bare Enter while sending executes immediately without queueing.
            inputBox.Text = "/inspector";
            inputBox.CaretIndex = inputBox.Text.Length;
            Dispatcher.UIThread.RunJobs();
            vm.ComposerCommands.DismissPopup();
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.IsContextInspectorOpen, 3000, "回复中手敲 /inspector + Enter 应立即打开上下文检查器");
            Check(vm.PromptQueue.Count == 1, "AllowWhileSending 本地命令不得进入队列");
            vm.CloseContextInspectorCommand.Execute(null);

            // 3) Typing "/model gpt-5" (with autocomplete dismissed) + bare Enter while sending is rejected with error and preserves input.
            inputBox.Text = "/model gpt-5";
            inputBox.CaretIndex = inputBox.Text.Length;
            Dispatcher.UIThread.RunJobs();
            vm.ComposerCommands.DismissPopup();
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.ComposerCommands.CommandFeedbackIsError, 3000, "回复中手敲 /model + Enter 应报错拒绝");
            Check(vm.PromptQueue.Count == 1 && vm.InputText == "/model gpt-5", "被拒绝的本地命令不得入队且应保留草稿");

            // 4) Steering while waiting on approval/clarification records SteerPending and shows waiting hint without bypassing.
            vm.IsWaitingForUserInteraction = true;
            inputBox.Text = "审批完之后优先改这里";
            inputBox.CaretIndex = inputBox.Text.Length;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            PumpUntil(() => vm.PromptQueue.Count == 2 && vm.PromptQueue.Items[0].IsSteerPending, 3000,
                "等待确认期间发起 Steer 应标记为 SteerPending");
            Check(vm.ComposerCommands.HasCommandFeedback && !vm.ComposerCommands.CommandFeedbackIsError
                  && vm.ComposerCommands.CommandFeedbackMessage.Contains("确认", StringComparison.Ordinal),
                "等待审批/澄清期间标记 Steer 应给出诚实提示");

            vm.PromptQueue.Clear();
            turn1Gate.TrySetResult();
            PumpUntil(() => sendTask.IsCompleted && !vm.IsSending, 5000, "清理第一轮");
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyDoubleEscStopPauseOnInterruptFailureAndManualSend(string? screenshotOutputPath)
    {
        var root = CreateTempRoot("pause-resume");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);

        var gateChat = new ControlledQueueChatService();
        var (vm, provider) = BuildHarnessWithChatService(root, workspaceDir, gateChat);
        Window? window = null;
        try
        {
            var view = new MainConversationView { DataContext = vm };
            window = new Window { Width = 780, Height = 680, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var inputBox = window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "MessageInputTextBox");
            var escHint = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "InlineStopEscapeHint");
            inputBox.Focus();

            // 1) Start Turn 1, queue 1 normal + 1 steer.
            _ = gateChat.EnqueueTurn("WILL_STOP");
            var manualGate = gateChat.EnqueueTurn("MANUAL_OK");
            var resumeGate1 = gateChat.EnqueueTurn("RESUMED_STEER_FIRST");
            var resumeGate2 = gateChat.EnqueueTurn("RESUMED_SECOND");

            vm.InputText = "会被双击 Esc 停止的任务";
            var turn1Task = vm.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vm.IsSending, 5000, "应进入发送态");

            vm.PromptQueue.TryEnqueue("普通排队项", null, null, requestSteer: false);
            vm.PromptQueue.TryEnqueue("原引导项", null, null, requestSteer: true);
            Check(vm.PromptQueue.Items[0].RawInputText == "原引导项" && vm.PromptQueue.Items[0].IsSteerPending, "引导项应置顶");

            // First Esc KeyDown -> armed + visible hint, still sending.
            inputBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsStopEscapeArmed && escHint.IsVisible && vm.IsSending, "首按 Esc 应显示提示条且不得直接停止");

            // Held-key repeat KeyDown (without KeyUp) -> ignored, still sending.
            inputBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsStopEscapeArmed && vm.IsSending, "长按重复 KeyDown 不得误停会话");

            // KeyUp + second Esc KeyDown -> stops Turn 1 and pauses queue!
            inputBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Escape });
            inputBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            PumpUntil(() => turn1Task.IsCompleted && !vm.IsSending, 5000, "连按两次 Esc 应停止当前回复");

            Check(!vm.IsStopEscapeArmed && !escHint.IsVisible, "停止后提示条应立即隐藏");
            Check(vm.PromptQueue.IsPaused && vm.PromptQueue.PauseReason == PromptQueuePauseReason.Interrupted,
                "主动停止后队列必须自动暂停并标注原因");
            Check(vm.PromptQueue.Count == 2
                  && vm.PromptQueue.Items[0].RawInputText == "原引导项"
                  && !vm.PromptQueue.Items[0].IsSteerPending
                  && vm.PromptQueue.Items[1].RawInputText == "普通排队项",
                "暂停时应保留全部条目，并将 SteerPending 降级为 Queued 且保持队首顺序");
            SaveCaptureIfRequested(window, screenshotOutputPath, "prompt-queue-paused.png");

            // 2) Manual send while paused keeps the paused queue parked.
            vm.InputText = "手动插播消息";
            var manualTask = vm.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vm.IsSending, 5000, "暂停态允许手动发送新消息");
            manualGate.TrySetResult();
            PumpUntil(() => manualTask.IsCompleted && !vm.IsSending, 5000, "手动消息应完成");
            Check(vm.PromptQueue.IsPaused && vm.PromptQueue.Count == 2, "手动发送完成后原暂停队列应保持暂停不被误触发");

            // 3) Resume drains remaining 2 items in preserved priority order.
            vm.PromptQueue.ResumeCommand.Execute(null);
            PumpUntil(() => gateChat.StartedInputs.Count == 3, 5000, "点继续发送后应先发原队首项");
            resumeGate1.TrySetResult();
            PumpUntil(() => gateChat.StartedInputs.Count == 4, 5000, "接着应自动发送第二项");
            resumeGate2.TrySetResult();
            PumpUntil(() => !vm.IsSending && vm.PromptQueue.Count == 0, 5000, "全部恢复项应执行完毕");
            Check(gateChat.StartedInputs.Skip(2).SequenceEqual(["原引导项", "普通排队项"]),
                "恢复发送顺序应保留原队首优先级");

            // 4) Provider failure pauses queue and retains pending item.
            var failGate = gateChat.EnqueueTurn("ERR_TEXT", failWithProviderError: true);
            vm.InputText = "会触发上游失败的请求";
            var failTask = vm.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vm.IsSending, 5000, "失败用例应进入发送态");
            vm.PromptQueue.TryEnqueue("失败后应保留的消息", null, null, requestSteer: false);
            failGate.TrySetResult();
            PumpUntil(() => failTask.IsCompleted && !vm.IsSending, 5000, "失败回合应结束");
            Check(vm.PromptQueue.IsPaused && vm.PromptQueue.PauseReason == PromptQueuePauseReason.Failed
                  && vm.PromptQueue.Count == 1 && vm.PromptQueue.Items[0].RawInputText == "失败后应保留的消息",
                "供应商报错后队列必须自动暂停并保留待发项");
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyDoubleEscPrioritySessionIsolationAndPetBounds()
    {
        var root = CreateTempRoot("esc-priority-pet");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);

        var chatA = new ControlledQueueChatService();
        var chatB = new ControlledQueueChatService();
        var (vmA, providerA) = BuildHarnessWithChatService(root, workspaceDir, chatA);
        var (vmB, providerB) = BuildHarnessWithChatService(Path.Combine(root, "b"), workspaceDir, chatB);
        Window? window = null;
        try
        {
            var gateA = chatA.EnqueueTurn("A_DONE");
            var gateB = chatB.EnqueueTurn("B_DONE");

            var view = new MainConversationView { Name = "MainConversationView", DataContext = vmA };
            vmA.Pet.IsEnabled = true;
            vmA.Pet.RoamArea = VirtualPetRoamArea.LowerHalf;
            var petView = new VirtualPetView { DataContext = vmA.Pet };
            var shellGrid = new Grid();
            var nameScope = new NameScope();
            NameScope.SetNameScope(shellGrid, nameScope);
            nameScope.Register("MainConversationView", view);
            shellGrid.Children.Add(view);
            shellGrid.Children.Add(petView);
            window = new Window { Width = 860, Height = 720, Content = shellGrid };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var inputBox = view.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "MessageInputTextBox");
            inputBox.Focus();

            vmA.InputText = "会话 A";
            var taskA = vmA.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vmA.IsSending, 5000, "会话 A 应处于发送态");

            // 1) Popup open: Esc closes popup only, never arms double-Esc.
            vmA.ComposerCommands.OpenSlashMenuCommand.Execute(null);
            PumpUntil(() => vmA.ComposerCommands.IsPopupOpen, 3000, "命令菜单应打开");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            PumpUntil(() => !vmA.ComposerCommands.IsPopupOpen, 3000, "Esc 应优先关闭命令菜单");
            Check(!vmA.IsStopEscapeArmed, "关闭命令浮层时不得顺带预备双击 Esc");

            // 2) ContextInspector open: Esc closes inspector only, never arms double-Esc.
            vmA.IsContextInspectorOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            PumpUntil(() => !vmA.IsContextInspectorOpen, 3000, "Esc 应优先关闭上下文检查器");
            Check(!vmA.IsStopEscapeArmed, "关闭上下文检查器时不得顺带预备双击 Esc");

            // 3) Any non-Esc key disarms an armed double-Esc.
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vmA.IsStopEscapeArmed, "无浮层时首按 Esc 应预备");
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(!vmA.IsStopEscapeArmed, "按其他键后应立即解除 Esc 预备态");

            // 4) Switching conversation disarms old VM and never stops the newly selected VM on first Esc.
            vmB.InputText = "会话 B";
            var taskB = vmB.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => vmB.IsSending, 5000, "会话 B 应处于发送态");

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vmA.IsStopEscapeArmed, "会话 A 应处于 Esc 预备态");

            view.DataContext = vmB;
            Dispatcher.UIThread.RunJobs();
            Check(!vmA.IsStopEscapeArmed && !vmB.IsStopEscapeArmed, "切换会话必须解除旧会话 Esc 预备态");

            inputBox.Focus();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vmB.IsStopEscapeArmed && vmB.IsSending && vmA.IsSending, "切到会话 B 后首次按 Esc 只应预备，不得误停");
            vmB.DisarmStopEscape();

            // 5) VirtualPet stays above InlinePendingPromptQueue when visible.
            view.DataContext = vmA;
            vmA.PromptQueue.TryEnqueue("排队项 1", null, null, false);
            vmA.PromptQueue.TryEnqueue("排队项 2", null, null, false);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var queueView = view.FindControl<PendingPromptQueueView>("InlinePendingPromptQueue")!;
            Check(queueView.IsEffectivelyVisible && queueView.Bounds.Height > 0, "排队停靠条应可见");
            var updateBounds = typeof(VirtualPetView).GetMethod("UpdateMotionBounds", BindingFlags.NonPublic | BindingFlags.Instance)!;
            updateBounds.Invoke(petView, null);
            var heightField = typeof(VirtualPetView).GetField("_targetPanelHeight", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var petCeiling = (double)heightField.GetValue(petView)!;
            var queueTopY = queueView.TranslatePoint(default, view)!.Value.Y;
            Check(petCeiling <= queueTopY, $"桌宠活动底边 ({petCeiling:F1}) 必须位于排队停靠条顶部 ({queueTopY:F1}) 之上");

            vmA.PromptQueue.Clear();
            gateA.TrySetResult();
            gateB.TrySetResult();
            PumpUntil(() => taskA.IsCompleted && taskB.IsCompleted && !vmA.IsSending && !vmB.IsSending, 5000, "释放会话 A/B");
        }
        finally
        {
            window?.Close();
            vmA.Dispose();
            vmB.Dispose();
            DisposeProvider(providerA);
            DisposeProvider(providerB);
            CleanupRoot(root);
        }
    }

    private static void VerifyDualProtocolLoopbackSteerBatchSkipTimelineAndPersistence()
    {
        foreach (var protocol in new[] { ProviderProtocol.ChatCompletions, ProviderProtocol.Responses })
        {
            var root = CreateTempRoot($"steer-{protocol}");
            var workspaceDir = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspaceDir);
            File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"), "Console.WriteLine(\"spec\");");

            using var server = new ScriptedSteerModelServer(protocol);
            var (vm, provider, registry, timelines) = BuildLoopbackSteerHarness(root, workspaceDir, server.BaseUrl, protocol);
            try
            {
                string? delegatedTaskBefore = null;
                string? delegatedTaskAfter = null;
                var step2Executed = false;

                registry.RegisterProbe("steer_step_1", _ =>
                {
                    delegatedTaskBefore = ToolApprovalContext.CurrentDelegatedTask;
                    // Enqueue a Steer message while batch 0 (steer_step_1) is running.
                    Dispatcher.UIThread.Invoke(() =>
                    {
                        var enq = vm.PromptQueue.TryEnqueue("改用只读方案并验证第三步", null, null, requestSteer: true);
                        Check(enq.Accepted && enq.EffectiveState == QueuedPromptState.SteerPending,
                            $"{protocol}: 工具执行中提交纯文本 Steer 应进入 SteerPending");
                    });
                    return Task.FromResult(FunctionResult.SuccessResult("STEP_1_OK"));
                });
                registry.RegisterProbe("steer_step_2", _ =>
                {
                    step2Executed = true;
                    return Task.FromResult(FunctionResult.SuccessResult("STEP_2_SHOULD_BE_SKIPPED"));
                });
                registry.RegisterProbe("steer_step_3", _ =>
                {
                    delegatedTaskAfter = ToolApprovalContext.CurrentDelegatedTask;
                    return Task.FromResult(FunctionResult.SuccessResult("STEP_3_OK"));
                });

                // Attach an @Program.cs reference chip (using full path as produced by WorkspaceMentionIndexService)
                // so ActiveTurnUserAppendix is non-null and pinned to user1.Id.
                var programPath = Path.Combine(workspaceDir, "Program.cs");
                vm.ComposerCommands.PendingChips.Add(new ComposerChipItem(
                    Id: "at:file:Program.cs",
                    Kind: ComposerChipKind.WorkspaceFile,
                    Label: "@Program.cs",
                    Detail: "Program.cs",
                    IconKey: "AthenaIconOpenFile",
                    TargetKey: programPath));
                vm.InputText = "先执行初始化步骤";

                var sendTask = vm.SendMessageCommand.ExecuteAsync(null);
                PumpUntil(() => sendTask.IsCompleted && !vm.IsSending, 15000, $"{protocol}: Steer 端到端回合超时");
                sendTask.GetAwaiter().GetResult();
                Check(!vm.ComposerCommands.CommandFeedbackIsError,
                    $"{protocol}: 发送前解析失败：{vm.ComposerCommands.CommandFeedbackMessage}");

                // 1) Batch skip: steer_step_2 must NOT have executed.
                Check(!step2Executed, $"{protocol}: 批次间收到 Steer 后，同轮未启动的 steer_step_2 必须被跳过");
                Check(server.CapturedRequests.Count == 3,
                    $"{protocol}: 预期 3 次模型请求（初轮+Steer 后工具轮+终轮），实际 {server.CapturedRequests.Count}");

                // 2) Wire request pairing + appendix pinning + delegatedTask refresh.
                var round2Body = server.CapturedRequests[1];
                Check(round2Body.Contains("STEP_1_OK", StringComparison.Ordinal)
                      && round2Body.Contains("steering message mid-turn", StringComparison.Ordinal)
                      && round2Body.Contains("改用只读方案并验证第三步", StringComparison.Ordinal),
                    $"{protocol}: 第 2 轮请求必须包含 step1 结果、step2 跳过结果与 Steer 用户消息");

                Check(delegatedTaskBefore?.Contains("先执行初始化步骤", StringComparison.Ordinal) == true,
                    $"{protocol}: Steer 前 delegatedTask 应含原始请求");
                Check(delegatedTaskAfter?.Contains("改用只读方案并验证第三步", StringComparison.Ordinal) == true,
                    $"{protocol}: Steer 后 delegatedTask 必须刷新为最新用户引导");
                Check(delegatedTaskAfter?.Contains("<referenced_paths>", StringComparison.Ordinal) != true,
                    $"{protocol}: delegatedTask 绝不得混入 ActiveTurnUserAppendix");

                // Verify ActiveTurnUserAppendix stays pinned to user1 (not relocated onto steer user message on BuildMessages rebuild).
                var idxRef = round2Body.IndexOf("referenced_paths", StringComparison.Ordinal);
                var idxSteer = round2Body.IndexOf("改用只读方案并验证第三步", StringComparison.Ordinal);
                Check(idxRef > 0 && idxSteer > idxRef,
                    $"{protocol}: ActiveTurnUserAppendix 必须停留在首条用户消息上，不得漂移到 Steer 消息之后");

                var chatSvc = provider.GetRequiredService<IChatService>();
                var firstUserId = vm.Messages.First(m => m.Role == "user").Id;
                var rebuildCtx = new ConversationContext();
                rebuildCtx.TurnWireAppendices[firstUserId] = "<referenced_paths>Program.cs</referenced_paths>";
                rebuildCtx.AddUserMessage("先执行初始化步骤", id: firstUserId);
                rebuildCtx.AddUserMessage("改用只读方案并验证第三步", id: "steer-msg-check");
                var rawEntries = chatSvc.BuildRawContext(rebuildCtx);
                var userEntries = rawEntries.Where(e => string.Equals(e.Role, "user", StringComparison.OrdinalIgnoreCase)).ToList();
                Check(userEntries.Count == 2
                      && userEntries[0].FullText.Contains("referenced_paths", StringComparison.Ordinal)
                      && !userEntries[1].FullText.Contains("referenced_paths", StringComparison.Ordinal),
                    $"{protocol}: 重建上下文时 ActiveTurnUserAppendix 必须严格按消息 ID 绑定在原消息上");

                // 3) Chronological bubble split & ReasoningContent deduplication.
                var visibleBubbles = vm.Messages.Where(m => !m.IsHidden && m.Role is "user" or "assistant").ToList();
                Check(visibleBubbles.Count == 4
                      && visibleBubbles[0].Role == "user"
                      && visibleBubbles[1].Role == "assistant"
                      && visibleBubbles[2].Role == "user" && visibleBubbles[2].Content == "改用只读方案并验证第三步"
                      && visibleBubbles[3].Role == "assistant" && visibleBubbles[3].Content.Contains("STEER_DONE", StringComparison.Ordinal),
                    $"{protocol}: 可见气泡顺序应为 [user1, sealed assistant1, userSteer, assistant2]，实际为 [{string.Join(", ", visibleBubbles.Select(b => b.Role + ":" + b.Content))}]");

                var sealedBubble = visibleBubbles[1];
                var finalBubble = visibleBubbles[3];
                Check(!sealedBubble.IsLoading && !sealedBubble.IsStreaming, $"{protocol}: 封口助手气泡不得保留 loading/streaming");
                Check(sealedBubble.ReasoningContent is null, $"{protocol}: 封口助手气泡的累计 ReasoningContent 必须清空以防上下文重复回放");
                Check(sealedBubble.Segments.Any(s => s.Kind == ChatMessageSegmentKind.ToolCallGroup),
                    $"{protocol}: 封口助手气泡必须保留可见工具调用段");
                Check(vm.PromptQueue.Count == 0, $"{protocol}: Steer 消费后队列行应已移除");

                // 4) Independent ExecutionTimeline per visible assistant bubble + NotStarted state for skipped tool.
                ExecutionTimelineLoadResult? load1 = null;
                ExecutionTimelineLoadResult? load2 = null;
                PumpUntil(() =>
                {
                    load1 = LoadTimelinePumped(timelines, sealedBubble.Id);
                    load2 = LoadTimelinePumped(timelines, finalBubble.Id);
                    return load1.Snapshot is not null && !load1.IsLive
                           && load2.Snapshot is not null && !load2.IsLive;
                }, 5000, $"{protocol}: 拆封后的前后两个助手气泡应各自拥有独立已落盘的时间线快照");
                var snap1 = load1!.Snapshot!;
                var skippedSpan = snap1.Spans.FirstOrDefault(s => s.Kind == ExecutionTimelineKind.ToolCall && s.Name == "steer_step_2");
                Check(skippedSpan is { State: ExecutionTimelineState.NotStarted },
                    $"{protocol}: 被 Steer 跳过的未启动工具时间线状态应为 NotStarted（实际：{skippedSpan?.State}）");
                var snap2 = load2!.Snapshot!;
                Check(snap2.Spans.Any(s => s.Kind == ExecutionTimelineKind.ToolCall && s.Name == "steer_step_3"),
                    $"{protocol}: 后继助手气泡时间线应记录 steer_step_3");

                // 5) Persistence round-trip (Rule-2 whitelist CloneMessages + RestorePersistedConversation).
                var persisted = ConversationPersistenceHelper.CloneMessages(
                    vm.Messages.Where(ConversationPersistenceHelper.ShouldPersistMessage));
                var historyItem = new ConversationHistoryItem
                {
                    Id = "hist-steer",
                    ConversationId = vm.ConversationId,
                    Messages = persisted
                };
                vm.RestorePersistedConversation(historyItem, ownsMessages: false);
                var restoredVisible = vm.Messages.Where(m => !m.IsHidden && m.Role is "user" or "assistant").ToList();
                Check(restoredVisible.Count == 4
                      && restoredVisible[1].Segments.Any(s => s.Kind == ChatMessageSegmentKind.ToolCallGroup)
                      && restoredVisible[2].Content == "改用只读方案并验证第三步"
                      && restoredVisible[3].Content.Contains("STEER_DONE", StringComparison.Ordinal),
                    $"{protocol}: 存档恢复后封口工具气泡、Steer 气泡与最终气泡应完整保留");

                // 6) Steer arriving during a pure-text (no-tool) turn runs strictly ahead of normal queued items on next turn.
                server.SwitchToPureTextMode();
                vm.PromptQueue.SetHostSending(true);
                vm.PromptQueue.TryEnqueue("普通下一轮", null, null, requestSteer: false);
                vm.PromptQueue.TryEnqueue("纯正文期间的引导", null, null, requestSteer: true);
                vm.PromptQueue.SetHostSending(false);
                vm.PromptQueue.ResumeCommand.Execute(null); // no-op since not paused
                vm.InputText = "纯正文首轮";
                var pureTask = vm.SendMessageCommand.ExecuteAsync(null);
                PumpUntil(() => pureTask.IsCompleted && !vm.IsSending && vm.PromptQueue.Count == 0,
                    15000, $"{protocol}: 纯正文首轮后应依次自动发送引导项与普通项");
                var recentUsers = vm.Messages.Where(m => m.Role == "user").Select(m => m.Content).TakeLast(3).ToArray();
                Check(recentUsers.SequenceEqual(["纯正文首轮", "纯正文期间的引导", "普通下一轮"]),
                    $"{protocol}: 纯正文收尾后 SteerPending 必须优先于普通 Queued 项发出（实际：{string.Join(" -> ", recentUsers)}）");
            }
            finally
            {
                vm.Dispose();
                DisposeProvider(provider);
                CleanupRoot(root);
            }
        }
    }

    private static (MainConversationViewModel Vm, ServiceProvider Provider)
        BuildHarnessWithChatService(string root, string workspaceDir, IChatService chatService)
    {
        var appData = Path.Combine(root, "AthenaData");
        var kbDir = Path.Combine(appData, "KnowledgeBase");
        Directory.CreateDirectory(kbDir);

        var config = new AppConfig
        {
            ToolApprovalMode = ToolApprovalMode.Balanced,
            EnableSkills = false,
            EnableMcp = false,
            WebSearchEnabled = false,
            ImageGenerationEnabled = false,
            DocumentParserEnabled = false,
            PtcEnabled = false
        };
        config.ContextPolicy.AutoCompress = false;
        config.AiModels.Providers.Add(new OpenAiProviderConfiguration
        {
            Id = "test-provider",
            DisplayName = "Test",
            BaseUrl = "http://127.0.0.1:9/v1",
            ApiKey = "test-key"
        });
        config.AiModels.MainConversation.ProviderId = "test-provider";
        config.AiModels.MainConversation.Model = "openai/gpt-5";

        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IPlatformPathService>(new TestPaths(appData, kbDir));
        services.AddSingleton<IConfigService>(new HeadlessConfigService(config));
        services.AddSingleton<ISystemNotificationService>(new RecordingNotificationService());
        services.AddSingleton<IAppForegroundProbe>(new StubForegroundProbe { IsForeground = true });
        services.AddSingleton(chatService);

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ILocalizationService>().SwitchLanguage("zh-CN");
        var vm = sp.GetRequiredService<ChatSessionFactory>().Create();
        vm.AssignWorkspace(new WorkspaceProfile { Id = Guid.NewGuid().ToString("N"), Name = "WS", DirectoryPath = workspaceDir });
        return (vm, sp);
    }

    private static (MainConversationViewModel Vm, ServiceProvider Provider, ProbeFunctionRegistry Registry, ExecutionTimelineService Timelines)
        BuildLoopbackSteerHarness(string root, string workspaceDir, string baseUrl, ProviderProtocol protocol)
    {
        var appData = Path.Combine(root, "AthenaData");
        var kbDir = Path.Combine(appData, "KnowledgeBase");
        Directory.CreateDirectory(kbDir);

        var config = new AppConfig
        {
            ToolApprovalMode = ToolApprovalMode.Off,
            ExecutionAnalysisEnabled = true,
            EnableSkills = false,
            EnableMcp = false,
            WebSearchEnabled = false,
            ImageGenerationEnabled = false,
            DocumentParserEnabled = false,
            PtcEnabled = false
        };
        config.ContextPolicy.AutoCompress = false;
        config.AiModels.Providers.Add(new OpenAiProviderConfiguration
        {
            Id = "loopback",
            DisplayName = "Loopback",
            BaseUrl = baseUrl,
            ApiKey = "test-key",
            Protocol = protocol
        });
        config.AiModels.MainConversation.ProviderId = "loopback";
        config.AiModels.MainConversation.Model = "openai/gpt-5";

        var registry = new ProbeFunctionRegistry();
        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IPlatformPathService>(new TestPaths(appData, kbDir));
        services.AddSingleton<IConfigService>(new HeadlessConfigService(config));
        services.AddSingleton<IFunctionRegistry>(registry);
        services.AddSingleton<ISystemNotificationService>(new RecordingNotificationService());
        services.AddSingleton<IAppForegroundProbe>(new StubForegroundProbe { IsForeground = true });

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ILocalizationService>().SwitchLanguage("zh-CN");
        var timelines = sp.GetRequiredService<ExecutionTimelineService>();
        var vm = sp.GetRequiredService<ChatSessionFactory>().Create();
        vm.AssignWorkspace(new WorkspaceProfile { Id = Guid.NewGuid().ToString("N"), Name = "WS", DirectoryPath = workspaceDir });
        return (vm, sp, registry, timelines);
    }

    private static void SaveCaptureIfRequested(Window window, string? baseOutputPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(baseOutputPath)) return;
        var dir = Path.GetDirectoryName(baseOutputPath);
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is not null)
        {
            using var output = File.Create(Path.Combine(dir, fileName));
            frame.Save(output, PngBitmapEncoderOptions.Default);
        }
    }

    private static ExecutionTimelineLoadResult LoadTimelinePumped(ExecutionTimelineService timelines, string messageId)
    {
        var task = timelines.LoadAsync(messageId);
        PumpUntil(() => task.IsCompleted, 5000, $"读取时间线快照 {messageId} 超时");
        return task.GetAwaiter().GetResult();
    }

    private static string CreateTempRoot(string tag)
    {
        var tempBase = OperatingSystem.IsMacOS() ? "/tmp" : Path.GetTempPath();
        var dir = Path.Combine(tempBase, $"athena-prompt-queue-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DisposeProvider(ServiceProvider provider)
    {
        var task = provider.DisposeAsync().AsTask();
        PumpUntil(() => task.IsCompleted, 5000, "释放 DI 容器超时");
        task.GetAwaiter().GetResult();
    }

    private static void CleanupRoot(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"PromptQueueHeadlessTests: {failureMessage}");
            Thread.Sleep(15);
        }
    }

    private static void AssertIconsResolved(Window window)
    {
        var missing = window.GetVisualDescendants()
            .OfType<PathIcon>()
            .Where(icon => icon.IsVisible && icon.Data is null && icon.TemplatedParent is null)
            .ToArray();
        Check(missing.Length == 0, $"存在未解析的 PathIcon（数量={missing.Length}）");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PromptQueueHeadlessTests: " + message);
    }

    private sealed class ControlledQueueChatService : HeadlessChatService
    {
        private readonly Queue<(TaskCompletionSource Gate, string Reply, bool Fail)> _turns = new();
        public List<string> StartedInputs { get; } = [];
        public List<TurnToolPolicy> StartedPolicies { get; } = [];

        public TaskCompletionSource EnqueueTurn(string reply, bool failWithProviderError = false)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _turns.Enqueue((tcs, reply, failWithProviderError));
            return tcs;
        }

        public override async IAsyncEnumerable<string> StreamMessageAsync(
            string userMessage,
            ConversationContext context,
            IReadOnlyList<ChatAttachment>? attachments = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            Action<ChatMessage>? onMessageAdded = null,
            Action<TokenUsageSnapshot>? onUsageReported = null,
            Action<string>? onToolCallArgumentsStreaming = null,
            Action<string>? onReasoningDelta = null,
            bool addToContext = true,
            Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>? onCompressionTransition = null,
            Action<string>? onContextWarning = null,
            Action<ContextAnchorRecord>? onAnchorObserved = null,
            Action<CompressionProgress>? onCompressionProgress = null,
            CancellationToken skipCompressionToken = default,
            Action<ChatTurnFailure>? onProviderError = null,
            Action<ProviderRetryNotice>? onProviderRetry = null,
            Action<IReadOnlyList<string>>? onToolResultsCleared = null,
            Action<PtcProgress>? onPtcProgress = null,
            ExecutionTimelineCollector? executionTimeline = null,
            ChatTurnSteerHooks? steerHooks = null,
            Action<bool>? onBackgroundJobWaitChanged = null)
        {
            StartedInputs.Add(userMessage);
            StartedPolicies.Add(context.TurnToolPolicy);
            var (gate, reply, fail) = _turns.Count > 0
                ? _turns.Dequeue()
                : (CreateCompletedGate(), "AUTO_OK", false);

            await using var reg = cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken));
            try
            {
                await gate.Task;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Mirror OpenAIChatService's exact contract (swallows OCE on user Stop).
                yield break;
            }

            if (fail)
            {
                onProviderError?.Invoke(new ChatTurnFailure("Simulated upstream 500", ProviderErrorCategory.TimeoutOrNetwork));
                yield return "[错误] Simulated upstream 500";
                yield break;
            }

            yield return reply;
        }

        private static TaskCompletionSource CreateCompletedGate()
        {
            var tcs = new TaskCompletionSource();
            tcs.SetResult();
            return tcs;
        }
    }

    private sealed class ProbeFunctionRegistry : IFunctionRegistry
    {
        private readonly Dictionary<string, Func<string, Task<FunctionResult>>> _handlers = new(StringComparer.Ordinal);
        private readonly List<OpenAI.Chat.ChatTool> _tools = [];

        public void RegisterProbe(string name, Func<string, Task<FunctionResult>> handler)
        {
            _handlers[name] = handler;
            _tools.Add(OpenAI.Chat.ChatTool.CreateFunctionTool(name, $"Probe tool {name}", BinaryData.FromString("{\"type\":\"object\",\"properties\":{}}")));
        }

        public bool HasFunctions => _tools.Count > 0;

        public IEnumerable<object> GetToolDefinitions() => _tools;

        public IEnumerable<object> GetToolDefinitions(IEnumerable<string> toolNames)
        {
            var wanted = toolNames.ToHashSet(StringComparer.Ordinal);
            return _tools.Where(t => wanted.Contains(t.FunctionName));
        }

        public Task<FunctionResult> ExecuteAsync(string functionName, string argumentsJson)
            => _handlers.TryGetValue(functionName, out var handler)
                ? handler(argumentsJson)
                : Task.FromResult(FunctionResult.FailureResult($"Unknown probe tool: {functionName}"));
    }

    private sealed class TestPaths(string appData, string kbDir) : IPlatformPathService
    {
        public string GetAppDataDirectory() => appData;
        public string GetConfigFilePath() => Path.Combine(appData, "config.json");
        public string GetLogDirectory() => Path.Combine(appData, "Logs");
        public string GetKnowledgeBaseDirectory() => kbDir;
        public string GetHistoryDirectory() => Path.Combine(appData, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(appData, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(appData, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(appData, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(appData, "cron-tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(appData, "scheduled-tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(appData, "vector.db");
        public string GetWorkspacesDirectory() => Path.Combine(appData, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(appData, "Workspaces", workspaceId);
    }

    private sealed class ScriptedSteerModelServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ProviderProtocol _protocol;
        private readonly Task _pump;
        private int _requestIndex;
        private bool _pureTextMode;
        private bool _stopping;

        public string BaseUrl { get; }
        public List<string> CapturedRequests { get; } = [];

        public ScriptedSteerModelServer(ProviderProtocol protocol)
        {
            _protocol = protocol;
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _pump = Task.Run(PumpAsync);
        }

        public void SwitchToPureTextMode() => _pureTextMode = true;

        private async Task PumpAsync()
        {
            while (!_stopping)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                CapturedRequests.Add(body);
                var idx = _requestIndex++;

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                string sse;
                if (_pureTextMode)
                {
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesTextSse($"PURE_{idx}")
                        : BuildChatTextSse($"PURE_{idx}");
                }
                else if (idx == 0)
                {
                    // Round 1: reasoning + 2 sequential mutating tools (planned into 2 batches).
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesMultiToolSse(("call_s1", "steer_step_1", "{}"), ("call_s2", "steer_step_2", "{}"))
                        : BuildChatMultiToolSse("第一轮思考内容", ("call_s1", "steer_step_1", "{}"), ("call_s2", "steer_step_2", "{}"));
                }
                else if (idx == 1)
                {
                    // Round 2 (after steer): call steer_step_3 to observe refreshed delegatedTask.
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesMultiToolSse(("call_s3", "steer_step_3", "{}"))
                        : BuildChatMultiToolSse("转向后的思考", ("call_s3", "steer_step_3", "{}"));
                }
                else
                {
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesTextSse("STEER_DONE")
                        : BuildChatTextSse("STEER_DONE");
                }

                var bytes = Encoding.UTF8.GetBytes(sse);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                await ctx.Response.OutputStream.FlushAsync();
                ctx.Response.Close();
            }
        }

        private static string Sse(object payload) => "data: " + JsonSerializer.Serialize(payload) + "\n\n";

        private static string BuildChatMultiToolSse(string reasoning, params (string Id, string Name, string Args)[] calls)
        {
            var sb = new StringBuilder();
            sb.Append(Sse(new
            {
                id = "chatcmpl-steer",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = new { role = "assistant", reasoning_content = reasoning },
                        finish_reason = (string?)null
                    }
                }
            }));
            for (var i = 0; i < calls.Length; i++)
            {
                var (id, name, args) = calls[i];
                sb.Append(Sse(new
                {
                    id = "chatcmpl-steer",
                    @object = "chat.completion.chunk",
                    created = 1700000000,
                    model = "openai/gpt-5",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new { index = i, id, type = "function", function = new { name, arguments = args } }
                                }
                            },
                            finish_reason = (string?)null
                        }
                    }
                }));
            }
            sb.Append(Sse(new
            {
                id = "chatcmpl-steer",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
                usage = new { prompt_tokens = 120, completion_tokens = 25, total_tokens = 145 }
            }));
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        private static string BuildChatTextSse(string text)
        {
            return Sse(new
            {
                id = "chatcmpl-final",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = (string?)null } }
            })
            + Sse(new
            {
                id = "chatcmpl-final",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 160, completion_tokens = 18, total_tokens = 178 }
            })
            + "data: [DONE]\n\n";
        }

        private static string BuildResponsesMultiToolSse(params (string Id, string Name, string Args)[] calls)
        {
            var seq = 0;
            var sb = new StringBuilder();
            var outputItems = new List<object>();
            sb.Append(Sse(new
            {
                type = "response.created",
                sequence_number = seq++,
                response = new { id = "resp_steer", @object = "response", created_at = 1700000000, status = "in_progress", model = "openai/gpt-5", output = Array.Empty<object>() }
            }));
            for (var i = 0; i < calls.Length; i++)
            {
                var (callId, name, args) = calls[i];
                var itemId = $"fc_{callId}";
                var doneItem = new { id = itemId, type = "function_call", status = "completed", call_id = callId, name, arguments = args };
                outputItems.Add(doneItem);
                sb.Append(Sse(new { type = "response.output_item.added", sequence_number = seq++, output_index = i, item = new { id = itemId, type = "function_call", status = "in_progress", call_id = callId, name, arguments = "" } }));
                sb.Append(Sse(new { type = "response.function_call_arguments.delta", sequence_number = seq++, item_id = itemId, output_index = i, delta = args }));
                sb.Append(Sse(new { type = "response.function_call_arguments.done", sequence_number = seq++, item_id = itemId, output_index = i, arguments = args }));
                sb.Append(Sse(new { type = "response.output_item.done", sequence_number = seq++, output_index = i, item = doneItem }));
            }
            sb.Append(Sse(new
            {
                type = "response.completed",
                sequence_number = seq++,
                response = new
                {
                    id = "resp_steer",
                    @object = "response",
                    created_at = 1700000000,
                    status = "completed",
                    model = "openai/gpt-5",
                    output = outputItems.ToArray(),
                    usage = new { input_tokens = 120, output_tokens = 25, total_tokens = 145 }
                }
            }));
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        private static string BuildResponsesTextSse(string text)
        {
            var msgItem = new
            {
                id = "msg_final",
                type = "message",
                status = "completed",
                role = "assistant",
                content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
            };
            return Sse(new { type = "response.created", sequence_number = 0, response = new { id = "resp_final", @object = "response", created_at = 1700000000, status = "in_progress", model = "openai/gpt-5", output = Array.Empty<object>() } })
                + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = "msg_final", type = "message", status = "in_progress", role = "assistant", content = Array.Empty<object>() } })
                + Sse(new { type = "response.output_text.delta", sequence_number = 2, item_id = "msg_final", output_index = 0, content_index = 0, delta = text })
                + Sse(new { type = "response.output_text.done", sequence_number = 3, item_id = "msg_final", output_index = 0, content_index = 0, text })
                + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item = msgItem })
                + Sse(new
                {
                    type = "response.completed",
                    sequence_number = 5,
                    response = new
                    {
                        id = "resp_final",
                        @object = "response",
                        created_at = 1700000000,
                        status = "completed",
                        model = "openai/gpt-5",
                        output = new object[] { msgItem },
                        usage = new { input_tokens = 160, output_tokens = 18, total_tokens = 178 }
                    }
                })
                + "data: [DONE]\n\n";
        }

        public void Dispose()
        {
            _stopping = true;
            try { _listener.Stop(); _listener.Close(); }
            catch (ObjectDisposedException) { }
        }
    }
}
