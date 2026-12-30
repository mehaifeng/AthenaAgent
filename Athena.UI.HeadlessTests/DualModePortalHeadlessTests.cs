using System.Reflection;
using Athena.UI;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

internal static class DualModePortalHeadlessTests
{
    public static void Run()
    {
        VerifyAnimatedPortalAssetsAndPlaybackLifecycle();
        VerifyPortalTriggerDirectSwitchSessionIsolationAndLayout();
        VerifyColdStartPortalEntranceAndHideRecovery();
        VerifySessionMountBarAndDynamicMountsInView();
        VerifyAutonomousSkillCreationAndFunctionRegistryGating();
        Console.WriteLine("[PASS] dual-mode (Peripatos × Ergasterion): animated portal WebP assets & decoder lifecycle, first-launch portal & non-repeat gate, cold-start reverse entrance & hide/show timer recovery, in-shell direct switch without portal animation, strict session & pinned isolation, per-mode layout collapse, zero workbench overhead in Peripatos, SessionMountBar mount/unmount UI, and autonomous skill creation + tool gating");
    }

    private static void VerifyAnimatedPortalAssetsAndPlaybackLifecycle()
    {
        // 1. Validate all four replaced Portal portraits decode as 540x720 seamless 6s animated WebPs,
        //    while Polis portraits remain single-frame 864x1152 static WebPs.
        foreach (var asset in new[]
                 {
                     "Portal/PeripatosDark.webp",
                     "Portal/PeripatosLight.webp",
                     "Portal/ErgasterionDark.webp",
                     "Portal/ErgasterionLight.webp"
                 })
        {
            var (w, h, frames, totalMs) = ModePortalCanvas.InspectPortalAssetForTesting(asset);
            Check(w == 540 && h == 720, $"{asset} must be 540x720, got {w}x{h}");
            Check(frames == 75, $"{asset} must have 75 frames (6.0s @ 12.5fps), got {frames}");
            Check(Math.Abs(totalMs - 6000.0) <= 100.0, $"{asset} loop duration must be ~6000ms, got {totalMs}ms");
        }
        foreach (var polis in new[] { "Portal/PolisDark.webp", "Portal/PolisLight.webp" })
        {
            var (w, h, frames, _) = ModePortalCanvas.InspectPortalAssetForTesting(polis);
            Check(w == 864 && h == 1152 && frames == 1, $"{polis} must remain static 864x1152 (got {w}x{h}, frames={frames})");
        }

        // 2. Validate live streaming decode, staggered frame advance, loop wrap, light/dark/3-mode rendering,
        //    and full decoder release when the portal closes.
        var timerField = typeof(ModePortalCanvas).GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var canvas = new ModePortalCanvas { Width = 1280, Height = 820, IsLightTheme = false, ShowPolis = false };
        var window = new Window { Content = canvas, Width = 1280, Height = 820 };
        window.Show();
        try
        {
            canvas.SetActive(true, playReverseEntrance: false);
            Check(canvas.IsActive && canvas.HasActiveAnimatedDecoders && timerField.GetValue(canvas) != null,
                "active ModePortalCanvas must load animated WebP decoders and start the render timer");

            canvas.AdvanceAnimatedTracksForTesting(0.0);
            var p0 = canvas.ActivePeripatosFrameIndex;
            var e0 = canvas.ActiveErgasterionFrameIndex;
            canvas.AdvanceAnimatedTracksForTesting(1600.0);
            var pMid = canvas.ActivePeripatosFrameIndex;
            var eMid = canvas.ActiveErgasterionFrameIndex;
            Check(pMid == 20 && eMid == 20, $"expected frame 20 at 1600ms (with 40ms stagger still within 80ms frame), got P={pMid}, E={eMid}");
            Check(pMid != p0 && eMid != e0, "animated portal tracks must advance frames over time");

            // Test seamless wrap-around past 6000ms loop boundary
            canvas.AdvanceAnimatedTracksForTesting(6160.0);
            Check(canvas.ActivePeripatosFrameIndex == 2,
                $"expected loop wrap to frame 2 at 6160ms, got {canvas.ActivePeripatosFrameIndex}");

            // Capture Dark & Light renders (including 3-mode with Polis to verify independent per-panel uLeftRes/uMidRes/uRightRes)
            var outDir = Path.Combine(Path.GetTempPath(), "athena-portal-verify");
            Directory.CreateDirectory(outDir);
            using (var darkFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing Dark portal capture"))
            using (var fs = File.Create(Path.Combine(outDir, "portal-animated-dark.png")))
                darkFrame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);

            canvas.IsLightTheme = true;
            canvas.SetActive(true, playReverseEntrance: false);
            canvas.AdvanceAnimatedTracksForTesting(2400.0);
            Check(canvas.ActivePeripatosFrameIndex == 30,
                $"expected Light Peripatos frame 30 at 2400ms, got {canvas.ActivePeripatosFrameIndex}");
            using (var lightFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing Light portal capture"))
            using (var fs = File.Create(Path.Combine(outDir, "portal-animated-light.png")))
                lightFrame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);

            canvas.ShowPolis = true;
            canvas.AdvanceAnimatedTracksForTesting(3200.0);
            using (var threeFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing 3-mode portal capture"))
            using (var fs = File.Create(Path.Combine(outDir, "portal-animated-3mode-light.png")))
                threeFrame.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);

            // Closing the portal must release all SKCodec/bitmap decoder state immediately.
            canvas.SetActive(false);
            Check(!canvas.IsActive && !canvas.HasActiveAnimatedDecoders,
                "closing ModePortalCanvas must release all animated WebP decoders");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine("[PASS] Portal 4 animated WebPs (540x720, 75f, 6s loop) stream via SKCodec, loop cleanly, render Dark/Light/3-mode, and release decoders on close");
    }

    private static void VerifyPortalTriggerDirectSwitchSessionIsolationAndLayout()
    {
        var root = CreateTempRoot("portal-shell");
        var wsDir = Path.Combine(root, "ws-alpha");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Alpha");

        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = false,
            ActiveAppMode = AppMode.Ergasterion,
            Theme = "Dark",
            ColorScheme = "Solarized"
        };
        config.MainLayout.RightPanelCollapsed = false;
        config.MainLayout.PeripatosRightPanelCollapsed = true;

        var configService = new DualModeTestConfigService(config, Path.Combine(root, "config.json"));
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        using var store = new ConversationArchiveStore(pathService, Log.Logger);
        var workspaceService = new WorkspaceService(pathService, Log.Logger, configService);

        var ws = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "AlphaProject", DirectoryPath = wsDir };
        PumpTask(workspaceService.SaveAsync(ws), "保存测试工作区");

