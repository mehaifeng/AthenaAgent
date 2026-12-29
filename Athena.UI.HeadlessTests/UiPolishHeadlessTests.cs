using Athena.UI;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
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

internal static class UiPolishHeadlessTests
{
    public static void Run(string artifactDirectory)
    {
        Directory.CreateDirectory(artifactDirectory);
        var previousTheme = Application.Current!.RequestedThemeVariant;
        var previousScheme = App.CurrentColorScheme;
        try
        {
            VerifyRightTabHoverCloseWithoutSwitching();
            VerifyGitChangesLongFileNameNoOverlap(artifactDirectory);
            VerifyProviderListHoverAndSelection(artifactDirectory);
            VerifyProviderRoleBilingualLabels();
            CaptureVisualCheckpoints(artifactDirectory);
        }
        finally
        {
            App.SetColorScheme(previousScheme);
            Application.Current.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine("[PASS] ui-polish: standard buttons, inactive right-tab hover close without switching, git long-filename layout isolation, and provider list states");
    }

    private static void VerifyRightTabHoverCloseWithoutSwitching()
    {
        var config = new AppConfig();
        using var session = new AppConfigurationSession(new HeadlessConfigService(config));
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            new HeadlessPathService(),
            new HeadlessInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));
        using var vm = new MainWindowViewModel(
            null, null, null, null, null, null, null, null,
            null, null, null, null, null, null,
            configurationSession: session,
            workbench: workbench);

        using var file1 = new WorkspaceEditorTabViewModel { FullPath = "/tmp/a.cs", RelativePath = "a.cs", Mode = WorkspaceEditorMode.Edit };
        using var file2 = new WorkspaceEditorTabViewModel { FullPath = "/tmp/b.cs", RelativePath = "b.cs", Mode = WorkspaceEditorMode.Edit };
        file1.ReplaceFromDisk("class A {}", DateTime.UtcNow);
        file2.ReplaceFromDisk("class B {}", DateTime.UtcNow);
        workbench.EditorTabs.Add(file1);
        workbench.EditorTabs.Add(file2);
        workbench.SelectedEditorTab = file1;
        workbench.IsEditorVisible = true;
        vm.RightPane.OpenLogsTab();

