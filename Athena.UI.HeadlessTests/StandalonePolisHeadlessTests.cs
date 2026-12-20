using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.GameMode;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Preview;
using Athena.UI.ViewModels;
using Athena.UI.ViewModels.GameMode;
using Athena.UI.Views;
using Athena.UI.Views.GameMode;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;

internal static class StandalonePolisHeadlessTests
{
    public static void Run()
    {
        VerifyThreeModePortalModelGateSettingsMultiSaveAndRoundTrip();
        Console.WriteLine("[PASS] standalone polis: 3-mode accordion Portal (Peripatos × Ergasterion × Polis), strict Model Readiness Gate, in-game provider Settings, multi-slot Save Lobby, full-window PolisView, FakePolisPage gameplay round-trip, and zero WebView airspace bleed");
    }

    private static void Check(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException($"StandalonePolisHeadlessTests failed: {message}");
    }

    private static void PumpUntil(Func<bool> cond, int timeoutMs, string message)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!cond())
        {
            if (Environment.TickCount64 > deadline)
                throw new InvalidOperationException($"Timed out: {message}");
            using var slice = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            Dispatcher.UIThread.MainLoop(slice.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyThreeModePortalModelGateSettingsMultiSaveAndRoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "athena-standalone-polis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var previousFactory = PolisPageFactory.Create;
        var pages = new List<FakePolisPage>();
        PolisPageFactory.Create = uri =>
        {
            var p = new FakePolisPage(uri);
            pages.Add(p);
            return p;
        };

        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = false,
            ActiveAppMode = AppMode.Ergasterion,
        };
        config.AiModels.Providers.Add(new OpenAiProviderConfiguration
        {
            Id = "prov-fast",
            DisplayName = "FastCloud",
            BaseUrl = "https://fast.example.com/v1",
            ApiKey = "sk-fast-key",
            Models =
            [
                new ProviderModelDescriptor { Id = "flash-mini", DisplayName = "flash-mini" },
                new ProviderModelDescriptor { Id = "flash-pro", DisplayName = "flash-pro" }
            ]
        });
        config.AiModels.Providers.Add(new OpenAiProviderConfiguration
        {
            Id = "prov-narr",
            DisplayName = "StoryCloud",
            BaseUrl = "https://story.example.com/v1",
            ApiKey = "sk-story-key",
            Models =
            [
                new ProviderModelDescriptor { Id = "narrative-pro", DisplayName = "narrative-pro" }
            ]
        });

        var configService = new HeadlessConfigService(config);
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        using var session = new AppConfigurationSession(configService);
        using var previewHost = new OfficePreviewHost();
        var saveStore = new PolisSaveStore(Path.Combine(root, "AthenaData", "Game", "saves"), Log.Logger);
        using var settingsStore = new PolisSettingsStore(Path.Combine(root, "AthenaData", "Game", "settings.json"), Log.Logger);
        var assetStore = new PolisAssetStore(Path.Combine(root, "AthenaData", "Game", "assets"), Log.Logger);
        var fakeAi = new FakePolisAiEngine(settingsStore, configService);
        var fakeDebate = new FakePolisDebateService();

        using var gameMode = new GameModeViewModel(
            session, previewHost, saveStore, settingsStore, fakeAi, fakeDebate, localization, assetStore);
        using var store = new ConversationArchiveStore(pathService, Log.Logger);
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
            workspaceService: new WorkspaceService(pathService, Log.Logger, configService),
            conversationStore: store,
            workbench: workbench,
            configurationSession: session,
            gameMode: gameMode);

        MainWindow? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, Width = 1280, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. 3-Mode Accordion Portal 触发与 Polis 未配置模型提示徽标
            Check(vm.TryActivateStartupModePortal(forceOverride: true, systemPrefersLightOverride: false), "应成功打开三模式启动门廊");
            Dispatcher.UIThread.RunJobs();
            Check(vm.ModePortal.ShowPolisSetupHint, "游戏模型尚未配置时，门廊第三栏应显示配置提示徽标");

            // 悬停手风琴布局计算：聚焦 Polis 时第三栏变宽
            var canvas = window.GetVisualDescendants().OfType<ModePortalCanvas>().Single();
            canvas.HoveredMode = AppMode.Polis;
            Check(canvas.HoveredMode == AppMode.Polis, "ModePortalCanvas 支持悬停 AppMode.Polis");

            // 2. 通过三模式门廊选择 Polis 模式 → 门廊收起、全窗口挂载 PolisView，而非 MainConversationView 内嵌
            canvas.CompleteImmediately(AppMode.Polis);
            PumpUntil(() => !vm.IsModePortalVisible && vm.ActiveAppMode == AppMode.Polis && vm.IsPolisMode, 3000, "从三模式门廊选择 Polis 后应关闭门廊并切入 Polis 模式");
            Dispatcher.UIThread.RunJobs();
            Check(vm.ActiveAppMode == AppMode.Polis && vm.IsPolisMode, "主窗口应切换至 AppMode.Polis");
            var polisView = window.GetVisualDescendants().OfType<PolisView>().Single();
            Check(polisView.IsEffectivelyVisible, "顶层 PolisView 应全窗口可见");
            var polisTitleBar = polisView.FindControl<Avalonia.Controls.Border>("PolisTitleBar");
            var polisDragArea = polisView.FindControl<Avalonia.Controls.Border>("PolisTitleBarDragArea");
            Check(polisTitleBar != null && polisDragArea != null, "PolisView 顶部标题栏必须挂载独立拖拽底板以支持拖动窗口");
            var polisRoot = polisView.FindControl<Avalonia.Controls.Grid>("PolisRoot");
            Check(polisRoot?.Background != null, "PolisRoot 必须具备不透明背景画刷（App.CanvasBackground），绝不透出底部主对话界面");
            Check(!gameMode.CanPlay && gameMode.ShowLobbyOverlay && !gameMode.IsWebViewVisible,
                "未配置游戏模型时，严格拦截开玩并隐藏 WebView（无离线降级）");
            Check(pages.Count == 0, "未通过模型校验前不创建任何 WebView 实例");

            // 3. 在游戏内设置页按供应商配置高并发快模型 + 强叙事模型
            gameMode.OpenSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(gameMode.ShowSettingsOverlay && !gameMode.IsWebViewVisible, "打开游戏设置页时隐藏 WebView 防止穿透");
            gameMode.SelectedFastProvider = gameMode.Providers.Single(p => p.Id == "prov-fast");
            gameMode.FastModelId = "flash-mini";
            gameMode.FastMaxConcurrency = 12;
            gameMode.SelectedNarrativeProvider = gameMode.Providers.Single(p => p.Id == "prov-narr");
            gameMode.NarrativeModelId = "narrative-pro";
            gameMode.SaveSettingsCommand.Execute(null);
            PumpUntil(() => gameMode.CanPlay && !gameMode.ShowSettingsOverlay, 3000, "保存双模型配置后应解锁游戏模式并关闭设置页");
            Check(!vm.ModePortal.ShowPolisSetupHint, "双模型就绪后门廊配置提示徽标应消失");

            // 4. 多存档大厅创建 2 个独立城邦存档并进入 1 号城邦
            gameMode.NewCityName = "艾吉翁";
            gameMode.CreateAndPlaySlotCommand.Execute(null);
            PumpUntil(() => gameMode.HasActiveSession && pages.Count == 1, 5000, "创建并载入首个城邦存档应创建 FakePolisPage");

            var page = pages[0];
            page.Navigate(true);
            page.Send("""{"v":1,"type":"ready"}""");
            PumpUntil(() => gameMode.PageState == PolisPageState.Ready && page.MessageTypes.Contains("world"), 5000, "页面握手后应收到 init 与 world");

            Check(page.MessageTypes.Contains("init"), "推送 init（14类建筑+6法令目录）");
            Check(page.MessageTypes.Contains("citizens"), "推送 citizens（含巡逻卫兵与城墙弓兵）");
            Check(page.MessageTypes.Contains("play-intro"), "新存档首次进入触发 30 秒 3D 开场播片");
            Check(gameMode.IsWebViewVisible, "游玩期间 WebView 可见");

            // 5. 纯游戏意图往返：结束开场播片、清理废墟、动工建酒馆、雅典娜纯顾问对话
            page.Send("""{"v":1,"type":"intro-complete"}""");
            page.Send("""{"v":1,"type":"clear-ruin","plotId":"p_2_1"}""");
            page.Send("""{"v":1,"type":"build-plot","plotId":"p_2_1","kind":"tavern"}""");
            page.Send("""{"v":1,"type":"athena-chat","text":"雅典娜，我们该先修剧场还是兵营？"}""");
            PumpUntil(() => page.MessageTypes.Count(t => t == "talk") >= 2, 5000, "雅典娜纯顾问交谈应通过 Narrative 池流式回传 talk");
            Check(fakeAi.Calls.Any(c => c.Tier == PolisAiTier.Narrative), "雅典娜交谈必须走 Narrative 强模型池");

            // 6. 游玩中打开设置直接在 3D 游戏内以游戏前端展开（不关闭游戏画面），且保存后立即持久化；切出门廊/大厅时 WebView Airspace 保护仍生效
            gameMode.OpenSettingsCommand.Execute(null);
            PumpUntil(() => page.MessageTypes.Count(t => t == "settings-state") >= 2, 3000, "游玩中点击游戏设置应向 WebView 推送 settings-state 以在游戏画面内展开");
            Check(gameMode.IsWebViewVisible && !gameMode.ShowSettingsOverlay, "游玩中打开游戏设置必须保持 3D 游戏画面可见，不关闭 WebView 也不切回 Avalonia 设置页");

            page.Send("""{"v":1,"type":"save-settings","fastProviderId":"prov-fast","fastModel":"flash-pro","fastMaxConcurrency":16,"narrativeProviderId":"prov-narr","narrativeModel":"narrative-pro","defaultTimeScale":2}""");
            PumpUntil(() => settingsStore.Load().FastMaxConcurrency == 16 && settingsStore.Load().FastRole.Model == "flash-pro", 3000, "从游戏内设置弹窗保存模型配置应直接持久化");
            Check(gameMode.IsWebViewVisible, "从游戏内保存设置后 3D 游戏画面始终保持连续可见");

            gameMode.SetHostOverlaySuppressed(true);
            Dispatcher.UIThread.RunJobs();
            Check(!gameMode.IsWebViewVisible, "打开宿主三模式门廊/模态窗时 WebView 必须隐藏防穿透");
            gameMode.SetHostOverlaySuppressed(false);
            Dispatcher.UIThread.RunJobs();
            Check(gameMode.IsWebViewVisible, "关闭宿主覆盖层后 WebView 恢复可见");

            // 7. 返回存档大厅并验证槽位持久化与第二个独立存档
            gameMode.ReturnToLobbyCommand.Execute(null);
            PumpUntil(() => gameMode.ShowLobbyOverlay && !gameMode.IsWebViewVisible, 3000, "打开存档大厅时隐藏 WebView");
            Check(gameMode.SaveSlots.Count == 1 && gameMode.SaveSlots[0].CityName == "艾吉翁", "大厅列出已保存的 1 号存档");

            gameMode.NewCityName = "米利都";
            gameMode.CreateAndPlaySlotCommand.Execute(null);
            PumpUntil(() => gameMode.SaveSlots.Count == 2 && gameMode.ActiveCityBanner.Contains("米利都", StringComparison.Ordinal), 5000, "支持多存档独立创建与切换");
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            PolisPageFactory.Create = previousFactory;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakePolisAiEngine(IPolisSettingsStore settingsStore, IConfigService configService) : IPolisAiEngine
    {
        public List<(PolisAiTier Tier, PolisTalkPrompt Prompt)> Calls { get; } = new();

        public PolisModelValidationResult ValidateConfiguration()
            => PolisModelConfigValidator.Validate(settingsStore.Load(), configService.Load().AiModels.Providers);

        public PolisAiPoolTelemetry GetTelemetry()
            => new(0, settingsStore.Load().FastMaxConcurrency, 0, Calls.Count(c => c.Tier == PolisAiTier.Fast), Calls.Count(c => c.Tier == PolisAiTier.Narrative));

        public Task<PolisTalkReply> CompleteAsync(PolisAiTier tier, PolisTalkPrompt prompt, Action<string>? onVisible = null, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add((tier, prompt));
            var text = tier == PolisAiTier.Narrative
                ? "执政官，兵营护佑城邦安宁，剧场滋养民心，视眼下银币与城防权衡即可。"
                : "[]";
            onVisible?.Invoke(text);
            return Task.FromResult(new PolisTalkReply(PolisTalkStatus.Ok, text));
        }
    }

    private sealed class FakePolisDebateService : IPolisDebateService
    {
        public Task<PolisTalkReply> SpeakAsAthenaAsync(PolisDebateState state, PolisWorldFacts world, string language, Action<string>? onVisible = null, CancellationToken cancellationToken = default)
        {
            const string reply = "我以为城邦应先固根本，再图奢华。";
            onVisible?.Invoke(reply);
            return Task.FromResult(new PolisTalkReply(PolisTalkStatus.Ok, reply));
        }

        public Task<PolisDebateVerdict> JudgeAsync(PolisDebateState state, PolisWorldFacts world, int avgMorale, string language, string tieReason, CancellationToken cancellationToken = default)
            => Task.FromResult(new PolisDebateVerdict(7, 3, "you", "执政官的论证切中民心。", false));
    }
}
