using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ModelMetadata;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ChatTool = OpenAI.Chat.ChatTool;

internal static class TaskPlanBarHeadlessTests
{
    public static void Run()
    {
        VerifyRegistryVisibilityAndPromptInjection();
        VerifyEndToEndDockedPlanBarLifecycle();
        VerifyInterruptedPauseIsolationRewindAndLocalization();
        VerifyThreeLayerContextAwarenessEndToEnd();
        Console.WriteLine("[PASS] docked task plan bar (update_steps): visibility/prompt isolation, live step progression, manual collapse memory, auto-collapse on completion, auto-clear on new turn, pause on stop, session isolation, theme icons, bilingual switch & 3-layer KV-safe context sync");
    }

    private static void VerifyRegistryVisibilityAndPromptInjection()
    {
        var root = CreateTempRoot("visibility");
        var provider = BuildServiceProvider(root, new AppConfig { ToolApprovalMode = ToolApprovalMode.Balanced });
        try
        {
            var registry = provider.GetRequiredService<IFunctionRegistry>();

            var interactive = registry.GetToolDefinitions(allowInteractiveTools: true).Cast<ChatTool>().ToArray();
            var scheduled = registry.GetToolDefinitions(allowInteractiveTools: false).Cast<ChatTool>().ToArray();
            var readOnlyInteractive = registry.GetToolDefinitions(allowInteractiveTools: true, readOnlyTurnOnly: true).Cast<ChatTool>().ToArray();
            var explicitList = registry.GetToolDefinitions(["update_steps", "read_system_file"]).Cast<ChatTool>().ToArray();

            Check(interactive.Any(t => t.FunctionName == TaskPlanFunctions.ToolName),
                "交互主对话工具列表必须包含 update_steps");
            Check(readOnlyInteractive.Any(t => t.FunctionName == TaskPlanFunctions.ToolName),
                "/plan 等只读交互回合工具列表应保留 update_steps");
            Check(!scheduled.Any(t => t.FunctionName == TaskPlanFunctions.ToolName),
                "无人值守/定时任务工具列表必须隐藏 update_steps");
            Check(!explicitList.Any(t => t.FunctionName == TaskPlanFunctions.ToolName),
                "子代理/维护显式白名单必须结构性排除 update_steps");

            var configService = provider.GetRequiredService<IConfigService>();
            var chatService = new OpenAIChatService(
                configService.Load(),
                provider.GetRequiredService<IPromptService>(),
                configService: configService,
                functionRegistry: registry,
                metadataResolver: new ModelMetadataResolver(new ModelIdentityMatcher()));

            var interactiveCtx = new ConversationContext { ConversationId = "conv-plan-prompt" };
            interactiveCtx.AddUserMessage("帮我按步骤完成改造", id: "u1");
            var interactiveSystem = chatService.BuildRawContext(interactiveCtx).First(e => e.Role == "system").FullText;
            Check(interactiveSystem.Contains("# Multi-Step Task Progress (`update_steps`)", StringComparison.Ordinal),
                "交互主对话系统提示词应注入 TaskPlanPolicy");

            var scheduledCtx = new ConversationContext
            {
                ConversationId = "conv-cron-plan",
                ScheduledInstruction = "每晚巡检"
            };
            scheduledCtx.AddUserMessage("每晚巡检");
            var scheduledSystem = chatService.BuildRawContext(scheduledCtx).First(e => e.Role == "system").FullText;
            Check(!scheduledSystem.Contains("# Multi-Step Task Progress (`update_steps`)", StringComparison.Ordinal),
                "定时任务系统提示词不应注入 TaskPlanPolicy");
        }
        finally
        {
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyEndToEndDockedPlanBarLifecycle()
    {
        var root = CreateTempRoot("e2e");
        var throwingPrompter = new ThrowingApprovalPrompter();
        var throwingEvaluator = new ThrowingApprovalEvaluator();
        using var model = new ScriptedTaskPlanModel();
        var config = BuildTestConfig(model.BaseUrl, ProviderProtocol.ChatCompletions, ToolApprovalMode.Strict);
        var provider = BuildServiceProvider(root, config, throwingPrompter, throwingEvaluator);

        try
        {
            var sessionFactory = provider.GetRequiredService<ChatSessionFactory>();
            using var chat = sessionFactory.Create();
            var view = new MainConversationView { DataContext = chat };
            var window = new Window
            {
                Content = view,
                Width = 920,
                Height = 760
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var planBar = view.FindControl<TaskPlanBarView>("InlineTaskPlanBar")
                    ?? throw new InvalidOperationException("找不到主对话停靠区中的 InlineTaskPlanBar");
                Check(!planBar.IsVisible && !chat.TaskPlan.HasPlan, "初始状态下步骤看板应隐藏");

                // 回合 1：模型在 Strict 模式下连续调用 3 次 update_steps（步骤 1 -> 步骤 2 -> 全部完成）
                model.GateBetweenRounds = true;
                chat.InputText = "帮我分三步改造检索并验证";
                var sendTask1 = chat.SendMessageCommand.ExecuteAsync(null);

                // 第 1 步到达：默认展开，3 条步骤，进度 0/3，零审批弹窗
                PumpUntil(() => chat.TaskPlan.HasPlan && chat.TaskPlan.Steps.Count == 3 && chat.TaskPlan.IsActive,
                    8000, "等待第 1 次 update_steps 驱动看板出现超时");
                Dispatcher.UIThread.RunJobs();

                Check(planBar.IsVisible, "出现步骤后 InlineTaskPlanBar 必须可见");
                Check(chat.TaskPlan.IsExpanded, "新任务看板默认应处于展开态");
                Check(chat.TaskPlan.ProgressCounterText == "0/3", $"初始完成计数应为 0/3，实际：{chat.TaskPlan.ProgressCounterText}");
                Check(chat.TaskPlan.HeaderTitleText.Contains("梳理模块依赖", StringComparison.Ordinal),
                    $"顶栏标题应展示当前进行中的步骤，实际：{chat.TaskPlan.HeaderTitleText}");
                Check(chat.TaskPlan.Steps[0].IsActivelyRunning, "进行中步骤在活动回合中应处于旋转运行态");
                Check(chat.TaskPlan.Steps[0].ShowDetail && chat.TaskPlan.Steps[0].Detail.Contains("读取 3 个核心文件", StringComparison.Ordinal),
                    "进行中步骤应展示简短进展说明");
                Check(!chat.TaskPlan.ShowDismissButton, "执行中不应显示关闭按钮");
                AssertIconsResolved(window);

                // 手动折叠看板，验证后续进度更新尊重用户的手动折叠状态
                chat.TaskPlan.ToggleExpandedCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(!chat.TaskPlan.IsExpanded, "点击顶栏后应折叠步骤明细");
                var stepsHost = planBar.FindControl<ScrollViewer>("TaskPlanStepsHost")
                    ?? throw new InvalidOperationException("找不到 TaskPlanStepsHost");
                Check(!stepsHost.IsVisible, "折叠后步骤明细区应隐藏");

                // 放行第 2 轮（第 1 步 done，第 2 步 in_progress）
                model.ReleaseNextRound();
                PumpUntil(() => chat.TaskPlan.ProgressCounterText == "1/3",
                    8000, "等待第 2 次 update_steps 更新进度至 1/3 超时");
                Dispatcher.UIThread.RunJobs();

                Check(!chat.TaskPlan.IsExpanded, "用户手动折叠后，同任务进度更新不得擅自强行展开");
                Check(chat.TaskPlan.HeaderTitleText.Contains("搭建停靠看板", StringComparison.Ordinal),
                    $"折叠态顶栏也应实时同步当前步骤标题：{chat.TaskPlan.HeaderTitleText}");

                // 重新展开，随后放行第 3 轮（全部完成 -> 自动折叠成绿色完成条）
                chat.TaskPlan.ToggleExpandedCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(chat.TaskPlan.IsExpanded, "用户再次点击顶栏应重新展开");

                model.ReleaseNextRound();
                PumpUntil(() => sendTask1.IsCompleted, 10000, "等待第 1 回合完成超时");
                sendTask1.GetAwaiter().GetResult();
                Dispatcher.UIThread.RunJobs();

                Check(throwingPrompter.CallCount == 0 && throwingEvaluator.CallCount == 0,
                    "Strict 模式下 update_steps 绝不能触发审批弹窗或审批模型调用");
                Check(chat.TaskPlan.IsCompleted, "全部步骤完成后看板必须处于 Completed 状态");
                Check(!chat.TaskPlan.IsExpanded, "全部完成后必须自动折叠为单行完成条");
                Check(chat.TaskPlan.ShowDismissButton, "完成后必须显示手动关闭按钮");
                Check(chat.TaskPlan.ProgressCounterText == "3/3" && Math.Abs(chat.TaskPlan.ProgressPercent - 100.0) < 0.01,
                    $"完成后进度应为 3/3 (100%)，实际：{chat.TaskPlan.ProgressCounterText} / {chat.TaskPlan.ProgressPercent}");

                // 明暗主题切换下图标全部有效解析
                if (Avalonia.Application.Current != null)
                {
                    Avalonia.Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
                    Dispatcher.UIThread.RunJobs();
                    AssertIconsResolved(window);
                    Avalonia.Application.Current.RequestedThemeVariant = ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                    AssertIconsResolved(window);
                }

                // 过程行里应展示可读摘要而不是原始 JSON
                var toolRow = chat.Messages
                    .SelectMany(m => m.Segments)
                    .SelectMany(s => s.ToolCalls)
                    .FirstOrDefault(t => t.Name == TaskPlanFunctions.ToolName);
                Check(toolRow != null && toolRow.Status == ToolCallStatus.Success,
                    "气泡过程记录中应包含成功的 update_steps 工具行");
                Check(toolRow!.Summary.Contains("更新任务步骤", StringComparison.Ordinal),
                    $"工具行应使用本地化友好名称：{toolRow.Summary}");

                // 回合 2（普通简单提问）：启动新回合时应自动清理上一轮已完成的绿色完成条
                model.GateBetweenRounds = false;
                chat.InputText = "好的，谢谢";
                var sendTask2 = chat.SendMessageCommand.ExecuteAsync(null);
                PumpUntil(() => sendTask2.IsCompleted, 8000, "等待第 2 回合完成超时");
                sendTask2.GetAwaiter().GetResult();
                Dispatcher.UIThread.RunJobs();

                Check(!chat.TaskPlan.HasPlan && !planBar.IsVisible,
                    "新一轮对话开启后，上一轮已完成的绿色完成条应自动清理隐藏");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyInterruptedPauseIsolationRewindAndLocalization()
    {
        var root = CreateTempRoot("lifecycle");
        var provider = BuildServiceProvider(root, new AppConfig { ToolApprovalMode = ToolApprovalMode.Balanced });
        var localization = provider.GetRequiredService<ILocalizationService>();
        var planService = provider.GetRequiredService<ITaskPlanService>();
        var sessionFactory = provider.GetRequiredService<ChatSessionFactory>();

        try
        {
            localization.SwitchLanguage("zh-CN");
            Dispatcher.UIThread.RunJobs();

            using var chatA = sessionFactory.Create();
            using var chatB = sessionFactory.Create();
            var convA = chatA.ConversationId;
            var convB = chatB.ConversationId;

            planService.UpdatePlan(convA, [
                new TaskStepItem(1, "排查配置", TaskStepStatus.Done, null),
                new TaskStepItem(2, "应用改动", TaskStepStatus.InProgress, "等待中"),
                new TaskStepItem(3, "验证结果", TaskStepStatus.Pending, null)
            ], "热修计划");
            Dispatcher.UIThread.RunJobs();

            Check(chatA.TaskPlan.HasPlan && chatA.TaskPlan.IsActive, "会话 A 应实时收到看板更新");
            Check(!chatB.TaskPlan.HasPlan, "会话 B 不得看到会话 A 的步骤看板");

            // 回合中断 -> 转为暂停态，旋转停止，出现关闭按钮
            planService.MarkTurnEnded(convA);
            Dispatcher.UIThread.RunJobs();
            Check(chatA.TaskPlan.IsPaused && chatA.TaskPlan.ShowDismissButton,
                "未完成看板在回合结束后应进入暂停态并显示关闭按钮");
            Check(!chatA.TaskPlan.Steps[1].IsActivelyRunning && chatA.TaskPlan.Steps[1].IsPausedInProgress,
                "暂停态下进行中步骤不得继续旋转，应显示暂停图标");

            // 中英双语实时切换
            var zhHeader = chatA.TaskPlan.HeaderTitleText;
            var zhStatus = chatA.TaskPlan.Steps[1].StatusText;
            localization.SwitchLanguage("en-US");
            Dispatcher.UIThread.RunJobs();
            var enHeader = chatA.TaskPlan.HeaderTitleText;
            var enStatus = chatA.TaskPlan.Steps[1].StatusText;
            Check(zhHeader != enHeader && enHeader.StartsWith("Paused", StringComparison.Ordinal),
                $"切换英文后顶栏标题应实时刷新：zh={zhHeader}, en={enHeader}");
            Check(zhStatus != enStatus && enStatus == "Paused",
                $"切换英文后步骤状态标签应实时刷新：zh={zhStatus}, en={enStatus}");

            // 手动关闭清空
            chatA.TaskPlan.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!chatA.TaskPlan.HasPlan && planService.GetPlan(convA) == null,
                "点击关闭按钮后应清空当前会话步骤看板");
        }
        finally
        {
            // 按 headless 规范恢复 zh-CN，避免影响后续测试断言。
            localization.SwitchLanguage("zh-CN");
            Dispatcher.UIThread.RunJobs();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyThreeLayerContextAwarenessEndToEnd()
    {
        var root = CreateTempRoot("context-sync");
        using var model = new ScriptedContextSyncModel();
        var config = BuildTestConfig(model.BaseUrl, ProviderProtocol.ChatCompletions, ToolApprovalMode.Balanced);
        var provider = BuildServiceProvider(root, config);

        try
        {
            var sessionFactory = provider.GetRequiredService<ChatSessionFactory>();
            using var chat = sessionFactory.Create();

            // 回合 1：Round 1 调用 update_steps -> Round 2 调用失败工具 -> Round 3 收到尾部 <task_plan_reminder> 后直接收尾（未完成，进入 Paused）
            chat.InputText = "开始三步排查";
            var turn1 = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => turn1.IsCompleted, 10000, "等待三层同步回合 1 完成超时");
            turn1.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();

            Check(model.CapturedRequestBodies.Count == 3, $"回合 1 应发送 3 次模型请求，实际：{model.CapturedRequestBodies.Count}");
            var sys1 = ExtractFirstSystemMessage(model.CapturedRequestBodies[0]);
            var sys3 = ExtractFirstSystemMessage(model.CapturedRequestBodies[2]);
            Check(string.Equals(sys1, sys3, StringComparison.Ordinal),
                "单回合内尾部提醒不得修改 SystemChatMessage，以保护 KV 前缀缓存");
            Check(model.CapturedRequestBodies[2].Contains("<task_plan_reminder>", StringComparison.Ordinal)
                  && model.CapturedRequestBodies[2].Contains("tool call failed", StringComparison.Ordinal)
                  && model.CapturedRequestBodies[2].Contains("检查配置", StringComparison.Ordinal),
                $"工具失败后的下一轮请求应包含 <task_plan_reminder> 与当前步骤：{model.CapturedRequestBodies[2]}");
            Check(chat.Messages.All(m => !(m.Content?.Contains("<task_plan_reminder>", StringComparison.Ordinal) ?? false)),
                "瞬态 <task_plan_reminder> 不得污染可见消息列表或落盘归档");
            Check(chat.TaskPlan.IsPaused, "回合 1 结束但步骤未全部完成时看板应进入 Paused 态");

            // 回合 2：用户说「继续」，请求尾部的 user 消息应携带 <task_plan_state>（state=paused）且 SystemChatMessage 依然字节一致
            chat.InputText = "继续";
            var turn2 = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => turn2.IsCompleted, 10000, "等待三层同步回合 2 完成超时");
            turn2.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();

            var reqTurn2 = model.CapturedRequestBodies[3];
            Check(string.Equals(sys1, ExtractFirstSystemMessage(reqTurn2), StringComparison.Ordinal),
                "跨回合同步 <task_plan_state> 不得改写 SystemChatMessage");
            Check(reqTurn2.Contains("<task_plan_state>", StringComparison.Ordinal)
                  && reqTurn2.Contains("state=paused", StringComparison.Ordinal)
                  && reqTurn2.Contains("1. [in_progress] 检查配置", StringComparison.Ordinal),
                $"回合 2 用户消息附录应包含当前暂停中的看板步骤：{reqTurn2}");

            // 回合 3：用户手动关闭看板后发新消息，应把「已被关闭」增量通知给模型
            chat.TaskPlan.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!chat.TaskPlan.HasPlan, "手动关闭后看板应立即隐藏");

            chat.InputText = "换个方向聊聊";
            var turn3 = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => turn3.IsCompleted, 10000, "等待三层同步回合 3 完成超时");
            turn3.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();

            var reqTurn3 = model.CapturedRequestBodies[4];
            Check(reqTurn3.Contains("cleared or dismissed", StringComparison.Ordinal),
                $"用户手动关闭看板后，下一轮应向模型通报看板已清空：{reqTurn3}");

            // 回合 4：看板状态未再变化，最新用户消息不应重复注入 <task_plan_state>
            chat.InputText = "再确认一句";
            var turn4 = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => turn4.IsCompleted, 10000, "等待三层同步回合 4 完成超时");
            turn4.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();

            var lastUserMsgTurn4 = ExtractLastUserMessage(model.CapturedRequestBodies[5]);
            Check(!lastUserMsgTurn4.Contains("<task_plan_state>", StringComparison.Ordinal),
                $"看板状态无变化时不应重复注入 <task_plan_state>：{lastUserMsgTurn4}");
        }
        finally
        {
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static string ExtractFirstSystemMessage(string requestBody)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(requestBody);
        foreach (var msg in doc.RootElement.GetProperty("messages").EnumerateArray())
        {
            if (msg.GetProperty("role").GetString() == "system")
            {
                return msg.GetProperty("content").GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static string ExtractLastUserMessage(string requestBody)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(requestBody);
        var last = string.Empty;
        foreach (var msg in doc.RootElement.GetProperty("messages").EnumerateArray())
        {
            if (msg.GetProperty("role").GetString() == "user")
            {
                last = msg.GetProperty("content").GetString() ?? string.Empty;
            }
        }
        return last;
    }

    private static ServiceProvider BuildServiceProvider(
        string root,
        AppConfig config,
        IToolApprovalPrompter? approvalPrompter = null,
        IAiToolApprovalEvaluator? approvalEvaluator = null)
    {
        var paths = new TemporaryPathService(root);
        var configService = new HeadlessConfigService(config);
        var sessions = new ConversationSessionAccessor();
        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IConfigService>(configService);
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<IConversationSessionAccessor>(sessions);
        services.AddSingleton<ISystemNotificationService>(new NoopNotificationService());
        services.AddSingleton<IAppForegroundProbe>(new AlwaysForegroundProbe());
        if (approvalPrompter != null) services.AddSingleton(approvalPrompter);
        if (approvalEvaluator != null) services.AddSingleton(approvalEvaluator);
        return services.BuildServiceProvider();
    }

    private static AppConfig BuildTestConfig(string endpoint, ProviderProtocol protocol, ToolApprovalMode approvalMode)
    {
        var config = new AppConfig
        {
            ToolApprovalMode = approvalMode,
            EnableMcp = false,
            EnableSkills = false,
            WebSearchEnabled = false,
            ImageGenerationEnabled = false,
            DocumentParserEnabled = false,
            PtcEnabled = false
        };
        config.ContextPolicy.AutoCompress = false;
        var provider = new OpenAiProviderConfiguration
        {
            Id = "task-plan-test-provider",
            ProviderPreset = "Custom",
            BaseUrl = endpoint,
            ApiKey = "task-plan-test-key",
            Protocol = protocol
        };
        provider.Models.Add(new ProviderModelDescriptor { Id = "task-plan-model", Capability = ModelCapability.Text });
        config.AiModels.Providers.Add(provider);
        config.AiModels.MainConversation.ProviderId = provider.Id;
        config.AiModels.MainConversation.Model = "task-plan-model";
        config.AiModels.Approval.ProviderId = provider.Id;
        config.AiModels.Approval.Model = "task-plan-model";
        return config;
    }

    private static string CreateTempRoot(string tag)
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-taskplan-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DisposeProvider(ServiceProvider provider)
    {
        var task = provider.DisposeAsync().AsTask();
        PumpUntil(() => task.IsCompleted, 5000, "释放测试 DI 容器超时");
        task.GetAwaiter().GetResult();
    }

    private static void CleanupRoot(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // 临时测试目录清理尽力而为，不掩盖断言结果。
        }
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"TaskPlanBarHeadlessTests: {failureMessage}");
            }
            Thread.Sleep(15);
        }
    }