        var tab1 = vm.RightPane.Tabs.Single(t => ReferenceEquals(t.EditorTab, file1));
        var tab2 = vm.RightPane.Tabs.Single(t => ReferenceEquals(t.EditorTab, file2));
        var logsTab = vm.RightPane.Tabs.Single(t => t.Kind == RightPaneTabKind.Logs);
        vm.RightPane.SelectTab(tab1);
        if (vm.IsRightPanelCollapsed) vm.ToggleRightPanelCommand.Execute(null);

        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        window.Show();
        Settle();
        try
        {
            var tabBar = window.FindControl<RightPaneTabBar>("RightPaneTabBar")
                         ?? throw new InvalidOperationException("RightPaneTabBar not found.");
            Border FindTabBorder(RightPaneTabItemViewModel target) =>
                tabBar.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Classes.Contains("right-pane-tab") && ReferenceEquals(b.DataContext, target));
            Button FindCloseButton(Border tabBorder) =>
                tabBorder.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("right-tab-close"));

            var activeBorder = FindTabBorder(tab1);
            var inactiveBorder = FindTabBorder(tab2);
            var activeClose = FindCloseButton(activeBorder);
            var inactiveClose = FindCloseButton(inactiveBorder);

            Check(BaseOpacity(activeClose) > 0.99 && activeClose.IsHitTestVisible,
                "Active right-pane tab close button must be visible and clickable.");
            Check(BaseOpacity(inactiveClose) < 0.01 && !inactiveClose.IsHitTestVisible,
                "Idle inactive right-pane tab close button must be hidden and non-hit-testable.");

            // Hover over inactive File2 tab: close button must reveal without switching ActiveTab.
            var hoverPt = inactiveBorder.TranslatePoint(new Point(inactiveBorder.Bounds.Width * 0.4, inactiveBorder.Bounds.Height / 2), window)!.Value;
            window.MouseMove(hoverPt);
            Settle();
            Check(ReferenceEquals(vm.RightPane.ActiveTab, tab1), "Hovering an inactive tab must not switch ActiveTab.");
            Check(BaseOpacity(inactiveClose) > 0.99 && inactiveClose.IsHitTestVisible,
                "Hovering an inactive tab must reveal its close button and enable clicking it.");

            // Click the revealed close button on inactive File2 tab: must close File2 while keeping File1 active.
            var closePt = inactiveClose.TranslatePoint(new Point(inactiveClose.Bounds.Width / 2, inactiveClose.Bounds.Height / 2), window)!.Value;
            window.MouseMove(closePt);
            Settle();
            window.MouseDown(closePt, MouseButton.Left);
            window.MouseUp(closePt, MouseButton.Left);
            Settle();

            Check(!vm.RightPane.Tabs.Contains(tab2), "Clicking inactive tab close button must close that tab.");
            Check(ReferenceEquals(vm.RightPane.ActiveTab, tab1), "Closing inactive File2 tab must keep File1 active without switching.");
            Check(ReferenceEquals(workbench.SelectedEditorTab, file1), "Closing inactive editor tab must not alter SelectedEditorTab.");

            // Open '+' launcher, hover inactive Logs tab, close it: must stay on launcher instead of switching tabs.
            vm.RightPane.OpenLauncherCommand.Execute(null);
            Settle();
            Check(vm.RightPane.IsLauncherActive, "Launcher must be active.");
            var logsBorder = FindTabBorder(logsTab);
            var logsClose = FindCloseButton(logsBorder);
            var logsHoverPt = logsBorder.TranslatePoint(new Point(logsBorder.Bounds.Width * 0.4, logsBorder.Bounds.Height / 2), window)!.Value;
            window.MouseMove(logsHoverPt);
            Settle();
            Check(BaseOpacity(logsClose) > 0.99 && logsClose.IsHitTestVisible,
                "Hovering an inactive tab while launcher is open must reveal its close button.");
            var logsClosePt = logsClose.TranslatePoint(new Point(logsClose.Bounds.Width / 2, logsClose.Bounds.Height / 2), window)!.Value;
            window.MouseMove(logsClosePt);
            Settle();
            window.MouseDown(logsClosePt, MouseButton.Left);
            window.MouseUp(logsClosePt, MouseButton.Left);
            Settle();
            Check(!vm.RightPane.Tabs.Contains(logsTab), "Logs tab must close from hovered inactive close button.");
            Check(vm.RightPane.IsLauncherActive, "Closing a tab while launcher is open must keep the launcher open.");
        }
        finally { window.Close(); }
    }

    private static void VerifyGitChangesLongFileNameNoOverlap(string artifactDirectory)
    {
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            new HeadlessPathService(),
            new HeadlessInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));

        workbench.HasGitRepository = true;
        workbench.CurrentBranchName = "feature/long-file-name-overflow-guard";
        workbench.IsReviewVisible = true;
        workbench.GitChanges.Add(new GitChangeFileViewModel
        {
            RelativePath = "Services/AgentLoop/Internal/DeeplyNestedSubmodule/SuperLongRepositoryConfigurationMigrationOrchestratorServiceImplementationTests.cs",
            FullPath = "/tmp/SuperLongRepositoryConfigurationMigrationOrchestratorServiceImplementationTests.cs",
            StatusCode = " M",
            StatusLabel = "已修改",
            HasWorkingTreeChange = true
        });
        workbench.GitChanges.Add(new GitChangeFileViewModel
        {
            RelativePath = "Athena.UI.HeadlessTests/Fixtures/VeryLongDirectoryNameForVerification/ExtremelyLongChineseFileName_超长中文文件名测试验证是否会和右侧操作按钮重合.axaml",
            FullPath = "/tmp/ExtremelyLongChineseFileName.axaml",
            StatusCode = "M ",
            StatusLabel = "已暂存",
            HasStagedChange = true
        });

        var view = new WorkspaceWorkbenchView
        {
            DataContext = workbench,
            ActiveSection = WorkspaceWorkbenchSection.Review
        };
        // Narrow review column matching the 268px wide-split sidebar column.
        var window = new Window { Content = view, Width = 280, Height = 520 };
        window.Show();
        Settle();
        try
        {
            var list = view.FindControl<ListBox>("GitChangesList")
                       ?? throw new InvalidOperationException("GitChangesList not found.");
            var items = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Check(items.Count == 2, $"Expected 2 Git change rows, found {items.Count}.");

            foreach (var item in items)
            {
                var card = item.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains("git-change-card"));
                var fileName = card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Name == "GitChangeFileNameText");
                var dirName = card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Name == "GitChangeDirectoryText");
                var actions = card.GetVisualDescendants().OfType<StackPanel>()
                    .Single(p => p.Name == "GitChangeActionsPanel");

                var fileRight = fileName.TranslatePoint(new Point(fileName.Bounds.Width, 0), card)!.Value.X;
                var dirRight = dirName.TranslatePoint(new Point(dirName.Bounds.Width, 0), card)!.Value.X;
                var actionsLeft = actions.TranslatePoint(new Point(0, 0), card)!.Value.X;
                var actionsRight = actions.TranslatePoint(new Point(actions.Bounds.Width, 0), card)!.Value.X;

                Check(fileRight <= actionsLeft + 0.5,
                    $"Long FileName overlapped action buttons: fileRight={fileRight:F1}, actionsLeft={actionsLeft:F1}.");
                Check(dirRight <= actionsLeft + 0.5,
                    $"Long DirectoryName overlapped action buttons: dirRight={dirRight:F1}, actionsLeft={actionsLeft:F1}.");
                Check(actionsRight <= card.Bounds.Width + 0.5,
                    $"Action buttons overflowed card width: actionsRight={actionsRight:F1}, cardWidth={card.Bounds.Width:F1}.");
            }

            SaveFrame(window, Path.Combine(artifactDirectory, "ui-git-changes-long.png"));
        }
        finally { window.Close(); }
    }

    private static void VerifyProviderListHoverAndSelection(string artifactDirectory)
    {
        var config = new AppConfig();
        config.AiModels.Providers.Clear();
        var p1 = new OpenAiProviderConfiguration { Id = "p1", DisplayName = "OpenAI Official", BaseUrl = "https://api.openai.com/v1" };
        var p2 = new OpenAiProviderConfiguration { Id = "p2", DisplayName = "OrcaRouter Cloud", BaseUrl = "https://api.orcarouter.com/v1" };
        var p3 = new OpenAiProviderConfiguration { Id = "p3", DisplayName = "Local Ollama Gateway", BaseUrl = "http://localhost:11434/v1" };
        config.AiModels.Providers.Add(p1);
        config.AiModels.Providers.Add(p2);
        config.AiModels.Providers.Add(p3);
        config.AiModels.MainConversation.ProviderId = p1.Id;

        using var session = new AppConfigurationSession(new HeadlessConfigService(config));
        using var vm = new ProviderModelsViewModel(session, new HeadlessModelCatalogService()) { SelectedProvider = p1 };

        var view = new ProviderModelsView { DataContext = vm };
        var window = new Window { Content = view, Width = 1120, Height = 760 };
        window.Show();
        Settle();
        try
        {
            var list = view.FindControl<ListBox>("ProviderListBox")
                       ?? throw new InvalidOperationException("ProviderListBox not found.");
            var items = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Check(items.Count == 3, $"Expected 3 provider list items, found {items.Count}.");

            Border CardOf(ListBoxItem item) => item.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("provider-item-card"));
            Border AccentOf(ListBoxItem item) => item.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("provider-item-accent"));
            Button DeleteOf(ListBoxItem item) => item.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("provider-item-delete"));

            var selectedCard = CardOf(items[0]);
            var unselectedCard = CardOf(items[1]);
            var selectedAccent = AccentOf(items[0]);
            var unselectedAccent = AccentOf(items[1]);
            var selectedDelete = DeleteOf(items[0]);
            var unselectedDelete = DeleteOf(items[1]);

            Check(BaseOpacity(selectedAccent) > 0.99, "Selected provider item must display the left accent bar.");
            Check(BaseOpacity(unselectedAccent) < 0.01, "Unselected provider item must hide the left accent bar.");
            Check(BaseOpacity(selectedDelete) > 0.99 && selectedDelete.IsHitTestVisible, "Selected provider item must reveal its delete button.");
            Check(BaseOpacity(unselectedDelete) < 0.01 && !unselectedDelete.IsHitTestVisible, "Idle unselected provider item must hide its delete button.");

            // Hover unselected 2nd provider card: background and border must update and delete button must reveal.
            var hoverPt = unselectedCard.TranslatePoint(new Point(unselectedCard.Bounds.Width * 0.4, unselectedCard.Bounds.Height / 2), window)!.Value;
            window.MouseMove(hoverPt);
            Settle();
            Check(unselectedCard.TryFindResource("App.CardHoverBackground", window.ActualThemeVariant, out var hoverBg)
                  && ReferenceEquals(BaseBackground(unselectedCard), hoverBg),
                "Hovered unselected provider card must pick up App.CardHoverBackground.");
            Check(BaseOpacity(unselectedDelete) > 0.99 && unselectedDelete.IsHitTestVisible,
                "Hovered unselected provider card must reveal its delete button.");

            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Settle();
            SaveFrame(window, Path.Combine(artifactDirectory, "ui-providers-dark.png"));

            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Settle();
            SaveFrame(window, Path.Combine(artifactDirectory, "ui-providers-light.png"));
        }
        finally { window.Close(); }
    }

    private static void VerifyProviderRoleBilingualLabels()
    {
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        try
        {
            var config = new AppConfig();
            using var session = new AppConfigurationSession(new HeadlessConfigService(config));
            using var vm = new ProviderModelsViewModel(session, new HeadlessModelCatalogService(), localizationService: localization);

            string RoleName(ModelRoleSettings target) => vm.Roles.Single(r => ReferenceEquals(r.Settings, target)).Name;

            Check(RoleName(config.AiModels.Embedding) == "向量嵌入",
                $"zh-CN Embedding 角色应显示「向量嵌入」，实际为 '{RoleName(config.AiModels.Embedding)}'");
            Check(RoleName(config.AiModels.ComputerUse) == "电脑操作",
                $"zh-CN ComputerUse 角色应显示「电脑操作」，实际为 '{RoleName(config.AiModels.ComputerUse)}'");

            localization.SwitchLanguage("en-US");
            Settle();

            Check(RoleName(config.AiModels.Embedding) == "Embedding",
                $"en-US Embedding 角色应显示 'Embedding'，实际为 '{RoleName(config.AiModels.Embedding)}'");
            Check(RoleName(config.AiModels.ComputerUse) == "Computer Use",
                $"en-US ComputerUse 角色应显示 'Computer Use'，实际为 '{RoleName(config.AiModels.ComputerUse)}'");
        }
        finally
        {
            localization.SwitchLanguage("zh-CN");
            Settle();
        }
    }

    private static void CaptureVisualCheckpoints(string artifactDirectory)
    {
        // Render standard button showcase + trimmed GeneralSettingsView for visual inspection.
        var showcase = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new Button { Content = "保存设置", Classes = { "btn-primary" } },
                        new Button { Content = "取消", Classes = { "btn-secondary" } },
                        new Button { Content = "跳过", Classes = { "btn-ghost" } },
                        new Button { Content = "删除项", Classes = { "btn-danger" } },
                        new Button { Content = "禁用态", Classes = { "btn-primary" }, IsEnabled = false },
                        new Button { Content = "紧凑主按钮", Classes = { "btn-primary", "compact" } },
                        new Button { Content = "紧凑次按钮", Classes = { "btn-secondary", "compact" } },
                        new Button { Content = "紧凑危险", Classes = { "btn-danger", "compact" } },
                    }
                }
            }
        };
        var btnWindow = new Window { Content = showcase, Width = 780, Height = 120 };
        btnWindow.Show();
        try
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Settle();
            SaveFrame(btnWindow, Path.Combine(artifactDirectory, "ui-buttons-dark.png"));

            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Settle();
            SaveFrame(btnWindow, Path.Combine(artifactDirectory, "ui-buttons-light.png"));
        }
        finally { btnWindow.Close(); }

        var config = new AppConfig();
        using var session = new AppConfigurationSession(new HeadlessConfigService(config));
        using var state = new AppSettingsState(session);
        using var generalVm = new GeneralSettingsViewModel(state);
        var settingsView = new GeneralSettingsView { DataContext = generalVm };
        var settingsWindow = new Window { Content = settingsView, Width = 1080, Height = 760 };
        settingsWindow.Show();
        try
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Settle();
            SaveFrame(settingsWindow, Path.Combine(artifactDirectory, "ui-settings-general-dark.png"));

            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Settle();
            SaveFrame(settingsWindow, Path.Combine(artifactDirectory, "ui-settings-general-light.png"));
        }
        finally { settingsWindow.Close(); }
    }

    private static double BaseOpacity(Visual visual)
    {
        var raw = visual.GetBaseValue(Visual.OpacityProperty);
        return raw.HasValue ? raw.Value : visual.Opacity;
    }

    private static IBrush? BaseBackground(Border border)
    {
        var raw = border.GetBaseValue(Border.BackgroundProperty);
        return raw.HasValue ? raw.Value : border.Background;
    }

    private static void Settle()
    {
        var until = Environment.TickCount64 + 260;
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(16);
        } while (Environment.TickCount64 < until);
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveFrame(Window window, string path)
    {
        using var frame = window.CaptureRenderedFrame()
                          ?? throw new InvalidOperationException($"Failed to capture rendered frame for {path}.");
        using var fs = File.Create(path);
        frame.Save(fs, PngBitmapEncoderOptions.Default);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
