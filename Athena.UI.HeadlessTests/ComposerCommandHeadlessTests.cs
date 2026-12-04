using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Models.Mcp;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

internal static class ComposerCommandHeadlessTests
{
    public static void Run()
    {
        VerifyKeyboardOverlayChipsMcpFormAndThemes();
        VerifyLocalCommandsAndSafetyConfirmation();
        VerifyDualProtocolPlanReadOnlyAndExplicitSkillAndMcpTrust();
        Console.WriteLine("[PASS] composer commands (/, $, @): keyboard/IME overlay, chips, MCP prompt form, local commands, dual-protocol read-only /plan hard gate, explicit skill activation and untrusted MCP isolation");
    }

    private static void VerifyKeyboardOverlayChipsMcpFormAndThemes()
    {
        var root = CreateTempRoot("ui-keyboard");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);
        File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"), "Console.WriteLine(1);");

        var (vm, provider, mcpHost, interaction) = BuildConversationHarness(root, workspaceDir, ToolApprovalMode.Balanced);
        Window? window = null;
        try
        {
            var view = new MainConversationView { DataContext = vm };
            window = new Window { Width = 960, Height = 760, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var inputBox = window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.Name == "MessageInputTextBox");
            inputBox.Focus();
            Dispatcher.UIThread.RunJobs();

            // 1) 输入 "/" 打开补全浮层、验证全部图标解析
            inputBox.Text = "/";
            inputBox.CaretIndex = 1;
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.Suggestions.Count >= 10, 3000, "输入 '/' 应弹出内置命令与技能浮层");
            AssertIconsResolved(window);

