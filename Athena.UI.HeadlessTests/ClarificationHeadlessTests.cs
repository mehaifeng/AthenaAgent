using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ModelMetadata;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ChatTool = OpenAI.Chat.ChatTool;

internal static class ClarificationHeadlessTests
{
    public static void Run()
    {
        VerifyRegistryVisibilityAndPromptInjection();
        VerifyEndToEndWizardBothProtocols();
        VerifySkipAndStopCancellation();
        VerifyMultiConversationNotificationAndLocalization();
        Console.WriteLine("[PASS] structured clarification (ask_user): dual-protocol loop, wizard UI, skip/stop, multi-session notifications, strict/automatic exemption and ActiveTurnDirective");
    }

    private static void VerifyRegistryVisibilityAndPromptInjection()
    {
        var root = CreateTempRoot("visibility");
        var provider = BuildServiceProvider(root, new AppConfig { ToolApprovalMode = ToolApprovalMode.Balanced },
            new RecordingNotificationService(), new StubForegroundProbe { IsForeground = true });
        try
        {
            var registry = provider.GetRequiredService<IFunctionRegistry>();

            var interactive = registry.GetToolDefinitions(allowInteractiveTools: true).Cast<ChatTool>().ToArray();
            var scheduled = registry.GetToolDefinitions(allowInteractiveTools: false).Cast<ChatTool>().ToArray();
            var explicitList = registry.GetToolDefinitions(["ask_user", "read_system_file"]).Cast<ChatTool>().ToArray();

            Check(interactive.Any(t => t.FunctionName == ClarificationFunctions.ToolName),
                "交互主对话工具列表必须包含 ask_user");
            Check(!scheduled.Any(t => t.FunctionName == ClarificationFunctions.ToolName),
                "无人值守/定时任务工具列表必须隐藏 ask_user");
            Check(!explicitList.Any(t => t.FunctionName == ClarificationFunctions.ToolName),
                "子代理/维护显式白名单必须结构性排除 ask_user");

            var configService = provider.GetRequiredService<IConfigService>();
            var chatService = new OpenAIChatService(
                configService.Load(),
                provider.GetRequiredService<IPromptService>(),
                configService: configService,
                functionRegistry: registry,
                metadataResolver: new ModelMetadataResolver(new ModelIdentityMatcher()));

            var baselineCtx = new ConversationContext { ConversationId = "conv-baseline" };
            baselineCtx.AddUserMessage("普通提问", id: "u-base");
            var baselineSystem = chatService.BuildRawContext(baselineCtx).First(e => e.Role == "system").FullText;

            var interactiveCtx = new ConversationContext { ConversationId = "conv-directive" };
            interactiveCtx.AddUserMessage("帮我规划导出功能", id: "u-plan");
            interactiveCtx.TurnWireAppendices["u-plan"] = "<turn_mode scope=\"this_turn_only\">\n# Plan Mode\nInvestigate first, then call ask_user before writing code.\n</turn_mode>";
            var interactiveRaw = chatService.BuildRawContext(interactiveCtx);
            var interactiveSystem = interactiveRaw.First(e => e.Role == "system").FullText;
            var interactiveUser = interactiveRaw.First(e => e.Role == "user").FullText;
            Check(interactiveSystem.Contains("# Structured Clarification (`ask_user`)", StringComparison.Ordinal),
                "交互对话系统提示词应注入 ClarificationPolicy");
            Check(string.Equals(baselineSystem, interactiveSystem, StringComparison.Ordinal),
                "单回合模式指令不得改写 SystemChatMessage，以保护跨回合 KV 前缀缓存");
            Check(interactiveUser.Contains("# Plan Mode", StringComparison.Ordinal),
                "单回合模式指令应附着在目标 user 消息的 TurnWireAppendices 中");

            var scheduledCtx = new ConversationContext
            {
                ConversationId = "conv-cron",
                ScheduledInstruction = "每晚汇总日志"
            };
            scheduledCtx.AddUserMessage("每晚汇总日志");
            var scheduledSystem = chatService.BuildRawContext(scheduledCtx).First(e => e.Role == "system").FullText;
            Check(!scheduledSystem.Contains("# Structured Clarification (`ask_user`)", StringComparison.Ordinal),
                "定时任务系统提示词不应注入 ClarificationPolicy");
        }
        finally
        {
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyEndToEndWizardBothProtocols()
    {
        var cases = new (ProviderProtocol Protocol, ToolApprovalMode Mode)[]
        {
            (ProviderProtocol.ChatCompletions, ToolApprovalMode.Strict),
            (ProviderProtocol.Responses, ToolApprovalMode.Automatic)
        };

        foreach (var (protocol, mode) in cases)
        {
            RunEndToEndWizardCase(protocol, mode);
        }
    }

    private static void RunEndToEndWizardCase(ProviderProtocol protocol, ToolApprovalMode mode)
    {
        var root = CreateTempRoot($"e2e-{protocol}-{mode}");
        var notifications = new RecordingNotificationService();
        var foreground = new StubForegroundProbe { IsForeground = true };
        var throwingApprovalPrompter = new ThrowingApprovalPrompter();
        var throwingApprovalJudge = new CountingThrowingApprovalEvaluator();

        using var model = new ScriptedClarificationModel(protocol, modeName: $"{protocol}-{mode}");
        var config = BuildTestConfig(model.BaseUrl, protocol, mode);
        config.ExecutionAnalysisEnabled = true;

        var provider = BuildServiceProvider(root, config, notifications, foreground, throwingApprovalPrompter, throwingApprovalJudge);
        try
        {
            var localization = provider.GetRequiredService<ILocalizationService>();
            localization.SwitchLanguage("zh-CN");

            var queue = provider.GetRequiredService<ClarificationQueueViewModel>();
            var registry = provider.GetRequiredService<IFunctionRegistry>();
            var sessions = provider.GetRequiredService<IConversationSessionAccessor>();
            var configService = provider.GetRequiredService<IConfigService>();
            var chatService = new OpenAIChatService(
                config,
                provider.GetRequiredService<IPromptService>(),
                conversationSessionAccessor: sessions,
                configService: configService,
                functionRegistry: registry,
                metadataResolver: new ModelMetadataResolver(new ModelIdentityMatcher()));

            using var chat = new MainConversationViewModel(
                chatService,
                configService,
                provider.GetRequiredService<IPromptService>(),
                registry,
                tokenService: null,
                localizationService: localization,
                sessionAccessor: sessions,
                executionCoordinator: provider.GetRequiredService<ConversationExecutionCoordinator>());

            queue.ShowConversation(chat.ConversationId);

            var view = new MainConversationView
            {
                DataContext = chat,
                ClarificationQueue = queue
            };
            var window = new Window { Content = view, Width = 1000, Height = 760 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var host = view.FindControl<StackPanel>("InlineInteractionHost")!;
                var cardHost = view.FindControl<ClarificationQueueView>("InlineClarificationQueue")!;
                Check(!cardHost.IsVisible && host.Bounds.Height < 0.5,
                    "无待澄清项时 InlineInteractionHost 高度必须完全折叠为 0");

                chat.InputText = "帮我设计一个导出功能";
                var sendTask = chat.SendMessageCommand.ExecuteAsync(null);

                PumpUntil(() => queue.HasVisiblePending && cardHost.IsEffectivelyVisible,
                    8000, $"[{protocol}/{mode}] 等待 ask_user 分步澄清卡片出现超时");

                AssertIconsResolved(window);
                Check(throwingApprovalPrompter.CallCount == 0 && throwingApprovalJudge.CallCount == 0,
                    $"[{protocol}/{mode}] ask_user 绝不能触发套娃审批弹窗或审批模型调用");

                var session = queue.ActiveSession!;
                Check(session.IsMultiQuestion && session.StepProgressText == "1 / 2",
                    $"[{protocol}] 初始步骤应为 1 / 2，实际 {session.StepProgressText}");
                Check(!session.CanSubmit, "未回答完所有问题前不允许提交");
                Check(session.CurrentQuestion.Options[0].IsRecommended
                    && session.CurrentQuestion.Options[0].DisplayLabel == "Markdown",
                    "首选项应带推荐标记且剥离 (Recommended) 后缀");

                var captureDir = protocol == ProviderProtocol.ChatCompletions
                    ? Environment.GetEnvironmentVariable("ATHENA_CLARIFY_CAPTURE_DIR")
                    : null;

                // 截第 1 题单选浅色态（带副标题与推荐徽章）
                CaptureFrame(window, captureDir, "clarification-step1-light.png");

                // 第 1 题（单选）点击推荐项 -> 自动推进至第 2 题
                session.CurrentQuestion.Options[0].SelectCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(session.CurrentIndex == 1 && session.StepProgressText == "2 / 2",
                    $"[{protocol}] 多题第 1 题单选后应自动推进到 2 / 2，实际 {session.StepProgressText}");

                // 测试顶部步骤条回看修改再切回
                session.Questions[0].SelectThisStepCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(session.CurrentIndex == 0, "点击步骤胶囊应可回看第 1 题");
                session.NextCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(session.CurrentIndex == 1, "点击下一题应回到第 2 题");

                // 第 2 题（多选）：勾选第 1 项并填写自定义补充输入
                session.CurrentQuestion.Options[0].SelectCommand.Execute(null);
                session.CurrentQuestion.CustomText = "包含 CSV 导出";
                Dispatcher.UIThread.RunJobs();
                Check(session.CanSubmit, "两题均作答后提交按钮必须启用");

                var submitButton = cardHost.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Name == "ClarificationSubmitButton");
                Check(submitButton.IsEffectivelyEnabled && submitButton.Command is not null
                    && submitButton.Command.CanExecute(submitButton.CommandParameter),
                    $"[{protocol}] 提交按钮必须绑定有效 Command 且处于启用状态");

                CaptureFrame(window, captureDir, "clarification-step2-light.png");

                // 如开启截图目录，临时切到深色主题拍一张「其他（手动输入）」展开态，再恢复状态继续提交
                if (!string.IsNullOrWhiteSpace(captureDir))
                {
                    var previousWindowTheme = window.RequestedThemeVariant;
                    try
                    {
                        session.Questions[0].SelectThisStepCommand.Execute(null);
                        session.CurrentQuestion.SelectCustomCommand.Execute(null);
                        session.CurrentQuestion.CustomText = "希望同时输出 JSON 与 Markdown 两种格式";
                        window.RequestedThemeVariant = ThemeVariant.Dark;
                        Dispatcher.UIThread.RunJobs();
                        CaptureFrame(window, captureDir, "clarification-other-dark.png");
                    }
                    finally
                    {
                        window.RequestedThemeVariant = previousWindowTheme;
                        session.Questions[0].Options[0].SelectCommand.Execute(null);
                        Dispatcher.UIThread.RunJobs();
                    }
                }

                submitButton.Command!.Execute(submitButton.CommandParameter);

                PumpUntil(() => sendTask.IsCompleted && !chat.IsSending,
                    8000, $"[{protocol}] 提交回答后对话未在预期内完成");
                sendTask.GetAwaiter().GetResult();

                Check(!queue.HasPending && !cardHost.IsVisible, "提交后澄清卡片应彻底消失");
                Check(model.RequestCount == 2, $"[{protocol}] 应完成 2 轮模型请求（提问+续跑），实际 {model.RequestCount}");
                Check(model.SecondRequestBody.Contains("Markdown (Recommended)", StringComparison.Ordinal)
                    && model.SecondRequestBody.Contains("包含 CSV 导出", StringComparison.Ordinal),
                    $"[{protocol}] 第二轮请求必须收到用户的真实选择与自定义文本");

                var assistant = chat.Messages.Last(m => m.Role == "assistant" && !m.IsHidden);
                Check(assistant.Content.Contains("澄清完毕", StringComparison.Ordinal),
                    $"[{protocol}] 最终助手回复应正常输出：{assistant.Content}");
                var toolEntry = assistant.Segments
                    .Where(s => s.IsToolCallGroup)
                    .SelectMany(s => s.ToolCalls)
                    .Single(t => t.Name == ClarificationFunctions.ToolName);
                Check(toolEntry.Status == ToolCallStatus.Success, "ask_user 工具行状态应为成功");
                Check(toolEntry.Summary.Contains("导出方案", StringComparison.Ordinal) && toolEntry.Summary.Contains("2", StringComparison.Ordinal),
                    $"ask_user 工具行摘要应包含标题与题数：{toolEntry.Summary}");
                Check(toolEntry.Result.Contains("包含 CSV 导出", StringComparison.Ordinal)
                    && !toolEntry.Result.Contains("\"status\"", StringComparison.Ordinal),
                    $"ask_user 展开结果应为可读 Q&A 文本而非冗余 JSON：{toolEntry.Result}");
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

    private static void VerifySkipAndStopCancellation()
    {
        var root = CreateTempRoot("skip-stop");
        using var model = new ScriptedClarificationModel(ProviderProtocol.ChatCompletions, modeName: "skip-stop");
        var config = BuildTestConfig(model.BaseUrl, ProviderProtocol.ChatCompletions, ToolApprovalMode.Balanced);
        var provider = BuildServiceProvider(root, config, new RecordingNotificationService(), new StubForegroundProbe { IsForeground = true });

        var queue = provider.GetRequiredService<ClarificationQueueViewModel>();
        var registry = provider.GetRequiredService<IFunctionRegistry>();
        var sessions = provider.GetRequiredService<IConversationSessionAccessor>();
        var configService = provider.GetRequiredService<IConfigService>();
        var chatService = new OpenAIChatService(
            config,
            provider.GetRequiredService<IPromptService>(),
            conversationSessionAccessor: sessions,
            configService: configService,
            functionRegistry: registry,
            metadataResolver: new ModelMetadataResolver(new ModelIdentityMatcher()));

        using var chat = new MainConversationViewModel(
            chatService,
            configService,
            provider.GetRequiredService<IPromptService>(),
            registry,
            tokenService: null,
            localizationService: provider.GetRequiredService<ILocalizationService>(),
            sessionAccessor: sessions,
            executionCoordinator: provider.GetRequiredService<ConversationExecutionCoordinator>());

        queue.ShowConversation(chat.ConversationId);
        try
        {
            // 1) 跳过路径：不报错、返回 status=skipped，模型继续完成回复
            chat.InputText = "帮我写个脚本";
            var skipTurn = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => queue.HasVisiblePending, 8000, "跳过场景：等待澄清卡片超时");
            queue.ActiveSession!.SkipCommand.Execute(null);
            PumpUntil(() => skipTurn.IsCompleted && !chat.IsSending, 8000, "跳过场景：等待回合收尾超时");
            skipTurn.GetAwaiter().GetResult();

            Check(!queue.HasPending, "跳过后卡片应移除");
            Check(model.SecondRequestBody.Contains("skipped", StringComparison.Ordinal)
                && model.SecondRequestBody.Contains("User skipped clarification", StringComparison.Ordinal),
                $"跳过后工具结果必须带 skipped 状态与说明：{model.SecondRequestBody}");
            var skipEntry = chat.Messages
                .SelectMany(m => m.Segments)
                .Where(s => s.IsToolCallGroup)
                .SelectMany(s => s.ToolCalls)
                .Last(t => t.Name == ClarificationFunctions.ToolName);
            Check(skipEntry.Status == ToolCallStatus.Success, "用户跳过不应显示红叉失败状态");

            // 2) 停止/取消路径：卡片立即可撤，不卡死，且会话可继续发下一轮
            model.ResetRounds();
            chat.InputText = "再来一个模糊需求";
            var stopTurn = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => queue.HasVisiblePending, 8000, "取消场景：等待澄清卡片超时");
            chat.StopResponseCommand.Execute(null);
            PumpUntil(() => stopTurn.IsCompleted && !chat.IsSending && !queue.HasPending, 8000,
                "点击停止后澄清卡片与当前回合必须立刻干净结束");
            stopTurn.GetAwaiter().GetResult();
            Check(!queue.HasPending && !queue.HasVisiblePending, "停止后队列必须清空无残留");
        }
        finally
        {
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyMultiConversationNotificationAndLocalization()
    {
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var notifications = new RecordingNotificationService();
        var foreground = new StubForegroundProbe { IsForeground = false };
        var sessions = new ConversationSessionAccessor();
        var queue = new ClarificationQueueViewModel(sessions, Log.Logger, localization, notifications, foreground);

        try
        {
            queue.ShowConversation("conv-A");
            var reqB = new UserClarificationRequest(
                "req-b",
                "conv-B",
                null,
                [
                    new UserClarificationQuestion(
                        0, "范围", "是否包含单元测试？", false,
                        [
                            new UserClarificationOption("包含", "包含", "推荐同时补齐", true),
                            new UserClarificationOption("仅实现", "仅实现", null, false)
                        ])
                ]);

            Task<UserClarificationResponse> promptTask;
            using (sessions.Enter("conv-B"))
            {
                promptTask = queue.PromptAsync(reqB, CancellationToken.None);
            }

            PumpUntil(() => queue.HasPending && notifications.Shown.Count == 1, 5000,
                "后台会话 B 发起澄清应入队并触发系统通知");

            Check(!queue.HasVisiblePending && queue.ActiveSession == null,
                "正在查看会话 A 时绝不能误显会话 B 的澄清卡片");
            Check(notifications.Shown[0].Key == "athena.user-clarification"
                && notifications.Shown[0].Urgency == SystemNotificationUrgency.Critical,
                "澄清通知必须使用专用 key 与 Critical 紧急度");

            // 切到会话 B 后卡片可见，并测试「其他（手动输入）」逃生通道与双语切换
            queue.ShowConversation("conv-B");
            Dispatcher.UIThread.RunJobs();
            Check(queue.HasVisiblePending && queue.ActiveSession!.Request.RequestId == "req-b",
                "切回会话 B 后必须立刻显示对应澄清卡片");

            var zhTitle = queue.ActiveSession!.DisplayTitle;
            localization.SwitchLanguage("en-US");
            Dispatcher.UIThread.RunJobs();
            var enTitle = queue.ActiveSession.DisplayTitle;
            Check(zhTitle != enTitle && enTitle == "Clarification needed",
                $"切换语言应实时刷新卡片默认标题：zh={zhTitle}, en={enTitle}");

            // 选择「其他（手动输入）」并提交
            queue.ActiveSession.CurrentQuestion.SelectCustomCommand.Execute(null);
            Check(queue.ActiveSession.CurrentQuestion.IsCustomSelected && !queue.ActiveSession.CanSubmit,
                "选中其他但未输入内容前不可提交");
            queue.ActiveSession.CurrentQuestion.CustomText = "先写核心单测";
            Check(queue.ActiveSession.CanSubmit, "填写自定义文本后应允许提交");

            // 通过键盘快捷键 Enter 提交
            var view = new ClarificationQueueView { DataContext = queue };
            var win = new Window { Content = view, Width = 680, Height = 420 };
            try
            {
                win.Show();
                Dispatcher.UIThread.RunJobs();
                AssertIconsResolved(win);
                view.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.None
                });
                PumpUntil(() => promptTask.IsCompleted && notifications.Withdrawn.Contains("athena.user-clarification"),
                    5000, "提交后应完成 Promise 并撤回系统通知");
            }
            finally
            {
                win.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var result = promptTask.GetAwaiter().GetResult();
            Check(result.Outcome == UserClarificationOutcome.Answered
                && result.Answers.Count == 1
                && result.Answers[0].SelectedOptions.Count == 0
                && result.Answers[0].CustomText == "先写核心单测",
                "自定义输入提交结果应准确无误");
        }
        finally
        {
            localization.SwitchLanguage("zh-CN");
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static ServiceProvider BuildServiceProvider(
        string root,
        AppConfig config,
        ISystemNotificationService notifications,
        IAppForegroundProbe foreground,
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
        services.AddSingleton(notifications);
        services.AddSingleton(foreground);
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
            Id = "clarify-test-provider",
            ProviderPreset = "Custom",
            BaseUrl = endpoint,
            ApiKey = "clarify-test-key-not-real",
            Protocol = protocol
        };
        provider.Models.Add(new ProviderModelDescriptor { Id = "clarify-model", Capability = ModelCapability.Text });
        config.AiModels.Providers.Add(provider);
        config.AiModels.MainConversation.ProviderId = provider.Id;
        config.AiModels.MainConversation.Model = "clarify-model";
        config.AiModels.Approval.ProviderId = provider.Id;
        config.AiModels.Approval.Model = "clarify-model";
        return config;
    }

    private static string CreateTempRoot(string tag)
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-clarify-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void CaptureFrame(Window window, string? captureDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(captureDir)) return;
        Directory.CreateDirectory(captureDir);
        using var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException($"Clarification window did not render for {fileName}.");
        using var stream = File.Create(Path.Combine(captureDir, fileName));
        frame.Save(stream, PngBitmapEncoderOptions.Default);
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
            // 临时测试目录清理尽力而为，不掩盖真实断言结果。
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
                throw new TimeoutException($"ClarificationHeadlessTests: {failureMessage}");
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
        if (!condition) throw new InvalidOperationException("ClarificationHeadlessTests: " + message);
    }

    private sealed class ThrowingApprovalPrompter : IToolApprovalPrompter
    {
        public int CallCount { get; private set; }
        public Task<ToolApprovalScope> PromptAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException($"ask_user 不应触发审批弹窗：{request.FunctionName}");
        }
    }

    private sealed class CountingThrowingApprovalEvaluator : IAiToolApprovalEvaluator
    {
        public int CallCount { get; private set; }
        public Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException($"ask_user 不应调用自动审批模型：{request.FunctionName}");
        }
    }

    private sealed class ScriptedClarificationModel : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _pump;
        private readonly ProviderProtocol _protocol;
        private readonly string _modeName;
        private bool _stopping;

        public string BaseUrl { get; }
        public int RequestCount { get; private set; }
        public string SecondRequestBody { get; private set; } = string.Empty;

        private const string AskArgs =
            "{\"title\":\"导出方案\",\"questions\":[" +
            "{\"header\":\"格式\",\"question\":\"优先输出哪种格式？\",\"options\":[" +
            "{\"label\":\"Markdown (Recommended)\",\"description\":\"易读易版本管理\",\"recommended\":true}," +
            "{\"label\":\"PDF\",\"description\":\"适合打印分发\"}" +
            "]}," +
            "{\"header\":\"范围\",\"question\":\"导出包含哪些内容？\",\"allowMultiple\":true,\"options\":[" +
            "{\"label\":\"正文消息\",\"recommended\":true}," +
            "{\"label\":\"工具调用记录\"}" +
            "]}" +
            "]}";

        public ScriptedClarificationModel(ProviderProtocol protocol, string modeName)
        {
            _protocol = protocol;
            _modeName = modeName;
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _pump = Task.Run(PumpAsync);
        }

        public void ResetRounds()
        {
            RequestCount = 0;
            SecondRequestBody = string.Empty;
        }

        private async Task PumpAsync()
        {
            try
            {
                while (!_stopping)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                    var rawBody = await reader.ReadToEndAsync();
                    RequestCount++;
                    if (RequestCount == 2) SecondRequestBody = rawBody;

                    var isResponses = context.Request.Url!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal);
                    var output = isResponses ? BuildResponsesSse(RequestCount == 1) : BuildChatSse(RequestCount == 1);
                    var bytes = Encoding.UTF8.GetBytes(output);
                    context.Response.ContentType = "text/event-stream";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            }
            catch (HttpListenerException) when (_stopping) { }
            catch (ObjectDisposedException) when (_stopping) { }
        }

