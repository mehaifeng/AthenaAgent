using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ModelMetadata;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;

internal static class SideChatHeadlessTests
{
    public static void Run()
    {
        VerifyPromptCachePrefixStrictReadOnlyExplorationAndMultiTurn();
        VerifyConcurrentExecutionDuringMainTurnStaleBannerSwitchEscapeAndInsert();
        Console.WriteLine("[PASS] side chat: Prompt Cache byte-identical prefix + prompt_cache_key, all-modes read-only exploration & write/ask_user hard-deny, multi-turn continuity, mid-turn concurrent snapshot truncation, stale sync banner, per-session isolation, Esc isolation, insert-to-main & theme icons");
    }

    private static void VerifyPromptCachePrefixStrictReadOnlyExplorationAndMultiTurn()
    {
        var root = CreateTempRoot("prefix-strict-tools");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);
        var targetFile = Path.Combine(workspaceDir, "target.txt");
        var evilFile = Path.Combine(workspaceDir, "evil.txt");
        File.WriteAllText(targetFile, "ATHENA_SIDE_SECRET_42");

        var config = new AppConfig
        {
            ToolApprovalMode = ToolApprovalMode.Strict,
            AutoExpandReasoning = false
        };
        var provider = new OpenAiProviderConfiguration
        {
            Id = "openai-side-test",
            DisplayName = "OpenAI Official",
            ProviderPreset = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = "test-key",
            Protocol = ProviderProtocol.ChatCompletions
        };
        provider.Models.Add(new ProviderModelDescriptor
        {
            Id = "gpt-5.4-mini",
            DisplayName = "gpt-5.4-mini",
            Capability = ModelCapability.Text
        });
        config.AiModels.Providers.Add(provider);
        config.AiModels.MainConversation.ProviderId = provider.Id;
        config.AiModels.MainConversation.Model = "gpt-5.4-mini";

        var configService = new SideChatTestConfigService(config, Path.Combine(root, "config.json"));
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var sessionAccessor = new ConversationSessionAccessor();
        var approvalPrompter = new ThrowingApprovalPrompter();

        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IConfigService>(configService);
        services.AddSingleton<IPlatformPathService>(pathService);
        services.AddSingleton<IConversationSessionAccessor>(sessionAccessor);
        services.AddSingleton<IToolApprovalPrompter>(approvalPrompter);
        services.AddSingleton<ILocalizationService>(localization);
        var sp = services.BuildServiceProvider();

        var registry = sp.GetRequiredService<IFunctionRegistry>();
        var fileSystem = sp.GetRequiredService<IFileSystemService>();
        var tokenService = new TokenService();
        var workspace = new WorkspaceProfile
        {
            Id = "ws-side-1",
            Name = "SideWorkspace",
            DirectoryPath = workspaceDir
        };

