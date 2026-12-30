#pragma warning disable CA2000 // Test fixtures explicitly dispose async browser/terminal/service hosts in finally blocks.
using System.Diagnostics;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.BackgroundJobs;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;
using TKCode.Arc;

internal static class LiveProgressAndSessionArchiveHeadlessTests
{
    public static void Run()
    {
        VerifyPerConversationRightPaneLayoutArchiveAndBackgroundSurvival();
        VerifyReadOnlyTerminalMonitorAndInlineLiveTail();
        VerifyGlauxMinimalFixedLineLiveActivityAndIdleCpuFix();
        Console.WriteLine("[PASS] live-progress & session-archive: per-conversation persisted right pane + layout archive + background browser/terminal survival + cold-restart restoration + delete cleanup; read-only TerminalMonitor with script-name title, disambiguation, idempotent focus, filter/wrap/retention, zero Stop button, Ergasterion/Peripatos auto-expand, and BackgroundJobBar watch entry; Glaux minimalist fixed-line plain-language action + target + live elapsed timer, zero tool cards/docked bars, accurate human step count, dispatch relay, and hidden avatar/edge zero idle timer");
    }

    private static void VerifyPerConversationRightPaneLayoutArchiveAndBackgroundSurvival()
    {
        var root = CreateTempRoot("session-archive");
        var wsDir = Path.Combine(root, "ws-main");
        Directory.CreateDirectory(wsDir);
        var fileA = Path.Combine(wsDir, "README.md");
        File.WriteAllText(fileA, "# Athena Session Archive\n");

        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = true,
            ActiveAppMode = AppMode.Ergasterion
        };
        config.MainLayout.LeftPanelCollapsed = false;
        config.MainLayout.RightPanelCollapsed = false;
        config.MainLayout.LeftWidth = 260;
        config.MainLayout.RightWidth = 440;