    private static void AssertIconsResolved(Window window)
    {
        var missing = window.GetVisualDescendants()
            .OfType<PathIcon>()
            .Where(icon => icon.IsEffectivelyVisible && icon.Data is null)
            .ToArray();
        Check(missing.Length == 0, $"存在未解析的 PathIcon（数量={missing.Length}）");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("TaskPlanBarHeadlessTests: " + message);
    }

    private sealed class NoopNotificationService : ISystemNotificationService
    {
        public bool IsSupported => false;
        public Task ShowAsync(SystemNotificationRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WithdrawAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class AlwaysForegroundProbe : IAppForegroundProbe
    {
        public bool IsForeground => true;
    }

    private sealed class ThrowingApprovalPrompter : IToolApprovalPrompter
    {
        public int CallCount { get; private set; }
        public Task<ToolApprovalScope> PromptAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException($"update_steps 不应触发审批弹窗：{request.FunctionName}");
        }
    }

    private sealed class ThrowingApprovalEvaluator : IAiToolApprovalEvaluator
    {
        public int CallCount { get; private set; }
        public Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException($"update_steps 不应调用自动审批模型：{request.FunctionName}");
        }
    }

    private sealed class ScriptedTaskPlanModel : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _pump;
        private readonly SemaphoreSlim _gate = new(0, 8);
        private bool _stopping;
        private int _requestIndex;