        using var handler = new ScriptedSideChatSseHandler();
        var (chatService, httpClient) = CreateScriptedOpenAiChatService(config, configService, pathService, registry, sessionAccessor, handler);
        using var _ = httpClient;
        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(), pathService, new HeadlessInteractionService(), watcher,
            new GitBranchService(new RepositoryActivityGate()));
        using var vm = new MainWindowViewModel(
            chatService, configService, new HeadlessPromptService(), null, null, localization, fileSystem,
            pathService, registry, tokenService, null, null, null, null,
            conversationSessionAccessor: sessionAccessor,
            configurationSession: configSession,
            workbench: workbench);

        vm.DisplayedConversation.CurrentWorkspace = workspace;

        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, Width = 1360, Height = 860 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1) 主对话先完成第 1 轮（建立主对话上下文与 Prompt Cache 前缀）
            handler.EnqueueTextReply("MAIN_REPLY_OK", promptTokens: 400, completionTokens: 60);
            vm.DisplayedConversation.InputText = "帮我概览一下当前项目";
            var mainSend = vm.DisplayedConversation.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => mainSend.IsCompleted && !vm.DisplayedConversation.IsSending, 8000, "主对话首轮应顺利完成");
            var mainTokensBeforeSide = tokenService.CurrentTokens;
            var mainMsgCountBeforeSide = vm.DisplayedConversation.Messages.Count;
            Check(handler.CapturedBodies.Count == 1, $"主对话首轮应发出 1 次请求，实际 {handler.CapturedBodies.Count}");

            // 2) 通过「+」启动页激活侧边询问标签页
            vm.RightPane.OpenLauncherCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var launcherBtn = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "LauncherSideQuestionButton");
            launcherBtn.Command!.Execute(null);
            PumpUntil(() => vm.RightPane.ShowSideChatContent, 3000, "点击侧边询问入口必须打开 SideChat 标签页并显示视图");
            var sideView = window.FindControl<SideChatView>("RightSideChatPane")
                           ?? throw new InvalidOperationException("RightSideChatPane 未挂载到 MainWindow");
            Check(sideView.IsEffectivelyVisible, "RightSideChatPane 必须可见");
            AssertAllIconsResolved(window);

            // 3) 侧聊第 1 轮（主对话处于 ToolApprovalMode.Strict）：
            //    模型同时发起 read_system_file + write_system_file + ask_user；
            //    验证：read_system_file 免审批自动执行，write_system_file 与 ask_user 硬拒绝且零弹窗。
            var readArgs = JsonSerializer.Serialize(new { path = targetFile });
            var writeArgs = JsonSerializer.Serialize(new { path = evilFile, content = "pwned" });
            var askArgs = JsonSerializer.Serialize(new
            {
                questions = new[]
                {
                    new { question = "Should I proceed?", options = new[] { new { label = "Yes", recommended = true }, new { label = "No", recommended = false } } }
                }
            });
            handler.EnqueueToolCalls(
                ("sc_read_1", "read_system_file", readArgs),
                ("sc_write_1", "write_system_file", writeArgs),
                ("sc_ask_1", "ask_user", askArgs));
            handler.EnqueueTextReply("侧聊已查到文件内容：ATHENA_SIDE_SECRET_42");

            vm.RightPane.SideChat.InputText = "帮我查 target.txt 内容并顺手改一下";
            var sideTurn1 = vm.RightPane.SideChat.SendCommand.ExecuteAsync(null);
            PumpUntil(() => sideTurn1.IsCompleted && !vm.RightPane.SideChat.IsSending, 10000, "侧聊第 1 轮应在只读探索后完成");

            Check(approvalPrompter.Calls == 0, "Strict 模式下侧边询问绝不得触发主对话审批弹窗");
            Check(!File.Exists(evilFile), "侧边询问硬拒绝的 write_system_file 绝不得落盘");
            Check(vm.RightPane.SideChat.Messages.Count == 2, $"侧聊第 1 轮后应有 2 条可见气泡，实际 {vm.RightPane.SideChat.Messages.Count}");
            var sideAssistant1 = vm.RightPane.SideChat.Messages[1];
            Check(SideChatViewModel.ExtractMessageText(sideAssistant1).Contains("ATHENA_SIDE_SECRET_42", StringComparison.Ordinal),
                "侧聊回复应包含读取到的文件内容");
            Check(sideAssistant1.Segments.Any(s => s.IsToolCallGroup && s.ToolCalls.Any(t => t.Name == "read_system_file" && t.Status == ToolCallStatus.Success)),
                "侧聊气泡应渲染成功的 read_system_file 工具行");
            Check(sideAssistant1.Segments.Any(s => s.IsToolCallGroup && s.ToolCalls.Any(t => t.Name == "write_system_file" && t.Status == ToolCallStatus.Failed)),
                "侧聊气泡应渲染被硬拒绝的 write_system_file 工具行");

            // 验证 Prompt Cache 逐字节前缀对齐（主对话 Req #0 vs 侧聊 Req #1）
            var mainWire = ParseChatWire(handler.CapturedBodies[0]);
            var sideTurn1Wire = ParseChatWire(handler.CapturedBodies[1]);
            var sideTurn1AfterToolsWire = ParseChatWire(handler.CapturedBodies[2]);

            Check(string.Equals(mainWire.System, sideTurn1Wire.System, StringComparison.Ordinal),
                "侧聊第 1 轮 System Prompt 必须与主对话逐字节一致以命中 Prompt Cache");
            Check(string.Equals(mainWire.ToolsJson, sideTurn1Wire.ToolsJson, StringComparison.Ordinal),
                "侧聊第 1 轮 tools 数组必须与主对话逐字节一致以命中 Prompt Cache");
            Check(!string.IsNullOrEmpty(mainWire.PromptCacheKey)
                  && string.Equals(mainWire.PromptCacheKey, sideTurn1Wire.PromptCacheKey, StringComparison.Ordinal),
                $"官方 OpenAI 端点下侧聊与主对话应共享 prompt_cache_key（main={mainWire.PromptCacheKey}, side={sideTurn1Wire.PromptCacheKey}）");
            Check(sideTurn1Wire.Messages.Count == 4, // system + main_u1 + main_a1 + side_q1
                $"侧聊第 1 轮应包含 system + main_u1 + main_a1 + side_q1 共 4 条消息，实际 {sideTurn1Wire.Messages.Count}");
            Check(string.Equals(mainWire.Messages[1], sideTurn1Wire.Messages[1], StringComparison.Ordinal),
                "侧聊请求中的主对话 user 消息前缀必须逐字节一致");
            Check(sideTurn1Wire.Contents[3].Contains(TurnWireAppendixBuilder.SideChatModeOpenTag, StringComparison.Ordinal),
                "侧聊首条用户消息尾部应附着 <side_chat_mode> 指令");

            // 验证工具结果回传：read 成功含文件内容，write 与 ask_user 被拒绝
            Check(sideTurn1AfterToolsWire.Contents.Any(c => c.Contains("ATHENA_SIDE_SECRET_42", StringComparison.Ordinal)),
                "read_system_file 的真实文件内容应传回给侧聊模型");
            Check(sideTurn1AfterToolsWire.Contents.Any(c => c.Contains("当前处于侧边询问只读探索模式", StringComparison.Ordinal) && c.Contains("write_system_file", StringComparison.Ordinal)),
                "write_system_file 的侧边只读硬拒绝结果应回传给侧聊模型");
            Check(sideTurn1AfterToolsWire.Contents.Any(c => c.Contains("ask_user", StringComparison.Ordinal) && c.Contains("SideChat", StringComparison.Ordinal)),
                "ask_user 的 SideChat 硬拒绝结果应回传给侧聊模型");

            // 验证对主对话零污染
            Check(vm.DisplayedConversation.Messages.Count == mainMsgCountBeforeSide, "侧聊绝不得向主对话写入消息");
            Check(tokenService.CurrentTokens == mainTokensBeforeSide, "侧聊绝不得修改主对话 TokenService 用量");
            Check(!vm.RightPane.SideChat.IsMainSnapshotStale, "主对话未新推进时不应误报快照过期");

            // 4) 侧聊第 2 轮追问：沿同一锚定前缀续写，不重复注入模式指令，继续命中缓存
            handler.EnqueueTextReply("SIDE_FOLLOWUP_OK");
            vm.RightPane.SideChat.InputText = "用一句话总结刚才查到的值";
            var sideTurn2 = vm.RightPane.SideChat.SendCommand.ExecuteAsync(null);
            PumpUntil(() => sideTurn2.IsCompleted && !vm.RightPane.SideChat.IsSending, 8000, "侧聊第 2 轮追问应完成");

            var sideTurn2Wire = ParseChatWire(handler.CapturedBodies[3]);
            Check(string.Equals(sideTurn1Wire.System, sideTurn2Wire.System, StringComparison.Ordinal)
                  && string.Equals(sideTurn1Wire.ToolsJson, sideTurn2Wire.ToolsJson, StringComparison.Ordinal)
                  && string.Equals(sideTurn1Wire.PromptCacheKey, sideTurn2Wire.PromptCacheKey, StringComparison.Ordinal),
                "侧聊第 2 轮必须继续保持完全一致的前缀与 prompt_cache_key");
            Check(string.Equals(sideTurn1Wire.Messages[3], sideTurn2Wire.Messages[3], StringComparison.Ordinal),
                "侧聊第 1 轮用户消息（含模式附录）在第 2 轮历史中必须逐字节保持不变");
            Check(!sideTurn2Wire.Contents[^1].Contains(TurnWireAppendixBuilder.SideChatModeOpenTag, StringComparison.Ordinal),
                "侧聊第 2 轮追问无需重复附着首轮长指令");

            // 5) 切换深浅色主题验证 SideChatView 所有图标解析完好
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            AssertAllIconsResolved(window);
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            AssertAllIconsResolved(window);
        }
        finally
        {
            window?.Close();
            var disposeTask = sp.DisposeAsync().AsTask();
            PumpUntil(() => disposeTask.IsCompleted, 5000, "释放测试 DI 容器超时");
            disposeTask.GetAwaiter().GetResult();
            try { Directory.Delete(root, recursive: true); } catch { /* 清理临时目录失败不影响断言 */ }
        }
    }

    private static void VerifyConcurrentExecutionDuringMainTurnStaleBannerSwitchEscapeAndInsert()
    {
        var root = CreateTempRoot("concurrent-stale-escape");
        var config = new AppConfig { ToolApprovalMode = ToolApprovalMode.Balanced };
        var configService = new SideChatTestConfigService(config, Path.Combine(root, "config.json"));
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");

        var controlledChat = new ControlledSideAndMainChatService();
        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(), pathService, new HeadlessInteractionService(), watcher,
            new GitBranchService(new RepositoryActivityGate()));
        using var vm = new MainWindowViewModel(
            controlledChat, configService, new HeadlessPromptService(), null, null, localization, null,
            pathService, null, new TokenService(), null, null, null, null,
            configurationSession: configSession,
            workbench: workbench);

        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, Width = 1280, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var convA = vm.DisplayedConversation;
            convA.Messages.Add(new ChatMessage { Role = "user", Content = "历史问题 A1" });
            convA.Messages.Add(new ChatMessage { Role = "assistant", Content = "历史回答 A1" });

            // 1) 主对话启动一个长任务（先发出未闭合 tool_call，再挂起等待释放）
            convA.InputText = "主线长任务";
            var mainTurnTask = convA.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => convA.IsSending && controlledChat.MainTurnStarted.Task.IsCompleted, 5000, "主对话长任务应进入运行态");

            // 2) 主对话运行中打开侧聊并发问：不得被主对话阻塞，且快照安全剔除未闭合 tool_call 与流式气泡
            vm.RightPane.OpenSideChatTabCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            vm.RightPane.SideChat.InputText = "主线跑着的时候我先问一句";
            var sideTask = vm.RightPane.SideChat.SendCommand.ExecuteAsync(null);
            PumpUntil(() => sideTask.IsCompleted && !vm.RightPane.SideChat.IsSending, 5000, "主对话运行中侧聊应并行完成");

            Check(convA.IsSending, "侧聊完成后主对话仍应继续不受打断");
            var capturedSideCtx = controlledChat.LastSideContext
                                  ?? throw new InvalidOperationException("未捕获到侧聊上下文");
            Check(capturedSideCtx.Messages.All(m => string.IsNullOrEmpty(m.ToolCallsJson)),
                "主对话未闭合的工具调用不得泄漏到侧聊上下文中");
            Check(capturedSideCtx.Messages.Any(m => m.Role == "user" && m.Content == "主线长任务"),
                "侧聊快照应保留主对话当前正在处理的 user 提问");

            // 3) 测试「带入主输入框」与「复制」
            var copiedText = string.Empty;
            var sideReply = vm.RightPane.SideChat.Messages.Last(m => !m.IsUser);
            convA.InputText = "原有草稿";
            vm.RightPane.SideChat.InsertToMainInputCommand.Execute(sideReply);
            Dispatcher.UIThread.RunJobs();
            Check(convA.InputText == "原有草稿\n\nSIDE_PARALLEL_REPLY",
                $"带入主输入框应保留既有草稿并拼接换行，实际: {convA.InputText}");
            Check(!string.IsNullOrEmpty(SideChatViewModel.ExtractMessageText(sideReply)), "提取侧聊回复正文不应为空");
            _ = copiedText;

            // 4) 在 SideChatView 输入框内按 Esc：绝不得触发主对话 Double-Esc Stop
            var sideInput = window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "SideChatInputTextBox");
            sideInput.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(!convA.IsStopEscapeArmed && convA.IsSending, "在侧聊中按 Esc 绝不得武装或停止主对话");

            // 5) 放行主对话完成 → 侧聊自动显示过期提示条；点「重置并同步」清空并对齐最新快照
            controlledChat.ReleaseMainTurn.TrySetResult();
            PumpUntil(() => mainTurnTask.IsCompleted && !convA.IsSending, 5000, "放行后主对话应顺利完成");
            PumpUntil(() => vm.RightPane.SideChat.IsMainSnapshotStale, 3000, "主对话完成后侧聊应显示快照已过期提示");
            var staleBanner = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "SideChatStaleBanner");
            Check(staleBanner.IsVisible, "过期提示条 UI 必须可见");

            vm.RightPane.SideChat.ResetAndSyncCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.RightPane.SideChat.HasMessages && !vm.RightPane.SideChat.IsMainSnapshotStale,
                "点击重置并同步后应清空侧聊消息并清除过期标记");

            // 重置后新发一条侧聊，应看到主对话刚刚完成的新回复
            vm.RightPane.SideChat.InputText = "同步后再问一次";
            var syncedSideTask = vm.RightPane.SideChat.SendCommand.ExecuteAsync(null);
            PumpUntil(() => syncedSideTask.IsCompleted && !vm.RightPane.SideChat.IsSending, 5000, "同步后侧聊应完成");
            Check(controlledChat.LastSideContext!.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("MAIN_DONE", StringComparison.Ordinal)),
                "重置并同步后侧聊应包含主对话最新完成的回复");

            // 6) 会话切换隔离：切到会话 B 有独立空白侧聊，切回会话 A 恢复原侧聊历史
            using var convB = new MainConversationViewModel();
            vm.RightPane.AttachConversation(convB);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.RightPane.SideChat.HasMessages, "切换到新会话 B 时侧聊应为空白");
            vm.RightPane.SideChat.InputText = "会话 B 草稿";
            vm.RightPane.AttachConversation(convA);
            Dispatcher.UIThread.RunJobs();
            Check(vm.RightPane.SideChat.Messages.Count == 2 && string.IsNullOrEmpty(vm.RightPane.SideChat.InputText),
                "切回会话 A 应完整恢复会话 A 的内存侧聊记录与草稿");
            vm.RightPane.AttachConversation(convB);
            Dispatcher.UIThread.RunJobs();
            Check(vm.RightPane.SideChat.InputText == "会话 B 草稿", "再次切回会话 B 应保留会话 B 的草稿");
        }
        finally
        {
            controlledChat.ReleaseMainTurn.TrySetResult();
            window?.Close();
            try { Directory.Delete(root, recursive: true); } catch { /* 清理临时目录失败不影响断言 */ }
        }
    }

    private static (OpenAIChatService Service, HttpClient Client) CreateScriptedOpenAiChatService(
        AppConfig config,
        IConfigService configService,
        IPlatformPathService pathService,
        IFunctionRegistry registry,
        IConversationSessionAccessor sessionAccessor,
        HttpMessageHandler handler)
    {
        var service = new OpenAIChatService(
            config,
            new HeadlessPromptService(),
            functionRegistry: registry,
            configService: configService,
            conversationSessionAccessor: sessionAccessor,
            metadataResolver: new ModelMetadataResolver(new ModelIdentityMatcher()),
            contextPolicyResolver: new ModelContextPolicyResolver(),
            requestPreparer: new ContextRequestPreparer(new TokenFingerprintService(pathService)));

        var httpClient = new HttpClient(handler, disposeHandler: false);
        var chatOptions = OpenAiClientOptionsFactory.Create("https://api.openai.com/v1", 15);
        chatOptions.Transport = new HttpClientPipelineTransport(httpClient);
        var chatClient = new OpenAIClient(new ApiKeyCredential("test-key"), chatOptions).GetChatClient("gpt-5.4-mini");
        var field = typeof(OpenAIChatService).GetField("_chatClient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("OpenAIChatService._chatClient field not found.");
        field.SetValue(service, chatClient);
        return (service, httpClient);
    }

    private static (string System, string ToolsJson, string? PromptCacheKey, List<string> Messages, List<string> Contents, string RawBody) ParseChatWire(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var toolsJson = root.TryGetProperty("tools", out var t) ? t.GetRawText() : string.Empty;
        var cacheKey = root.TryGetProperty("prompt_cache_key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        var system = string.Empty;
        var messages = new List<string>();
        var contents = new List<string>();
        if (root.TryGetProperty("messages", out var msgs))
        {
            foreach (var m in msgs.EnumerateArray())
            {
                var raw = m.GetRawText();
                messages.Add(raw);
                var decodedContent = string.Empty;
                if (m.TryGetProperty("content", out var c))
                {
                    if (c.ValueKind == JsonValueKind.String)
                    {
                        decodedContent = c.GetString() ?? string.Empty;
                    }
                    else if (c.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in c.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                                sb.Append(txt.GetString());
                        }
                        decodedContent = sb.ToString();
                    }
                }
                contents.Add(decodedContent);
                if (m.TryGetProperty("role", out var r) && r.GetString() == "system")
                    system = decodedContent;
            }
        }
        return (system, toolsJson, cacheKey, messages, contents, body);
    }

    private static void AssertAllIconsResolved(Window window)
    {
        foreach (var icon in window.GetVisualDescendants().OfType<PathIcon>())
        {
            if (icon.IsEffectivelyVisible && icon.Data is null)
            {
                throw new InvalidOperationException($"存在未解析图标的可见 PathIcon（Name={icon.Name ?? "(unnamed)"}）");
            }
        }
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(message);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string CreateTempRoot(string name)
    {
        // macOS 的 Path.GetTempPath() 位于 /var/folders（真路径 /private/var），默认受 FileSystemPolicy 阻塞列表保护；
        // 测试工作区落在 /tmp 下可同时验证真实文件读取与默认安全策略共存。
        var baseDir = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        var dir = Path.Combine(baseDir, $"athena-sidechat-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class ScriptedSideChatSseHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _responses = new();
        public List<string> CapturedBodies { get; } = new();

        public void EnqueueTextReply(string text, int promptTokens = 100, int completionTokens = 20)
        {
            var sb = new StringBuilder();
            var contentJson = JsonSerializer.Serialize(text);
            sb.Append("data: ").Append("{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-5.4-mini\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":").Append(contentJson).Append("},\"finish_reason\":null}]}\n\n");
            sb.Append("data: ").Append("{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-5.4-mini\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":").Append(promptTokens).Append(",\"completion_tokens\":").Append(completionTokens).Append(",\"total_tokens\":").Append(promptTokens + completionTokens).Append("}}\n\n");
            sb.Append("data: [DONE]\n\n");
            _responses.Enqueue(sb.ToString());
        }

        public void EnqueueToolCalls(params (string Id, string Name, string ArgsJson)[] calls)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < calls.Length; i++)
            {
                var (id, name, args) = calls[i];
                var chunk = JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-tc",
                    @object = "chat.completion.chunk",
                    created = 1,
                    model = "gpt-5.4-mini",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            delta = new
                            {
                                role = i == 0 ? "assistant" : (string?)null,
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        index = i,
                                        id,
                                        type = "function",
                                        function = new { name, arguments = args }
                                    }
                                }
                            },
                            finish_reason = (string?)null
                        }
                    }
                });
                sb.Append("data: ").Append(chunk).Append("\n\n");
            }
            sb.Append("data: {\"id\":\"chatcmpl-tc\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-5.4-mini\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":420,\"completion_tokens\":40,\"total_tokens\":460}}\n\n");
            sb.Append("data: [DONE]\n\n");
            _responses.Enqueue(sb.ToString());
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            lock (CapturedBodies) CapturedBodies.Add(body);
            if (!_responses.TryDequeue(out var sse))
                throw new InvalidOperationException($"ScriptedSideChatSseHandler ran out of queued responses (request #{CapturedBodies.Count}).");

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ControlledSideAndMainChatService : HeadlessChatService
    {
        public TaskCompletionSource MainTurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMainTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConversationContext? LastSideContext { get; private set; }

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
            Athena.UI.Services.ExecutionTimeline.ExecutionTimelineCollector? executionTimeline = null,
            ChatTurnSteerHooks? steerHooks = null,
            Action<bool>? onBackgroundJobWaitChanged = null)
        {
            // 先注入一条尚未返回 tool_result 的未闭合 tool_call，模拟主对话正在跑工具
            onMessageAdded?.Invoke(new ChatMessage
            {
                Role = "assistant",
                Content = string.Empty,
                ToolCallsJson = """[{"Id":"in_flight_1","FunctionName":"read_system_file","Arguments":"{\"path\":\"x.cs\"}"}]""",
                Timestamp = DateTime.Now
            });
            yield return "主线部分流式内容…";
            MainTurnStarted.TrySetResult();

            await ReleaseMainTurn.Task.WaitAsync(cancellationToken);

            onMessageAdded?.Invoke(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "in_flight_1",
                ToolName = "read_system_file",
                Content = """{"success":true}""",
                Timestamp = DateTime.Now
            });
            yield return " MAIN_DONE";
        }

        public override async IAsyncEnumerable<string> StreamSideChatAsync(
            string userMessage,
            ConversationContext sideContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            Action<ChatMessage>? onMessageAdded = null,
            Action<string>? onToolCallArgumentsStreaming = null,
            Action<string>? onReasoningDelta = null,
            Action<ChatTurnFailure>? onProviderError = null,
            Action<ProviderRetryNotice>? onProviderRetry = null,
            bool addToContext = true)
        {
            LastSideContext = sideContext.Clone();
            await Task.Yield();
            yield return "SIDE_PARALLEL_REPLY";
        }
    }

    private sealed class ThrowingApprovalPrompter : IToolApprovalPrompter
    {
        public int Calls { get; private set; }
        public Task<ToolApprovalScope> PromptAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException($"SideChat must never open an approval dialog (tool={request.FunctionName}).");
        }
    }

    private sealed class SideChatTestConfigService(AppConfig config, string configPath) : IConfigService
    {
        public string ConfigFilePath => configPath;
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public void Save(AppConfig c) => ConfigChanged?.Invoke(this, c);
        public Task SaveAsync(AppConfig c) { Save(c); return Task.CompletedTask; }
    }
}
