using System.Text.Json;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Serilog;

internal static class GlauxHeadlessTests
{
    public static void Run()
    {
        VerifyPackedAssetsAndThemeRendering();
        VerifyCornerTriggerGeometryAndClickThrough();
        VerifyOnboardingWakeUpDrawersAndRecycleRestore();
        VerifyMainWindowOverlaySuppression();
        Console.WriteLine("[PASS] Glaux UI & controls: packed sprites (9 sets), 9 palettes x light/dark Skia tinting, L-edge hit-test isolation, first-time landing gate, wake-up gap, 4 drawers, budget & recycle restore, MainWindow overlay suppression");
    }

    private static void VerifyPackedAssetsAndThemeRendering()
    {
        Check(GlauxAvatarControl.HasIdleAsset, "idle.png packed sprite must load from Athena.Assets");
        Check(GlauxAvatarControl.CanonicalEyes.Count == 2,
            $"idle.png must detect 2 canonical eyes (got {GlauxAvatarControl.CanonicalEyes.Count})");
        Check(GlauxAvatarShaders.TintEffect != null, "GlauxAvatarShaders SkSL TintEffect must compile");

        var control = new GlauxAvatarControl { Width = 196, Height = 196, ReducedMotion = true };
        var edge = new GlauxCornerEdgeControl { ReducedMotion = true };
        var host = new Grid { Width = 320, Height = 320 };
        host.Children.Add(edge);
        host.Children.Add(control);

        var window = new Window { Content = host, Width = 320, Height = 320 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Render across every AppPalettes scheme in both Light and Dark modes
            foreach (var scheme in AppPalettes.All)
            {
                foreach (var isLight in new[] { false, true })
                {
                    var p = isLight ? scheme.Light : scheme.Dark;
                    var surface = Color.Parse(p.Surface);
                    var raised = Color.Parse(p.Raised);
                    var text = Color.Parse(p.Text);
                    var accent = Color.Parse(p.Accent);

                    control.SyncThemeColors(isLight, surface, raised, text, accent);
                    edge.IsLightTheme = isLight;
                    edge.ThemeAccentColor = accent;
                    edge.ThemeTextColor = text;

                    using var rtb = new RenderTargetBitmap(new PixelSize(320, 320), new Vector(96, 96));
                    rtb.Render(host);
                }
            }

            // Exercise animation state transitions without ReducedMotion
            control.ReducedMotion = false;
            var completed = new List<string>();
            control.AnimationCompleted += (_, key) => completed.Add(key);

            control.PlayEntrance();
            Check(control.CurrentAnimationKey == "land" && control.CurrentMode == GlauxAvatarControl.PlaybackMode.Play,
                "PlayEntrance must start 'land' playback");

            control.PlayReaction("poke");
            Check(control.CurrentAnimationKey == "poke", "PlayReaction('poke') must switch to poke");

            control.EnterDoze();
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Doze, "EnterDoze must enter Doze mode");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyCornerTriggerGeometryAndClickThrough()
    {
        const double winH = 800;
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(8, 700), winH),
            "Left border bottom strip must trigger L-edge");
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(150, 790), winH),
            "Bottom border left strip must trigger L-edge");
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(50, 750), winH),
            "Bottom-left corner 78x78 zone must trigger L-edge");
        Check(!GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(180, 620), winH),
            "Sidebar interior above bottom strip must NOT trigger L-edge");
        Check(!GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(400, 790), winH),
            "Bottom edge past 230px must NOT trigger L-edge");

        var entry = new GlauxCornerEntryView();
        var window = new Window { Content = entry, Width = 400, Height = 400 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Check(entry.Background == null, "GlauxCornerEntryView Background must be null for click-through");
            var peekButton = entry.FindControl<Button>("PeekButton")
                ?? throw new InvalidOperationException("PeekButton missing in GlauxCornerEntryView");
            Check(!peekButton.IsHitTestVisible, "PeekButton must not intercept clicks before corner hover");
            entry.SetNearImmediate(true);
            Dispatcher.UIThread.RunJobs();
            Check(peekButton.IsHitTestVisible, "PeekButton must become clickable when corner is hovered");
            entry.SetNearImmediate(false);
            Dispatcher.UIThread.RunJobs();
            Check(!peekButton.IsHitTestVisible, "PeekButton must revert to click-through after hover ends");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyOnboardingWakeUpDrawersAndRecycleRestore()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-glaux-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TempPathService(root);
            var configService = new InMemoryConfigService(new AppConfig());
            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var recycleBin = new GlauxRecycleBin(db, paths, configService, Log.Logger);
            var noteStore = new GlauxNoteStore(db);
            using var memoryIndex = new GlauxMemoryIndexService(db, threadStore, Log.Logger);
            var fakeOrchestrator = new FakeOrchestrator(recycleBin, noteStore);
            using var fakeAgent = new FakeAgentService(threadStore);

            using var vm = new GlauxModalViewModel(
                configService,
                threadStore,
                auditLedger,
                recycleBin,
                noteStore,
                memoryIndex,
                fakeOrchestrator,
                fakeAgent,
                Log.Logger);

            var modalView = new GlauxModalView { DataContext = vm };
            var window = new Window { Content = modalView, Width = 900, Height = 720 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // 1. First open: must land in onboarding confirmation flow
                var requestedSeqs = new List<string>();
                vm.AvatarSequenceRequested += (_, seq) => requestedSeqs.Add(seq);

                Pump(vm.OpenCommand.ExecuteAsync(null));

                Check(vm.IsOpen, "Glaux modal must be open");
                Check(vm.ShowConfirmationFlow && !vm.ShowChatFlow, "Unconfirmed first open must show confirmation flow");
                Check(!vm.IsConfirmationCardVisible, "Confirmation card must wait until landing animation finishes");
                Check(requestedSeqs.LastOrDefault() == "land", "First open must request 'land' entrance sequence");

                vm.OnAvatarSequenceCompleted("land");
                Dispatcher.UIThread.RunJobs();
                Check(vm.IsConfirmationCardVisible, "Confirmation card must become visible after 'land' completes");

                // 2. Confirm full autonomy -> persists and switches to calm chat flow
                Pump(vm.ConfirmFullAutonomyCommand.ExecuteAsync(null));
                Check(vm.IsFullAutonomyConfirmed && vm.ShowChatFlow && !vm.ShowConfirmationFlow,
                    "After confirming full autonomy, modal must switch to chat flow");
                Check(configService.Load().Glaux.FullAutonomyConfirmed,
                    "FullAutonomyConfirmed must be persisted to config");

                // 3. Close & simulate 120-minute gap -> re-open triggers 'wake'
                vm.Close();
                var cfg = configService.Load();
                cfg.Glaux.LastClosedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-120);
                Pump(configService.SaveAsync(cfg));

                Pump(vm.OpenCommand.ExecuteAsync(null));
                Check(vm.IsWakeUpAnimating && requestedSeqs.LastOrDefault() == "wake",
                    "Re-opening after WakeUpGapMinutes must trigger 'wake' animation");
                vm.OnAvatarSequenceCompleted("wake");
                Check(!vm.IsWakeUpAnimating, "Completing 'wake' must exit wake-up animating state");

                // 4. Send message & receive streamed reply
                vm.InputText = "帮我查一下今天的工作安排";
                Pump(vm.SendCommand.ExecuteAsync(null));
                Check(vm.Messages.Count == 2 && vm.ShowMessageList && !vm.ShowHeroEmptyStage,
                    "Sending message must populate conversation stream and hide empty hero");
                Check(vm.Messages[1].Content.Contains("收到", StringComparison.Ordinal),
                    "Assistant bubble must display streamed reply");

                // 5. All 4 drawers + budget config + one-click pause + recycle-bin restore
                Pump(vm.ToggleDrawerCommand.ExecuteAsync("Schedule"));
                Check(vm.IsScheduleDrawer && vm.IsDrawerOpen, "Schedule drawer must open");
                vm.MaxDailyAutonomousRunsDecimal = 20;
                vm.MaxDailyAutonomousTokensDecimal = 2_000_000;
                Pump(vm.ToggleAutonomousPausedCommand.ExecuteAsync(null));
                Check(vm.AutonomousPaused && vm.PauseButtonText == "恢复", "Pause toggle must update state & label");
                Check(configService.Load().Glaux.MaxDailyAutonomousRuns == 20
                      && configService.Load().Glaux.MaxDailyAutonomousTokens == 2_000_000,
                    "Budget settings must persist");

                var savedNote = Pump(noteStore.UpsertAsync(new GlauxNoteRecord(
                    Id: "",
                    Kind: GlauxNoteKind.PendingTask,
                    Content: "检查明天发布会材料",
                    WorkspaceId: null,
                    DueAtUtc: null,
                    Source: "user",
                    CreatedAtUtc: DateTimeOffset.UtcNow,
                    UpdatedAtUtc: DateTimeOffset.UtcNow,
                    CompletedAtUtc: null,
                    IsFired: false)));

                Pump(vm.ToggleDrawerCommand.ExecuteAsync("Memory"));
                Check(vm.IsMemoryDrawer && vm.Notes.Any(n => n.Id == savedNote.Id), "Memory drawer must list active notes");
                Pump(vm.DeleteNoteCommand.ExecuteAsync(savedNote.Id));

                Pump(vm.ToggleDrawerCommand.ExecuteAsync("Capabilities"));
                Check(vm.IsCapabilitiesDrawer && vm.Capabilities.Count >= 4, "Capabilities drawer must render inherited summary");

                Pump(vm.ToggleDrawerCommand.ExecuteAsync("Audit"));
                Check(vm.IsAuditDrawer && vm.RecycleItems.Count == 1, "Deleted note must appear in Recycle Bin drawer");

                var recycledId = vm.RecycleItems[0].Id;
                Pump(vm.RestoreRecycleItemCommand.ExecuteAsync(recycledId));
                Check(vm.RecycleItems.Count == 0, "1-click restore must remove item from active recycle list");
                Check(Pump(noteStore.ListAsync()).Any(n => n.Id == savedNote.Id),
                    "1-click restore must bring back the deleted note");

                // 6. Proactive message arriving while closed increments unread counter
                vm.Close();
                fakeAgent.EmitProactive("检测到构建失败，已定位原因");
                Dispatcher.UIThread.RunJobs();
                Check(vm.HasUnreadProactive && vm.UnreadProactiveCount == 1,
                    "Proactive message while closed must light up unread badge");

                using var rtb = new RenderTargetBitmap(new PixelSize(900, 720), new Vector(96, 96));
                rtb.Render(modalView);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void VerifyMainWindowOverlaySuppression()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-glaux-shell-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TempPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            var configService = new InMemoryConfigService(cfg);
            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var recycleBin = new GlauxRecycleBin(db, paths, configService, Log.Logger);
            var noteStore = new GlauxNoteStore(db);
            using var memoryIndex = new GlauxMemoryIndexService(db, threadStore, Log.Logger);
            var fakeOrchestrator = new FakeOrchestrator(recycleBin, noteStore);
            using var fakeAgent = new FakeAgentService(threadStore);

            using var glauxVm = new GlauxModalViewModel(
                configService, threadStore, auditLedger, recycleBin, noteStore, memoryIndex, fakeOrchestrator, fakeAgent, Log.Logger);

            using var mainVm = new MainWindowViewModel(
                chatService: null,
                configService: configService,
                promptService: null,
                logService: null,
                knowledgeBaseService: null,
                localizationService: null,
                fileSystemService: null,
                platformPathService: paths,
                functionRegistry: null,
                tokenService: null,
                attachmentStoreService: null,
                systemAudioService: null,
                archiveService: null,
                imageGenerationSessionService: null,
                glaux: glauxVm,
                glauxOrchestrator: fakeOrchestrator);

            Check(mainVm.ShowGlauxCornerEntry && !mainVm.IsGlauxOpen && !mainVm.IsAnyModalOverlayOpen,
                "Before opening Glaux, corner entry should be visible and modal closed");

            Pump(glauxVm.OpenCommand.ExecuteAsync(null));

            Check(mainVm.IsGlauxOpen && mainVm.IsAnyModalOverlayOpen, "Opening Glaux must mark modal overlay active");
            Check(!mainVm.ShowGlauxCornerEntry, "Corner entry must hide while Glaux modal is open");
            Check(mainVm.IsNativeOfficePreviewSuppressed && !mainVm.IsBrowserPreviewActive,
                "Opening Glaux must suppress native WebView / Office preview overlays");

            glauxVm.Close();
            Dispatcher.UIThread.RunJobs();
            Check(!mainVm.IsGlauxOpen && mainVm.ShowGlauxCornerEntry,
                "Closing Glaux must restore corner entry");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void Pump(Task task, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"GlauxHeadlessTests timed out after {timeoutMs}ms waiting for async task");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private static T Pump<T>(Task<T> task, int timeoutMs = 15000)
    {
        Pump((Task)task, timeoutMs);
        return task.GetAwaiter().GetResult();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"GlauxHeadlessTests assertion failed: {message}");
    }

    private sealed class TempPathService(string root) : IPlatformPathService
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

    private sealed class InMemoryConfigService(AppConfig config) : IConfigService
    {
        private AppConfig _config = config;
        public string ConfigFilePath => Path.Combine(Path.GetTempPath(), "glaux-test-config.json");
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => _config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(_config);
        public Task SaveAsync(AppConfig config)
        {
            _config = config;
            ConfigChanged?.Invoke(this, config);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAgentService(IGlauxThreadStore store) : IGlauxAgentService
    {
        public bool IsBusy => false;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

        public async Task<GlauxAgentTurnResult> SendUserMessageAsync(
            string userText, Action<GlauxAgentStreamEvent>? onEvent = null, CancellationToken cancellationToken = default)
        {
            await store.AppendMessageAsync(new GlauxMessageRecord(0, "", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, userText, null, null, null, null, DateTimeOffset.UtcNow, null, false), cancellationToken);
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.TextDelta, Text: "收到，正在处理。"));
            var rec = await store.AppendMessageAsync(new GlauxMessageRecord(0, "", "assistant", GlauxMessageKind.Assistant, GlauxTriggerSource.UserChat, "收到，正在处理。", null, null, null, null, DateTimeOffset.UtcNow, null, false), cancellationToken);
            return new GlauxAgentTurnResult(true, "收到，正在处理。", rec, 120, 40, 0, false, null);
        }

        public void CancelCurrentUserTurn() { }

        public Task<GlauxAgentTurnResult> RunSilentAutonomousTurnAsync(
            string triggerPrompt, GlauxTriggerSource triggerSource, GlauxMessageKind cardKind = GlauxMessageKind.ProactiveCard, string? metadataJson = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxAgentTurnResult(true, string.Empty, null, 0, 0, 0, false, null));

        public void EmitProactive(string text)
        {
            var rec = new GlauxMessageRecord(999, Guid.NewGuid().ToString("N"), "assistant", GlauxMessageKind.ProactiveCard, GlauxTriggerSource.ProactiveExploration, text, null, null, null, null, DateTimeOffset.UtcNow, null, false);
            ProactiveMessageArrived?.Invoke(this, rec);
        }

        public void Dispose() { }
    }

    private sealed class FakeOrchestrator(IGlauxRecycleBin bin, IGlauxNoteStore noteStore) : IGlauxSessionOrchestrator
    {
        public bool IsHostReady => true;
        public void AttachHost(IGlauxSessionHost host) { }
        public void DetachHost(IGlauxSessionHost host) { }

        public Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(string intent, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxWorkspaceIntentResolution(AppMode.Peripatos, null, null, "test", Array.Empty<GlauxWorkspaceIntentCandidate>()));

        public Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(IReadOnlyList<GlauxSessionDispatchSpec> specs, bool waitForAll = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxSessionRunOutcome>>(Array.Empty<GlauxSessionRunOutcome>());

        public Task<GlauxSessionRunOutcome> ContinueSessionAsync(string historyId, string instruction, bool waitForCompletion = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxSessionRunOutcome(true, historyId, "c", AppMode.Peripatos, null, "t", "ok", Array.Empty<string>(), null));

        public Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteSessionAsync(string historyId, string reason, CancellationToken cancellationToken = default)
            => Task.FromResult((true, (string?)null, "ok"));

        public Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(string name, string directoryPath, CancellationToken cancellationToken = default)
            => Task.FromResult((true, (WorkspaceProfile?)null, "ok"));

        public Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteWorkspaceAsync(string workspaceId, string reason, CancellationToken cancellationToken = default)
            => Task.FromResult((true, (string?)null, "ok"));

        public async Task<GlauxRestoreOutcome> RestoreFromRecycleBinAsync(string recycleBinId, CancellationToken cancellationToken = default)
        {
            var item = await bin.GetByIdAsync(recycleBinId, cancellationToken);
            if (item == null) return new GlauxRestoreOutcome(false, null, null, "未找到");
            if (item.Kind == GlauxRecycleKind.Note)
            {
                var note = JsonSerializer.Deserialize<GlauxNoteRecord>(item.PayloadJson);
                if (note != null) await noteStore.UpsertAsync(note, cancellationToken);
            }
            await bin.MarkRestoredAsync(recycleBinId, cancellationToken);
            return new GlauxRestoreOutcome(true, item.Kind, item.OriginalId, "已恢复");
        }

        public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>(Array.Empty<GlauxLiveSessionSummary>());

        public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