        var configService = new TestConfigService(config, Path.Combine(root, "config.json"));
        var pathService = new TestPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var workspaceService = new WorkspaceService(pathService, Log.Logger, configService);
        var ws = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "ArchiveProj", DirectoryPath = wsDir };
        PumpTask(workspaceService.SaveAsync(ws), "保存测试工作区");

        var historyIdA = Guid.NewGuid().ToString();
        var historyIdB = Guid.NewGuid().ToString();
        const string convIdA = "conv-archive-a";
        const string convIdB = "conv-archive-b";

        using (var store = new ConversationArchiveStore(pathService, Log.Logger))
        {
            PumpTask(store.SaveAsync(new ConversationHistoryItem
            {
                Id = historyIdA,
                ConversationId = convIdA,
                WorkspaceId = ws.Id,
                Summary = "会话 A",
                SessionMode = AppMode.Ergasterion,
                UpdatedAt = DateTime.Now.AddMinutes(-1),
                Messages = [new ChatMessage { Role = "user", Content = "A 的任务" }]
            }), "写入会话 A");
            PumpTask(store.SaveAsync(new ConversationHistoryItem
            {
                Id = historyIdB,
                ConversationId = convIdB,
                WorkspaceId = ws.Id,
                Summary = "会话 B",
                SessionMode = AppMode.Ergasterion,
                UpdatedAt = DateTime.Now.AddMinutes(-2),
                Messages = [new ChatMessage { Role = "user", Content = "B 的任务" }]
            }), "写入会话 B");

            var uiStore = new SessionUiStateStore(pathService, Log.Logger);
            var browserHost = new EmbeddedBrowser(
                Path.Combine(root, "missing-cef"),
                Path.Combine(root, "BrowserProfile"),
                configService);
            var computerUse = new ComputerUseService(configService, Log.Logger, browserHost, new ModelRoleProbeService());
            using var browserVm = new EmbeddedBrowserViewModel(browserHost, computerUse, localization, new NoopUrlOpener());
            using var configSession = new AppConfigurationSession(configService);
            using var watcher = new WorkspaceWatcherService();
            using var workbench = new WorkspaceWorkbenchViewModel(
                new WorkspaceOperationCoordinator(),
                pathService,
                new StubInteractionService(),
                watcher,
                new GitBranchService(new RepositoryActivityGate()));
            var terminalManager = new TerminalSessionManager(Log.Logger);
            using var terminalVm = new TerminalPanelViewModel(terminalManager);

            using var vm = new MainWindowViewModel(
                chatService: null,
                configService: configService,
                promptService: null,
                logService: null,
                knowledgeBaseService: null,
                localizationService: localization,
                fileSystemService: null,
                platformPathService: pathService,
                functionRegistry: null,
                tokenService: new TokenService(),
                attachmentStoreService: null,
                systemAudioService: null,
                archiveService: null,
                imageGenerationSessionService: null,
                workspaceService: workspaceService,
                conversationStore: store,
                workbench: workbench,
                configurationSession: configSession,
                terminalPanelViewModel: terminalVm,
                browser: browserVm,
                sessionUiStateStore: uiStore);

            try
            {
                PumpUntil(() => !vm.IsConversationTreeLoading, 5000, "会话树加载完成");

                // 1) Open Conversation A and customize right pane + layout + live browser task + interactive terminal
                var itemA = FindConversationItem(vm, historyIdA);
                vm.SelectConversationCommand.Execute(itemA);
                PumpUntil(() => !vm.IsConversationSwitching && vm.SelectedConversation?.ConversationId == convIdA, 5000, "切换到会话 A");

                // Attach browser tabs (normal + background task) while Conv A is active
                var pageA1 = browserHost.AddTestTab("page-a-1", new Uri("https://example.com/release-a"), "Release A");
                var pageATask = browserHost.AddTestTab("page-a-task", new Uri("https://example.com/task-a"), "Browser Task A", task: true);
                Dispatcher.UIThread.RunJobs();

                vm.RightPane.OpenLogsTab();
                PumpTask(workbench.OpenFileByPathAsync(fileA), "会话 A 打开工作区文件");
                PumpTask(vm.RightPane.OpenTerminalTabAsync(), "会话 A 启动交互终端");
                Dispatcher.UIThread.RunJobs();

                vm.Config!.MainLayout.LeftPanelCollapsed = false;
                vm.Config.MainLayout.RightPanelCollapsed = false;
                vm.Config.MainLayout.LeftWidth = 290;
                vm.Config.MainLayout.RightWidth = 560;
                vm.PersistActiveConversationUiState(synchronous: true);

                Check(browserVm.Tabs.Count == 2, $"会话 A 应可见 2 个浏览器标签，实际 {browserVm.Tabs.Count}");
                Check(vm.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.Logs), "会话 A 右栏应包含 Logs 标签");
                Check(vm.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.FileEditor), "会话 A 右栏应包含文件编辑标签");
                Check(terminalManager.GetSessions($"conv:{convIdA}").Count == 1, "会话 A 交互终端应运行于 conv:<id> 作用域");

                // 2) Switch to Conversation B -> Conv A's tabs & layout isolate cleanly while Conv A's browser & terminal stay alive!
                var itemB = FindConversationItem(vm, historyIdB);
                vm.SelectConversationCommand.Execute(itemB);
                PumpUntil(() => !vm.IsConversationSwitching && vm.SelectedConversation?.ConversationId == convIdB, 5000, "切换到会话 B");

                Check(browserVm.Tabs.Count == 0, $"会话 B 不应混入会话 A 的浏览器标签，实际 {browserVm.Tabs.Count}");
                Check(!vm.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.Logs), "会话 B 不应继承会话 A 的 Logs 标签");
                Check(browserHost.AllTabs().Contains(pageA1) && browserHost.AllTabs().Contains(pageATask),
                    "切到会话 B 后，会话 A 的普通与任务浏览器页必须在后台保持存活");
                Check(terminalManager.GetSessions($"conv:{convIdA}").Count == 1,
                    "切到会话 B 后，会话 A 的终端会话必须在后台保持运行");

                // Customize Conv B differently (collapsed right panel, different width, Terminal tab)
                PumpTask(vm.RightPane.OpenTerminalTabAsync(), "会话 B 打开终端标签");
                vm.Config.MainLayout.RightWidth = 415;
                vm.Config.MainLayout.RightPanelCollapsed = true;
                vm.PersistActiveConversationUiState(synchronous: true);

                // 3) Switch back Conv B -> Conv A -> restores Conv A's exact tabs & layout
                vm.SelectConversationCommand.Execute(itemA);
                PumpUntil(() => !vm.IsConversationSwitching && vm.SelectedConversation?.ConversationId == convIdA, 5000, "切回会话 A");

                Check(!vm.IsRightPanelCollapsed, "切回会话 A 应恢复右侧栏展开状态");
                Check(Math.Abs(vm.Config.MainLayout.RightWidth - 560) < 0.5 && Math.Abs(vm.Config.MainLayout.LeftWidth - 290) < 0.5,
                    $"切回会话 A 应恢复左右侧边栏宽度 (got L={vm.Config.MainLayout.LeftWidth}, R={vm.Config.MainLayout.RightWidth})");
                Check(browserVm.Tabs.Count == 2, $"切回会话 A 应立即恢复 2 个存活浏览器标签，实际 {browserVm.Tabs.Count}");
                Check(vm.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.Logs)
                      && vm.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.FileEditor),
                    "切回会话 A 应完整恢复 Logs 与 FileEditor 标签");

                vm.PersistActiveConversationUiState(synchronous: true);
            }
            finally
            {
                PumpTask(computerUse.DisposeAsync().AsTask(), "释放首个 ComputerUseService");
                PumpTask(terminalManager.DisposeAsync().AsTask(), "释放首个 TerminalSessionManager");
                PumpTask(browserHost.DisposeAsync().AsTask(), "释放首个 EmbeddedBrowser");
            }
        }

        // 4) Cold restart simulation: fresh MainWindowViewModel + fresh SessionUiStateStore + fresh EmbeddedBrowser
        using (var restartedStore = new ConversationArchiveStore(pathService, Log.Logger))
        {
            var restartedUiStore = new SessionUiStateStore(pathService, Log.Logger);
            var restartedBrowserHost = new EmbeddedBrowser(
                Path.Combine(root, "missing-cef"),
                Path.Combine(root, "BrowserProfile"),
                configService);
            var restartedCu = new ComputerUseService(configService, Log.Logger, restartedBrowserHost, new ModelRoleProbeService());
            using var restartedBrowserVm = new EmbeddedBrowserViewModel(restartedBrowserHost, restartedCu, localization, new NoopUrlOpener());
            using var configSession2 = new AppConfigurationSession(configService);
            using var watcher2 = new WorkspaceWatcherService();
            using var workbench2 = new WorkspaceWorkbenchViewModel(
                new WorkspaceOperationCoordinator(),
                pathService,
                new StubInteractionService(),
                watcher2,
                new GitBranchService(new RepositoryActivityGate()));
            var terminalManager2 = new TerminalSessionManager(Log.Logger);
            using var terminalVm2 = new TerminalPanelViewModel(terminalManager2);

            using var vm2 = new MainWindowViewModel(
                chatService: null,
                configService: configService,
                promptService: null,
                logService: null,
                knowledgeBaseService: null,
                localizationService: localization,
                fileSystemService: null,
                platformPathService: pathService,
                functionRegistry: null,
                tokenService: new TokenService(),
                attachmentStoreService: null,
                systemAudioService: null,
                archiveService: null,
                imageGenerationSessionService: null,
                workspaceService: workspaceService,
                conversationStore: restartedStore,
                workbench: workbench2,
                configurationSession: configSession2,
                terminalPanelViewModel: terminalVm2,
                browser: restartedBrowserVm,
                sessionUiStateStore: restartedUiStore);

            try
            {
                PumpUntil(() => !vm2.IsConversationTreeLoading, 5000, "重启后会话树加载完成");
                var itemA = FindConversationItem(vm2, historyIdA);
                vm2.SelectConversationCommand.Execute(itemA);
                PumpUntil(() => !vm2.IsConversationSwitching && vm2.SelectedConversation?.ConversationId == convIdA, 5000, "重启后打开会话 A");

                Check(!vm2.IsRightPanelCollapsed, "冷重启后打开会话 A 应恢复右侧栏展开状态");
                Check(Math.Abs(vm2.Config!.MainLayout.RightWidth - 560) < 0.5 && Math.Abs(vm2.Config.MainLayout.LeftWidth - 290) < 0.5,
                    $"冷重启后应恢复会话 A 的侧边栏尺寸 (got L={vm2.Config.MainLayout.LeftWidth}, R={vm2.Config.MainLayout.RightWidth})");
                Check(vm2.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.Logs), "冷重启后应恢复会话 A 的 Logs 标签");
                Check(vm2.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.FileEditor), "冷重启后应恢复会话 A 的 FileEditor 标签");
                Check(vm2.RightPane.Tabs.Any(t => t.Kind == RightPaneTabKind.Browser)
                      && restartedBrowserVm.Tabs.Any(t => t.Url.Contains("release-a", StringComparison.Ordinal)),
                    "冷重启后应恢复会话 A 持久化的浏览器标签 URL 与标题");

                // Switch to Conv B and verify Conv B's collapsed state & width survived cold restart too
                var itemB = FindConversationItem(vm2, historyIdB);
                vm2.SelectConversationCommand.Execute(itemB);
                PumpUntil(() => !vm2.IsConversationSwitching && vm2.SelectedConversation?.ConversationId == convIdB, 5000, "重启后切到会话 B");
                Check(vm2.IsRightPanelCollapsed && Math.Abs(vm2.Config.MainLayout.RightWidth - 415) < 0.5,
                    $"冷重启后会话 B 应独立恢复其折叠与宽度 (collapsed={vm2.IsRightPanelCollapsed}, R={vm2.Config.MainLayout.RightWidth})");

                // 5) Deleting Conv A cleans up its persisted SessionUiState without touching Conv B
                itemA.RequestDeleteCommand.Execute(null);
                PumpUntil(() => restartedUiStore.Load(convIdA) == null, 5000, "删除会话 A 后必须清理其 SessionUiState 存档");
                Check(restartedUiStore.Load(convIdB) != null, "删除会话 A 不得影响会话 B 的 SessionUiState 存档");
            }
            finally
            {
                PumpTask(restartedCu.DisposeAsync().AsTask(), "释放重启后 ComputerUseService");
                PumpTask(terminalManager2.DisposeAsync().AsTask(), "释放重启后 TerminalSessionManager");
                PumpTask(restartedBrowserHost.DisposeAsync().AsTask(), "释放重启后 EmbeddedBrowser");
            }
        }

        TryDeleteDirectory(root);
    }

    private static void VerifyReadOnlyTerminalMonitorAndInlineLiveTail()
    {
        var root = CreateTempRoot("terminal-monitor");
        var wsDir = Path.Combine(root, "ws-mon");
        Directory.CreateDirectory(wsDir);

        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = true,
            ActiveAppMode = AppMode.Peripatos
        };
        config.MainLayout.PeripatosRightPanelCollapsed = true;

        var configService = new TestConfigService(config, Path.Combine(root, "config.json"));
        var pathService = new TestPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var uiStore = new SessionUiStateStore(pathService, Log.Logger);
        var liveStreams = new LiveTaskStreamService();
        var bgJobs = new BackgroundJobService(Log.Logger);
        using var store = new ConversationArchiveStore(pathService, Log.Logger);
        var workspaceService = new WorkspaceService(pathService, Log.Logger, configService);
        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            pathService,
            new StubInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));

        using var vm = new MainWindowViewModel(
            chatService: null,
            configService: configService,
            promptService: null,
            logService: null,
            knowledgeBaseService: null,
            localizationService: localization,
            fileSystemService: null,
            platformPathService: pathService,
            functionRegistry: null,
            tokenService: new TokenService(),
            attachmentStoreService: null,
            systemAudioService: null,
            archiveService: null,
            imageGenerationSessionService: null,
            workspaceService: workspaceService,
            conversationStore: store,
            workbench: workbench,
            configurationSession: configSession,
            sessionUiStateStore: uiStore,
            liveTaskStreams: liveStreams);

        Window? monitorWindow = null;
        try
        {
            PumpUntil(() => !vm.IsConversationTreeLoading && !vm.IsConversationSwitching && vm.SelectedConversation != null,
                5000, "加载会话树与默认会话");
            var convId = vm.SelectedConversation!.ConversationId;
            Check(!string.IsNullOrWhiteSpace(convId), "默认会话应存在有效的 ConversationId");
            Check(vm.IsRightPanelCollapsed, "Peripatos 默认右侧栏应处于收起状态");

            // Add an assistant message with a running execute_terminal_command ToolCallEntry
            var assistantMsg = new ChatMessage { Role = "assistant" };
            var toolEntry = new ToolCallEntry
            {
                ToolCallId = "call-release-1",
                Name = "execute_terminal_command",
                Summary = "运行命令 · bash Scripts/release.sh --version 1.14.0",
                Status = ToolCallStatus.Running,
                StartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-5)
            };
            var seg = new ChatMessageSegment { Kind = ChatMessageSegmentKind.ToolCallGroup };
            seg.ToolCalls.Add(toolEntry);
            assistantMsg.Segments.Add(seg);
            vm.DisplayedConversation.Messages.Add(assistantMsg);

            // Start live run & stream ANSI + CR spinner + real log lines
            var run1 = liveStreams.StartRun(
                convId,
                "bash Scripts/release.sh --version 1.14.0",
                wsDir,
                toolCallId: "call-release-1");
            liveStreams.AppendOutput(run1.RunId, "\u001b[32m⠋ Packing...\rStep 1: Building Release\nStep 2: Signing bundle\n");
            // Wait past 250ms throttle window and push another line so TailUpdated fires
            Thread.Sleep(280);
            liveStreams.AppendOutput(run1.RunId, "Step 3: Uploading checksums\n");
            Dispatcher.UIThread.RunJobs();

            Check(toolEntry.CanPinToMonitor && toolEntry.LiveRunId == run1.RunId,
                "运行中的终端工具行应绑定 LiveRunId 并显示手动挂载监视器入口");
            Check(toolEntry.ShowLiveTail && toolEntry.LiveTailText.Contains("Step 3: Uploading checksums", StringComparison.Ordinal),
                $"运行中的终端工具行应显示清洗后的实时输出尾 (got: '{toolEntry.LiveTailText}')");
            Check(!toolEntry.LiveTailText.Contains("\u001b", StringComparison.Ordinal),
                "实时输出尾必须清洗 ANSI 转义序列");

            // Manual pin -> auto-expands right panel even in Peripatos & opens TerminalMonitor with script name!
            toolEntry.PinToMonitorCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Check(!vm.IsRightPanelCollapsed, "手动挂载只读监视器时（含 Peripatos）必须自动展开右侧工作栏");
            var monitorTabs = vm.RightPane.Tabs.Where(t => t.Kind == RightPaneTabKind.TerminalMonitor).ToList();
            Check(monitorTabs.Count == 1 && monitorTabs[0].Title == "release.sh",
                $"监视器标签标题应自动提取脚本名 'release.sh' (got count={monitorTabs.Count}, title='{monitorTabs.FirstOrDefault()?.Title}')");

            // Idempotent re-pin focuses existing tab without creating duplicates
            toolEntry.PinToMonitorCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(vm.RightPane.Tabs.Count(t => t.Kind == RightPaneTabKind.TerminalMonitor) == 1,
                "重复点击同一任务的监视器按钮必须幂等聚焦，不得重复开标签");

            // Second run with same script name disambiguates to "release.sh #2"
            var run2 = liveStreams.StartRun(convId, "bash Scripts/release.sh --dry-run", wsDir, toolCallId: "call-release-2");
            vm.RightPane.OpenTerminalMonitor(run2.RunId);
            Dispatcher.UIThread.RunJobs();
            var titles = vm.RightPane.Tabs.Where(t => t.Kind == RightPaneTabKind.TerminalMonitor).Select(t => t.Title).ToList();
            Check(titles.Contains("release.sh") && titles.Contains("release.sh #2"),
                $"同名命令的第二个监视器应自动编号消歧 (got: {string.Join(", ", titles)})");

            // Render TerminalMonitorView and verify STRICT READ-ONLY UI with ZERO Stop button!
            vm.RightPane.OpenTerminalMonitor(run1.RunId);
            Dispatcher.UIThread.RunJobs();
            var monitorVm = vm.RightPane.ActiveTerminalMonitor
                ?? throw new InvalidOperationException("应激活有效的 TerminalMonitorViewModel");

            var monitorView = new TerminalMonitorView { DataContext = monitorVm };
            monitorWindow = new Window { Content = monitorView, Width = 640, Height = 520 };
            monitorWindow.Show();
            Dispatcher.UIThread.RunJobs();

            var codeEditor = monitorView.GetVisualDescendants().OfType<CodeEditor>().FirstOrDefault();
            Check(codeEditor != null && codeEditor.IsReadOnly,
                "TerminalMonitorView 必须使用只读 CodeEditor");

            var allButtons = monitorView.GetVisualDescendants().OfType<Avalonia.Controls.Button>().ToList();
            Check(allButtons.All(b =>
                    (b.Name == null || !b.Name.Contains("Stop", StringComparison.OrdinalIgnoreCase))
                    && !string.Equals(b.Content?.ToString(), "停止", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(b.Content?.ToString(), "Stop", StringComparison.OrdinalIgnoreCase)),
                "只读终端监视器绝不允许出现任何停止按钮！");

            // Live stream chunk arrives in monitor, filter works, and output stays retained after completion
            liveStreams.AppendOutput(run1.RunId, "Step 4: Verification complete\n");
            PumpUntil(() => monitorVm.OutputText.Contains("Step 4: Verification complete", StringComparison.Ordinal),
                3000, "监视器应实时收到增量输出");

            monitorVm.ToggleSearchCommand.Execute(null);
            monitorVm.FilterText = "Verification";
            Dispatcher.UIThread.RunJobs();
            Check(monitorVm.IsSearchVisible
                  && monitorVm.DisplayedText.Contains("Step 4: Verification complete", StringComparison.Ordinal)
                  && !monitorVm.DisplayedText.Contains("Step 1:", StringComparison.Ordinal),
                "监视器行过滤应仅保留匹配行");
            monitorVm.ClearFilterCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            liveStreams.CompleteRun(run1.RunId, LiveTaskRunState.Succeeded, exitCode: 0);
            PumpUntil(() => monitorVm.IsSucceeded && !monitorVm.IsRunning, 3000, "任务完成后监视器应切换为已成功状态");
            Check(monitorVm.OutputText.Contains("Step 4: Verification complete", StringComparison.Ordinal),
                "任务结束后监视器必须保留历史输出便于复盘");

            // TerminalMonitor tabs are transient in-memory and MUST NOT persist into SessionUiStateStore!
            vm.PersistActiveConversationUiState(synchronous: true);
            var persisted = uiStore.Load(convId);
            Check(persisted == null || persisted.Tabs.All(t => !string.Equals(t.Kind, "TerminalMonitor", StringComparison.OrdinalIgnoreCase)),
                "瞬态只读终端监视器标签不得写入持久化 SessionUiState 存档");

            // Verify BackgroundJobBarViewModel derives crisp script title and exposes WatchInRightPaneCommand
            string? watchedRunId = null;
            using var bgBarVm = new BackgroundJobBarViewModel(
                bgJobs,
                (key, fallback) => localization.GetString(key, fallback),
                liveStreams,
                openTerminalMonitor: id => watchedRunId = id);
            bgBarVm.SetConversationId(convId);

            var jobGate = new TaskCompletionSource<BackgroundJobCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bgSnap = bgJobs.StartJob(
                convId,
                BackgroundJobKind.ShellCommand,
                "bash Scripts/release.sh --version 1.14.0",
                (_, ct) => jobGate.Task.WaitAsync(ct));
            liveStreams.AttachJob(run2.RunId, bgSnap.JobId);
            Dispatcher.UIThread.RunJobs();
            PumpUntil(() => bgBarVm.HasActiveJobs, 3000, "后台任务栏应显示运行中的 shell 任务");
            var jobItem = bgBarVm.ActiveJobs.First(j => j.JobId == bgSnap.JobId);
            Check(jobItem.DisplayTitle == "release.sh", $"后台任务栏应提取脚本名 'release.sh'，实际 '{jobItem.DisplayTitle}'");
            Check(jobItem.CanWatchInRightPane, "后台 shell 任务应暴露右侧监视器观测入口");
            jobItem.WatchInRightPaneCommand.Execute(null);
            Check(watchedRunId == run2.RunId, "点击后台任务栏观测图标必须触发对应 RunId 的右侧监视器回调");
            jobGate.TrySetResult(new BackgroundJobCompletion(BackgroundJobState.Succeeded, "done", 0));
            PumpUntil(() => !bgBarVm.HasActiveJobs, 3000, "后台任务完成后应从活动栏移除");
        }
        finally
        {
            monitorWindow?.Close();
            Dispatcher.UIThread.RunJobs();
            PumpTask(bgJobs.DisposeAsync().AsTask(), "释放 BackgroundJobService");
            TryDeleteDirectory(root);
        }
    }

    private static void VerifyGlauxMinimalFixedLineLiveActivityAndIdleCpuFix()
    {
        var root = CreateTempRoot("glaux-live-progress");
        var paths = new TestPathService(root);
        var configService = new TestConfigService(new AppConfig
        {
            Glaux = new GlauxConfig { Enabled = true, FullAutonomyConfirmed = true }
        }, Path.Combine(root, "config.json"));
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");

        using var db = new GlauxDatabase(paths, Log.Logger);
        var threadStore = new GlauxThreadStore(db);
        var orchestrator = new DispatchProgressFakeOrchestrator();
        using var fakeAgent = new MultiStepFakeGlauxAgent();

        using var vm = new GlauxModalViewModel(
            configService,
            threadStore,
            fakeAgent,
            Log.Logger,
            orchestrator: orchestrator,
            localizationService: localization);

        var modalView = new GlauxModalView { DataContext = vm, IsVisible = false };
        var cornerView = new GlauxCornerEntryView { IsVisible = false };
        var hostGrid = new Grid();
        hostGrid.Children.Add(cornerView);
        hostGrid.Children.Add(modalView);

        var window = new Window { Content = hostGrid, Width = 1200, Height = 880 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1) Idle CPU fix: hidden GlauxModalView and hidden GlauxCornerEntryView MUST have zero running timers!
            var headerOwl = modalView.FindControl<GlauxAvatarControl>("HeaderOwl")
                ?? throw new InvalidOperationException("HeaderOwl missing");
            var onboardingOwl = modalView.FindControl<GlauxAvatarControl>("OnboardingOwl")
                ?? throw new InvalidOperationException("OnboardingOwl missing");
            var heroOwl = modalView.FindControl<GlauxAvatarControl>("ChatHeroOwl")
                ?? throw new InvalidOperationException("ChatHeroOwl missing");
            var cornerEdge = cornerView.FindControl<GlauxCornerEdgeControl>("CornerEdge")
                ?? throw new InvalidOperationException("CornerEdge missing");
            var peekOwl = cornerView.FindControl<GlauxAvatarControl>("PeekOwl")
                ?? throw new InvalidOperationException("PeekOwl missing");

            Check(!headerOwl.IsTimerRunning && !onboardingOwl.IsTimerRunning && !heroOwl.IsTimerRunning && !peekOwl.IsTimerRunning,
                "初始关闭/隐藏状态下的 GlauxAvatarControl 必须全部停表，不得空转消耗 CPU");
            Check(!cornerEdge.IsTimerRunning,
                "隐藏状态下的 GlauxCornerEdgeControl 必须停表");

            // Open then close -> verify visible hero owl starts animating AND hiding modal stops ALL owl timers immediately!
            modalView.IsVisible = true;
            PumpTask(vm.OpenCommand.ExecuteAsync(null), "打开 Glaux");
            Dispatcher.UIThread.RunJobs();
            Check(heroOwl.IsTimerRunning, "展开后处于可见大舞台的 ChatHeroOwl 应正常驱动动画计时器");
            Check(!headerOwl.IsTimerRunning && !onboardingOwl.IsTimerRunning,
                "展开期间隐藏分支的 HeaderOwl 与 OnboardingOwl 不得启动计时器");

            modalView.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Check(!heroOwl.IsTimerRunning && !headerOwl.IsTimerRunning && !onboardingOwl.IsTimerRunning,
                "关闭 Glaux 弹窗后，所有 GlauxAvatarControl 必须立即停表实现零空闲 CPU");

            // 2) Re-open Glaux and verify strictly minimalist UI: ZERO docked bars, ZERO tool/reasoning cards!
            modalView.IsVisible = true;
            vm.OnAvatarSequenceCompleted("land");
            Dispatcher.UIThread.RunJobs();

            Check(modalView.FindControl<TaskPlanBarView>("GlauxTaskPlanBar") == null,
                "Glaux 对话页不得包含停靠多步计划栏");
            Check(modalView.FindControl<BackgroundJobBarView>("GlauxBackgroundJobBar") == null,
                "Glaux 对话页不得包含停靠后台任务栏");
            Check(!modalView.GetVisualDescendants().OfType<ToolCallRowView>().Any(),
                "Glaux 对话页不得堆叠重型 ToolCallRowView 卡片");
            Check(!modalView.GetVisualDescendants().OfType<ReasoningRowView>().Any(),
                "Glaux 对话页不得堆叠 ReasoningRowView 容器");

            // 3) Multi-round fixed-line live activity: plain-language action + target + live elapsed timer + dispatch relay
            vm.InputText = "帮我跑完发布构建";
            var sendTask = vm.SendCommand.ExecuteAsync(null);
            PumpUntil(() => fakeAgent.IsWaitingForRelease, 3000, "等待测试代理进入运行态");
            Dispatcher.UIThread.RunJobs();

            var assistantMsg = vm.Messages.Last(m => m.IsAssistant);
            Check(assistantMsg.IsProcessing, "运行期间应显示固定内联加载行");
            Check(assistantMsg.ActiveActivityText.Contains("正在运行 release.sh", StringComparison.Ordinal)
                  && !assistantMsg.ActiveActivityText.Contains("execute_terminal_command", StringComparison.Ordinal),
                $"固定活动行应展示人话动作与脚本名而非英文函数名 (got: '{assistantMsg.ActiveActivityText}')");

            // Deterministic clock tick verifies live elapsed suffix on the exact same fixed line
            vm.RefreshActiveActivityClockForTest(DateTimeOffset.UtcNow.AddSeconds(14));
            Check(assistantMsg.ActiveActivityText.Contains("正在运行 release.sh · 14s", StringComparison.Ordinal),
                $"实时计时应直接刷新在原位单行尾部 (got: '{assistantMsg.ActiveActivityText}')");

            // Dispatch progress updates the same fixed single line in-place when glaux_dispatch_sessions is active
            fakeAgent.EmitDispatchStarting("g-call-dispatch");
            Dispatcher.UIThread.RunJobs();
            orchestrator.EmitProgress(new GlauxDispatchedSessionProgress(
                ToolCallId: "g-call-dispatch",
                Title: "发布 1.14.0",
                TargetMode: AppMode.Ergasterion,
                HistoryId: "hist-1",
                IsCompleted: false,
                Succeeded: false,
                StatusLine: "正在工作区执行：发布 1.14.0"));
            Dispatcher.UIThread.RunJobs();
            vm.RefreshActiveActivityClockForTest(DateTimeOffset.UtcNow.AddSeconds(26));
            Check(assistantMsg.ActiveActivityText.Contains("正在交给工作区处理「发布 1.14.0」", StringComparison.Ordinal)
                  && assistantMsg.ActiveActivityText.Contains("26s", StringComparison.Ordinal),
                $"委派会话进展应在原位单行展示人话状态与计时 (got: '{assistantMsg.ActiveActivityText}')");
            fakeAgent.EmitDispatchCompleted("g-call-dispatch");
            Dispatcher.UIThread.RunJobs();

            // Still zero heavy tool/reasoning containers even during active multi-tool turn!
            Check(!modalView.GetVisualDescendants().OfType<ToolCallRowView>().Any()
                  && !modalView.GetVisualDescendants().OfType<ReasoningRowView>().Any(),
                "运行多步工具期间 Glaux 对话页仍不得实例化任何工具卡片或思考折叠容器");

            fakeAgent.Release();
            PumpTask(sendTask, "完成 Glaux 多轮回复");
            Dispatcher.UIThread.RunJobs();

            // Verify step count deduplication bug stays fixed AND uses plain-language human labels (no snake_case!)
            Check(!assistantMsg.IsProcessing && string.IsNullOrEmpty(assistantMsg.ActiveActivityText),
                "回复完成后应隐藏加载行并清空实时动作文本");
            Check(assistantMsg.ToolStatusSummary.Contains("4", StringComparison.Ordinal)
                  && assistantMsg.ToolStatusSummary.Contains("运行命令", StringComparison.Ordinal)
                  && !assistantMsg.ToolStatusSummary.Contains("execute_terminal_command", StringComparison.Ordinal),
                $"连续多步调用必须以人话汇总准确总步数 4 (got: '{assistantMsg.ToolStatusSummary}')");
            Check(assistantMsg.Content.Contains("全部三步已完成", StringComparison.Ordinal),
                "最终正文应完整呈现");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            TryDeleteDirectory(root);
        }
    }

    private static ConversationSessionItemViewModel FindConversationItem(MainWindowViewModel vm, string historyId)
    {
        foreach (var item in vm.PinnedConversations)
            if (item.HistoryId == historyId) return item;
        foreach (var item in vm.PeripatosConversations)
            if (item.HistoryId == historyId) return item;
        foreach (var group in vm.ConversationGroups)
            foreach (var item in group.Conversations)
                if (item.HistoryId == historyId) return item;
        throw new InvalidOperationException($"Conversation item '{historyId}' not found in MainWindowViewModel.");
    }

    private static void PumpTask(Task task, string label, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out ({timeoutMs}ms) while {label}.");
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string description)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out ({timeoutMs}ms): {description}");
            Thread.Sleep(15);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"athena-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class MultiStepFakeGlauxAgent : IGlauxAgentService
    {
        private TaskCompletionSource? _gate;
        private Action<GlauxAgentStreamEvent>? _activeOnEvent;
        public bool IsBusy => _gate is { Task.IsCompleted: false };
        public bool IsWaitingForRelease => _gate is { Task.IsCompleted: false };
        public event EventHandler<bool>? BusyChanged;
        public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived { add { } remove { } }
        public void PublishProactiveMessage(GlauxMessageRecord message) { }
        public void CancelCurrentUserTurn() => _gate?.TrySetCanceled();
        public void Release() => _gate?.TrySetResult();

        public void EmitDispatchStarting(string toolCallId)
            => _activeOnEvent?.Invoke(new GlauxAgentStreamEvent(
                GlauxStreamEventKind.ToolStarting,
                ToolName: "glaux_dispatch_sessions",
                ToolCallId: toolCallId,
                ToolArguments: "{\"tasksJson\":\"[{\\\"title\\\":\\\"发布 1.14.0\\\"}]\"}"));

        public void EmitDispatchCompleted(string toolCallId)
            => _activeOnEvent?.Invoke(new GlauxAgentStreamEvent(
                GlauxStreamEventKind.ToolCompleted,
                Text: "done",
                ToolName: "glaux_dispatch_sessions",
                ToolSucceeded: true,
                ToolCallId: toolCallId));

        public async Task<GlauxAgentTurnResult> SendUserMessageAsync(
            string userText,
            Action<GlauxAgentStreamEvent>? onEvent = null,
            IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            _activeOnEvent = onEvent;
            BusyChanged?.Invoke(this, true);
            try
            {
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ReasoningDelta, Text: "先分析三步构建顺序"));

                // Step 1
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolStarting, ToolName: "execute_terminal_command", ToolCallId: "g-call-1", ToolArguments: "{\"command\":\"dotnet restore\"}"));
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolCompleted, Text: "restored", ToolName: "execute_terminal_command", ToolSucceeded: true, ToolCallId: "g-call-1", ToolArguments: "{\"command\":\"dotnet restore\"}"));

                // Step 2
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolStarting, ToolName: "execute_terminal_command", ToolCallId: "g-call-2", ToolArguments: "{\"command\":\"dotnet build -c Release\"}"));
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolCompleted, Text: "built", ToolName: "execute_terminal_command", ToolSucceeded: true, ToolCallId: "g-call-2", ToolArguments: "{\"command\":\"dotnet build -c Release\"}"));

                // Step 3 (stays running past debounce window while test verifies fixed-line action + live clock + dispatch relay)
                await Task.Delay(230, cancellationToken);
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolStarting, ToolName: "execute_terminal_command", ToolCallId: "g-call-3", ToolArguments: "{\"command\":\"bash Scripts/release.sh --version 1.14.0\"}"));

                _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _gate.Task.WaitAsync(cancellationToken);

                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolCompleted, Text: "packed", ToolName: "execute_terminal_command", ToolSucceeded: true, ToolCallId: "g-call-3", ToolArguments: "{\"command\":\"bash Scripts/release.sh --version 1.14.0\"}"));
                onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.TextDelta, Text: "全部三步已完成。"));

                return new GlauxAgentTurnResult(true, "全部三步已完成。", null, 100, 50, 3, false, null);
            }
            finally
            {
                BusyChanged?.Invoke(this, false);
            }
        }

        public Task<GlauxAgentTurnResult> RunSilentAutonomousTurnAsync(
            string triggerPrompt,
            GlauxTriggerSource triggerSource,
            GlauxMessageKind cardKind = GlauxMessageKind.ProactiveCard,
            string? metadataJson = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxAgentTurnResult(true, string.Empty, null, 0, 0, 0, false, null));

        public void Dispose() { }
    }

    private sealed class DispatchProgressFakeOrchestrator : IGlauxSessionOrchestrator
    {
        public bool IsHostReady => true;
        public event EventHandler<GlauxDispatchedSessionProgress>? DispatchProgressChanged;
        public void EmitProgress(GlauxDispatchedSessionProgress progress) => DispatchProgressChanged?.Invoke(this, progress);
        public void AttachHost(IGlauxSessionHost host) { }
        public void DetachHost(IGlauxSessionHost host) { }
        public Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(string intent, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxWorkspaceIntentResolution(AppMode.Peripatos, null, null, "", Array.Empty<GlauxWorkspaceIntentCandidate>()));
        public Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(IReadOnlyList<GlauxSessionDispatchSpec> specs, bool waitForAll = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxSessionRunOutcome>>(Array.Empty<GlauxSessionRunOutcome>());
        public Task<GlauxSessionRunOutcome> ContinueSessionAsync(string historyId, string instruction, bool waitForCompletion = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxSessionRunOutcome(true, historyId, "", AppMode.Peripatos, null, "", "", Array.Empty<string>(), null));
        public Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<(bool Succeeded, string Message)> DeleteSessionAsync(string historyId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, ""));
        public Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(string name, string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult((true, (WorkspaceProfile?)null, ""));
        public Task<(bool Succeeded, string Message)> DeleteWorkspaceAsync(string workspaceId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, ""));
        public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>(Array.Empty<GlauxLiveSessionSummary>());
        public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestConfigService(AppConfig config, string path) : IConfigService
    {
        private AppConfig _config = config;
        public string ConfigFilePath => path;
        public event EventHandler<AppConfig>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => _config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(_config);
        public void Save(AppConfig config) => _config = config;
        public Task SaveAsync(AppConfig config)
        {
            _config = config;
            return Task.CompletedTask;
        }
        public Task SaveImmediateAsync(AppConfig config) => SaveAsync(config);
        public void ResetToDefault() => _config = new AppConfig();
    }

    private sealed class TestPathService(string root) : IPlatformPathService
    {
        public string GetAppDataDirectory() => root;
        public string GetConfigFilePath() => Path.Combine(root, "config.json");
        public string GetLogDirectory() => Path.Combine(root, "Logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(root, "KnowledgeBase");
        public string GetHistoryDirectory() => Path.Combine(root, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(root, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(root, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(root, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(root, "cron_tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled_tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(root, "vectors.db");
        public string GetWorkspacesDirectory() => Path.Combine(root, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "Workspaces", workspaceId);
    }

    private sealed class NoopUrlOpener : IExternalUrlOpener
    {
        public bool TryOpen(string url) => true;
    }

    private sealed class StubInteractionService : IUserInteractionService
    {
        public Task<bool> ConfirmAsync(
            string title,
            string message,
            string confirmText,
            string cancelText,
            bool showDontAskAgain = true)
            => Task.FromResult(true);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, string displayName, IReadOnlyList<string> patterns, bool allowMultiple)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string displayName, IReadOnlyList<string> patterns)
            => Task.FromResult<string?>(null);
        public Task ShowImagePreviewAsync(ChatAttachment attachment) => Task.CompletedTask;
    }
}
