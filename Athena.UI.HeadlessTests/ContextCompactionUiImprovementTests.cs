using System.Runtime.CompilerServices;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class ContextCompactionUiImprovementTests
{
    public static void Run()
    {
        VerifyRawContextExpandPreservesViewportAndShowsBodyBelowHeader();
        VerifyRawContextDisplaysApiTokenCountsAndLocalizedTitle();
        VerifyBoundaryFullWidthAndBorderlessTextButtonsMatchLeftFontSize();
        VerifyManualCompactNeutralProgressSleekCancelAndNoDuplication();
        VerifyInspectorOverviewSummaryFormattingAndUsageThresholds();
        VerifyInFlightAutoCompactionRebasesAcrossSteer();
        Console.WriteLine("[PASS] compaction-ui: RAW Context expand scroll lock, full-width divider & borderless text buttons, neutral manual progress & compact cancel, formatted summary/overview, threshold usage colors, and steer-rebase");
    }

    private static void VerifyRawContextExpandPreservesViewportAndShowsBodyBelowHeader()
    {
        var cfg = CreateTestConfig();
        using var chat = new MainConversationViewModel(
            new HeadlessChatService(),
            new HeadlessConfigService(cfg),
            null,
            null,
            new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 },
            new HeadlessLocalizationService(),
            contextPolicyProvider: new CompactionUiPolicyProvider(cfg));

        chat.SelectedContextInspectorTab = 3;
        chat.IsContextInspectorOpen = true;
        for (var i = 0; i < 30; i++)
        {
            var entry = new RawContextEntry
            {
                Role = i == 0 ? "system" : (i % 2 == 1 ? "user" : "assistant"),
                Header = $"[{i}] {(i == 0 ? "system" : (i % 2 == 1 ? "user" : "assistant"))}",
                FullText = $"ENTRY_{i:D2}_START\n" + string.Join("\n", Enumerable.Range(1, 220).Select(line => $"Entry {i:D2} payload line {line:D3}: " + new string('R', 60)))
            };
            entry.InitializePreview();
            chat.RawContextEntries.Add(entry);
        }

        using var host = ShowWindow(chat, 1120, 820);
        PumpLayout(host.Window);

        var scrollViewer = host.Window.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(sv => sv.Name == "RawContextScrollViewer")
            ?? throw new InvalidOperationException("RAW Context must use RawContextScrollViewer + ItemsControl instead of virtualized ListBox.");

        if (host.Window.GetVisualDescendants().OfType<ListBox>()
            .Any(lb => ReferenceEquals(lb.ItemsSource, chat.RawContextEntries)))
            throw new InvalidOperationException("RAW Context must not bind RawContextEntries to a virtualized ListBox.");

        // Scroll to middle so entry #15 sits inside the viewport.
        var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(0, Math.Min(maxY, 260));
        PumpLayout(host.Window);

        var targetToggle = scrollViewer.GetVisualDescendants().OfType<ToggleButton>()
            .FirstOrDefault(tb => tb.DataContext is RawContextEntry e && e.Header.StartsWith("[15]", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Could not find entry [15] ToggleButton in RAW Context.");

        var beforePt = targetToggle.TranslatePoint(default, scrollViewer)
                       ?? throw new InvalidOperationException("Could not measure entry [15] header before expand.");
        var beforeOffsetY = scrollViewer.Offset.Y;

        targetToggle.IsChecked = true;
        targetToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, targetToggle));
        PumpLayout(host.Window);

        var afterPt = targetToggle.TranslatePoint(default, scrollViewer)
                      ?? throw new InvalidOperationException("Could not measure entry [15] header after expand.");
        var afterOffsetY = scrollViewer.Offset.Y;

        if (afterOffsetY < beforeOffsetY - 1.0)
            throw new InvalidOperationException($"Expanding RAW entry scrolled viewport upward: Offset.Y {beforeOffsetY:F1} -> {afterOffsetY:F1}.");
        if (Math.Abs(afterPt.Y - beforePt.Y) > 1.5)
            throw new InvalidOperationException($"Expanding RAW entry drifted clicked header Y: {beforePt.Y:F1} -> {afterPt.Y:F1}.");

        var entryContainer = targetToggle.Parent as StackPanel
                             ?? throw new InvalidOperationException("RAW entry ToggleButton parent should be StackPanel.");
        var expandedText = entryContainer.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault()
                           ?? throw new InvalidOperationException("Expanding RAW entry did not realize SelectableTextBlock.");
        var bodyPt = expandedText.TranslatePoint(default, scrollViewer)
                     ?? throw new InvalidOperationException("Could not measure expanded SelectableTextBlock position.");
        if (bodyPt.Y < afterPt.Y || bodyPt.Y >= scrollViewer.Viewport.Height)
            throw new InvalidOperationException($"Expanded RAW entry body is not visible directly below header: headerY={afterPt.Y:F1}, bodyY={bodyPt.Y:F1}, viewportH={scrollViewer.Viewport.Height:F1}.");
    }

    private static void VerifyRawContextDisplaysApiTokenCountsAndLocalizedTitle()
    {
        var localization = (Athena.UI.App.Services?.GetService(typeof(ILocalizationService)) as ILocalizationService)
                           ?? new LocalizationService();
        var previousLanguage = localization.CurrentLanguage;
        localization.SwitchLanguage("zh-CN");
        try
        {
            var cfg = CreateTestConfig();
            using var chat = new MainConversationViewModel(
                new HeadlessChatService(),
                new HeadlessConfigService(cfg),
                null,
                null,
                new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 },
                localization,
                contextPolicyProvider: new CompactionUiPolicyProvider(cfg));

            chat.SelectedContextInspectorTab = 3;
            chat.IsContextInspectorOpen = true;

            var sysEntry = new RawContextEntry { Role = "system", Header = "[0] system", FullText = "sys" };
            sysEntry.InitializePreview();
            var userEntry = new RawContextEntry
            {
                Role = "user",
                Header = "[1] user",
                ReportedTokens = 12_500,
                TokenUsageText = "输入累计 12,500 tokens",
                TokenUsageTooltip = "API 返回截至本条消息的请求总输入 12,500 tokens",
                FullText = "hello"
            };
            userEntry.InitializePreview();
            var assistantEntry = new RawContextEntry
            {
                Role = "assistant",
                Header = "[2] assistant",
                ReportedTokens = 320,
                TokenUsageText = "输出 320 tokens",
                TokenUsageTooltip = "API 返回本条助手回复输出 320 tokens",
                FullText = "world"
            };
            assistantEntry.InitializePreview();
            var unmeasuredEntry = new RawContextEntry { Role = "user", Header = "[3] user", FullText = "pending" };
            unmeasuredEntry.InitializePreview();

            chat.RawContextEntries.Add(sysEntry);
            chat.RawContextEntries.Add(userEntry);
            chat.RawContextEntries.Add(assistantEntry);
            chat.RawContextEntries.Add(unmeasuredEntry);

            using var host = ShowWindow(chat, 1120, 820);
            PumpLayout(host.Window);

            var rawTab = host.Window.GetVisualDescendants().OfType<TabItem>()
                .FirstOrDefault(tab => string.Equals(tab.Header?.ToString(), "原始上下文", StringComparison.Ordinal))
                ?? throw new InvalidOperationException("Context inspector raw tab must be localized to '原始上下文' in zh-CN.");

            var visibleTokenBadges = host.Window.GetVisualDescendants().OfType<TextBlock>()
                .Where(tb => tb.Classes.Contains("raw-token-usage") && tb.IsEffectivelyVisible)
                .Select(tb => tb.Text)
                .ToList();
            if (visibleTokenBadges.Count != 2
                || !visibleTokenBadges.Contains("输入累计 12,500 tokens")
                || !visibleTokenBadges.Contains("输出 320 tokens"))
            {
                throw new InvalidOperationException(
                    $"Raw context must display API token counts only on entries with reported tokens (found: [{string.Join(", ", visibleTokenBadges)}]).");
            }

            localization.SwitchLanguage("en-US");
            PumpLayout(host.Window);
            if (!string.Equals(rawTab.Header?.ToString(), "Raw context", StringComparison.Ordinal))
                throw new InvalidOperationException($"Context inspector raw tab must switch to 'Raw context' in en-US (got '{rawTab.Header}').");
        }
        finally
        {
            localization.SwitchLanguage(previousLanguage);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void VerifyBoundaryFullWidthAndBorderlessTextButtonsMatchLeftFontSize()
    {
        var cfg = CreateTestConfig();
        var tokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
        tokens.TryApplyUsage(new TokenUsageSnapshot(120_000, 0, 2_000, 122_000, "req-b", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));

        using var chat = new MainConversationViewModel(
            new HeadlessChatService(),
            new HeadlessConfigService(cfg),
            null,
            null,
            tokens,
            new HeadlessLocalizationService(),
            contextPolicyProvider: new CompactionUiPolicyProvider(cfg),
            compressionPlanner: new CompressionPlanner(),
            compressionCandidateGenerator: new FixedTestCandidateGenerator("Summary body prose.\n\n[recent_files]\nfile: /repo/a.cs"),
            compressionValidator: new CompressionValidator());

        var store = new HeadlessConversationStore();
        using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "Boundary" };
        chat.Messages.Add(new ChatMessage { Id = "u1", Role = "user", Content = "Long context " + new string('L', 3_000), Timestamp = DateTime.Now.AddMinutes(-5) });
        chat.Messages.Add(new ChatMessage { Id = "a1-tool", Role = "assistant", ToolCallsJson = "[{\"id\":\"c1\",\"functionName\":\"read_system_file\",\"arguments\":\"{\\\"path\\\":\\\"/repo/a.cs\\\"}\"}]", IsHidden = true });
        chat.Messages.Add(new ChatMessage { Id = "t1", Role = "tool", ToolCallId = "c1", Content = "file contents" });
        chat.Messages.Add(new ChatMessage { Id = "a1", Role = "assistant", Content = "Done checking.", Timestamp = DateTime.Now.AddMinutes(-4) });
        chat.Messages.Add(new ChatMessage { Id = "u2", Role = "user", Content = "继续", Timestamp = DateTime.Now.AddMinutes(-1) });

        var compact = chat.CompactNowCommand.ExecuteAsync(null);
        PumpUntil(() => compact.IsCompleted, 5000, "Boundary test compaction did not finish.");
        compact.GetAwaiter().GetResult();

        if (!chat.CompressionBoundaryText.Contains("3", StringComparison.Ordinal)
            || !chat.CompressionBoundaryText.Contains("1", StringComparison.Ordinal))
            throw new InvalidOperationException($"Boundary text should reflect 3 visible messages and 1 tool call, saw '{chat.CompressionBoundaryText}'.");

        using var host = ShowWindow(chat, 1120, 820);
        PumpLayout(host.Window);

        var boundaryHost = host.Window.GetVisualDescendants().OfType<ContentControl>()
            .FirstOrDefault(cc => cc.Name == "CompressionBoundaryHost" && cc.IsEffectivelyVisible)
            ?? throw new InvalidOperationException("CompressionBoundaryHost was not visible.");
        var sv = host.Window.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.Name == "ChatScrollViewer");
        var topLeft = boundaryHost.TranslatePoint(default, sv)!.Value;
        var ratio = boundaryHost.Bounds.Width / sv.Viewport.Width;
        if (ratio < 0.80 || topLeft.X > sv.Viewport.Width * 0.15)
            throw new InvalidOperationException($"Short-user compression boundary must span full width cleanly: width={boundaryHost.Bounds.Width:F1}/{sv.Viewport.Width:F1} ({ratio:P1}), left={topLeft.X:F1}.");

        var leftText = boundaryHost.GetVisualDescendants().OfType<TextBlock>()
            .First(tb => tb.Text == chat.CompressionBoundaryText);
        var inspectorBtn = boundaryHost.GetVisualDescendants().OfType<Button>()
            .First(b => b.Name == "BoundaryInspectorButton");
        var undoBtn = boundaryHost.GetVisualDescendants().OfType<Button>()
            .First(b => b.Name == "BoundaryUndoButton");

        foreach (var btn in new[] { inspectorBtn, undoBtn })
        {
            if (btn.BorderThickness != new Thickness(0))
                throw new InvalidOperationException($"Boundary button '{btn.Name}' must be borderless, saw BorderThickness={btn.BorderThickness}.");
            if (Math.Abs(btn.FontSize - leftText.FontSize) > 0.1)
                throw new InvalidOperationException($"Boundary button '{btn.Name}' FontSize ({btn.FontSize}) must match left text FontSize ({leftText.FontSize}).");
            if (btn.Bounds.Height > 24.0)
                throw new InvalidOperationException($"Boundary button '{btn.Name}' should be compact text-button height (<= 24px), saw {btn.Bounds.Height:F1}px.");
        }
    }

    private static void VerifyManualCompactNeutralProgressSleekCancelAndNoDuplication()
    {
        var cfg = CreateTestConfig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var chat = new MainConversationViewModel(
            new HeadlessChatService(),
            new HeadlessConfigService(cfg),
            null,
            null,
            new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 },
            new HeadlessLocalizationService(),
            contextPolicyProvider: new CompactionUiPolicyProvider(cfg),
            compressionPlanner: new CompressionPlanner(),
            compressionCandidateGenerator: new GatedTestCandidateGenerator(gate, "summary"),
            compressionValidator: new CompressionValidator());

        var store = new HeadlessConversationStore();
        using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "ManualProgress" };
        chat.Messages.Add(new ChatMessage { Id = "m-u1", Role = "user", Content = new string('M', 3_000), Timestamp = DateTime.Now });
        chat.Messages.Add(new ChatMessage { Id = "m-a1", Role = "assistant", Content = "reply", Timestamp = DateTime.Now });

        using var host = ShowWindow(chat, 1120, 820);
        PumpLayout(host.Window);

        var running = chat.CompactNowCommand.ExecuteAsync(null);
        PumpUntil(() => chat.IsCompactionRunning && chat.ShowComposerCompactionProgress, 5000, "Manual compaction progress never showed.");
        PumpLayout(host.Window);

        if (!string.IsNullOrEmpty(chat.CompressionStatusMessage) || chat.ShowComposerCompressionWarning)
            throw new InvalidOperationException($"Normal manual compaction must NOT populate orange warning channel; status='{chat.CompressionStatusMessage}'.");

        var progressBanner = host.Window.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "ManualCompactionProgressBanner" && b.IsEffectivelyVisible)
            ?? throw new InvalidOperationException("Neutral ManualCompactionProgressBanner was not visible.");
        var cancelBtn = host.Window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Name == "ComposerCancelCompactionButton" && b.IsEffectivelyVisible)
            ?? throw new InvalidOperationException("ComposerCancelCompactionButton was not visible during manual compaction.");

        if (cancelBtn.Bounds.Height > 24.0)
            throw new InvalidOperationException($"Cancel button height must stay compact (<= 24px), saw {cancelBtn.Bounds.Height:F1}px.");
        if (progressBanner.Bounds.Height > 34.0)
            throw new InvalidOperationException($"Manual compaction banner must not be stretched tall (<= 34px), saw {progressBanner.Bounds.Height:F1}px.");

        chat.SelectedContextInspectorTab = 2;
        chat.IsContextInspectorOpen = true;
        PumpLayout(host.Window);
        if (chat.ShowComposerCompactionProgress)
            throw new InvalidOperationException("Opening Inspector Tab 2 must hide the external composer progress banner.");

        chat.CancelCompactionCommand.Execute(null);
        gate.TrySetResult();
        PumpUntil(() => running.IsCompleted, 5000, "Cancelled manual compaction did not complete.");
        running.GetAwaiter().GetResult();
        if (chat.IsCompactionRunning || !chat.HasCompressionStatusMessage)
            throw new InvalidOperationException("Cancelled compaction must stop running and report cancellation in CompressionStatusMessage.");
    }

    private static void VerifyInspectorOverviewSummaryFormattingAndUsageThresholds()
    {
        var cfg = CreateTestConfig();
        var tokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
        tokens.TryApplyUsage(new TokenUsageSnapshot(50_000, 0, 1_000, 51_000, "u1", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));

        var sha64 = new string('a', 64);
        var summaryWithAppendix =
            "## Summary\n\nKeep port `15432`.\n\n" +
            "[hard_facts]\nattachment_id: att-99\nattachment_path: /tmp/spec.pdf\n\n" +
            "[recent_files]\nfile: /repo/Program.cs\n\n" +
            "[latest_user_requests]\n[user_request chars=17]\nFix timezone bug.";

        using var chat = new MainConversationViewModel(
            new HeadlessChatService(),
            new HeadlessConfigService(cfg),
            null,
            null,
            tokens,
            new HeadlessLocalizationService(),
            contextPolicyProvider: new CompactionUiPolicyProvider(cfg),
            compressionPlanner: new CompressionPlanner(),
            compressionCandidateGenerator: new FixedTestCandidateGenerator(summaryWithAppendix, sha64, 1_450),
            compressionValidator: new CompressionValidator());

        var store = new HeadlessConversationStore();
        using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "Inspector" };
        chat.Messages.Add(new ChatMessage { Id = "i-u1", Role = "user", Content = "Fix timezone bug.\n" + new string('Z', 3_000), Timestamp = DateTime.Now });
        chat.Messages.Add(new ChatMessage { Id = "i-a1", Role = "assistant", Content = "Done.", Timestamp = DateTime.Now });

        var compact = chat.CompactNowCommand.ExecuteAsync(null);
        PumpUntil(() => compact.IsCompleted, 5000, "Inspector compaction did not finish.");
        compact.GetAwaiter().GetResult();

        if (!chat.ContextInspectorModelText.Contains("TencentTokenHub", StringComparison.Ordinal)
            || chat.ContextInspectorModelText.Contains(cfg.AiModels.MainConversation.ProviderId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Overview model must show DisplayName instead of GUID, saw '{chat.ContextInspectorModelText}'.");

        if (chat.CompressionSummaryDetails.Contains("→ 0", StringComparison.Ordinal))
            throw new InvalidOperationException($"Pending summary details must not show '→ 0', saw '{chat.CompressionSummaryDetails}'.");
        if (chat.CompressionSummaryDetails.Contains(sha64, StringComparison.Ordinal))
            throw new InvalidOperationException($"Summary details must not expose raw 64-char hash, saw '{chat.CompressionSummaryDetails}'.");

        if (!chat.HasActiveSummaryHardFacts || !chat.HasActiveSummaryRecentFiles || !chat.HasActiveSummaryLatestUserRequests)
            throw new InvalidOperationException("Structured summary appendix sections were not populated.");
        if (chat.ActiveSummaryProse.Contains("[user_request chars=", StringComparison.Ordinal))
            throw new InvalidOperationException("ActiveSummaryProse must not contain raw appendix markers.");

        chat.SelectedContextInspectorTab = 1;
        chat.IsContextInspectorOpen = true;
        using var host = ShowWindow(chat, 1120, 820);
        PumpLayout(host.Window);

        var undoSummaryBtn = host.Window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Name == "InspectorSummaryUndoButton" && b.IsEffectivelyVisible)
            ?? throw new InvalidOperationException("Top-pinned InspectorSummaryUndoButton was not visible.");
        var undoPt = undoSummaryBtn.TranslatePoint(default, host.Window)!.Value;
        if (undoPt.Y > 260)
            throw new InvalidOperationException($"Summary Undo button should stay pinned near top without scrolling, saw Y={undoPt.Y:F1}.");

        var usageBar = host.Window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(tb => tb.Name == "ContextUsageBarText")
            ?? throw new InvalidOperationException("ContextUsageBarText not found.");

        tokens.TryApplyUsage(new TokenUsageSnapshot(40_000, 0, 1_000, 41_000, "c1", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
        PumpLayout(host.Window);
        var normalBrush = usageBar.Foreground?.ToString();

        tokens.TryApplyUsage(new TokenUsageSnapshot(220_000, 0, 2_000, 222_000, "c2", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
        PumpLayout(host.Window);
        var warningBrush = usageBar.Foreground?.ToString();

        tokens.TryApplyUsage(new TokenUsageSnapshot(270_000, 0, 2_000, 272_000, "c3", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
        PumpLayout(host.Window);
        var nearBrush = usageBar.Foreground?.ToString();

        if (string.Equals(normalBrush, warningBrush, StringComparison.Ordinal)
            || string.Equals(normalBrush, nearBrush, StringComparison.Ordinal))
            throw new InvalidOperationException($"Usage bar Foreground must change across threshold states: normal={normalBrush}, warning={warningBrush}, near={nearBrush}.");
        if (!chat.ContextUsageTooltip.Contains("256K", StringComparison.Ordinal))
            throw new InvalidOperationException($"ContextUsageTooltip should mention compression threshold 256K, saw '{chat.ContextUsageTooltip}'.");
    }

    private static void VerifyInFlightAutoCompactionRebasesAcrossSteer()
    {
        var cfg = CreateTestConfig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CompressionCommitResult? commitResult = null;

        var chatSvc = new SteerRaceTestChatService(async (ctx, onProgress, onTransition, steerHooks, ct) =>
        {
            onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
            await gate.Task.WaitAsync(ct);

            if (steerHooks != null && steerHooks.HasPendingSteer())
            {
                var steer = steerHooks.TryDequeueSteer();
                if (steer != null) steerHooks.OnSteerInjected?.Invoke(steer);
            }

            var targetIds = ctx.Messages.Select(m => m.Id).ToList();
            var tr = new CompressionTransition(
                "p-race", "c-race", ctx.ConversationId, ctx.Revision, "ignored",
                CompressionTriggerMode.Auto, targetIds, null, "Rebased summary", "fp", 2, 260_000, 0, false, 1_100);
            commitResult = onTransition != null ? await onTransition(tr, ct) : null;
            return "Finished after steer rebase.";
        });

        using var chat = new MainConversationViewModel(
            chatSvc,
            new HeadlessConfigService(cfg),
            null,
            null,
            new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 },
            new HeadlessLocalizationService(),
            contextPolicyProvider: new CompactionUiPolicyProvider(cfg),
            compressionPlanner: new CompressionPlanner(),
            compressionCandidateGenerator: new FixedTestCandidateGenerator("unused"),
            compressionValidator: new CompressionValidator());

        var store = new HeadlessConversationStore();
        using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "SteerRebase" };
        chat.Messages.Add(new ChatMessage { Id = "r-u1", Role = "user", Content = "Initial history " + new string('H', 2_500), Timestamp = DateTime.Now.AddMinutes(-2) });
        chat.Messages.Add(new ChatMessage { Id = "r-a1", Role = "assistant", Content = "Initial answer", Timestamp = DateTime.Now.AddMinutes(-1) });

        chat.InputText = "Trigger auto compaction";
        var sending = chat.SendMessageCommand.ExecuteAsync(null);
        PumpUntil(() => chat.IsContextMaintenanceRunning, 5000, "Auto compaction did not start.");

        chat.InputText = "Steer during compaction: keep port 15432";
        var steerCmd = chat.SteerCurrentInputCommand.ExecuteAsync(null);
        PumpUntil(() => steerCmd.IsCompleted, 5000, "Steer submit did not finish.");
        steerCmd.GetAwaiter().GetResult();

        gate.TrySetResult();
        PumpUntil(() => sending.IsCompleted, 5000, "Steer rebase turn did not finish.");
        sending.GetAwaiter().GetResult();

        if (commitResult is not { IsCommitted: true })
            throw new InvalidOperationException($"In-flight auto compaction must rebase across appended Steer instead of failing Stale; got {commitResult?.Status} ({commitResult?.Error}).");
        var steerMsg = chat.Messages.FirstOrDefault(m => m.Content.Contains("keep port 15432", StringComparison.Ordinal));
        if (steerMsg == null || steerMsg.IsCompressed)
            throw new InvalidOperationException("Appended Steer message must remain active and uncompressed after rebased compaction.");
    }

    private static AppConfig CreateTestConfig()
    {
        var providerId = "a8976cb34fb04d34ab699a0878a8830d";
        var cfg = new AppConfig();
        var provider = new OpenAiProviderConfiguration
        {
            Id = providerId,
            DisplayName = "TencentTokenHub",
            ProviderPreset = "Custom",
            BaseUrl = "https://example.invalid/v1",
            ApiKey = "test-key"
        };
        provider.Models.Add(new ProviderModelDescriptor { Id = "deepseek/deepseek-flash", DisplayName = "deepseek-flash" });
        cfg.AiModels.Providers.Add(provider);
        cfg.AiModels.MainConversation.ProviderId = providerId;
        cfg.AiModels.MainConversation.Model = "deepseek/deepseek-flash";
        cfg.AiModels.ContextCompression.ProviderId = providerId;
        cfg.AiModels.ContextCompression.Model = "deepseek/deepseek-flash";
        return cfg;
    }

    private static WindowHost ShowWindow(MainConversationViewModel vm, double width, double height)
    {
        if (Application.Current != null) Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        var view = new MainConversationView { DataContext = vm };
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        PumpLayout(window);
        return new WindowHost(window);
    }

    private static void PumpLayout(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException(message);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class WindowHost : IDisposable
    {
        public Window Window { get; }
        public WindowHost(Window window) => Window = window;
        public void Dispose() { Window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    private sealed class CompactionUiPolicyProvider : IContextPolicyProvider
    {
        private readonly AppConfig _cfg;
        public CompactionUiPolicyProvider(AppConfig cfg) => _cfg = cfg;
        public event EventHandler? EffectivePolicyChanged { add { } remove { } }
        public EffectiveContextPolicySnapshot Resolve(WorkspaceContextPolicyOverride? workspaceOverride = null)
            => ResolveRole(AiModelRole.MainConversation, workspaceOverride);
        public EffectiveContextPolicySnapshot ResolveRole(AiModelRole role, WorkspaceContextPolicyOverride? workspaceOverride = null)
        {
            var binding = role == AiModelRole.ContextCompression ? _cfg.AiModels.ContextCompression : _cfg.AiModels.MainConversation;
            var meta = new ResolvedModelMetadata(
                binding.ProviderId,
                binding.Model,
                new ModelMatchResult(ModelMatchStatus.Matched, binding.Model, "exact", 100, null, null, true, [], [], "rev1", false),
                new ResolvedMetadataValue<long>(1_000_000, MetadataValueSource.ProviderReported),
                new ResolvedMetadataValue<long?>(64_000, MetadataValueSource.ProviderReported),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ProviderReported),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ProviderReported),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ProviderReported),
                new HashSet<string>(), new HashSet<string>(), []);
            var policy = new ResolvedContextPolicy(
                1_000_000, 1_000_000, 16_000, 32_768, 951_232, 256_000, true, 25_600, true, 120_000,
                ContextPolicyValueSource.ModelMetadata, ContextPolicyValueSource.AppDefault, [], 64_000);
            return new EffectiveContextPolicySnapshot(meta, policy, "cfg-1", binding.ProviderId, binding.Model);
        }
    }

    private sealed class FixedTestCandidateGenerator : ICompressionCandidateGenerator
    {
        private readonly string _summary;
        private readonly string _fp;
        private readonly long _summaryTokens;
        public FixedTestCandidateGenerator(string summary, string fp = "test-model", long summaryTokens = 800)
        {
            _summary = summary;
            _fp = fp;
            _summaryTokens = summaryTokens;
        }
        public Task<CompressionGenerationResult> GenerateAsync(CompressionPlan plan, CancellationToken cancellationToken = default, Action<CompressionProgress>? onProgress = null)
        {
            onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
            var candidate = new CompressionCandidate(
                Guid.NewGuid().ToString("N"), plan.PlanId, plan.BaseRevision, _summary,
                _fp, 2, DateTimeOffset.UtcNow, false, _summaryTokens);
            return Task.FromResult(CompressionGenerationResult.Generated(candidate));
        }
    }

    private sealed class GatedTestCandidateGenerator : ICompressionCandidateGenerator
    {
        private readonly TaskCompletionSource _gate;
        private readonly string _summary;
        public GatedTestCandidateGenerator(TaskCompletionSource gate, string summary) { _gate = gate; _summary = summary; }
        public async Task<CompressionGenerationResult> GenerateAsync(CompressionPlan plan, CancellationToken cancellationToken = default, Action<CompressionProgress>? onProgress = null)
        {
            onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
            await _gate.Task.WaitAsync(cancellationToken);
            var candidate = new CompressionCandidate(
                Guid.NewGuid().ToString("N"), plan.PlanId, plan.BaseRevision, _summary,
                "gated-model", 2, DateTimeOffset.UtcNow, false, 500);
            return CompressionGenerationResult.Generated(candidate);
        }
    }

    private sealed class SteerRaceTestChatService : HeadlessChatService
    {
        private readonly Func<ConversationContext, Action<CompressionProgress>?, Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>?, ChatTurnSteerHooks?, CancellationToken, Task<string>> _handler;
        public SteerRaceTestChatService(Func<ConversationContext, Action<CompressionProgress>?, Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>?, ChatTurnSteerHooks?, CancellationToken, Task<string>> handler)
            => _handler = handler;

        public override async IAsyncEnumerable<string> StreamMessageAsync(
            string userMessage,
            ConversationContext context,
            IReadOnlyList<ChatAttachment>? attachments = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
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
            ExecutionTimelineCollector? executionTimeline = null,
            ChatTurnSteerHooks? steerHooks = null,
            Action<bool>? onBackgroundJobWaitChanged = null)
        {
            yield return await _handler(context, onCompressionProgress, onCompressionTransition, steerHooks, cancellationToken);
        }
    }
}