        public string BaseUrl { get; }
        public bool GateBetweenRounds { get; set; }

        public ScriptedTaskPlanModel()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _pump = Task.Run(ServeLoopAsync);
        }

        public void ReleaseNextRound() => _gate.Release();

        private async Task ServeLoopAsync()
        {
            while (!_stopping)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }

                try
                {
                    using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    {
                        _ = await reader.ReadToEndAsync();
                    }

                    var idx = Interlocked.Increment(ref _requestIndex);
                    if (GateBetweenRounds && idx is 2 or 3)
                    {
                        await _gate.WaitAsync(TimeSpan.FromSeconds(10));
                    }

                    var sse = idx switch
                    {
                        1 => BuildToolCallSse("call_plan_1", """{"title":"检索改造","steps":[{"title":"梳理模块依赖","status":"in_progress","detail":"读取 3 个核心文件"},{"title":"搭建停靠看板","status":"pending"},{"title":"运行回归验证","status":"pending"}]}"""),
                        2 => BuildToolCallSse("call_plan_2", """{"steps":[{"title":"梳理模块依赖","status":"done"},{"title":"搭建停靠看板","status":"in_progress","detail":"编辑界面视图"},{"title":"运行回归验证","status":"pending"}]}"""),
                        3 => BuildToolCallSse("call_plan_3", """{"steps":[{"title":"梳理模块依赖","status":"done"},{"title":"搭建停靠看板","status":"done"},{"title":"运行回归验证","status":"done"}]}"""),
                        4 => BuildTextSse("三步任务已全部完成。"),
                        _ => BuildTextSse("不客气，随时找我。")
                    };

                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.OutputStream.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        }

        private static string BuildToolCallSse(string callId, string argsJson)
        {
            var escapedArgs = System.Text.Json.JsonSerializer.Serialize(argsJson);
            return
                $"data: {{\"id\":\"chatcmpl-{callId}\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"tool_calls\":[{{\"index\":0,\"id\":\"{callId}\",\"type\":\"function\",\"function\":{{\"name\":\"update_steps\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"id\":\"chatcmpl-{callId}\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":120,\"completion_tokens\":40,\"total_tokens\":160}}}}\n\n" +
                "data: [DONE]\n\n";
        }

        private static string BuildTextSse(string text)
        {
            var escaped = System.Text.Json.JsonSerializer.Serialize(text);
            return
                $"data: {{\"id\":\"chatcmpl-text\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{escaped}}},\"finish_reason\":null}}]}}\n\n" +
                "data: {\"id\":\"chatcmpl-text\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":20,\"total_tokens\":160}}\n\n" +
                "data: [DONE]\n\n";
        }

        public void Dispose()
        {
            _stopping = true;
            try { _listener.Stop(); _listener.Close(); } catch { }
            _gate.Dispose();
        }
    }

    private sealed class ScriptedContextSyncModel : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _pump;
        private bool _stopping;
        private int _requestIndex;

        public string BaseUrl { get; }
        public List<string> CapturedRequestBodies { get; } = [];

        public ScriptedContextSyncModel()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _pump = Task.Run(ServeLoopAsync);
        }

        private async Task ServeLoopAsync()
        {
            while (!_stopping)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }

                try
                {
                    string body;
                    using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    {
                        body = await reader.ReadToEndAsync();
                    }
                    lock (CapturedRequestBodies)
                    {
                        CapturedRequestBodies.Add(body);
                    }

                    var idx = Interlocked.Increment(ref _requestIndex);
                    var sse = idx switch
                    {
                        1 => BuildToolSse("c_sync_1", "update_steps", """{"title":"三步排查","steps":[{"title":"检查配置","status":"in_progress"},{"title":"修改逻辑","status":"pending"},{"title":"回归测试","status":"pending"}]}"""),
                        2 => BuildToolSse("c_sync_2", "read_system_file", """{"path":"/nonexistent/path/for-sync-test.txt"}"""),
                        3 => BuildTextSse("读取遇到一点问题，我先停在这里等确认。"),
                        _ => BuildTextSse("收到，已同步当前状态。")
                    };

                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.OutputStream.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        }

        private static string BuildToolSse(string callId, string toolName, string argsJson)
        {
            var escapedArgs = System.Text.Json.JsonSerializer.Serialize(argsJson);
            return
                $"data: {{\"id\":\"chatcmpl-{callId}\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"tool_calls\":[{{\"index\":0,\"id\":\"{callId}\",\"type\":\"function\",\"function\":{{\"name\":\"{toolName}\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"id\":\"chatcmpl-{callId}\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":120,\"completion_tokens\":30,\"total_tokens\":150}}}}\n\n" +
                "data: [DONE]\n\n";
        }

        private static string BuildTextSse(string text)
        {
            var escaped = System.Text.Json.JsonSerializer.Serialize(text);
            return
                $"data: {{\"id\":\"chatcmpl-text\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{escaped}}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"id\":\"chatcmpl-text\",\"object\":\"chat.completion.chunk\",\"created\":1760000000,\"model\":\"task-plan-model\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":140,\"completion_tokens\":20,\"total_tokens\":160}}}}\n\n" +
                "data: [DONE]\n\n";
        }

        public void Dispose()
        {
            _stopping = true;
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }
}