        private static string Sse(object payload) => "data: " + JsonSerializer.Serialize(payload) + "\n\n";

        private string BuildChatSse(bool askRound)
        {
            if (askRound)
            {
                var chunk = new
                {
                    id = "chat_clarify_1",
                    @object = "chat.completion.chunk",
                    created = 1785580000,
                    model = "clarify-model",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            delta = new
                            {
                                role = "assistant",
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        index = 0,
                                        id = "call_ask_1",
                                        type = "function",
                                        function = new { name = ClarificationFunctions.ToolName, arguments = AskArgs }
                                    }
                                }
                            },
                            finish_reason = "tool_calls"
                        }
                    },
                    usage = new { prompt_tokens = 120, completion_tokens = 40, total_tokens = 160 }
                };
                return Sse(chunk) + "data: [DONE]\n\n";
            }

            var finalChunk = new
            {
                id = "chat_clarify_2",
                @object = "chat.completion.chunk",
                created = 1785580001,
                model = "clarify-model",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = new { role = "assistant", content = $"澄清完毕（{_modeName}），已按你的选择生成方案。" },
                        finish_reason = "stop"
                    }
                },
                usage = new { prompt_tokens = 200, completion_tokens = 30, total_tokens = 230 }
            };
            return Sse(finalChunk) + "data: [DONE]\n\n";
        }

        private string BuildResponsesSse(bool askRound)
        {
            if (askRound)
            {
                var item = new
                {
                    id = "fc_ask_1",
                    type = "function_call",
                    status = "completed",
                    call_id = "call_ask_1",
                    name = ClarificationFunctions.ToolName,
                    arguments = AskArgs
                };
                var response = new
                {
                    id = "resp_ask_1",
                    @object = "response",
                    created_at = 1785580000,
                    status = "completed",
                    model = "clarify-model",
                    output = new[] { item },
                    usage = new { input_tokens = 120, output_tokens = 40, total_tokens = 160 }
                };
                return Sse(new { type = "response.created", sequence_number = 0, response = new { id = "resp_ask_1", @object = "response", created_at = 1785580000, status = "in_progress", model = "clarify-model", output = Array.Empty<object>() } })
                    + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = "fc_ask_1", type = "function_call", status = "in_progress", call_id = "call_ask_1", name = ClarificationFunctions.ToolName, arguments = "" } })
                    + Sse(new { type = "response.function_call_arguments.delta", sequence_number = 2, item_id = "fc_ask_1", output_index = 0, delta = AskArgs })
                    + Sse(new { type = "response.function_call_arguments.done", sequence_number = 3, item_id = "fc_ask_1", output_index = 0, arguments = AskArgs })
                    + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item })
                    + Sse(new { type = "response.completed", sequence_number = 5, response })
                    + "data: [DONE]\n\n";
            }

            var finalText = $"澄清完毕（{_modeName}），已按你的选择生成方案。";
            var msgItem = new
            {
                id = "msg_clarify_final",
                type = "message",
                status = "completed",
                role = "assistant",
                content = new[] { new { type = "output_text", text = finalText, annotations = Array.Empty<object>() } }
            };
            var finalResp = new
            {
                id = "resp_ask_2",
                @object = "response",
                created_at = 1785580001,
                status = "completed",
                model = "clarify-model",
                output = new[] { msgItem },
                usage = new { input_tokens = 200, output_tokens = 30, total_tokens = 230 }
            };
            return Sse(new { type = "response.created", sequence_number = 0, response = new { id = "resp_ask_2", @object = "response", created_at = 1785580001, status = "in_progress", model = "clarify-model", output = Array.Empty<object>() } })
                + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = "msg_clarify_final", type = "message", status = "in_progress", role = "assistant", content = Array.Empty<object>() } })
                + Sse(new { type = "response.output_text.delta", sequence_number = 2, item_id = "msg_clarify_final", output_index = 0, content_index = 0, delta = finalText })
                + Sse(new { type = "response.output_text.done", sequence_number = 3, item_id = "msg_clarify_final", output_index = 0, content_index = 0, text = finalText })
                + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item = msgItem })
                + Sse(new { type = "response.completed", sequence_number = 5, response = finalResp })
                + "data: [DONE]\n\n";
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Close();
            try { _pump.Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException)
            {
                // 监听关闭时的预期取消异常。
            }
        }
    }
}
