using Athena.UI.Controls;
using Athena.UI.Converters;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;

internal static class GlauxHeadlessTests
{
    public static void Run()
    {
        VerifyPackedAssetsThemeRenderingAndDizzyGesture();
        VerifyCornerEntrySizingOpaqueHoverFadeOutAndUnreadColors();
        VerifyModalRedesignHeaderOwlTimelineLoadingAndTunnelEnter();
        VerifySessionLaunchLandingHeaderEntranceAndScrollToBottom();
        VerifyGlauxDispatchedSessionShowsGlauxBubbleAndPersistsRole();
        VerifyMainWindowOverlaySuppression();
        Console.WriteLine("[PASS] Glaux UI & controls: 512px smooth RGB-opaque sprites, 9 palettes x light/dark Skia rendering, orbit dizzy gesture & animation, 56x56 opaque corner button + ribbon fade-out + Default/chromatic unread colors, larger sidebar-free modal, per-launch hero landing -> chat -> header owl entrance choreography, async-layout bottom pinning & user scroll respect, Glaux-role sender bubbles in dispatched/continued/restored/forked sessions, timeline dividers, inline loading, focusless Tunnel Enter/Shift+Enter, MainWindow overlay suppression");
    }

    private static void VerifyPackedAssetsThemeRenderingAndDizzyGesture()
    {
        Check(GlauxAvatarControl.HasIdleAsset, "idle.png 512px packed sprite must load from Athena.Assets");
        Check(GlauxAvatarControl.LoadedIdleFrameSize == 512,
            $"idle.png must be refined 512px atlas (got {GlauxAvatarControl.LoadedIdleFrameSize})");
        Check(GlauxAvatarControl.CanonicalEyes.Count == 2,
            $"idle.png must detect 2 canonical eyes (got {GlauxAvatarControl.CanonicalEyes.Count})");
        Check(GlauxAvatarShaders.TintEffect != null, "GlauxAvatarShaders SkSL TintEffect must compile");

        var dumpDir = Environment.GetEnvironmentVariable("ATHENA_GLAUX_DUMP_DIR");
        var control = new GlauxAvatarControl { Width = 204, Height = 204, ReducedMotion = true };
        var edge = new GlauxCornerEdgeControl { ReducedMotion = true };
        var host = new Grid { Width = 320, Height = 320, Background = new SolidColorBrush(Color.Parse("#121214")) };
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

                    host.Background = new SolidColorBrush(surface);
                    control.SyncThemeColors(isLight, surface, raised, text, accent);
                    edge.IsLightTheme = isLight;
                    edge.ThemeAccentColor = accent;
                    edge.ThemeTextColor = text;

                    using var rtb = new RenderTargetBitmap(new PixelSize(320, 320), new Vector(96, 96));
                    rtb.Render(host);

                    if (!string.IsNullOrWhiteSpace(dumpDir) && scheme.Name == "Default")
                    {
                        Directory.CreateDirectory(dumpDir);
                        rtb.Save(Path.Combine(dumpDir, $"avatar_default_{(isLight ? "light" : "dark")}_204.png"), PngBitmapEncoderOptions.Default);
                    }
                }
            }

            // Exercise animation states & mouse-orbit dizzy trigger without ReducedMotion
            control.ReducedMotion = false;
            var completed = new List<string>();
            var reactions = new List<string>();
            control.AnimationCompleted += (_, key) => completed.Add(key);
            control.ReactionTriggered += (_, key) => reactions.Add(key);

            control.PlayEntrance();
            Check(control.CurrentAnimationKey == "land" && control.CurrentMode == GlauxAvatarControl.PlaybackMode.Play,
                "PlayEntrance must start 'land' playback");

            control.PlayReaction("poke");
            Check(control.CurrentAnimationKey == "poke", "PlayReaction('poke') must switch to poke");

            // Step frame-by-frame through poke sequence back into Live mode
            var clock = GlauxAvatarControl.CurrentClockMs;
            for (var s = 1; s <= 25 && control.CurrentMode == GlauxAvatarControl.PlaybackMode.Play; s++)
            {
                clock += 200.0;
                control.StepAtForTest(clock);
            }
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Live, "Poke should finish back into Live mode");

            // Back-and-forth horizontal rubbing across top must NOT trigger dizzy
            var t = clock + 200.0;
            for (var i = 0; i < 20; i++)
            {
                var x = (i % 2 == 0) ? 55.0 : 150.0;
                control.FeedOrbitSampleForTest(new Point(x, 38.0), t);
                t += 40.0;
            }
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Live,
                "Back-and-forth head rubbing must NOT trigger dizzy animation");

            // Rapid circular orbiting (~2.6 revolutions in ~860ms) around owl center MUST trigger Dizzy!
            t += 500.0;
            var cx = control.Bounds.Width * 0.5;
            var cy = control.Bounds.Height * 0.45;
            for (var step = 0; step <= 48; step++)
            {
                var ang = step * (2.6 * 2.0 * Math.PI / 48.0);
                var pt = new Point(cx + Math.Cos(ang) * 90.0, cy + Math.Sin(ang) * 90.0);
                control.FeedOrbitSampleForTest(pt, t);
                t += 18.0;
            }
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Dizzy && reactions.Contains("dizzy"),
                "Rapid circular mouse orbiting around owl must trigger PlaybackMode.Dizzy");

            // Render dizzy frame mid-animation for visual verification
            control.StepAtForTest(t + 750.0);
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                host.Background = new SolidColorBrush(Color.Parse("#121214"));
                control.SyncThemeColors(false, Color.Parse("#121214"), Color.Parse("#1C1C1F"), Color.Parse("#F2F2F2"), Color.Parse("#A9C0FF"));
                edge.HasUnreadMessage = true;
                edge.ThemeAccentColor = Color.Parse("#A9C0FF");
                edge.IsLightTheme = false;
                using var dizzyRtb = new RenderTargetBitmap(new PixelSize(320, 320), new Vector(96, 96));
                dizzyRtb.Render(host);
                dizzyRtb.Save(Path.Combine(dumpDir, "avatar_dizzy_204.png"), PngBitmapEncoderOptions.Default);
            }

            // Advancing past full dizzy duration (2600ms) must recover cleanly to Live mode
            control.StepAtForTest(t + 2800.0);
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Live && completed.Contains("dizzy"),
                "Dizzy animation must finish cleanly back into Live mode");

            control.EnterDoze();
            Check(control.CurrentMode == GlauxAvatarControl.PlaybackMode.Doze, "EnterDoze must enter Doze mode");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyCornerEntrySizingOpaqueHoverFadeOutAndUnreadColors()
    {
        const double winH = 800;
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(8, 700), winH),
            "Left border bottom strip must trigger L-edge");
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(150, 790), winH),
            "Bottom border left strip must trigger L-edge");
        Check(GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(78, 722), winH),
            "Bottom-left corner 88x88 zone must cover enlarged 56x56 peek button");
        Check(!GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(180, 620), winH),
            "Sidebar interior above bottom strip must NOT trigger L-edge");
        Check(!GlauxCornerEdgeControl.IsPointInTriggerZone(new Point(400, 790), winH),
            "Bottom edge past 230px must NOT trigger L-edge");

        // Verify unread ribbon color rules:
        // 1) Default Light -> achromatic grey-black (darker than idle)
        var defLight = GlauxCornerEdgeControl.ResolveRibbonColors(Color.Parse("#262626"), Color.Parse("#181818"), isLight: true);
        Check(defLight.IsAchromatic && Luminance(defLight.AlertAccent) < Luminance(defLight.IdleAccent),
            "Default Light unread ribbon must be darker achromatic grey-black than read state");
        Check(Math.Abs(defLight.AlertAccent.R - defLight.AlertAccent.B) <= 6,
            "Default Light unread ribbon must remain grey-black achromatic");

        // 2) Default Dark -> achromatic grey-white (brighter than idle)
        var defDark = GlauxCornerEdgeControl.ResolveRibbonColors(Color.Parse("#E0E0E0"), Color.Parse("#F2F2F2"), isLight: false);
        Check(defDark.IsAchromatic && Luminance(defDark.AlertAccent) > Luminance(defDark.IdleAccent),
            "Default Dark unread ribbon must be brighter achromatic grey-white than read state");
        Check(Math.Abs(defDark.AlertAccent.R - defDark.AlertAccent.B) <= 8,
            "Default Dark unread ribbon must remain grey-white achromatic");

        // 3) Chromatic themes shift hue (Tokyo -> amber; Sandstone -> jade-teal)
        var tokyoDark = GlauxCornerEdgeControl.ResolveRibbonColors(Color.Parse("#A9C0FF"), Color.Parse("#E3E9FF"), isLight: false);
        Check(!tokyoDark.IsAchromatic && tokyoDark.AlertAccent.R > tokyoDark.AlertAccent.B,
            "Cool chromatic themes (Tokyo) must shift to warm amber-gold when unread");

        var sandstoneDark = GlauxCornerEdgeControl.ResolveRibbonColors(Color.Parse("#E8C491"), Color.Parse("#F5EEDF"), isLight: false);
        Check(!sandstoneDark.IsAchromatic && sandstoneDark.AlertAccent.G > sandstoneDark.AlertAccent.R,
            "Warm Sandstone theme must shift to contrasting jade-teal when unread");

        var entry = new GlauxCornerEntryView();
        var window = new Window { Content = entry, Width = 400, Height = 400 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Check(entry.Background == null, "GlauxCornerEntryView Background must be null for click-through");
            var edge = entry.FindControl<GlauxCornerEdgeControl>("CornerEdge")
                ?? throw new InvalidOperationException("CornerEdge missing");
            edge.ReducedMotion = true;

            var peekButton = entry.FindControl<Button>("PeekButton")
                ?? throw new InvalidOperationException("PeekButton missing in GlauxCornerEntryView");
            var peekOwl = entry.FindControl<GlauxAvatarControl>("PeekOwl")
                ?? throw new InvalidOperationException("PeekOwl missing in GlauxCornerEntryView");

            Check(peekButton.Width >= 54 && peekButton.Height >= 54,
                $"Enlarged PeekButton must be >=54px (got {peekButton.Width}x{peekButton.Height})");
            Check(peekOwl.Width >= 38 && peekOwl.Height >= 38,
                $"Enlarged PeekOwl must be >=38px (got {peekOwl.Width}x{peekOwl.Height})");
            Check(!peekButton.IsHitTestVisible, "PeekButton must not intercept clicks before corner hover");
            Check(edge.CurrentVisibility > 0.99f, "Ribbon must be visible before corner hover");

            entry.SetNearImmediate(true);
            Dispatcher.UIThread.RunJobs();
            Check(peekButton.IsHitTestVisible, "PeekButton must become clickable when corner is hovered");
            Check(edge.CurrentVisibility < 0.01f, "Ribbon must fade out completely when Glaux circular button emerges");

            entry.SetNearImmediate(false);
            Dispatcher.UIThread.RunJobs();
            Check(!peekButton.IsHitTestVisible, "PeekButton must revert to click-through after hover ends");
            Check(edge.CurrentVisibility > 0.99f, "Ribbon must fade back in after Glaux button hides");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyModalRedesignHeaderOwlTimelineLoadingAndTunnelEnter()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-glaux-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TempPathService(root);
            var configService = new InMemoryConfigService(new AppConfig());
            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var attachmentStore = new AttachmentStoreService(paths, Log.Logger);
            using var fakeAgent = new FakeAgentService(threadStore);

            using var vm = new GlauxModalViewModel(
                configService,
                threadStore,
                fakeAgent,
                Log.Logger,
                attachmentStoreService: attachmentStore);

            var modalView = new GlauxModalView { DataContext = vm };
            var window = new Window { Content = modalView, Width = 1200, Height = 880 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // Verify larger modal & removed drawer / bolt elements
                var dialogHost = modalView.FindControl<Border>("GlauxDialogHost")
                    ?? throw new InvalidOperationException("GlauxDialogHost missing");
                Check(dialogHost.MaxWidth >= 1000 && dialogHost.MaxHeight >= 800,
                    $"GlauxDialogHost must be enlarged (got MaxWidth={dialogHost.MaxWidth}, MaxHeight={dialogHost.MaxHeight})");
                Check(modalView.FindControl<Border>("GlauxDrawerHost") == null,
                    "Sidebar drawer host must be completely removed");
                Check(modalView.FindControl<Button>("ScheduleDrawerButton") == null,
                    "Drawer buttons must be completely removed");

                var headerOwl = modalView.FindControl<GlauxAvatarControl>("HeaderOwl")
                    ?? throw new InvalidOperationException("HeaderOwl missing");
                Check(headerOwl.Width >= 42 && headerOwl.Height >= 42,
                    $"HeaderOwl must be enlarged (got {headerOwl.Width}x{headerOwl.Height})");
                Check(headerOwl.EnableAutoIdle && headerOwl.EnablePointerInteractions,
                    "HeaderOwl must have full auto-idle and pointer interactions enabled");

                // 1. First open: onboarding flow -> NO header owl yet
                var requestedSeqs = new List<string>();
                vm.AvatarSequenceRequested += (_, seq) => requestedSeqs.Add(seq);

                Pump(vm.OpenCommand.ExecuteAsync(null));
                Check(vm.ShowConfirmationFlow && !vm.ShowHeaderOwl,
                    "First open onboarding must NOT show header owl");
                Check(requestedSeqs.LastOrDefault() == "land", "First open must request 'land' entrance");
                vm.OnAvatarSequenceCompleted("land");
                Check(vm.IsConfirmationCardVisible, "Confirmation card must appear after 'land'");

                // 2. Confirm autonomy -> empty hero stage, STILL NO header owl & title sits at X=0!
                Pump(vm.ConfirmFullAutonomyCommand.ExecuteAsync(null));
                Check(vm.ShowChatFlow && vm.ShowHeroEmptyStage && !vm.ShowHeaderOwl,
                    "Empty chat stage before first message must show big hero owl and hide header owl");
                Check(Math.Abs(modalView.HeaderTitleTranslateX) < 0.1 && !modalView.HeaderOwlHostVisible,
                    "Before first message, title must stay at X=0 and header owl host must stay hidden");

                // 3. Send first message with paused gate -> verify loading state & header owl handoff!
                fakeAgent.HoldNextReply();
                var inputBox = modalView.FindControl<TextBox>("GlauxInputBox")
                    ?? throw new InvalidOperationException("GlauxInputBox missing");

                // Verify focusless transparent brush resources on input box
                Check(inputBox.Resources.TryGetValue("TextBoxFocusBackground", out var focusBg)
                      && focusBg is SolidColorBrush fb && fb.Color.A == 0,
                    "GlauxInputBox must override TextBoxFocusBackground to Transparent");
                Check(inputBox.Resources.TryGetValue("TextBoxPointeroverBackground", out var hoverBg)
                      && hoverBg is SolidColorBrush hb && hb.Color.A == 0,
                    "GlauxInputBox must override TextBoxPointeroverBackground to Transparent");

                // Verify Shift+Enter inserts a newline natively and does NOT send
                vm.InputText = "第一行";
                Dispatcher.UIThread.RunJobs();
                inputBox.CaretIndex = inputBox.Text?.Length ?? 0;
                var shiftEnter = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.Shift,
                    Source = inputBox
                };
                inputBox.RaiseEvent(shiftEnter);
                Dispatcher.UIThread.RunJobs();
                Check(!vm.IsSending && (inputBox.Text?.Contains('\n') == true || inputBox.Text?.Contains('\r') == true),
                    $"Shift+Enter must insert a newline without sending (text='{inputBox.Text}')");

                // Verify pure Enter IS intercepted at Tunnel stage and triggers SendCommand
                vm.InputText = "小鸮你好，帮我查下今天的安排";
                var plainEnter = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.None,
                    Source = inputBox
                };
                inputBox.RaiseEvent(plainEnter);
                Dispatcher.UIThread.RunJobs();
                Check(plainEnter.Handled, "Plain Enter must be intercepted at Tunnel stage to send");
                Check(vm.IsSending, "Plain Enter must kick off SendCommand");
                Check(!vm.ShowHeroEmptyStage && vm.ShowMessageList && vm.ShowHeaderOwl,
                    "First message must hide hero owl and reveal HeaderOwl");
                Check(requestedSeqs.Contains("header-entrance") && modalView.IsHeaderTransitionRunning,
                    "First message transition must start 2-stage 'header-entrance' choreography");

                // Stage 1 (~250ms): title sliding right, owl still hidden off left edge
                modalView.AdvanceHeaderTransitionForTest(250.0);
                Check(modalView.HeaderTitleTranslateX is > 10.0 and < 50.0 && !modalView.HeaderOwlHostVisible,
                    $"At 250ms title must be sliding right while owl waits (titleX={modalView.HeaderTitleTranslateX}, owlVisible={modalView.HeaderOwlHostVisible})");

                // Stage 2A (~650ms): title settled at +56px, owl peeking from left edge with curious tilt
                modalView.AdvanceHeaderTransitionForTest(650.0);
                Check(Math.Abs(modalView.HeaderTitleTranslateX - 56.0) < 0.1
                      && modalView.HeaderOwlHostVisible
                      && modalView.HeaderOwlTranslateX < -10.0
                      && modalView.HeaderOwlRotateAngle > 5.0,
                    $"At 650ms owl must peek from left edge (titleX={modalView.HeaderTitleTranslateX}, owlX={modalView.HeaderOwlTranslateX}, rot={modalView.HeaderOwlRotateAngle})");

                // Stage 2C (~1050ms): owl walking/hopping toward vacated spot
                modalView.AdvanceHeaderTransitionForTest(1050.0);
                Check(modalView.HeaderOwlTranslateX is > -26.0 and < 0.0,
                    $"At 1050ms owl must be walking into vacated slot (owlX={modalView.HeaderOwlTranslateX})");

                // Transition finished (~1400ms): owl settled cleanly at X=0 beside shifted title
                modalView.AdvanceHeaderTransitionForTest(1400.0);
                Check(!modalView.IsHeaderTransitionRunning
                      && Math.Abs(modalView.HeaderTitleTranslateX - 56.0) < 0.1
                      && Math.Abs(modalView.HeaderOwlTranslateX) < 0.1
                      && Math.Abs(modalView.HeaderOwlRotateAngle) < 0.1
                      && modalView.HeaderOwlHostVisible,
                    "After transition finishes, title must sit at +56px and owl at 0px upright");

                var activeAssistant = vm.Messages[1];
                Check(activeAssistant.IsProcessing && activeAssistant.ActiveActivityText == "正在思考…",
                    "In-flight assistant message must show inline loading state");

                fakeAgent.EmitToolActivity("search_in_directory");
                Dispatcher.UIThread.RunJobs();
                Check(activeAssistant.IsProcessing
                      && activeAssistant.ActiveActivityText.Contains("正在搜索", StringComparison.Ordinal)
                      && !activeAssistant.ActiveActivityText.Contains("search_in_directory", StringComparison.Ordinal),
                    $"Tool execution must update inline loading activity text in plain language (got: '{activeAssistant.ActiveActivityText}')");

                // Close modal while reply is still running, then release -> must increment unread count!
                vm.Close();
                fakeAgent.ReleaseReply("收到啦，今天一切顺利！");
                WaitUntil(() => !vm.IsSending);
                Check(!activeAssistant.IsProcessing, "Loading indicator must clear after reply completes");
                Check(activeAssistant.Content.Contains("收到啦", StringComparison.Ordinal), "Reply text must render");
                Check(vm.HasUnreadMessages && vm.UnreadMessageCount == 1,
                    "Finishing a reply while modal is closed must mark unread message for corner ribbon");

                // 4. Re-open clears unread count, verify inline "已停止" for both empty-cancel & partial-cancel
                Pump(vm.OpenCommand.ExecuteAsync(null));
                Check(!vm.HasUnreadMessages, "Re-opening Glaux must clear unread count");

                // 4a. Cancel BEFORE any text output -> assistant message stays in place with IsStopped=true, no StatusNotice!
                var countBeforeEmptyCancel = vm.Messages.Count;
                fakeAgent.HoldNextReply();
                vm.InputText = "测试空输出停止";
                var emptyCancelTask = vm.SendCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                vm.StopSendingCommand.Execute(null);
                Pump(emptyCancelTask);
                Check(vm.Messages.Count == countBeforeEmptyCancel + 2,
                    "Cancelling before output must keep the assistant placeholder message in place");
                var emptyStoppedMsg = vm.Messages[^1];
                Check(!emptyStoppedMsg.HasContent && emptyStoppedMsg.IsStopped && !emptyStoppedMsg.IsProcessing
                      && string.IsNullOrEmpty(vm.StatusNotice),
                    "Empty-output cancel must show inline '已停止' at reply position instead of bottom StatusNotice");

                // 4b. Cancel AFTER partial text streamed -> keeps partial text with IsStopped=true underneath at bottom-left!
                fakeAgent.HoldNextReply();
                vm.InputText = "测试半截输出停止";
                var partialCancelTask = vm.SendCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                fakeAgent.EmitTextDelta("我已经查到一半啦，");
                Dispatcher.UIThread.RunJobs();
                vm.StopSendingCommand.Execute(null);
                Pump(partialCancelTask);
                var partialStoppedMsg = vm.Messages[^1];
                Check(partialStoppedMsg.HasContent && partialStoppedMsg.Content.Contains("查到一半", StringComparison.Ordinal)
                      && partialStoppedMsg.IsStopped && !partialStoppedMsg.IsProcessing
                      && string.IsNullOrEmpty(vm.StatusNotice),
                    "Partial-output cancel must keep streamed text with inline '已停止' directly underneath");

                // 5. Verify centered StatusNoticeBanner visual alignment & separation + dismissal
                var noticeBanner = modalView.FindControl<Border>("StatusNoticeBanner")
                    ?? throw new InvalidOperationException("StatusNoticeBanner missing");
                var composerCard = modalView.FindControl<Border>("GlauxComposerCard")
                    ?? throw new InvalidOperationException("GlauxComposerCard missing");
                var attachBtn = modalView.FindControl<Button>("AttachFileGlauxButton")
                    ?? throw new InvalidOperationException("AttachFileGlauxButton missing");
                Check(attachBtn.IsEnabled, "AttachFileGlauxButton must be enabled in confirmed chat flow");

                vm.StatusNotice = "语音转写失败：上游接口超时（示意文案，检查居中与背景隔离效果）";
                Dispatcher.UIThread.RunJobs();
                modalView.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var bannerOrigin = noticeBanner.TranslatePoint(new Point(0, 0), modalView);
                var composerOrigin = composerCard.TranslatePoint(new Point(0, 0), modalView);
                Check(noticeBanner.IsVisible && bannerOrigin.HasValue && composerOrigin.HasValue,
                    "StatusNoticeBanner must become visible with valid layout bounds");
                Check(Math.Abs(bannerOrigin!.Value.X - composerOrigin!.Value.X) < 1.5
                      && Math.Abs(noticeBanner.Bounds.Width - composerCard.Bounds.Width) < 1.5,
                    $"StatusNoticeBanner must align strictly with centered 820px composer column (bannerX={bannerOrigin.Value.X:0.0}, composerX={composerOrigin.Value.X:0.0}, bannerW={noticeBanner.Bounds.Width:0.0}, composerW={composerCard.Bounds.Width:0.0})");
                Check(noticeBanner.BorderThickness.Top > 0 && noticeBanner.Background != null,
                    "StatusNoticeBanner must have distinct background & border separating it from scrolling replies");

                vm.ClearStatusNoticeCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(!vm.HasStatusNotice && !noticeBanner.IsVisible, "Dismissing StatusNotice must hide StatusNoticeBanner");

                // 6. Verify attachment add, remove, attachment-only send & SQLite history reload
                using var sampleBmp = CreateSolidBitmap(64, 64, Color.Parse("#4B7BFF"));
                Pump(vm.AddClipboardBitmapAsync(sampleBmp));
                Check(vm.HasPendingAttachments && vm.PendingAttachments.Count == 1,
                    "AddClipboardBitmapAsync must add image attachment to PendingAttachments");
                var firstStoredPath = vm.PendingAttachments[0].StoredPath;
                Check(File.Exists(firstStoredPath), "Imported clipboard image must exist on disk");

                vm.RemovePendingAttachmentCommand.Execute(vm.PendingAttachments[0]);
                Check(!vm.HasPendingAttachments && !File.Exists(firstStoredPath),
                    "Removing pending attachment must remove from queue and delete stored file");

                // Re-add bitmap + generic file and send attachment-only message (empty InputText!)
                using var sentBmp = CreateSolidBitmap(96, 72, Color.Parse("#2EA07B"));
                Pump(vm.AddClipboardBitmapAsync(sentBmp));
                vm.PendingAttachments.Add(new ChatAttachment
                {
                    Id = "doc-1",
                    Kind = AttachmentKind.Unknown,
                    FileName = "release-notes.md",
                    StoredPath = Path.Combine(root, "release-notes.md"),
                    MimeType = "text/markdown",
                    SizeBytes = 2480
                });
                vm.InputText = string.Empty;
                Pump(vm.SendCommand.ExecuteAsync(null));
                Check(!vm.HasPendingAttachments, "PendingAttachments must clear after send");
                Check(fakeAgent.LastSentAttachments?.Count == 2,
                    $"Agent service must receive both attachments on send (got {fakeAgent.LastSentAttachments?.Count ?? 0})");
                var sentUserMsg = vm.Messages[^2];
                Check(sentUserMsg.IsUser && !sentUserMsg.HasContent && sentUserMsg.HasAttachments && sentUserMsg.Attachments.Count == 2,
                    "Attachment-only user message must carry Attachments with HasContent == false");

                // Reload latest history from SQLite and verify attachments survive persistence
                Pump(vm.LoadLatestHistoryAsync());
                Check(vm.Messages.Any(m => m.IsUser && m.Attachments.Any(a => a.FileName == "release-notes.md")),
                    "Attachments must round-trip cleanly through GlauxThreadStore metadata_json");

                // 7. Verify timeline divider on >=30min gap without adding synthetic messages
                // 用本机时区构造基时刻：分隔线按本地时间渲染，UTC runner 上 +08:00 会被显示成 01:52
                var baseTime = new DateTimeOffset(new DateTime(2026, 12, 29, 9, 0, 0, DateTimeKind.Local));
                using var visImgBmp = CreateSolidBitmap(120, 80, Color.Parse("#3D6FE8"));
                using var pendImgBmp = CreateSolidBitmap(110, 70, Color.Parse("#2B8A6E"));
                vm.Messages.Clear();
                vm.Messages.Add(new GlauxMessageItemViewModel("t1", "user", "第一轮", GlauxTriggerSource.UserChat, baseTime));
                vm.Messages.Add(new GlauxMessageItemViewModel("t2", "assistant", "第一轮回复", GlauxTriggerSource.UserChat, baseTime.AddMinutes(2)));
                vm.Messages.Add(new GlauxMessageItemViewModel("t3", "user", "隔了 50 分钟，顺便发你两份附件看看", GlauxTriggerSource.UserChat, baseTime.AddMinutes(52),
                    [
                        new ChatAttachment { Id = "vis-img", Kind = AttachmentKind.Image, FileName = "dashboard.png", PreviewImage = visImgBmp, SizeBytes = 42_500 },
                        new ChatAttachment { Id = "vis-pdf", Kind = AttachmentKind.Unknown, FileName = "需求评审纪要.pdf", SizeBytes = 186_400 }
                    ]));
                vm.Messages.Add(new GlauxMessageItemViewModel("t4", "assistant",
                    "第二轮回复：我已经看过了截图和纪要，重点都在这里：\n\n1. 页面核心内容严格居中在 820px 主列内；\n2. 底部瞬态提示条采用柔和卡片底色与细边框，和上方滚动的回复流形成自然边界；\n3. 附件支持文件选择、拖拽与剪贴板粘贴，发送后在气泡和历史记录中完整保留。",
                    GlauxTriggerSource.UserChat, baseTime.AddMinutes(53)));
                vm.RefreshTimelineDividers(baseTime.AddHours(2));

                Check(vm.Messages.Count == 4, "Timeline divider must NOT insert synthetic messages");
                Check(!vm.Messages[0].ShowTimeDivider && !vm.Messages[1].ShowTimeDivider, "Short-gap messages must not show divider");
                Check(vm.Messages[2].ShowTimeDivider && vm.Messages[2].TimeDividerText.Contains("09:52", StringComparison.Ordinal),
                    $"50-minute gap must show timeline divider (got '{vm.Messages[2].TimeDividerText}')");
                Check(!vm.Messages[3].ShowTimeDivider, "Immediate reply after divided turn must not duplicate divider");

                // 8. Proactive message arriving while closed lights up unread alert
                vm.Close();
                fakeAgent.EmitProactive("检测到构建失败，已定位原因");
                Dispatcher.UIThread.RunJobs();
                Check(vm.HasUnreadMessages && vm.UnreadMessageCount == 1,
                    "Proactive message while closed must light up unread badge");

                var dumpDir = Environment.GetEnvironmentVariable("ATHENA_GLAUX_DUMP_DIR");
                Pump(vm.OpenCommand.ExecuteAsync(null));
                vm.StatusNotice = "语音转写失败：模拟提示条展示居中对齐与柔和卡片隔离效果。";
                vm.PendingAttachments.Add(new ChatAttachment
                {
                    Id = "pend-1",
                    Kind = AttachmentKind.Image,
                    FileName = "screenshot.png",
                    PreviewImage = pendImgBmp,
                    SizeBytes = 28_120
                });
                vm.PendingAttachments.Add(new ChatAttachment
                {
                    Id = "pend-2",
                    Kind = AttachmentKind.Unknown,
                    FileName = "config.yaml",
                    SizeBytes = 1_536
                });
                Dispatcher.UIThread.RunJobs();
                modalView.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                using var rtb = new RenderTargetBitmap(new PixelSize(1200, 880), new Vector(96, 96));
                rtb.Render(modalView);
                if (!string.IsNullOrWhiteSpace(dumpDir))
                {
                    Directory.CreateDirectory(dumpDir);
                    rtb.Save(Path.Combine(dumpDir, "glaux_modal_full.png"), PngBitmapEncoderOptions.Default);
                }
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

    private static void VerifySessionLaunchLandingHeaderEntranceAndScrollToBottom()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-glaux-launch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TempPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            // Even when LastClosedAtUtc exceeds WakeUpGapMinutes, first open after app launch must play landing -> chat -> header entrance
            cfg.Glaux.LastClosedAtUtc = DateTimeOffset.UtcNow.AddHours(-5);
            var configService = new InMemoryConfigService(cfg);
            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            using var fakeAgent = new FakeAgentService(threadStore);

            // Seed 60 messages (30 turns) with multi-line Markdown so initial page (50) overflows viewport and CanLoadOlderHistory is true
            var seedTime = DateTimeOffset.UtcNow.AddHours(-3);
            for (var i = 0; i < 30; i++)
            {
                Pump(threadStore.AppendMessageAsync(new GlauxMessageRecord(
                    0, string.Empty, "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat,
                    $"第 {i + 1} 轮提问：请帮我核对发布前的改动清单与测试覆盖情况。",
                    null, null, null, null, seedTime.AddMinutes(i * 2), null, false)));
                Pump(threadStore.AppendMessageAsync(new GlauxMessageRecord(
                    0, string.Empty, "assistant", GlauxMessageKind.Assistant, GlauxTriggerSource.UserChat,
                    $"### 第 {i + 1} 轮回复\n\n- 已完成核心模块核查\n- 已确认布局与状态同步细节\n- 最新进度摘要：条目 #{i + 1} 一切正常。",
                    null, null, null, null, seedTime.AddMinutes(i * 2 + 1), null, false)));
            }

            // 1. Fresh app launch with existing conversation history (mirrors MainWindow binding IsVisible="{Binding IsOpen}")
            using (var vm = new GlauxModalViewModel(configService, threadStore, fakeAgent, Log.Logger))
            {
                var modalView = new GlauxModalView { DataContext = vm };
                modalView.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(GlauxModalViewModel.IsOpen)));
                var window = new Window { Content = modalView, Width = 1200, Height = 880 };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    var chatHeroOwl = modalView.FindControl<GlauxAvatarControl>("ChatHeroOwl")
                        ?? throw new InvalidOperationException("ChatHeroOwl missing");
                    var scrollViewer = modalView.FindControl<ScrollViewer>("MessageScrollViewer")
                        ?? throw new InvalidOperationException("MessageScrollViewer missing");

                    var requestedSeqs = new List<string>();
                    vm.AvatarSequenceRequested += (_, seq) => requestedSeqs.Add(seq);

                    // First open since software launch: big Glaux must appear and play 'land' first, hiding message list & header owl
                    Pump(vm.OpenCommand.ExecuteAsync(null));
                    Dispatcher.UIThread.RunJobs();
                    modalView.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Check(vm.IsOpen && vm.IsLaunchLandingAnimating && !vm.IsWakeUpAnimating,
                        "First open after launch must enter IsLaunchLandingAnimating (not wake-up)");
                    Check(vm.ShowHeroEmptyStage && !vm.ShowMessageList && !vm.ShowHeaderOwl,
                        "During launch landing, big hero Glaux must show while message list and header owl stay hidden");
                    Check(requestedSeqs.LastOrDefault() == "hero-land",
                        $"First open after launch must request 'hero-land' (got '{requestedSeqs.LastOrDefault()}')");
                    Check(chatHeroOwl.CurrentAnimationKey == "land" && chatHeroOwl.CurrentMode == GlauxAvatarControl.PlaybackMode.Play,
                        $"ChatHeroOwl must immediately be playing 'land' (got mode={chatHeroOwl.CurrentMode}, key={chatHeroOwl.CurrentAnimationKey})");
                    Check(Math.Abs(modalView.HeaderTitleTranslateX) < 0.1 && !modalView.HeaderOwlHostVisible,
                        "Header title must sit at X=0 and header owl must stay hidden during launch landing");

                    // Pointer tap/release while landing must NOT hijack or abort 'land'
                    using var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
                    var releaseEvt = new PointerReleasedEventArgs(
                        chatHeroOwl, pointer, window, new Point(100, 100), 0,
                        new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                        KeyModifiers.None, MouseButton.Left);
                    chatHeroOwl.RaiseEvent(releaseEvt);
                    Dispatcher.UIThread.RunJobs();
                    Check(chatHeroOwl.CurrentAnimationKey == "land" && chatHeroOwl.CurrentMode == GlauxAvatarControl.PlaybackMode.Play,
                        "Clicking ChatHeroOwl during landing animation must NOT interrupt 'land'");

                    // Advance 'land' sequence to completion -> big Glaux hides, conversation loads at bottom, header owl enters
                    var clock = GlauxAvatarControl.CurrentClockMs;
                    for (var step = 0; step < 45 && chatHeroOwl.CurrentMode == GlauxAvatarControl.PlaybackMode.Play; step++)
                    {
                        clock += 220.0;
                        chatHeroOwl.StepAtForTest(clock);
                    }
                    Check(!vm.IsLaunchLandingAnimating && !vm.ShowHeroEmptyStage && vm.ShowMessageList && vm.ShowHeaderOwl,
                        "Finishing launch landing must hide hero owl, show message list, and show header owl");
                    Check(requestedSeqs.LastOrDefault() == "header-entrance" && modalView.IsHeaderTransitionRunning,
                        "Finishing launch landing with history must trigger 2-stage 'header-entrance' animation");

                    // Verify header owl 2-stage choreography keyframes after launch landing
                    modalView.AdvanceHeaderTransitionForTest(250.0);
                    Check(modalView.HeaderTitleTranslateX is > 10.0 and < 50.0 && !modalView.HeaderOwlHostVisible,
                        "Post-landing header transition stage 1 must slide title right before owl appears");
                    modalView.AdvanceHeaderTransitionForTest(650.0);
                    Check(Math.Abs(modalView.HeaderTitleTranslateX - 56.0) < 0.1 && modalView.HeaderOwlHostVisible && modalView.HeaderOwlTranslateX < -10.0,
                        "Post-landing header transition stage 2A must peek owl from left edge");
                    modalView.AdvanceHeaderTransitionForTest(1400.0);
                    Check(!modalView.IsHeaderTransitionRunning && Math.Abs(modalView.HeaderOwlTranslateX) < 0.1 && modalView.HeaderOwlHostVisible,
                        "Post-landing header transition must settle owl upright at X=0");

                    // Pump layout & async MarkdownRenderer passes; verify viewport is scrolled all the way to the bottom!
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);
                    var maxOffset = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(maxOffset > 200.0, $"Seeded history must overflow viewport (Extent={scrollViewer.Extent.Height:0.0}, Viewport={scrollViewer.Viewport.Height:0.0})");
                    Check(Math.Abs(scrollViewer.Offset.Y - maxOffset) <= 2.0,
                        $"First open after launch must scroll to bottom showing latest messages (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={maxOffset:0.0})");

                    // Simulate delayed post-open Markdown expansion (e.g. cold MarkdownRenderer finishing asynchronously): must stay pinned at new bottom!
                    var prevExtent = scrollViewer.Extent.Height;
                    vm.Messages[^1].Content += "\n\n" + string.Join("\n\n", Enumerable.Range(1, 14).Select(n => $"补充异步渲染段落 {n}：确保视口紧贴最新消息底部。"));
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true, minExtentHeight: prevExtent + 80.0);
                    var expandedMaxOffset = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(scrollViewer.Extent.Height > prevExtent + 50.0, "Simulated async Markdown expansion must grow Extent.Height");
                    Check(Math.Abs(scrollViewer.Offset.Y - expandedMaxOffset) <= 2.0,
                        $"Async content expansion while pinned must keep viewport at bottom (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={expandedMaxOffset:0.0})");

                    // User manually scrolling UP must unpin auto-scroll; further content growth & LoadOlderHistory must NOT yank user back to bottom
                    scrollViewer.Offset = new Vector(0, Math.Max(0, expandedMaxOffset - 420.0));
                    Dispatcher.UIThread.RunJobs();
                    modalView.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var userOffset = scrollViewer.Offset.Y;
                    Check(!modalView.IsPinnedToBottomForTest, "Scrolling upward must release bottom pinning");

                    vm.Messages[^1].Content += "\n\n后台追加内容：不应打断用户向上翻阅历史记录。\n\n再加一行验证高度增长。";
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);
                    Check(Math.Abs(scrollViewer.Offset.Y - userOffset) <= 5.0,
                        $"Content growth while user scrolled up must NOT yank viewport to bottom (expected ~{userOffset:0.0}, got {scrollViewer.Offset.Y:0.0})");

                    Check(vm.CanLoadOlderHistory, "60 seeded messages must enable CanLoadOlderHistory");
                    Pump(vm.LoadOlderHistoryCommand.ExecuteAsync(null));
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);
                    var afterOlderMax = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(!modalView.IsPinnedToBottomForTest && scrollViewer.Offset.Y < afterOlderMax - 100.0,
                        $"Loading older history must NOT yank viewport to bottom (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={afterOlderMax:0.0})");

                    // Second open within the SAME app session: no duplicate launch landing, header owl snaps in place, and viewport re-scrolls to bottom!
                    vm.Close();
                    Dispatcher.UIThread.RunJobs();
                    cfg.Glaux.LastClosedAtUtc = DateTimeOffset.UtcNow;
                    requestedSeqs.Clear();

                    Pump(vm.OpenCommand.ExecuteAsync(null));
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);
                    var reopenMax = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(!vm.IsLaunchLandingAnimating && vm.ShowMessageList && vm.ShowHeaderOwl,
                        "Re-opening Glaux in the same app session must skip launch landing and show messages immediately");
                    Check(!requestedSeqs.Contains("hero-land") && !requestedSeqs.Contains("header-entrance") && !modalView.IsHeaderTransitionRunning,
                        "Re-opening Glaux in the same session must NOT replay hero-land or header-entrance");
                    Check(modalView.HeaderOwlHostVisible && Math.Abs(modalView.HeaderTitleTranslateX - 56.0) < 0.1,
                        "Re-opening Glaux must snap HeaderOwl into its settled position");
                    Check(Math.Abs(scrollViewer.Offset.Y - reopenMax) <= 2.0,
                        $"Re-opening Glaux must scroll to bottom showing latest messages (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={reopenMax:0.0})");
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            // 2. Sending a message mid-landing must cleanly cancel landing, trigger header-entrance, and scroll to bottom
            using (var vm = new GlauxModalViewModel(configService, threadStore, fakeAgent, Log.Logger))
            {
                var modalView = new GlauxModalView { DataContext = vm };
                modalView.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(GlauxModalViewModel.IsOpen)));
                var window = new Window { Content = modalView, Width = 1200, Height = 880 };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    var scrollViewer = modalView.FindControl<ScrollViewer>("MessageScrollViewer")
                        ?? throw new InvalidOperationException("MessageScrollViewer missing");

                    Pump(vm.OpenCommand.ExecuteAsync(null));
                    Check(vm.IsLaunchLandingAnimating && !vm.ShowHeaderOwl, "Mid-landing send test must start in landing state");

                    vm.InputText = "落地中途直接发消息";
                    Pump(vm.SendCommand.ExecuteAsync(null));
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);

                    Check(!vm.IsLaunchLandingAnimating && vm.ShowMessageList && vm.ShowHeaderOwl,
                        "Sending mid-landing must cancel landing and show messages + header owl");
                    Check(modalView.IsHeaderTransitionRunning,
                        "Sending mid-landing must smoothly animate header owl entrance instead of snapping");
                    var maxOff = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(Math.Abs(scrollViewer.Offset.Y - maxOff) <= 2.0,
                        $"Sending mid-landing must scroll to bottom (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={maxOff:0.0})");
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            // 3. ReducedMotion=true on fresh app launch must complete landing synchronously, reveal chat scrolled to bottom, and settle header owl
            using (var vm = new GlauxModalViewModel(configService, threadStore, fakeAgent, Log.Logger))
            {
                var modalView = new GlauxModalView { DataContext = vm };
                modalView.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(GlauxModalViewModel.IsOpen)));
                var window = new Window { Content = modalView, Width = 1200, Height = 880 };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    var chatHeroOwl = modalView.FindControl<GlauxAvatarControl>("ChatHeroOwl")!;
                    var headerOwl = modalView.FindControl<GlauxAvatarControl>("HeaderOwl")!;
                    var scrollViewer = modalView.FindControl<ScrollViewer>("MessageScrollViewer")!;
                    chatHeroOwl.ReducedMotion = true;
                    headerOwl.ReducedMotion = true;

                    Pump(vm.OpenCommand.ExecuteAsync(null));
                    PumpLayoutAndMarkdown(modalView, scrollViewer, requireOverflow: true);

                    Check(!vm.IsLaunchLandingAnimating && vm.ShowMessageList && vm.ShowHeaderOwl,
                        "ReducedMotion launch must finish landing synchronously and show conversation");
                    Check(!modalView.IsHeaderTransitionRunning && modalView.HeaderOwlHostVisible && Math.Abs(modalView.HeaderTitleTranslateX - 56.0) < 0.1,
                        "ReducedMotion launch must snap HeaderOwl into final position");
                    var maxOff = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    Check(Math.Abs(scrollViewer.Offset.Y - maxOff) <= 2.0,
                        $"ReducedMotion launch must scroll to bottom (OffsetY={scrollViewer.Offset.Y:0.0}, MaxOffset={maxOff:0.0})");
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            // 4. Fresh app launch with 0 messages must play landing and remain on hero empty stage without header owl
            var emptyRoot = Path.Combine(Path.GetTempPath(), $"athena-glaux-launch-empty-{Guid.NewGuid():N}");
            Directory.CreateDirectory(emptyRoot);
            try
            {
                var emptyPaths = new TempPathService(emptyRoot);
                using var emptyDb = new GlauxDatabase(emptyPaths, Log.Logger);
                var emptyStore = new GlauxThreadStore(emptyDb);
                using var emptyAgent = new FakeAgentService(emptyStore);
                using var vm = new GlauxModalViewModel(configService, emptyStore, emptyAgent, Log.Logger);
                var modalView = new GlauxModalView { DataContext = vm };
                modalView.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(GlauxModalViewModel.IsOpen)));
                var window = new Window { Content = modalView, Width = 1200, Height = 880 };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    var chatHeroOwl = modalView.FindControl<GlauxAvatarControl>("ChatHeroOwl")!;

                    Pump(vm.OpenCommand.ExecuteAsync(null));
                    Check(vm.IsLaunchLandingAnimating && vm.ShowHeroEmptyStage && !vm.ShowHeaderOwl,
                        "Empty-history launch must play hero landing");

                    var clock = GlauxAvatarControl.CurrentClockMs;
                    for (var step = 0; step < 45 && chatHeroOwl.CurrentMode == GlauxAvatarControl.PlaybackMode.Play; step++)
                    {
                        clock += 220.0;
                        chatHeroOwl.StepAtForTest(clock);
                    }
                    Check(!vm.IsLaunchLandingAnimating && vm.ShowHeroEmptyStage && !vm.ShowMessageList && !vm.ShowHeaderOwl,
                        "Empty-history launch must stay on hero stage without header owl after landing finishes");
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                try { Directory.Delete(emptyRoot, recursive: true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void PumpLayoutAndMarkdown(
        GlauxModalView modalView,
        ScrollViewer scrollViewer,
        bool requireOverflow,
        double minExtentHeight = 0.0,
        int timeoutMs = 4000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double lastExtent = -1;
        var stablePasses = 0;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            modalView.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var extent = scrollViewer.Extent.Height;
            var viewport = scrollViewer.Viewport.Height;
            var ready = viewport > 0
                        && extent >= minExtentHeight
                        && (!requireOverflow || extent > viewport + 50.0);
            if (ready && Math.Abs(extent - lastExtent) < 0.5)
            {
                stablePasses++;
                if (stablePasses >= 3) return;
            }
            else
            {
                stablePasses = 0;
            }
            lastExtent = extent;
            Thread.Sleep(15);
        }
    }

    private static void VerifyGlauxDispatchedSessionShowsGlauxBubbleAndPersistsRole()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-glaux-dispatch-bubble-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TempPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            var configService = new InMemoryConfigService(cfg);
            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            using var archiveStore = new ConversationArchiveStore(paths, Log.Logger);
            var fakeChat = new PlainReplyChatService();
            var fakeOrchestrator = new FakeOrchestrator();
            using var fakeAgent = new FakeAgentService(threadStore);
            using var glauxVm = new GlauxModalViewModel(configService, threadStore, fakeAgent, Log.Logger);

            using var mainVm = new MainWindowViewModel(
                chatService: fakeChat,
                configService: configService,
                promptService: new HeadlessPromptService(),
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
                glauxOrchestrator: fakeOrchestrator,
                conversationStore: archiveStore);

            const string initialInstruction = "请整理本周项目风险并列出待跟进事项。";
            var createTask = mainVm.CreateAndRunSessionAsync(
                new GlauxSessionDispatchSpec(AppMode.Peripatos, null, "周度风险整理", initialInstruction),
                waitForCompletion: true,
                glauxOperationNote: "Glaux 发起整理");
            Pump(createTask);
            var outcome = createTask.GetAwaiter().GetResult();
            Check(outcome.Succeeded, $"CreateAndRunSessionAsync must succeed (error={outcome.Error})");

            var session = mainVm.ConversationGroups.SelectMany(g => g.Conversations).FirstOrDefault(c => c.HistoryId == outcome.HistoryId)
                ?? throw new InvalidOperationException("Dispatched session missing from conversation tree");
            var visibleMessages = session.Chat.Messages.Where(m => m.IsBubbleVisible).ToList();
            Check(visibleMessages.Count == 2,
                $"Glaux-launched session must have 2 visible bubbles (Glaux sender + Athena reply), got {visibleMessages.Count}");

            var glauxMsg = visibleMessages[0];
            var athenaMsg = visibleMessages[1];
            Check(glauxMsg.Role == "user" && !glauxMsg.IsHidden && glauxMsg.IsGlauxSender,
                "First bubble in Glaux-launched session must be visible user-side message marked IsGlauxSender");
            Check(glauxMsg.Content == initialInstruction && glauxMsg.DisplayRoleKind == "glaux",
                $"Glaux bubble must carry exact instruction and DisplayRoleKind='glaux' (got '{glauxMsg.DisplayRoleKind}', '{glauxMsg.Content}')");
            Check(athenaMsg.Role == "assistant" && !athenaMsg.IsGlauxSender && athenaMsg.Content.Contains(PlainReplyChatService.Reply, StringComparison.Ordinal),
                "Second bubble must be Athena's assistant reply");

            var converter = new RoleToTitleConverter();
            Check(string.Equals(converter.Convert(glauxMsg.DisplayRoleKind, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)?.ToString(), "Glaux", StringComparison.Ordinal),
                "RoleToTitleConverter must render 'glaux' role kind as 'Glaux'");
            Check(!string.Equals(converter.Convert("user", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)?.ToString(), "Glaux", StringComparison.Ordinal),
                "RoleToTitleConverter must keep normal 'user' distinct from 'Glaux'");

            // Render MainConversationView and verify the actual UI tree shows both "Glaux" sender title and Athena reply
            var convView = new MainConversationView { DataContext = session.Chat };
            var window = new Window { Content = convView, Width = 1000, Height = 760 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                convView.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var roleTitleTexts = convView.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(tb => tb.Classes.Contains("role-title") && tb.IsEffectivelyVisible)
                    .Select(tb => tb.Text)
                    .ToList();
                Check(roleTitleTexts.Contains("Glaux", StringComparer.Ordinal),
                    $"MainConversationView must render a visible 'Glaux' role-title bubble header (found: [{string.Join(", ", roleTitleTexts)}])");
                Check(roleTitleTexts.Count >= 2,
                    $"MainConversationView must render both Glaux and Athena bubble headers (found: [{string.Join(", ", roleTitleTexts)}])");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }

            // Continue session via Glaux -> second visible Glaux sender bubble appears
            const string followUpInstruction = "再补一条下周一的检查项。";
            var contTask = mainVm.ContinueSessionAsync(outcome.HistoryId, followUpInstruction, waitForCompletion: true, "Glaux 续跑");
            Pump(contTask);
            var contOutcome = contTask.GetAwaiter().GetResult();
            Check(contOutcome.Succeeded, $"ContinueSessionAsync must succeed (error={contOutcome.Error})");
            Check(session.Chat.Messages.Count(m => m.IsGlauxSender && m.IsBubbleVisible) == 2,
                "Continuing session via Glaux must add a second visible Glaux sender bubble");

            // Archive persistence round-trip: reload from SQLite and verify Glaux sender role survives without touching ChatMessage JSON fields
            var persisted = PumpResult(archiveStore.LoadConversationAsync(outcome.HistoryId))
                ?? throw new InvalidOperationException("Persisted Glaux session missing in ConversationArchiveStore");
            Check(persisted.GlauxMetadata?.DispatchedMessageIds?.Count == 2,
                $"GlauxMetadata.DispatchedMessageIds must persist both Glaux messages (got {persisted.GlauxMetadata?.DispatchedMessageIds?.Count ?? 0})");

            using var restoredChat = new MainConversationViewModel(fakeChat, configService, new HeadlessPromptService(), null, null, null);
            restoredChat.RestorePersistedConversation(persisted);
            var restoredGlauxMsgs = restoredChat.Messages.Where(m => m.IsGlauxSender).ToList();
            Check(restoredGlauxMsgs.Count == 2 && restoredGlauxMsgs[0].Content == initialInstruction && restoredGlauxMsgs[1].Content == followUpInstruction,
                "Restoring archived Glaux session must hydrate IsGlauxSender on all Glaux-sent bubbles");

            // Forking a Glaux session must preserve DispatchedMessageIds for surviving messages
            var forkSnapTask = restoredChat.CaptureForkSnapshotAsync(
                Guid.NewGuid().ToString(),
                Guid.NewGuid().ToString("N"),
                outcome.HistoryId,
                "周度风险整理 · 分支",
                DateTime.Now,
                isPinned: false,
                workspaceId: null,
                forkPointMessage: restoredGlauxMsgs[1]);
            Pump(forkSnapTask);
            var (forkSnap, _) = forkSnapTask.GetAwaiter().GetResult();
            Check(forkSnap.GlauxMetadata?.DispatchedMessageIds?.SequenceEqual([restoredGlauxMsgs[0].Id]) == true,
                "Forking before the second Glaux message must keep only the surviving first Glaux message ID in GlauxMetadata");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static T PumpResult<T>(Task<T> task, int timeoutMs = 15000)
    {
        Pump(task, timeoutMs);
        return task.GetAwaiter().GetResult();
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
            var fakeOrchestrator = new FakeOrchestrator();
            using var fakeAgent = new FakeAgentService(threadStore);

            using var glauxVm = new GlauxModalViewModel(configService, threadStore, fakeAgent, Log.Logger);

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

    private static double Luminance(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private static Bitmap CreateSolidBitmap(int width, int height, Color color)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.FillRectangle(new SolidColorBrush(color), new Rect(0, 0, width, height));
        }
        return rtb;
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"GlauxHeadlessTests timed out after {timeoutMs}ms");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Pump(Task task, int timeoutMs = 15000)
    {
        WaitUntil(() => task.IsCompleted, timeoutMs);
        task.GetAwaiter().GetResult();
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
        private TaskCompletionSource<string>? _pendingReply;
        private Action<GlauxAgentStreamEvent>? _activeCallback;

        public IReadOnlyList<ChatAttachment>? LastSentAttachments { get; private set; }
        public bool IsBusy => _pendingReply != null;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

        public void PublishProactiveMessage(GlauxMessageRecord message)
            => ProactiveMessageArrived?.Invoke(this, message);

        public void HoldNextReply() => _pendingReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EmitToolActivity(string toolName)
            => _activeCallback?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolStarting, ToolName: toolName));

        public void EmitTextDelta(string text)
            => _activeCallback?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.TextDelta, Text: text));

        public void ReleaseReply(string text)
        {
            var tcs = _pendingReply;
            _pendingReply = null;
            tcs?.TrySetResult(text);
        }

        public async Task<GlauxAgentTurnResult> SendUserMessageAsync(
            string userText,
            Action<GlauxAgentStreamEvent>? onEvent = null,
            IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            _activeCallback = onEvent;
            LastSentAttachments = attachments?.ToList();
            var metadataJson = GlauxMessageMetadata.SerializeAttachments(attachments);
            await store.AppendMessageAsync(new GlauxMessageRecord(0, "", "user", GlauxMessageKind.User, GlauxTriggerSource.UserChat, userText, null, null, null, metadataJson, DateTimeOffset.UtcNow, null, false), cancellationToken);
            string reply;
            try
            {
                reply = _pendingReply != null ? await _pendingReply.Task : "收到，正在处理。";
            }
            catch (OperationCanceledException)
            {
                _activeCallback = null;
                return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: true, Error: null);
            }
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.TextDelta, Text: reply));
            var rec = await store.AppendMessageAsync(new GlauxMessageRecord(0, "", "assistant", GlauxMessageKind.Assistant, GlauxTriggerSource.UserChat, reply, null, null, null, null, DateTimeOffset.UtcNow, null, false), cancellationToken);
            _activeCallback = null;
            return new GlauxAgentTurnResult(true, reply, rec, 120, 40, 0, false, null);
        }

        public void CancelCurrentUserTurn()
        {
            var tcs = _pendingReply;
            _pendingReply = null;
            tcs?.TrySetCanceled();
        }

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

    private sealed class FakeOrchestrator : IGlauxSessionOrchestrator
    {
        public bool IsHostReady => true;
        public event EventHandler<GlauxDispatchedSessionProgress>? DispatchProgressChanged { add { } remove { } }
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

        public Task<(bool Succeeded, string Message)> DeleteSessionAsync(string historyId, string reason, CancellationToken cancellationToken = default)
            => Task.FromResult((true, "ok"));

        public Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(string name, string directoryPath, CancellationToken cancellationToken = default)
            => Task.FromResult((true, (WorkspaceProfile?)null, "ok"));

        public Task<(bool Succeeded, string Message)> DeleteWorkspaceAsync(string workspaceId, string reason, CancellationToken cancellationToken = default)
            => Task.FromResult((true, "ok"));

        public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>(Array.Empty<GlauxLiveSessionSummary>());

        public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