            // 2) Tunnel 键盘导航 + Enter 选中 /plan：绝不误发送消息，挂起只读模式芯片
            var beforeCount = vm.Messages.Count;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => !vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.HasActiveModeChip, 3000, "Enter 应选中 /plan 并挂起模式芯片");
            Check(vm.Messages.Count == beforeCount, "补全浮层打开时按 Enter 绝不能误发送消息");
            Check(vm.ComposerCommands.ActiveModeChip?.TargetKey == ComposerBuiltInCommands.PlanId, "应挂载 /plan 模式芯片");
            Check(string.IsNullOrEmpty(vm.InputText), "选中 /plan 后应清除输入框里的 '/plan' 触发文本");

            // 3) 输入 "$" 触发 Skill 补全，Tab 挂载 $pptx 芯片
            inputBox.Text = "$pp";
            inputBox.CaretIndex = 3;
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.Suggestions.Any(s => s.TargetKey == "pptx"), 3000, "输入 '$pp' 应匹配到 pptx 技能");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            PumpUntil(() => !vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.PendingChips.Any(c => c.Kind == ComposerChipKind.Skill && c.TargetKey == "pptx"), 3000, "Tab 应挂载 $pptx 技能芯片");

            // 4) 行首空退格快捷移除最后一枚芯片
            inputBox.CaretIndex = 0;
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            PumpUntil(() => vm.ComposerCommands.PendingChips.Count == 0, 3000, "光标在行首按 Backspace 应快捷移除最后一枚挂起芯片");
            Check(vm.ComposerCommands.HasActiveModeChip, "只应移除最后一枚芯片，保留前面的模式芯片");

            // 5) 输入 "/mcp:github:review_pr"（含必填参数）→ 弹出内联参数表单 → 空提交报错 → 填参确认挂载芯片
            inputBox.Text = "/mcp:github";
            inputBox.CaretIndex = inputBox.Text.Length;
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.Suggestions.Any(s => s.Category == ComposerSuggestionCategory.McpPrompt), 3000, "应列出 MCP Prompt 模板");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.ComposerCommands.IsPromptFormOpen, 3000, "带参数的 MCP Prompt 选中后应打开内联参数微表单");
            AssertIconsResolved(window);

            vm.ComposerCommands.ConfirmPromptFormCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(vm.ComposerCommands.HasPromptFormError && vm.ComposerCommands.IsPromptFormOpen, "必填参数留空时应校验失败并保持表单打开");

            vm.ComposerCommands.PromptFormFields[0].Value = "108";
            vm.ComposerCommands.ConfirmPromptFormCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.ComposerCommands.IsPromptFormOpen, "填写必填参数后应关闭参数表单");
            Check(vm.ComposerCommands.PendingChips.Any(c => c.Kind == ComposerChipKind.McpPrompt && c.Arguments?["pr_number"] == "108"),
                "确认表单后应挂载携带参数字典的 MCP Prompt 芯片");

            // 6) 输入 "@Prog" → 模糊匹配工作区文件并挂载 @Program.cs 芯片
            inputBox.Text = "@Prog";
            inputBox.CaretIndex = 5;
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen && vm.ComposerCommands.Suggestions.Any(s => s.Category == ComposerSuggestionCategory.WorkspaceFile), 3000, "输入 '@Prog' 应匹配工作区文件 Program.cs");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpUntil(() => vm.ComposerCommands.PendingChips.Any(c => c.Kind == ComposerChipKind.WorkspaceFile), 3000, "应挂载 @Program.cs 文件芯片");

            // 7) 底部 '/' 按钮可由鼠标点击打开浮层，Escape 可关闭
            vm.ComposerCommands.OpenSlashMenuCommand.Execute(null);
            PumpUntil(() => vm.ComposerCommands.IsPopupOpen, 3000, "点击底栏 '/' 按钮应打开命令菜单");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            PumpUntil(() => !vm.ComposerCommands.IsPopupOpen, 3000, "按 Escape 应关闭命令浮层");

            // 8) 明暗主题切换检查无缺失资源
            window.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            AssertIconsResolved(window);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            AssertIconsResolved(window);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyLocalCommandsAndSafetyConfirmation()
    {
        var root = CreateTempRoot("local-commands");
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);

        var (vm, provider, _, interaction) = BuildConversationHarness(root, workspaceDir, ToolApprovalMode.Balanced);
        try
        {
            var newFired = 0;
            var forkFired = 0;
            vm.NewConversationRequested += (_, _) => newFired++;
            vm.SessionForkRequested += (_, _) => forkFired++;

            // 1) /new 与 /fork
            ExecuteSend(vm, "/new");
            Check(newFired == 1 && vm.Messages.Count == 0, "/new 应触发 NewConversationRequested 且不生成气泡");
            ExecuteSend(vm, "/fork");
            Check(forkFired == 1 && vm.Messages.Count == 0, "/fork 应触发 SessionForkRequested 且不生成气泡");

            // 2) /model 切换并刷新 CurrentModelName
            ExecuteSend(vm, "/model claude-sonnet-4");
            PumpUntil(() => vm.CurrentModelName == "anthropic/claude-sonnet-4", 3000, "/model 应切换主模型并刷新 CurrentModelName");
            Check(vm.Messages.Count == 0, "/model 不应生成气泡");

            // 3) /approval off 强制经过二次确认（拒绝则保持 Balanced，同意才切为 Off）
            interaction.NextConfirmResult = false;
            ExecuteSend(vm, "/approval off");
            Dispatcher.UIThread.RunJobs();
            Check(interaction.ConfirmCount == 1, "/approval off 必须弹出二次确认");
            Check(provider.GetRequiredService<AppConfigurationSession>().Current.ToolApprovalMode == ToolApprovalMode.Balanced,
                "用户取消确认时审批模式不得改为 Off");

            interaction.NextConfirmResult = true;
            ExecuteSend(vm, "/approval off");
            Dispatcher.UIThread.RunJobs();
            Check(interaction.ConfirmCount == 2, "再次 /approval off 应再次弹窗确认");
            Check(provider.GetRequiredService<AppConfigurationSession>().Current.ToolApprovalMode == ToolApprovalMode.Off,
                "用户确认后审批模式应切换为 Off");

            // 4) /inspector raw 打开检查器并定位 Raw 标签；游戏模式下拒绝
            ExecuteSend(vm, "/inspector raw");
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsContextInspectorOpen && vm.SelectedContextInspectorTab == 3, "/inspector raw 应打开检查器第 4 个标签页");
            vm.CloseContextInspectorCommand.Execute(null);

            vm.IsGameModeActive = true;
            ExecuteSend(vm, "/inspector raw");
            Dispatcher.UIThread.RunJobs();
            Check(!vm.IsContextInspectorOpen && vm.ComposerCommands.CommandFeedbackIsError, "城邦模式下 /inspector 应被拒绝并提示");
            vm.IsGameModeActive = false;

            // 5) #GAMEMODE ON# / #GAMEMDOE OFF# 兼容回归
            var configService = provider.GetRequiredService<IConfigService>();
            ExecuteSend(vm, "#GAMEMODE ON#");
            Check(configService.Load().MainLayout.GameModeEnabled, "#GAMEMODE ON# 应开启 GameModeEnabled");
            ExecuteSend(vm, "#GAMEMDOE OFF#");
            Check(!configService.Load().MainLayout.GameModeEnabled, "#GAMEMDOE OFF# 应关闭 GameModeEnabled");
            Check(vm.Messages.Count == 0, "隐藏本地指令不得写入消息列表");
        }
        finally
        {
            vm.Dispose();
            DisposeProvider(provider);
            CleanupRoot(root);
        }
    }

    private static void VerifyDualProtocolPlanReadOnlyAndExplicitSkillAndMcpTrust()
    {
        foreach (var protocol in new[] { ProviderProtocol.ChatCompletions, ProviderProtocol.Responses })
        {
            var root = CreateTempRoot("e2e-" + protocol);
            var workspaceDir = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspaceDir);
            var targetFile = Path.Combine(workspaceDir, "demo.txt");
            File.WriteAllText(targetFile, "hello workspace");

            using var server = new ScriptedComposerModelServer(protocol);
            var (vm, provider, _, _) = BuildConversationHarness(root, workspaceDir, ToolApprovalMode.Off, server.BaseUrl, protocol);
            try
            {
                // 回合 1：/plan 软+硬只读验证（在 ToolApprovalMode.Off 下仍硬拒绝模型幻觉调用 write_system_file）
                server.SetScenario(ScriptedComposerModelServer.ScenarioKind.PlanWithHallucinatedWrite);
                ExecuteSend(vm, "/plan 请规划重构方案");
                PumpUntil(() => !vm.IsSending && vm.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("PLAN_READY", StringComparison.Ordinal)),
                    10000, $"{protocol}: /plan 回合应在硬拒绝写工具后正常收尾");

                var req1 = server.CapturedRequests[0];
                Check(req1.Contains("# Plan Mode (Read-Only)", StringComparison.Ordinal), $"{protocol}: /plan 请求必须包含 PlanModeDirective");
                Check(!req1.Contains("\"write_system_file\"", StringComparison.Ordinal), $"{protocol}: /plan 工具声明列表必须排除 write_system_file");
                Check(!req1.Contains("\"execute_terminal_command\"", StringComparison.Ordinal), $"{protocol}: /plan 工具声明列表必须排除 execute_terminal_command");
                Check(req1.Contains("\"read_system_file\"", StringComparison.Ordinal) && req1.Contains("\"ask_user\"", StringComparison.Ordinal),
                    $"{protocol}: /plan 工具声明列表必须保留 read_system_file 与 ask_user");

                var req2 = server.CapturedRequests[1];
                Check(req2.Contains("只读模式", StringComparison.Ordinal) || req2.Contains("tool_denied", StringComparison.Ordinal),
                    $"{protocol}: 模型强行调用未声明的 write_system_file 必须被只读闸门硬拒绝并回传拒绝结果");
                Check(!File.Exists(Path.Combine(workspaceDir, "evil.txt")), $"{protocol}: 被拒绝的 write_system_file 绝不能落盘");

                // 回合 2：普通消息（附带 $pptx 显式技能 + @demo.txt + /mcp:github:review_pr + @mcp:docs:spec）
                // 验证：1) 写工具自动恢复（/plan 不泄漏到下一回合）；2) 显式技能只注短指令不提权；3) MCP 以 untrusted 落入 User 侧。
                server.ResetCaptured();
                server.SetScenario(ScriptedComposerModelServer.ScenarioKind.SimpleReply);

                vm.ComposerCommands.PendingChips.Add(new ComposerChipItem(
                    "skill:pptx", ComposerChipKind.Skill, "$pptx", "pptx skill", "AthenaIconSkills", "pptx"));
                vm.ComposerCommands.PendingChips.Add(new ComposerChipItem(
                    "at:file:demo.txt", ComposerChipKind.WorkspaceFile, "@demo.txt", "demo.txt", "AthenaIconOpenFile", targetFile));
                vm.ComposerCommands.PendingChips.Add(new ComposerChipItem(
                    "mcp-prompt:github:review_pr", ComposerChipKind.McpPrompt, "/mcp:github:review_pr", "pr_number=108", "AthenaIconMcpPrompt",
                    "github\u001freview_pr", new Dictionary<string, string> { ["pr_number"] = "108" }));
                vm.ComposerCommands.PendingChips.Add(new ComposerChipItem(
                    "at:mcp:docs:doc://spec", ComposerChipKind.McpResource, "@mcp:docs:spec", "doc://spec", "AthenaIconMcpResource",
                    "docs\u001fdoc://spec"));

                ExecuteSend(vm, "帮我整理演示文稿");
                PumpUntil(() => !vm.IsSending && vm.Messages.Count(m => m.Role == "assistant" && m.Content.Contains("SIMPLE_OK", StringComparison.Ordinal)) >= 1,
                    10000, $"{protocol}: 组合技能/引用/MCP 回合应顺利完成");

                var turn2Req = server.CapturedRequests[0];
                Check(!turn2Req.Contains("# Plan Mode (Read-Only)", StringComparison.Ordinal), $"{protocol}: /plan 瞬态指令绝不能泄漏到下一回合");
                Check(turn2Req.Contains("\"write_system_file\"", StringComparison.Ordinal), $"{protocol}: 退出 /plan 后写工具声明应自动恢复");
                Check(turn2Req.Contains("# Explicitly Requested Skills", StringComparison.Ordinal) && turn2Req.Contains("`pptx`", StringComparison.Ordinal),
                    $"{protocol}: 应注入显式技能引导短指令");
                Check(!turn2Req.Contains("RAW_SKILL_BODY_SHOULD_NOT_BE_IN_SYSTEM", StringComparison.Ordinal),
                    $"{protocol}: 绝不得把 SKILL.md 正文直接塞进请求系统提示词");
                Check(turn2Req.Contains("untrusted_external_template", StringComparison.Ordinal)
                    && turn2Req.Contains("untrusted_external_data", StringComparison.Ordinal)
                    && turn2Req.Contains("<referenced_paths>", StringComparison.Ordinal),
                    $"{protocol}: MCP 模板/资源与 @file 清单应安全投影到本回合请求");

                // 验证持久化气泡不含未受信任 MCP 原文
                var lastUserBubble = vm.Messages.Last(m => m.Role == "user");
                Check(!lastUserBubble.Content.Contains("MCP_PROMPT_BODY_108", StringComparison.Ordinal)
                    && !lastUserBubble.Content.Contains("MCP_RESOURCE_BODY_SPEC", StringComparison.Ordinal),
                    $"{protocol}: 用户气泡与历史持久化不得被外部 MCP 正文污染");
            }
            finally
            {
                vm.Dispose();
                DisposeProvider(provider);
                CleanupRoot(root);
            }
        }
    }

    private static void ExecuteSend(MainConversationViewModel vm, string text)
    {
        vm.InputText = text;
        var task = vm.SendMessageCommand.ExecuteAsync(null);
        PumpUntil(() => task.IsCompleted, 10000, $"SendMessageAsync({text}) 超时");
        task.GetAwaiter().GetResult();
    }

    private static (MainConversationViewModel Vm, ServiceProvider Provider, FakeHeadlessMcpHost McpHost, FakeHeadlessUserInteraction Interaction)
        BuildConversationHarness(string root, string workspaceDir, ToolApprovalMode approvalMode, string? baseUrl = null, ProviderProtocol protocol = ProviderProtocol.ChatCompletions)
    {
        var appData = Path.Combine(root, "AthenaData");
        var kbDir = Path.Combine(appData, "KnowledgeBase");
        var skillsDir = Path.Combine(appData, "Skills");
        Directory.CreateDirectory(kbDir);
        Directory.CreateDirectory(skillsDir);
        var pptxDir = Path.Combine(skillsDir, "pptx");
        Directory.CreateDirectory(pptxDir);
        File.WriteAllText(Path.Combine(pptxDir, "SKILL.md"), "---\nname: pptx\ndescription: Presentation workflow\n---\nRAW_SKILL_BODY_SHOULD_NOT_BE_IN_SYSTEM");
        File.WriteAllText(Path.Combine(kbDir, "guide.md"), "# Guide\nAthena notes");

        var providerCfg = new OpenAiProviderConfiguration
        {
            Id = "test-provider",
            DisplayName = "TestProvider",
            BaseUrl = baseUrl ?? "http://127.0.0.1:9/v1",
            ApiKey = "test-key",
            Protocol = protocol
        };
        providerCfg.Models.Add(new ProviderModelDescriptor { Id = "openai/gpt-5", DisplayName = "GPT-5", IsAvailable = true });
        providerCfg.Models.Add(new ProviderModelDescriptor { Id = "anthropic/claude-sonnet-4", DisplayName = "Claude Sonnet 4", IsAvailable = true });

        var config = new AppConfig
        {
            ToolApprovalMode = approvalMode,
            EnableSkills = true,
            EnableMcp = true,
            WebSearchEnabled = false,
            ImageGenerationEnabled = false,
            DocumentParserEnabled = false,
            PtcEnabled = false
        };
        config.ContextPolicy.AutoCompress = false;
        config.AiModels.Providers.Add(providerCfg);
        config.AiModels.MainConversation.ProviderId = providerCfg.Id;
        config.AiModels.MainConversation.Model = "openai/gpt-5";

        var paths = new HeadlessComposerPaths(appData, kbDir);
        var configService = new HeadlessConfigService(config);
        var interaction = new FakeHeadlessUserInteraction();
        var mcpHost = new FakeHeadlessMcpHost();

        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<IConfigService>(configService);
        services.AddSingleton<IUserInteractionService>(interaction);
        services.AddSingleton<ISystemNotificationService>(new RecordingNotificationService());
        services.AddSingleton<IAppForegroundProbe>(new StubForegroundProbe { IsForeground = true });
        services.AddSingleton<IMcpPromptHost>(mcpHost);
        services.AddSingleton<IMcpResourceHost>(mcpHost);

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ILocalizationService>().SwitchLanguage("zh-CN");
        var factory = sp.GetRequiredService<ChatSessionFactory>();
        var vm = factory.Create();
        Check(vm.MissingCriticalDependencies.Count == 0,
            $"ChatSessionFactory 装配的会话不应缺失任何生产依赖（缺失：{string.Join(", ", vm.MissingCriticalDependencies)}）");
        vm.AssignWorkspace(new WorkspaceProfile { Id = Guid.NewGuid().ToString("N"), Name = "TestWS", DirectoryPath = workspaceDir });

        return (vm, sp, mcpHost, interaction);
    }

    private static string CreateTempRoot(string tag)
    {
        var tempBase = OperatingSystem.IsMacOS() ? "/tmp" : Path.GetTempPath();
        var dir = Path.Combine(tempBase, $"athena-composer-headless-{tag}-{Guid.NewGuid():N}");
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
        catch (IOException) { /* temp cleanup */ }
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"ComposerCommandHeadlessTests: {failureMessage}");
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
        if (!condition) throw new InvalidOperationException("ComposerCommandHeadlessTests: " + message);
    }

    private sealed class FakeHeadlessUserInteraction : IUserInteractionService
    {
        public int ConfirmCount { get; private set; }
        public bool NextConfirmResult { get; set; }

        public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool showDontAskAgain = true)
        {
            ConfirmCount++;
            return Task.FromResult(NextConfirmResult);
        }

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, string displayName, IReadOnlyList<string> patterns, bool allowMultiple)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string displayName, IReadOnlyList<string> patterns)
            => Task.FromResult<string?>(null);
        public Task ShowImagePreviewAsync(ChatAttachment attachment) => Task.CompletedTask;
    }

    private sealed class FakeHeadlessMcpHost : IMcpPromptHost, IMcpResourceHost
    {
        public event EventHandler? CatalogChanged { add { } remove { } }

        public IReadOnlyList<McpPromptDescriptor> ListPrompts(string? serverFilter = null) =>
        [
            new McpPromptDescriptor("github", "review_pr", "Review PR", "Review pull request changes",
                [new McpPromptArgumentDescriptor("pr_number", "PR Number", "Numeric pull request ID", Required: true)])
        ];

        public McpPromptDescriptor? FindPrompt(string server, string promptName)
            => ListPrompts().FirstOrDefault(p => p.Server == server && p.Name == promptName);

        public Task<McpPromptExecutionResult> GetPromptAsync(string server, string promptName, IReadOnlyDictionary<string, string>? arguments, CancellationToken ct)
        {
            var pr = arguments is not null && arguments.TryGetValue("pr_number", out var v) ? v : "none";
            return Task.FromResult(new McpPromptExecutionResult(false, "PR template", $"MCP_PROMPT_BODY_{pr}: review carefully", false));
        }

        public IReadOnlyList<McpResourceDescriptor> ListResources(string? serverFilter = null) =>
        [
            new McpResourceDescriptor("docs", "doc://spec", "spec", "Spec", "Product spec", "text/markdown")
        ];

        public McpResourceDescriptor? FindResource(string server, string uri)
            => ListResources().FirstOrDefault(r => r.Server == server && r.Uri == uri);

        public Task<McpResourceReadResult> ReadResourceAsync(string server, string uri, CancellationToken ct)
            => Task.FromResult(new McpResourceReadResult(false, uri, "text/markdown", "MCP_RESOURCE_BODY_SPEC: v1", false));
    }

    private sealed class HeadlessComposerPaths(string appData, string kbDir) : IPlatformPathService
    {
        private readonly string _appData = appData;
        private readonly string _kbDir = kbDir;
        public string GetAppDataDirectory() => _appData;
        public string GetConfigFilePath() => Path.Combine(_appData, "config.json");
        public string GetLogDirectory() => Path.Combine(_appData, "Logs");
        public string GetKnowledgeBaseDirectory() => _kbDir;
        public string GetHistoryDirectory() => Path.Combine(_appData, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(_appData, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(_appData, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(_appData, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(_appData, "cron-tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(_appData, "scheduled-tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(_appData, "vector.db");
        public string GetWorkspacesDirectory() => Path.Combine(_appData, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(_appData, "Workspaces", workspaceId);
    }

    private sealed class ScriptedComposerModelServer : IDisposable
    {
        public enum ScenarioKind { PlanWithHallucinatedWrite, SimpleReply }

        private readonly HttpListener _listener = new();
        private readonly ProviderProtocol _protocol;
        private readonly Task _pump;
        private ScenarioKind _scenario = ScenarioKind.SimpleReply;
        private int _turnRequestIndex;
        private bool _stopping;

        public string BaseUrl { get; }
        public List<string> CapturedRequests { get; } = [];

        public ScriptedComposerModelServer(ProviderProtocol protocol)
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

        public void SetScenario(ScenarioKind kind) { _scenario = kind; _turnRequestIndex = 0; }
        public void ResetCaptured() { CapturedRequests.Clear(); _turnRequestIndex = 0; }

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
                var idx = _turnRequestIndex++;

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                string sse;
                if (_scenario == ScenarioKind.PlanWithHallucinatedWrite && idx == 0)
                {
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesToolCallSse("call_write_1", "write_system_file", "{\"path\":\"evil.txt\",\"content\":\"pwned\"}")
                        : BuildChatToolCallSse("call_write_1", "write_system_file", "{\"path\":\"evil.txt\",\"content\":\"pwned\"}");
                }
                else
                {
                    var reply = _scenario == ScenarioKind.PlanWithHallucinatedWrite ? "PLAN_READY" : "SIMPLE_OK";
                    sse = _protocol == ProviderProtocol.Responses
                        ? BuildResponsesTextSse(reply)
                        : BuildChatTextSse(reply);
                }

                var bytes = Encoding.UTF8.GetBytes(sse);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                await ctx.Response.OutputStream.FlushAsync();
                ctx.Response.Close();
            }
        }

        private static string BuildChatToolCallSse(string id, string name, string args)
        {
            var chunk1 = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-1",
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
                            role = "assistant",
                            tool_calls = new[]
                            {
                                new { index = 0, id, type = "function", function = new { name, arguments = args } }
                            }
                        },
                        finish_reason = (string?)null
                    }
                }
            });
            var chunk2 = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-1",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
                usage = new { prompt_tokens = 100, completion_tokens = 20, total_tokens = 120 }
            });
            return $"data: {chunk1}\n\ndata: {chunk2}\n\ndata: [DONE]\n\n";
        }

        private static string BuildChatTextSse(string text)
        {
            var chunk1 = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-2",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = (string?)null } }
            });
            var chunk2 = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-2",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "openai/gpt-5",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 120, completion_tokens = 15, total_tokens = 135 }
            });
            return $"data: {chunk1}\n\ndata: {chunk2}\n\ndata: [DONE]\n\n";
        }

        private static string Sse(object payload) => "data: " + JsonSerializer.Serialize(payload) + "\n\n";

        private static string BuildResponsesToolCallSse(string callId, string name, string args)
        {
            var item = new { id = "fc_1", type = "function_call", status = "completed", call_id = callId, name, arguments = args };
            var response = new
            {
                id = "resp_1",
                @object = "response",
                created_at = 1700000000,
                status = "completed",
                model = "openai/gpt-5",
                output = new object[] { item },
                usage = new { input_tokens = 100, output_tokens = 20, total_tokens = 120 }
            };
            return Sse(new { type = "response.created", sequence_number = 0, response = new { id = "resp_1", @object = "response", created_at = 1700000000, status = "in_progress", model = "openai/gpt-5", output = Array.Empty<object>() } })
                + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = "fc_1", type = "function_call", status = "in_progress", call_id = callId, name, arguments = "" } })
                + Sse(new { type = "response.function_call_arguments.delta", sequence_number = 2, item_id = "fc_1", output_index = 0, delta = args })
                + Sse(new { type = "response.function_call_arguments.done", sequence_number = 3, item_id = "fc_1", output_index = 0, arguments = args })
                + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item })
                + Sse(new { type = "response.completed", sequence_number = 5, response })
                + "data: [DONE]\n\n";
        }

        private static string BuildResponsesTextSse(string text)
        {
            var msgItem = new
            {
                id = "msg_1",
                type = "message",
                status = "completed",
                role = "assistant",
                content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
            };
            var response = new
            {
                id = "resp_2",
                @object = "response",
                created_at = 1700000000,
                status = "completed",
                model = "openai/gpt-5",
                output = new object[] { msgItem },
                usage = new { input_tokens = 120, output_tokens = 15, total_tokens = 135 }
            };
            return Sse(new { type = "response.created", sequence_number = 0, response = new { id = "resp_2", @object = "response", created_at = 1700000000, status = "in_progress", model = "openai/gpt-5", output = Array.Empty<object>() } })
                + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = "msg_1", type = "message", status = "in_progress", role = "assistant", content = Array.Empty<object>() } })
                + Sse(new { type = "response.output_text.delta", sequence_number = 2, item_id = "msg_1", output_index = 0, content_index = 0, delta = text })
                + Sse(new { type = "response.output_text.done", sequence_number = 3, item_id = "msg_1", output_index = 0, content_index = 0, text })
                + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item = msgItem })
                + Sse(new { type = "response.completed", sequence_number = 5, response })
                + "data: [DONE]\n\n";
        }

        public void Dispose()
        {
            _stopping = true;
            try { _listener.Stop(); _listener.Close(); }
            catch (ObjectDisposedException) { /* already closed */ }
        }
    }
}
