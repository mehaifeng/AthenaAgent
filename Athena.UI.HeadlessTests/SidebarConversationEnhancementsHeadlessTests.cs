#pragma warning disable CA2000 // MainWindowViewModel.Dispose() owns and disposes attached sessions and chats.
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class SidebarConversationEnhancementsHeadlessTests
{
    public static void Run(string? screenshotOutputPath = null)
    {
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var previousTheme = Application.Current!.RequestedThemeVariant;

        try
        {
            VerifySidebarRelativeTimeTooltipAndGroupOverflow(localization, screenshotOutputPath);
            VerifySilentTitleGenerationPreservesUpdatedAt(localization);
            Console.WriteLine("[PASS] sidebar-sessions: relative time badges, silent title generation/rename/pin preserve UpdatedAt while dialogue edits refresh it, hover tooltip card (title/workspace-or-NULL/timestamp + folder & clock icons), and >6 collapsible group overflow toggle (zh-CN/en-US + search + live refresh)");
        }
        finally
        {
            localization.SwitchLanguage("zh-CN");
            Application.Current!.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifySidebarRelativeTimeTooltipAndGroupOverflow(
        LocalizationService localization,
        string? screenshotOutputPath)
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-sidebar-ui-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "AthenaWorkspace");
        var relocatedDir = Path.Combine(root, "AthenaWorkspaceMoved");
        var mountedDir = Path.Combine(root, "MountedDocs");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(relocatedDir);
        Directory.CreateDirectory(mountedDir);

        try
        {
            var pathService = new TemporaryPathService(root);
            var workspace = new WorkspaceProfile
            {
                Id = Guid.NewGuid().ToString(),
                Name = "AthenaWorkspace",
                DirectoryPath = wsDir
            };

            using var vm = new MainWindowViewModel(
                chatService: null,
                configService: null,
                promptService: null,
                logService: null,
                knowledgeBaseService: null,
                localizationService: localization,
                fileSystemService: null,
                platformPathService: pathService,
                functionRegistry: null,
                tokenService: null,
                attachmentStoreService: null,
                systemAudioService: null,
                archiveService: null,
                imageGenerationSessionService: null);

            PumpUntil(() => !vm.IsConversationTreeLoading, 5000, "等待主窗口会话树初始化完成");

            vm.ConversationGroups.Clear();
            vm.PeripatosConversations.Clear();

            var now = DateTime.Now;
            var globalGroup = new WorkspaceConversationGroupViewModel(null, pathService.GetHistoryDirectory(), localization);
            var wsGroup = new WorkspaceConversationGroupViewModel(workspace, string.Empty, localization);

            var globalChat = CreateChat(localization, AppMode.Ergasterion, null);
            var globalSession = new ConversationSessionItemViewModel(globalChat, null, null, null, localization, AppMode.Ergasterion)
            {
                Title = "全局无绑定目录会话",
                UpdatedAt = now.AddMinutes(-5)
            };
            globalGroup.Conversations.Add(globalSession);

            // 9 workspace sessions with diverse timestamps (now, 5m, 3h, 10h, 1d, 3d, 14d, 45d, 123d)
            var offsets = new[]
            {
                (Title: "超长会话标题测试：用于验证左侧栏省略但悬停浮窗能够完整展示会话全称", Delta: TimeSpan.FromSeconds(-20), Expected: "now"),
                (Title: "排查定时任务状态同步", Delta: TimeSpan.FromMinutes(-5), Expected: "5m"),
                (Title: "设计左侧会话分组折叠交互", Delta: TimeSpan.FromHours(-3), Expected: "3h"),
                (Title: "审查上下文压缩预算策略", Delta: TimeSpan.FromHours(-10), Expected: "10h"),
                (Title: "补齐工具审批边界测试", Delta: TimeSpan.FromDays(-1).Add(TimeSpan.FromMinutes(-10)), Expected: "1d"),
                (Title: "优化渲染管线与主题切换", Delta: TimeSpan.FromDays(-3), Expected: "3d"),
                (Title: "第七条会话（收起后隐藏）", Delta: TimeSpan.FromDays(-14), Expected: "14d"),
                (Title: "第八条会话（搜索定位目标-UNIQUE8848）", Delta: TimeSpan.FromDays(-45), Expected: "45d"),
                (Title: "第九条历史会话", Delta: TimeSpan.FromDays(-123), Expected: "123d")
            };

            var wsSessions = new List<ConversationSessionItemViewModel>();
            foreach (var entry in offsets)
            {
                var chat = CreateChat(localization, AppMode.Ergasterion, workspace);
                var session = new ConversationSessionItemViewModel(chat, workspace, null, null, localization, AppMode.Ergasterion)
                {
                    Title = entry.Title,
                    UpdatedAt = now.Add(entry.Delta)
                };
                wsGroup.Conversations.Add(session);
                wsSessions.Add(session);
            }

            // Peripatos session to verify NULL -> dynamic mounted directory transition
            var peripatosChat = CreateChat(localization, AppMode.Peripatos, null);
            var peripatosSession = new ConversationSessionItemViewModel(peripatosChat, null, null, null, localization, AppMode.Peripatos)
            {
                Title = "漫游动态挂载会话",
                UpdatedAt = now.AddHours(-2)
            };
            vm.PeripatosConversations.Add(peripatosSession);

            vm.ConversationGroups.Add(globalGroup);
            vm.ConversationGroups.Add(wsGroup);
            vm.SelectedConversation = wsSessions[0];

            // Verify Peripatos NULL vs dynamic mount live update
            Check(peripatosSession.BoundDirectoryDisplayText == "NULL", "未挂载目录的漫游会话绑定目录应显示 NULL");
            peripatosChat.TryMountDirectory(mountedDir, out _);
            Check(peripatosSession.BoundDirectoryDisplayText == mountedDir, "漫游会话挂载目录后悬停目录文本应即时刷新");
            peripatosChat.TryUnmountByTarget(mountedDir, out _);
            Check(peripatosSession.BoundDirectoryDisplayText == "NULL", "漫游会话卸载全部目录后应恢复显示 NULL");

            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            var window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            try
            {
                // 1. Group > 6 starts collapsed to first 6 items
                Check(wsGroup.Conversations.Count == 9, "工作区分组总会话数应保持为 9");
                Check(wsGroup.VisibleConversations.Count == 6, "超过 6 条时默认只展示前 6 条会话");
                Check(wsGroup.HasOverflowConversations && wsGroup.HiddenConversationCount == 3, "收起态应报告隐藏 3 个会话");
                Check(wsGroup.OverflowToggleText == "展开3个会话", $"中文收起态按钮应为“展开3个会话”，实际为：{wsGroup.OverflowToggleText}");
                Check(!globalGroup.HasOverflowConversations && globalGroup.VisibleConversations.Count == 1, "不超过 6 条的分组不应显示展开按钮");

                var navGroups = window.GetVisualDescendants().OfType<StackPanel>()
                    .Where(panel => panel.Classes.Contains("nav-group"))
                    .ToList();
                var wsNavGroup = navGroups.Single(panel => ReferenceEquals(panel.DataContext, wsGroup));
                var globalNavGroup = navGroups.Single(panel => ReferenceEquals(panel.DataContext, globalGroup));

                var wsRowsCollapsed = wsNavGroup.GetVisualDescendants().OfType<Grid>()
                    .Where(grid => grid.Classes.Contains("conversation-row") && grid.IsVisible)
                    .ToList();
                Check(wsRowsCollapsed.Count == 6, $"收起态下实际渲染的会话行数应为 6，实际为：{wsRowsCollapsed.Count}");

                // Verify relative time badges + placement strictly left of overflow menu button
                for (var i = 0; i < 6; i++)
                {
                    var row = wsRowsCollapsed.Single(r => ReferenceEquals(r.DataContext, wsSessions[i]));
                    var timeText = row.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(tb => tb.Classes.Contains("session-relative-time"))
                        ?? throw new InvalidOperationException("每个会话行必须渲染相对时间标签。");
                    Check(timeText.Text == offsets[i].Expected,
                        $"第 {i} 条会话相对时间应为 '{offsets[i].Expected}'，实际为 '{timeText.Text}'");

                    var menuBtn = row.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("conversation-menu"))
                        ?? throw new InvalidOperationException("会话行缺少菜单按钮。");
                    var timeRight = timeText.TranslatePoint(new Point(timeText.Bounds.Width, 0), row)!.Value.X;
                    var menuLeft = menuBtn.TranslatePoint(new Point(0, 0), row)!.Value.X;
                    Check(timeRight <= menuLeft + 1.0 && menuLeft - timeRight <= 16.0,
                        $"相对时间标签应紧挨着菜单按钮左侧（timeRight={timeRight:F1}, menuLeft={menuLeft:F1}）");
                }

                // Verify live relative time refresh timer hook
                vm.RefreshConversationRelativeTimes(now.AddMinutes(5));
                Dispatcher.UIThread.RunJobs();
                Check(wsSessions[0].RelativeTimeText == "5m", $"时间推进 5 分钟后 now 应刷新为 5m，实际为 '{wsSessions[0].RelativeTimeText}'");
                vm.RefreshConversationRelativeTimes(now);
                Dispatcher.UIThread.RunJobs();
                Check(wsSessions[0].RelativeTimeText == "now", "恢复参考时间后应重新显示 now");

                // 2. Verify hover tooltip card contents, bindings, and icons (workspace session & NULL global session)
                VerifyRowTooltip(wsRowsCollapsed.Single(r => ReferenceEquals(r.DataContext, wsSessions[0])),
                    expectedTitle: offsets[0].Title,
                    expectedDirectory: $"AthenaWorkspace · {wsDir}",
                    expectedUpdatedAt: ConversationSessionTimeFormatter.FormatUpdatedAt(wsSessions[0].UpdatedAt));

                var globalRow = globalNavGroup.GetVisualDescendants().OfType<Grid>()
                    .Single(grid => grid.Classes.Contains("conversation-row") && ReferenceEquals(grid.DataContext, globalSession));
                VerifyRowTooltip(globalRow,
                    expectedTitle: "全局无绑定目录会话",
                    expectedDirectory: "NULL",
                    expectedUpdatedAt: ConversationSessionTimeFormatter.FormatUpdatedAt(globalSession.UpdatedAt));

                // Workspace rename & relocate live-updates BoundDirectoryDisplayText
                workspace.DirectoryPath = relocatedDir;
                wsGroup.NotifyRelocated();
                Check(wsSessions[0].BoundDirectoryDisplayText == $"AthenaWorkspace · {relocatedDir}",
                    "工作区重新定位后悬停目录文本应即时同步");
                workspace.DirectoryPath = wsDir;
                wsGroup.NotifyRelocated();

                // 3. Verify text-style overflow button, zh-CN <-> en-US localization, expand & collapse back
                var overflowButton = wsNavGroup.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(btn => btn.Classes.Contains("group-overflow-toggle"))
                    ?? throw new InvalidOperationException("超过 6 条会话的分组应包含 group-overflow-toggle 按钮。");
                Check(overflowButton.IsVisible, "收起态下底部展开按钮必须可见");
                Check(Equals(overflowButton.Content, "展开3个会话"), $"中文展开按钮文案不符：{overflowButton.Content}");
                Check(overflowButton.BorderThickness == new Thickness(0), "展开按钮应为无边框文字类型");
                Check(overflowButton.Background is ISolidColorBrush { Color.A: 0 }, "展开按钮背景应为透明文字类型");

                var globalOverflowButton = globalNavGroup.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(btn => btn.Classes.Contains("group-overflow-toggle"));
                Check(globalOverflowButton == null || !globalOverflowButton.IsVisible, "不超过 6 条的分组底部展开按钮必须隐藏");

                // Capture Light collapsed + tooltip preview if requested
                if (!string.IsNullOrWhiteSpace(screenshotOutputPath))
                {
                    var dir = Path.GetDirectoryName(screenshotOutputPath)!;
                    Directory.CreateDirectory(dir);
                    var firstRowButton = wsRowsCollapsed[0].GetVisualDescendants().OfType<Button>()
                        .First(b => b.Classes.Contains("session-row"));
                    ToolTip.SetIsOpen(firstRowButton, true);
                    Dispatcher.UIThread.RunJobs();
                    SaveFrame(window, Path.Combine(dir, "sidebar-light-collapsed-tooltip.png"));
                    ToolTip.SetIsOpen(firstRowButton, false);
                    Dispatcher.UIThread.RunJobs();
                }

                // Switch to en-US and verify "Show N More"
                localization.SwitchLanguage("en-US");
                Dispatcher.UIThread.RunJobs();
                Check(Equals(overflowButton.Content, "Show 3 More"), $"英文展开按钮应显示 'Show 3 More'，实际为：'{overflowButton.Content}'");

                // Click to expand all 9 via real pointer click
                ClickButton(window, overflowButton);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Check(wsGroup.IsShowingAllConversations && wsGroup.VisibleConversations.Count == 9, "点击展开后应展示全部 9 条会话");
                Check(Equals(overflowButton.Content, "Show Less"), $"展开后英文按钮应切换为 'Show Less'，实际为：'{overflowButton.Content}'");
                var wsRowsExpanded = wsNavGroup.GetVisualDescendants().OfType<Grid>()
                    .Where(grid => grid.Classes.Contains("conversation-row") && grid.IsVisible)
                    .ToList();
                Check(wsRowsExpanded.Count == 9, $"展开后应实际渲染 9 行会话，实际为：{wsRowsExpanded.Count}");
                Check(wsRowsExpanded.Single(r => ReferenceEquals(r.DataContext, wsSessions[8]))
                    .GetVisualDescendants().OfType<TextBlock>()
                    .First(tb => tb.Classes.Contains("session-relative-time")).Text == "123d",
                    "第 9 条 123 天前的会话展开后应正确显示 123d");

                // Switch back to zh-CN while expanded
                localization.SwitchLanguage("zh-CN");
                Dispatcher.UIThread.RunJobs();
                Check(Equals(overflowButton.Content, "收起会话"), $"展开后中文按钮应显示 '收起会话'，实际为：'{overflowButton.Content}'");

                // Capture Dark expanded preview if requested
                if (!string.IsNullOrWhiteSpace(screenshotOutputPath))
                {
                    var dir = Path.GetDirectoryName(screenshotOutputPath)!;
                    Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var globalRowButton = globalRow.GetVisualDescendants().OfType<Button>()
                        .First(b => b.Classes.Contains("session-row"));
                    ToolTip.SetIsOpen(globalRowButton, true);
                    Dispatcher.UIThread.RunJobs();
                    SaveFrame(window, Path.Combine(dir, "sidebar-dark-expanded-null-tooltip.png"));
                    ToolTip.SetIsOpen(globalRowButton, false);
                    Dispatcher.UIThread.RunJobs();
                    Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                }

                // Search while expanded preserves expanded state after clearing search
                vm.ConversationSearchText = "UNIQUE8848";
                Dispatcher.UIThread.RunJobs();
                Check(wsGroup.VisibleConversations.Count == 1 && ReferenceEquals(wsGroup.VisibleConversations[0], wsSessions[7]),
                    "搜索位于第 8 条的会话时必须命中并立即展示");
                Check(!wsGroup.HasOverflowConversations, "仅命中 1 条时不应显示展开按钮");
                vm.ConversationSearchText = "";
                Dispatcher.UIThread.RunJobs();
                Check(wsGroup.IsShowingAllConversations && wsGroup.VisibleConversations.Count == 9,
                    "清空搜索后应保留用户原本的全展开状态");

                // Click again to collapse back to 6 via real pointer click
                ClickButton(window, overflowButton);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Check(!wsGroup.IsShowingAllConversations && wsGroup.VisibleConversations.Count == 6, "再次点击应重新收起到前 6 条");
                Check(Equals(overflowButton.Content, "展开3个会话"), $"重新收起后按钮应恢复为 '展开3个会话'，实际为：'{overflowButton.Content}'");

                // Search while collapsed surfaces item #8 (>6) immediately, then restores collapsed state on clear
                vm.ConversationSearchText = "UNIQUE8848";
                Dispatcher.UIThread.RunJobs();
                Check(wsGroup.VisibleConversations.Count == 1 && ReferenceEquals(wsGroup.VisibleConversations[0], wsSessions[7]),
                    "收起态下搜索第 8 条会话也必须立即展示");
                vm.ConversationSearchText = "";
                Dispatcher.UIThread.RunJobs();
                Check(!wsGroup.IsShowingAllConversations && wsGroup.VisibleConversations.Count == 6,
                    "收起态搜索清空后应恢复只展示前 6 条");

                // Collapsing group header hides both rows and overflow toggle
                wsGroup.IsExpanded = false;
                Dispatcher.UIThread.RunJobs();
                Check(!overflowButton.IsEffectivelyVisible, "折叠整个工作区分组时底部展开按钮也必须一并隐藏");
                wsGroup.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();

                // Removing items down to 6 hides the overflow toggle
                wsGroup.Conversations.RemoveAt(8);
                wsGroup.Conversations.RemoveAt(7);
                wsGroup.Conversations.RemoveAt(6);
                Dispatcher.UIThread.RunJobs();
                Check(wsGroup.VisibleConversations.Count == 6 && !wsGroup.HasOverflowConversations,
                    "分组会话删减到 6 条后不应再显示底部展开按钮");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifySilentTitleGenerationPreservesUpdatedAt(ILocalizationService localization)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"athena-title-updatedat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new TempTestPaths(tempRoot);
            using var store = new ConversationArchiveStore(paths, Serilog.Log.Logger);
            var originalUpdatedAt = DateTime.Now.AddHours(-3);
            var historyId = Guid.NewGuid().ToString();

            var seeded = new ConversationHistoryItem
            {
                Id = historyId,
                ConversationId = "conv-silent-title-time",
                Summary = "旧占位标题",
                SessionMode = AppMode.Peripatos,
                Revision = 1,
                CreatedAt = originalUpdatedAt.AddMinutes(-10),
                UpdatedAt = originalUpdatedAt,
                Messages =
                [
                    new ChatMessage { Role = "user", Content = "帮我分析线上慢查询日志", Timestamp = originalUpdatedAt.AddMinutes(-2) },
                    new ChatMessage { Role = "assistant", Content = "已定位到缺少复合索引导致的全表扫描。", Timestamp = originalUpdatedAt }
                ]
            };
            store.SaveAsync(seeded).GetAwaiter().GetResult();

            var config = new AppConfig { ActiveAppMode = AppMode.Peripatos };
            var fakeTitleGenerator = new FixedTitleGenerator("线上慢查询索引分析");
            using var mainVm = new MainWindowViewModel(
                chatService: null,
                configService: new HeadlessConfigService(config),
                promptService: new HeadlessPromptService(),
                logService: null,
                knowledgeBaseService: null,
                localizationService: localization,
                fileSystemService: null,
                platformPathService: paths,
                functionRegistry: null,
                tokenService: null,
                attachmentStoreService: null,
                systemAudioService: null,
                archiveService: null,
                imageGenerationSessionService: null,
                conversationStore: store,
                titleGenerator: fakeTitleGenerator);

            WaitUntil(() => !mainVm.IsConversationTreeLoading && mainVm.PeripatosConversations.Any(s => s.HistoryId == historyId));

            var targetSession = mainVm.PeripatosConversations.Single(s => s.HistoryId == historyId);
            Check(Math.Abs((targetSession.UpdatedAt - originalUpdatedAt).TotalSeconds) < 2.0,
                $"初始加载的 UpdatedAt 应为 3 小时前（actual={targetSession.UpdatedAt:O}）");
            var initialRelative = targetSession.RelativeTimeText;
            Check(initialRelative == "3h", $"初始右侧相对时间应为 3h（actual='{initialRelative}'）");

            // 选中旧会话并切换到新会话 -> 触发后台静默标题生成
            mainVm.SelectedConversation = targetSession;
            Dispatcher.UIThread.RunJobs();
            _ = targetSession.Chat; // 确保会话加载，允许离开时触发静默标题生成
            var otherChat = CreateChat(localization, AppMode.Peripatos, null);
            var otherSession = new ConversationSessionItemViewModel(otherChat, null, store, null, localization, AppMode.Peripatos)
            {
                Title = "另一段会话"
            };
            mainVm.PeripatosConversations.Insert(0, otherSession);
            mainVm.SelectedConversation = otherSession;

            WaitUntil(() => targetSession.Title == "线上慢查询索引分析");
            Dispatcher.UIThread.RunJobs();

            Check(Math.Abs((targetSession.UpdatedAt - originalUpdatedAt).TotalSeconds) < 2.0,
                $"后台生成标题不得修改 UpdatedAt（expected={originalUpdatedAt:O}, actual={targetSession.UpdatedAt:O}）");
            Check(targetSession.RelativeTimeText == initialRelative,
                $"后台生成标题不得改变右侧相对时间显示（expected='{initialRelative}', actual='{targetSession.RelativeTimeText}'）");

            // 等待静默标题落盘并从 SQLite 回读确认：新标题落库，UpdatedAt 保持原值
            WaitUntil(() =>
            {
                var reloaded = store.LoadConversationAsync(historyId).GetAwaiter().GetResult();
                return reloaded?.Summary == "线上慢查询索引分析";
            });
            var persistedAfterTitle = store.LoadConversationAsync(historyId).GetAwaiter().GetResult()!;
            Check(Math.Abs((persistedAfterTitle.UpdatedAt - originalUpdatedAt).TotalSeconds) < 2.0,
                $"标题落库后持久化 UpdatedAt 仍应保持原值（expected={originalUpdatedAt:O}, actual={persistedAfterTitle.UpdatedAt:O}）");

            // 手动重命名与置顶同样不改变 UpdatedAt
            targetSession.RenameCommand.Execute("手动重命名标题");
            targetSession.TogglePinnedCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(Math.Abs((targetSession.UpdatedAt - originalUpdatedAt).TotalSeconds) < 2.0,
                $"手动重命名/置顶不应改动 UpdatedAt（expected={originalUpdatedAt:O}, actual={targetSession.UpdatedAt:O}）");

            // 真正发生对话变化（新增消息）时，UpdatedAt 必须更新为最新时间
            var beforeDialogueChange = DateTime.Now.AddSeconds(-1);
            targetSession.Chat.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = "继续补充一条新问题",
                Timestamp = DateTime.Now
            });
            Dispatcher.UIThread.RunJobs();
            Check(targetSession.UpdatedAt >= beforeDialogueChange && targetSession.RelativeTimeText == "now",
                $"对话内容发生改变时必须刷新 UpdatedAt 与右侧时间（UpdatedAt={targetSession.UpdatedAt:O}, Relative='{targetSession.RelativeTimeText}'）");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 10_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"SidebarConversationEnhancementsHeadlessTests timed out after {timeoutMs}ms");
            using var slice = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            Dispatcher.UIThread.MainLoop(slice.Token);
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class FixedTitleGenerator(string title) : IConversationTitleGenerator
    {
        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, bool useAi, CancellationToken cancellationToken = default)
            => Task.FromResult(title);
    }

    private sealed class TempTestPaths(string root) : IPlatformPathService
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

    private static void VerifyRowTooltip(Grid row, string expectedTitle, string expectedDirectory, string expectedUpdatedAt)
    {
        var button = row.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("session-row"))
            ?? throw new InvalidOperationException("会话行缺少 session-row 按钮。");

        var tip = ToolTip.GetTip(button) as StackPanel
            ?? throw new InvalidOperationException("session-row 必须配置 StackPanel 类型的 ToolTip.Tip 悬停卡片。");

        ToolTip.SetIsOpen(button, true);
        Dispatcher.UIThread.RunJobs();
        try
        {
            var titleTb = tip.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Classes.Contains("session-tooltip-title"))
                ?? throw new InvalidOperationException("悬停卡片缺少会话名全称文本。");
            var dirTb = tip.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Classes.Contains("session-tooltip-directory"))
                ?? throw new InvalidOperationException("悬停卡片缺少绑定目录/工作区文本。");
            var updatedTb = tip.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Classes.Contains("session-tooltip-updated"))
                ?? throw new InvalidOperationException("悬停卡片缺少最近更新时间文本。");
            var folderIcon = tip.GetVisualDescendants().OfType<PathIcon>()
                .FirstOrDefault(icon => icon.Classes.Contains("session-tooltip-folder-icon"))
                ?? throw new InvalidOperationException("悬停卡片缺少文件夹图标。");
            var clockIcon = tip.GetVisualDescendants().OfType<PathIcon>()
                .FirstOrDefault(icon => icon.Classes.Contains("session-tooltip-clock-icon"))
                ?? throw new InvalidOperationException("悬停卡片缺少时钟图标。");

            Check(titleTb.Text == expectedTitle, $"悬停卡片会话全称不符：expected='{expectedTitle}', actual='{titleTb.Text}'");
            Check(dirTb.Text == expectedDirectory, $"悬停卡片绑定目录不符：expected='{expectedDirectory}', actual='{dirTb.Text}'");
            Check(updatedTb.Text == expectedUpdatedAt, $"悬停卡片更新时间不符：expected='{expectedUpdatedAt}', actual='{updatedTb.Text}'");
            Check(folderIcon.Data != null, "悬停卡片文件夹图标必须解析出有效几何（AthenaIconDirectory）");
            Check(clockIcon.Data != null, "悬停卡片时钟图标必须解析出有效几何（AthenaIconClock）");
        }
        finally
        {
            ToolTip.SetIsOpen(button, false);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static MainConversationViewModel CreateChat(
        ILocalizationService localization,
        AppMode mode,
        WorkspaceProfile? workspace)
    {
        var chat = new MainConversationViewModel(
            chatService: null,
            configService: null,
            promptService: null,
            functionRegistry: null,
            tokenService: null,
            localizationService: localization,
            attachmentStoreService: null,
            systemAudioService: null,
            archiveService: null,
            imageGenerationSessionService: null);
        chat.AssignSessionMode(mode);
        chat.AssignWorkspace(workspace);
        return chat;
    }

    private static void ClickButton(Window window, Button button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
                     ?? throw new InvalidOperationException("无法定位按钮中心坐标。");
        window.MouseMove(center);
        Dispatcher.UIThread.RunJobs();
        window.MouseDown(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveFrame(Window window, string path)
    {
        using var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("未能捕获主窗口渲染帧。");
        using var output = File.Create(path);
        frame.Save(output, PngBitmapEncoderOptions.Default);
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs, string description)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out while {description}.");
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(10);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