        // Seed one Peripatos session and one Ergasterion workspace session before opening MainWindow.
        var periHistoryId = Guid.NewGuid().ToString();
        var ergHistoryId = Guid.NewGuid().ToString();
        PumpTask(store.SaveAsync(new ConversationHistoryItem
        {
            Id = periHistoryId,
            ConversationId = "conv-peri-1",
            Summary = "漫游思想笔记",
            SessionMode = AppMode.Peripatos,
            IsPinned = true,
            UpdatedAt = DateTime.Now.AddMinutes(-2),
            Messages = [new ChatMessage { Role = "user", Content = "跨目录整理资料" }]
        }), "写入漫游测试会话");

        PumpTask(store.SaveAsync(new ConversationHistoryItem
        {
            Id = ergHistoryId,
            ConversationId = "conv-erg-1",
            WorkspaceId = ws.Id,
            Summary = "工坊代码评审",
            SessionMode = AppMode.Ergasterion,
            IsPinned = true,
            UpdatedAt = DateTime.Now.AddMinutes(-1),
            Messages = [new ChatMessage { Role = "user", Content = "检查 PR 差异" }]
        }), "写入工坊测试会话");

        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            pathService,
            new HeadlessInteractionService(confirmResult: true),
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
            configurationSession: configSession);

        Window? window = null;
        try
        {
            PumpUntil(() => !vm.IsConversationTreeLoading, 5000, "会话树应加载完成");

            // Default constructor must NOT auto-open portal (protects existing headless suites).
            Check(!vm.IsModePortalVisible, "默认构造不应自动显示模式门廊");

            // Explicit startup portal gate: no persisted config yet -> follows system theme (Light)!
            Check(vm.TryActivateStartupModePortal(forceOverride: false, systemPrefersLightOverride: true),
                "首次未选择过模式时 TryActivateStartupModePortal 应返回 true");
            Check(vm.ModePortal.IsLightTheme, "尚无配置文件时门廊应自动跟随系统浅色主题");

            // Once persisted config exists with Dark Solarized theme -> portal follows persisted app theme & palette colors!
            File.WriteAllText(configService.ConfigFilePath, "{}");
            vm.SyncModePortalTheme(systemPrefersLightOverride: true);
            Check(!vm.ModePortal.IsLightTheme, "存在主应用深色配置时门廊应跟随主应用深色主题");
            Check(vm.ModePortal.ThemeCanvasColor == Avalonia.Media.Color.Parse("#002B36"),
                "门廊应同步主窗口配色方案的 Canvas 主题色用于过渡衔接");
            Check(vm.ModePortal.ThemeSurfaceColor == Avalonia.Media.Color.Parse("#073642"),
                "门廊应同步主窗口配色方案的 Surface 主题色用于过渡衔接");
            Check(vm.ModePortal.ThemeAccentColor == Avalonia.Media.Color.Parse("#8DD2DB"),
                "门廊应同步主窗口配色方案的 Accent 强调色用于过渡衔接");

            Check(vm.IsModePortalVisible, "门廊应显示");
            Check(!vm.ShowTopRightChatControls, "门廊显示期间应隐藏右上角聊天辅助按钮");

            window = new MainWindow { DataContext = vm, Width = 1280, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var portalOverlay = window.GetVisualDescendants().OfType<ModePortalOverlayView>().FirstOrDefault();
            Check(portalOverlay != null && portalOverlay.IsVisible, "MainWindow 中应渲染可见的 ModePortalOverlayView");
            var startupTypography = portalOverlay!.FindControl<Panel>("PortalTypographyLayer");
            Check(startupTypography != null && startupTypography.IsVisible && startupTypography.Opacity >= 0.99,
                "首启直出模式门廊的文字标识层应立即完整显示");
            Check(portalOverlay!.FindControl<Button>("PortalThemeToggleButton") == null,
                "门廊界面不得包含独立的深/浅主题切换按钮");
            Check(!vm.IsGameModeEnabled && !vm.ModePortal.IsGameModeEnabled && !vm.ModePortal.ShowPolisSetupHint,
                "默认情况下游戏模式必须隐藏，且不展示 Polis 模型配置提示");
            var polisColumn = portalOverlay!.FindControl<StackPanel>("PolisColumn");
            var polisHitZone = portalOverlay!.FindControl<Border>("PolisHitZone");
            var columnsGrid = portalOverlay!.FindControl<Grid>("PortalColumnsGrid");
            var hitGrid = portalOverlay!.FindControl<Grid>("PortalHitGrid");
            Check(polisColumn != null && !polisColumn.IsVisible, "默认双模式门廊必须隐藏 Polis 文案栏");
            Check(polisHitZone != null && !polisHitZone.IsVisible, "默认双模式门廊必须隐藏 Polis 命中区");
            Check(columnsGrid != null && columnsGrid.ColumnDefinitions.Count == 3 && columnsGrid.ColumnDefinitions[2].Width.Value == 0,
                "默认双模式门廊第三列宽度必须为 0");
            Check(hitGrid != null && hitGrid.ColumnDefinitions.Count == 3 && hitGrid.ColumnDefinitions[2].Width.Value == 0,
                "默认双模式门廊命中网格第三列宽度必须为 0");
            var canvas = window.GetVisualDescendants().OfType<ModePortalCanvas>().FirstOrDefault();
            Check(canvas != null, "ModePortalOverlayView 应包含原生 ModePortalCanvas");
            Check(!canvas!.ShowPolis, "默认双模式门廊画布 ShowPolis 必须为 false");
            Check(canvas.ThemeCanvasColor == Avalonia.Media.Color.Parse("#002B36"),
                "ModePortalCanvas 必须绑定并接收主窗口主题色");
            Check(ModePortalShaders.PortalEffect != null,
                "统一非放大主题色衔接 SkiaSharp SkSL 门廊着色器必须成功编译（无回退）");
            Check(ModePortalShaders.DarkPortalEffect != null && ModePortalShaders.LightPortalEffect != null,
                "单主题快速路径 SkSL 着色器必须成功编译");

            // Attempting to select Polis while GameModeEnabled=false must be blocked at both canvas and ViewModel.
            canvas.CompleteImmediately(AppMode.Polis);
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsModePortalVisible && vm.ActiveAppMode != AppMode.Polis && !vm.IsPolisMode,
                "未开启游戏模式时不得通过门廊进入 Polis");
            PumpTask(vm.SwitchAppModeAsync(AppMode.Polis), "测试未开启游戏模式时拦截直切 Polis");
            Check(vm.ActiveAppMode != AppMode.Polis && !vm.IsPolisMode,
                "未开启游戏模式时 SwitchAppModeAsync(Polis) 必须被拦截");

            // Verify ConfigFieldCatalog does not expose GameModeEnabled and Settings UI has no GameMode toggle.
            Check(!Athena.UI.Services.ConfigSurface.ConfigFieldCatalog.Fields.Any(
                    f => f.Key.Contains("GameMode", StringComparison.OrdinalIgnoreCase)
                         || f.Key.Contains("Polis", StringComparison.OrdinalIgnoreCase)),
                "ConfigFieldCatalog 不得暴露游戏模式开关");

            // Simulate user choosing Peripatos from the portal (immediate completion for deterministic headless verification).
            canvas.CompleteImmediately(AppMode.Peripatos);
            PumpUntil(() => !vm.IsModePortalVisible && vm.ActiveAppMode == AppMode.Peripatos && !vm.IsConversationSwitching && !workbench.HasWorkspace, 3000,
                "从门廊选择 Peripatos 后应切入漫游模式、隐藏门廊并释放工作台");

            Check(configService.Load().ModePortalCompleted, "选择完成后应持久化 ModePortalCompleted=true");
            Check(configService.Load().ActiveAppMode == AppMode.Peripatos, "选择完成后应持久化 ActiveAppMode=Peripatos");

            // Second launch check: must NOT trigger startup portal automatically again!
            Check(!vm.TryActivateStartupModePortal(forceOverride: false),
                "再次启动（ModePortalCompleted=true）不应再次自动弹出门廊");

            // Permanent left-sidebar entry ("切换模式") opens portal on demand with reverse theme-veil entrance and Esc/Back dismiss!
            var openPortalBtn = window.FindControl<Button>("OpenModePortalButton");
            Check(openPortalBtn != null && openPortalBtn.IsVisible, "主窗口左侧会话区顶部应常驻可见的「切换模式」按钮");
            var portalTooltip = ToolTip.GetTip(openPortalBtn!)?.ToString() ?? string.Empty;
            Check(!portalTooltip.Contains("城邦", StringComparison.Ordinal)
                  && !portalTooltip.Contains("Polis", StringComparison.OrdinalIgnoreCase)
                  && !portalTooltip.Contains("游戏", StringComparison.Ordinal),
                $"默认隐藏游戏模式时，侧栏模式按钮提示不得提及城邦或游戏模式（实际：{portalTooltip}）");
            vm.OpenModePortalCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsModePortalVisible && vm.ModePortal.CanDismiss && vm.ModePortal.IsEntering,
                "点击常驻入口唤起门廊时应启用反向主题色薄雾入场并允许返回当前会话");
            vm.ModePortal.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.IsModePortalVisible && vm.ActiveAppMode == AppMode.Peripatos,
                "取消返回门廊后应关闭覆盖层并保持当前漫游模式不变");

            // Verify Peripatos strict isolation & layout defaults
            Check(vm.IsPeripatosMode && !vm.IsErgasterionMode, "当前应处于 Peripatos 模式");
            Check(vm.PeripatosConversations.Any(s => s.HistoryId == periHistoryId), "漫游时间轴应包含 peri-1");
            Check(vm.PeripatosConversations.All(s => s.SessionMode == AppMode.Peripatos), "漫游列表不得混入工坊会话");
            Check(vm.PinnedConversations.All(s => s.SessionMode == AppMode.Peripatos), "置顶列表应严格按当前模式隔离");
            Check(vm.IsRightPanelCollapsed, "漫游模式默认应收起右侧栏以保持纯粹双栏专注态");
            Check(vm.SelectedConversation?.SessionMode == AppMode.Peripatos, "当前选中会话必须为 Peripatos");
            Check(!workbench.HasWorkspace, "漫游模式不得挂载 WorkspaceWorkbench");

            // Switch directly to Ergasterion inside the shell -> NO portal animation!
            vm.SwitchToErgasterionCommand.Execute(null);
            PumpUntil(() => vm.IsErgasterionMode && vm.SelectedConversation?.SessionMode == AppMode.Ergasterion, 3000,
                "应用内直切工坊模式应成功切换且自动选中工坊会话");
            Check(!vm.IsModePortalVisible, "应用内直接切换模式不得触发门廊覆盖层");
            Check(!vm.IsRightPanelCollapsed, "切回工坊模式应恢复工坊独立的右侧栏展开状态");
            Check(vm.PinnedConversations.All(s => s.SessionMode == AppMode.Ergasterion), "工坊置顶列表应仅包含工坊会话");
            Check(vm.ConversationGroups.SelectMany(g => g.Conversations).Any(s => s.HistoryId == ergHistoryId),
                "工坊会话树应包含 erg-1");

            // Switch directly back to Peripatos -> remembers Peripatos right panel collapsed & Peripatos session!
            vm.SwitchToPeripatosCommand.Execute(null);
            PumpUntil(() => vm.IsPeripatosMode && vm.SelectedConversation?.HistoryId == periHistoryId, 3000,
                "切回漫游模式应记住上次选中的漫游会话 peri-1");
            Check(vm.IsRightPanelCollapsed, "切回漫游模式应恢复漫游独立布局（右侧收起）");
            Check(!vm.IsModePortalVisible, "切回漫游模式同样不触发门廊动画");
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            TryDeleteDir(root);
        }
    }

    private static void VerifyColdStartPortalEntranceAndHideRecovery()
    {
        var root = CreateTempRoot("portal-coldstart");
        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = true,
            ActiveAppMode = AppMode.Ergasterion,
            Theme = "Dark"
        };
        config.MainLayout.RightPanelCollapsed = false;
        var configService = new DualModeTestConfigService(config, Path.Combine(root, "config.json"));
        File.WriteAllText(configService.ConfigFilePath, "{}");
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        using var store = new ConversationArchiveStore(pathService, Log.Logger);
        var workspaceService = new WorkspaceService(pathService, Log.Logger, configService);
        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            pathService,
            new HeadlessInteractionService(confirmResult: true),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));
        var browserHost = new EmbeddedBrowser(
            BrowserRuntime.DefaultDirectory,
            Path.Combine(root, "Browser"),
            configService);
        try
        {
            var computerUse = new ComputerUseService(configService, Log.Logger, browserHost, new ModelRoleProbeService());
            Window? window = null;
            try
            {
                using var browserVm = new EmbeddedBrowserViewModel(
                browserHost,
                computerUse,
                localization,
                new NoOpUrlOpener());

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
                browser: browserVm);

            var timerField = typeof(ModePortalCanvas).GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!;
            PumpUntil(() => !vm.IsConversationTreeLoading, 5000, "冷启动测试会话树应加载完成");
            Check(!vm.TryActivateStartupModePortal(forceOverride: false),
                "ModePortalCompleted=true 时启动门廊不得弹出");
            Check(!vm.IsModePortalVisible, "冷启动初始门廊应隐藏");

            window = new MainWindow { DataContext = vm, Width = 1280, Height = 820 };
            window.Show();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();

            var overlay = window.FindControl<ModePortalOverlayView>("ModePortalOverlay")!;
            var canvas = overlay.FindControl<ModePortalCanvas>("PortalCanvas")!;
            var typographyLayer = overlay.FindControl<Panel>("PortalTypographyLayer")!;
            var hitGrid = overlay.FindControl<Grid>("PortalHitGrid")!;
            var backBtn = overlay.FindControl<Button>("PortalBackButton")!;
            var browserPane = window.FindControl<EmbeddedBrowserView>("EmbeddedBrowserPane")!;
            var cefHost = browserPane.FindControl<CefBrowserHostControl>("CefHost")!;
            var workbenchView = window.FindControl<WorkspaceWorkbenchView>("WorkspaceWorkbench")!;

            // 打开内置浏览器标签并确认打开门廊前原生预览处于激活状态
            browserVm.RevealCommand.Execute(null);
            PumpUntil(() => vm.RightPane.ShowBrowserContent && vm.IsBrowserPreviewActive && browserPane.PreviewEnabled,
                3000, "打开内置浏览器后 IsBrowserPreviewActive 与 PreviewEnabled 应为 true");
            Check(!vm.IsNativeOfficePreviewSuppressed && !workbenchView.IsNativePreviewSuppressed,
                "未打开门廊时不应抑制原生预览");

            Check(!canvas.IsActive && timerField.GetValue(canvas) == null,
                "门廊隐藏时画布应保持未激活且无计时器开销");
            Check(typographyLayer.Opacity == 0.0,
                "门廊隐藏时文字标识层初始不透明度应为 0，避免打开瞬间出现淡出残影");

            // 1) 进程中首次点击「选择会话模式」：PortalCanvas 在此时才因首次 ApplyTemplate 挂入视觉树，
            //    OnAttachedToVisualTree 不得把刚启动的 Entering 覆盖回 Idle 而导致 IsEntering 永久卡死；
            //    同时必须立即抑制内置浏览器/Office 原生宿主防止穿透门廊，且在配图显形前严格隐藏两侧文字标示。
            vm.OpenModePortalFromShell(new Avalonia.Point(0.11, 0.08));
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsModePortalVisible && vm.ModePortal.IsEntering && !vm.ModePortal.ShowOverlayChrome,
                "首次点击入口后应立即进入反向薄雾入场态");
            Check(!vm.IsBrowserPreviewActive && !browserPane.PreviewEnabled && !cefHost.IsVisible,
                "打开模式选择门廊时必须立即停用内置浏览器原生宿主，防止浏览器覆盖门廊");
            Check(vm.IsNativeOfficePreviewSuppressed && workbenchView.IsNativePreviewSuppressed,
                "打开模式选择门廊时必须同时抑制 Office 原生 WebView 预览");
            Check(!typographyLayer.IsVisible && typographyLayer.Opacity == 0.0,
                "点击切换门廊瞬间，配图尚未遮盖主窗体时，文字标识层必须不可见且透明度为 0");

            // 入场前期（薄雾尚在扩散、配图尚未显形遮盖主窗体）期间，文字层必须全程保持完全隐身
            PumpWithRenderTicks(320);
            Check(vm.ModePortal.IsEntering && !typographyLayer.IsVisible && typographyLayer.Opacity == 0.0,
                "入场前期配图未遮盖主窗体时，文字标识层不得提前显现在主窗体上");
            Check(!vm.IsBrowserPreviewActive && !browserPane.PreviewEnabled && !cefHost.IsVisible,
                "入场动画期间内置浏览器原生宿主应持续保持隐藏");

            PumpWithRenderTicksUntil(
                () => !vm.ModePortal.IsEntering && vm.ModePortal.ShowOverlayChrome
                      && typographyLayer.IsVisible && hitGrid.IsVisible && backBtn.IsVisible,
                6000,
                "冷启动首次进入门廊后入场动效必须完成并解锁文字层、命中层与返回按钮");
            PumpWithRenderTicksUntil(
                () => typographyLayer.Opacity >= 0.99,
                3000,
                "配图显形后门廊文字标识层应平滑渐显至完全可见");
            Check(hitGrid.Bounds.Width > 0 && hitGrid.Bounds.Height > 0,
                "入场完成后 50/50 命中层必须完成布局并可接收点击");

            // 等待完整入场进入 Idle 后验证默认双模式悬停交互（仅 Peripatos / Ergasterion，右侧全程为 Ergasterion，不暴露 Polis）
            PumpWithRenderTicksUntil(() =>
            {
                canvas.UpdatePointer(new Avalonia.Point(200, 400));
                return vm.ModePortal.HoveredMode == AppMode.Peripatos;
            }, 3000, "首次打开门廊入场结束后，鼠标游走左侧应触发 Peripatos 悬停态");
            canvas.UpdatePointer(new Avalonia.Point(960, 400));
            Check(vm.ModePortal.HoveredMode == AppMode.Ergasterion,
                "首次打开门廊入场结束后，鼠标游走右侧应触发 Ergasterion 悬停态");
            canvas.UpdatePointer(new Avalonia.Point(1220, 400));
            Check(vm.ModePortal.HoveredMode == AppMode.Ergasterion
                  && canvas.ResolveModeAtNormalizedX(0.95) == AppMode.Ergasterion,
                "默认双模式下最右侧区域仍归属 Ergasterion，绝不暴露 Polis");
            canvas.SetKeyboardPreview(AppMode.Polis);
            Check(vm.ModePortal.HoveredMode == AppMode.Ergasterion,
                "默认双模式下键盘预览不得落到 Polis");

            // 验证 Esc 退场正常关闭，且退场期间持续抑制浏览器、关闭后恢复内置浏览器预览且文字层归零
            overlay.RequestAnimatedDismiss();
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsModePortalVisible && vm.ModePortal.IsTransitioning
                  && !vm.IsBrowserPreviewActive && !browserPane.PreviewEnabled && !cefHost.IsVisible,
                "退场动画尚未完成前不得提前恢复内置浏览器原生宿主");
            PumpWithRenderTicksUntil(() => !vm.IsModePortalVisible && !vm.ModePortal.IsTransitioning,
                4000, "首次打开门廊后按 Esc 应正常播放退场并关闭门廊");
            Check(!canvas.IsActive && timerField.GetValue(canvas) == null,
                "门廊关闭后应停表并释放激活状态");
            Check(vm.IsBrowserPreviewActive && browserPane.PreviewEnabled,
                "门廊关闭回到工坊会话后应恢复内置浏览器原生预览");
            Check(typographyLayer.Opacity == 0.0,
                "门廊关闭后文字标识层应立即归零，防止下次打开时闪现");

            // 2) 再次打开门廊 + 窗口隐藏/恢复韧性：再次进入仍不得提前显示文字且继续抑制浏览器；
            //    Entering 期间隐藏主窗口，定时阶段仍应完成解锁且 Idle 休眠停表；
            //    窗口重新显示后渲染/悬停自动续启计时器；Dismissing 期间隐藏也不得卡死 IsTransitioning。
            vm.OpenModePortalFromShell(new Avalonia.Point(0.11, 0.08));
            Dispatcher.UIThread.RunJobs();
            Check(!typographyLayer.IsVisible && typographyLayer.Opacity == 0.0 && !vm.IsBrowserPreviewActive && !browserPane.PreviewEnabled,
                "二次打开门廊时文字标识层不得提前闪现，且仍须立即抑制内置浏览器");
            PumpWithRenderTicks(180);
            Check(!typographyLayer.IsVisible && typographyLayer.Opacity == 0.0,
                "二次打开门廊入场前期文字标识层必须持续保持隐藏");
            window.Hide();
            PumpWithRenderTicksUntil(
                () => !vm.ModePortal.IsEntering && vm.ModePortal.ShowOverlayChrome && timerField.GetValue(canvas) == null,
                2500,
                "Entering 期间窗口隐藏仍应完成入场解锁，并在进入 Idle 后停表休眠");

            window.Show();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            canvas.UpdatePointer(new Avalonia.Point(220, 420));
            Check(vm.ModePortal.HoveredMode == AppMode.Peripatos && timerField.GetValue(canvas) != null,
                "窗口恢复显示后应自动恢复悬停交互与动画计时器");

            overlay.RequestAnimatedDismiss();
            PumpWithRenderTicks(120);
            window.Hide();
            PumpWithRenderTicksUntil(() => !vm.IsModePortalVisible && !vm.ModePortal.IsTransitioning,
                2000,
                "Dismissing 期间窗口隐藏仍应完成退场，不得永久锁死 IsTransitioning");
            Check(vm.IsBrowserPreviewActive && browserPane.PreviewEnabled,
                "二次退场关闭门廊后应恢复内置浏览器预览");
            window?.Close();
            window = null;
            Dispatcher.UIThread.RunJobs();
        }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                PumpTask(computerUse.DisposeAsync().AsTask(), "释放测试 ComputerUse 服务");
            }
        }
        finally
        {
            PumpTask(browserHost.DisposeAsync().AsTask(), "释放测试浏览器宿主");
            TryDeleteDir(root);
        }
    }

    private static void VerifySessionMountBarAndDynamicMountsInView()
    {
        var root = CreateTempRoot("mount-bar");
        var mountDirA = Path.Combine(root, "research-a");
        var mountDirB = Path.Combine(root, "research-b");
        Directory.CreateDirectory(mountDirA);
        Directory.CreateDirectory(mountDirB);

        var config = new AppConfig();
        var configService = new DualModeTestConfigService(config, Path.Combine(root, "config.json"));
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");

        using var chat = new MainConversationViewModel(
            chatService: null,
            configService: configService,
            promptService: null,
            functionRegistry: null,
            tokenService: new TokenService(),
            localizationService: localization);

        Window? window = null;
        try
        {
            chat.AssignSessionMode(AppMode.Peripatos);
            var view = new MainConversationView { DataContext = chat };
            window = new Window { Width = 780, Height = 640, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var mountBar = window.GetVisualDescendants().OfType<SessionMountBarView>().FirstOrDefault();
            Check(mountBar != null && mountBar.IsVisible, "漫游模式会话下 SessionMountBarView 必须可见");
            Check(!chat.HasMountedContexts, "新漫游会话初始应为 0 挂载");

            Check(chat.TryMountDirectory(mountDirA, out var errA) && errA == null, "挂载有效目录 A 应成功");
            Check(chat.TryMountDirectory(mountDirB, out var errB) && errB == null, "挂载有效目录 B 应成功");
            Check(chat.MountedContexts.Count == 2 && chat.HasMountedContexts, "应成功动态挂载 2 个目录");

            // Duplicate mount is idempotent
            Check(chat.TryMountDirectory(mountDirA, out _), "重复挂载同一目录应幂等");
            Check(chat.MountedContexts.Count == 2, "重复挂载不应产生重复条目");

            // Non-existent directory rejected cleanly
            Check(!chat.TryMountDirectory(Path.Combine(root, "does-not-exist"), out var missingErr) && !string.IsNullOrWhiteSpace(missingErr),
                "不存在的目录应返回明确错误");

            // Snapshot persistence carries SessionMode and MountedContexts
            var snap = chat.CapturePersistenceSnapshot("h-mount", "动态挂载测试", DateTime.Now, isPinned: false, workspaceId: null);
            Check(snap.SessionMode == AppMode.Peripatos, "快照应记录 Peripatos 模式");
            Check(snap.MountedContexts?.Count == 2, "快照应携带 2 个动态挂载目录");

            // Unmount single item & unmount all
            chat.UnmountContextCommand.Execute(chat.MountedContexts[0]);
            Check(chat.MountedContexts.Count == 1, "点击卸载后应剩余 1 个目录");
            Check(chat.TryUnmountByTarget("all", out var removed) && removed == 1 && chat.MountedContexts.Count == 0,
                "/unmount all 应清空全部挂载");
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            TryDeleteDir(root);
        }
    }

    private static void VerifyAutonomousSkillCreationAndFunctionRegistryGating()
    {
        var root = CreateTempRoot("skills-registry");
        var paths = new TemporaryPathService(root);
        var config = new AppConfig
        {
            EnableSkills = true,
            ToolApprovalMode = ToolApprovalMode.Off
        };
        var configService = new DualModeTestConfigService(config, Path.Combine(root, "config.json"));
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        var sessionAccessor = new ConversationSessionAccessor();

        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IConfigService>(configService);
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<IConversationSessionAccessor>(sessionAccessor);
        services.AddSingleton<ILocalizationService>(localization);
        var sp = services.BuildServiceProvider();

        try
        {
            // 1) SkillCatalogService.CreateOrUpdateSkillAsync validation + hot-reload
            var catalog = sp.GetRequiredService<ISkillCatalogService>();
            var badSlug = PumpTask(catalog.CreateOrUpdateSkillAsync("../escape", "desc", "body"), "校验非法 Skill 名称");
            Check(!badSlug.Success, "非法路径穿越 slug 必须被拒绝");

            var created = PumpTask(catalog.CreateOrUpdateSkillAsync(
                name: "morning-brief",
                description: "Summarize daily highlights cleanly.",
                instructions: "# Morning Brief\n\n1. Check pending priorities.\n2. Present 3 bullet takeaways."), "创建 Skill");
            Check(created.Success && created.Skill != null && File.Exists(created.Skill.SkillFilePath),
                $"合法 Skill 创建应落盘成功：{created.Message}");

            var snapshot = catalog.GetSnapshot(workspaceDirectory: null);
            Check(snapshot.Skills.Any(s => string.Equals(s.Name, "morning-brief", StringComparison.Ordinal)),
                "新建的 Skill 应在下一次 GetSnapshot 自动热加载发现");

            // 2) FunctionRegistry gating: archive tools only in Peripatos (or Trusted), never in interactive Ergasterion!
            var registry = sp.GetRequiredService<IFunctionRegistry>();

            using (ToolApprovalContext.EnterInteractive(delegatedTask: "erg task", workspaceDirectory: null, sessionMode: AppMode.Ergasterion))
            {
                var ergTools = registry.GetAllAvailableToolDefinitions(allowInteractiveTools: true, readOnlyTurnOnly: false)
                    .OfType<OpenAI.Chat.ChatTool>().Select(t => t.FunctionName).ToHashSet(StringComparer.Ordinal);
                Check(!ergTools.Contains("list_conversations") && !ergTools.Contains("search_conversations"),
                    "工坊交互模式下默认不暴露跨模式会话归档工具");
                Check(ergTools.Contains("create_or_update_skill"),
                    "EnableSkills=true 时应注册 create_or_update_skill");
            }

            using (ToolApprovalContext.EnterInteractive(delegatedTask: "peri task", workspaceDirectory: null, sessionMode: AppMode.Peripatos))
            {
                var periTools = registry.GetAllAvailableToolDefinitions(allowInteractiveTools: true, readOnlyTurnOnly: false)
                    .OfType<OpenAI.Chat.ChatTool>().Select(t => t.FunctionName).ToHashSet(StringComparer.Ordinal);
                Check(periTools.Contains("list_conversations")
                      && periTools.Contains("search_conversations")
                      && periTools.Contains("read_conversation")
                      && periTools.Contains("create_or_update_skill"),
                    "漫游交互模式下应向模型开放跨会话检索工具与 create_or_update_skill");

                // Read-only /plan turn must exclude create_or_update_skill while keeping read-only archive tools.
                var planTools = registry.GetAllAvailableToolDefinitions(allowInteractiveTools: true, readOnlyTurnOnly: true)
                    .OfType<OpenAI.Chat.ChatTool>().Select(t => t.FunctionName).ToHashSet(StringComparer.Ordinal);
                Check(!planTools.Contains("create_or_update_skill"), "/plan 只读回合必须移除 create_or_update_skill");
                Check(planTools.Contains("search_conversations"), "/plan 只读回合应保留只读 search_conversations");
            }

            // 3) Verify UserProfileService & IConversationReflectionService resolve cleanly from production DI!
            var userProfileSvc = sp.GetRequiredService<IUserProfileService>();
            var reflectionSvc = sp.GetRequiredService<IConversationReflectionService>();
            var archiveReader = sp.GetRequiredService<IConversationArchiveReader>();
            Check(userProfileSvc != null && reflectionSvc != null && archiveReader != null,
                "生产 DI 容器应完整装配 IUserProfileService、IConversationReflectionService 与 IConversationArchiveReader");
        }
        finally
        {
            PumpTask(sp.DisposeAsync().AsTask(), "异步释放 DI 容器");
            TryDeleteDir(root);
        }
    }

    private static string CreateTempRoot(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"athena-headless-dualmode-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void PumpTask(Task task, string label, int timeoutMs = 15000)
    {
        PumpUntil(() => task.IsCompleted, timeoutMs, $"等待异步任务超时：{label}");
        task.GetAwaiter().GetResult();
    }

    private static T PumpTask<T>(Task<T> task, string label, int timeoutMs = 15000)
    {
        PumpUntil(() => task.IsCompleted, timeoutMs, $"等待异步任务超时：{label}");
        return task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        if (!predicate())
            throw new InvalidOperationException($"[DualModePortalHeadlessTests] {message}");
    }

    private static void PumpWithRenderTicksUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            using var slice = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            Dispatcher.UIThread.MainLoop(slice.Token);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
        }
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        if (!predicate())
            throw new InvalidOperationException($"[DualModePortalHeadlessTests] {message}");
    }

    private static void PumpWithRenderTicks(int durationMs)
    {
        var deadline = Environment.TickCount64 + durationMs;
        while (Environment.TickCount64 < deadline)
        {
            using var slice = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            Dispatcher.UIThread.MainLoop(slice.Token);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"[DualModePortalHeadlessTests] {message}");
    }

    private sealed class NoOpUrlOpener : IExternalUrlOpener
    {
        public bool TryOpen(string url) => true;
    }

    private sealed class DualModeTestConfigService(AppConfig initial, string filePath) : IConfigService
    {
        private AppConfig _current = initial;
        public string ConfigFilePath => filePath;
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => _current;
        public Task<AppConfig> LoadAsync() => Task.FromResult(_current);
        public void Save(AppConfig config)
        {
            _current = config;
            ConfigChanged?.Invoke(this, config);
        }
        public Task SaveAsync(AppConfig config)
        {
            Save(config);
            return Task.CompletedTask;
        }
    }
}
