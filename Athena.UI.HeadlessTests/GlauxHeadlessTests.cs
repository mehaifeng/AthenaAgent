using Athena.UI.Controls;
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
using Serilog;

internal static class GlauxHeadlessTests
{
    public static void Run()
    {
        VerifyPackedAssetsThemeRenderingAndDizzyGesture();
        VerifyCornerEntrySizingOpaqueHoverFadeOutAndUnreadColors();
        VerifyModalRedesignHeaderOwlTimelineLoadingAndTunnelEnter();
        VerifyMainWindowOverlaySuppression();
        Console.WriteLine("[PASS] Glaux UI & controls: 512px smooth RGB-opaque sprites, 9 palettes x light/dark Skia rendering, orbit dizzy gesture & animation, 56x56 opaque corner button + ribbon fade-out + Default/chromatic unread colors, larger sidebar-free modal, header owl entrance handoff, timeline dividers, inline loading, focusless Tunnel Enter/Shift+Enter, MainWindow overlay suppression");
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
                Check(activeAssistant.IsProcessing && activeAssistant.ActiveActivityText.Contains("search_in_directory", StringComparison.Ordinal),
                    "Tool execution must update inline loading activity text");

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
                var baseTime = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.FromHours(8));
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
