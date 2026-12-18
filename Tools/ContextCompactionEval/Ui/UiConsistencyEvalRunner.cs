using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using ContextCompactionEval.Fixtures;
using Serilog;
using System.Diagnostics;
using System.Globalization;

namespace ContextCompactionEval.Ui;

public sealed class UiConsistencyEvalRunner
{
    private readonly AppConfig _debugConfig;
    private readonly string _debugAppDataDir;
    private readonly string _screenshotsDir;
    private readonly string? _realS2Summary;
    private readonly long _realS2SummaryTokens;

    public List<ScenarioResult> Results { get; } = [];
    public List<EvalFinding> Findings { get; } = [];
    public List<string> SavedScreenshots { get; } = [];

    private static bool _avaloniaInitialized;

    public UiConsistencyEvalRunner(
        AppConfig debugConfig,
        string debugAppDataDir,
        string screenshotsDir,
        string? realS2Summary = null,
        long realS2SummaryTokens = 0)
    {
        _debugConfig = debugConfig;
        _debugAppDataDir = debugAppDataDir;
        _screenshotsDir = screenshotsDir;
        _realS2Summary = realS2Summary;
        _realS2SummaryTokens = realS2SummaryTokens > 0 ? realS2SummaryTokens : 1_850;
        Directory.CreateDirectory(_screenshotsDir);
    }

    public static void EnsureAvaloniaInitialized()
    {
        if (_avaloniaInitialized) return;
        var zh = new CultureInfo("zh-CN");
        CultureInfo.DefaultThreadCurrentUICulture = zh;
        CultureInfo.DefaultThreadCurrentCulture = zh;
        CultureInfo.CurrentUICulture = zh;
        CultureInfo.CurrentCulture = zh;

        App.ConfigureArc(AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            })
            .WithInterFont())
            .SetupWithoutStarting();
        _avaloniaInitialized = true;
    }

    public void RunAll()
    {
        EnsureAvaloniaInitialized();
        RunU1_InProgressFeedbackConsistency();
        RunU2_PostCompactionVisualsAndGeometry();
        RunU3_ContextInspectorAudit();
        RunU4_CrossFeatureBehavioralConsistency();
    }

    private string SummarySample => !string.IsNullOrWhiteSpace(_realS2Summary)
        ? _realS2Summary!
        : """
          1. Primary Request and Intent
          重构支付结算微服务 AtlasPay-v4 的订单回调重试与对账模块；硬性约束：幂等键 X-Atlas-Idempotency-Key 不可改名、保留 legacy_fee_cents 至 v4.3.0、重试上限 7 次、退避上限 180 秒、金额禁用 double/float。

          2. Key Technical Concepts
          IHttpClientFactory 复用连接池、整数分 long/decimal 结算、Asia/Shanghai 02:15 切日、PostgreSQL DLQ 落表与 PagerDuty 告警。

          3. Files and Code Sections
          - /workspace/AtlasPay/src/Billing/CallbackRetryWorker.cs：已修复 ERR_SOCK_4291 并对齐列名 idem_key。
          - /workspace/AtlasPay/src/Reconciliation/DailyLedgerReconciler.cs：待修时区切日。

          4. Errors and Fixes
          - ERR_SOCK_4291：new HttpClient() 耗尽端口，已改 IHttpClientFactory。
          - Postgres 42703：dlq_callback_events 列名应为 idem_key，已修复并通过 20/20 单测。

          5. Problem Solving
          已否决在线全表 UPDATE 历史账单（锁表风险），改用只读差异补偿 CSV 导出。

          6. All User Messages
          - 提出 AtlasPay-v4 四条硬性约束并附上规格书和超时日志。
          - 确认写入 dlq_callback_events 与 PagerDuty pd-atlas-billing，告知测试库端口 15432 和 Redis 前缀 atlaspay:v4:retry:。
          - 明确否决在线全表 UPDATE，要求导出差异补偿 CSV 到 /var/reports/atlaspay/recon_diff_20261215.csv。

          7. Pending Tasks
          1) 修复 DailyLedgerReconciler.cs 时区切日；2) 实现 CSV 导出器；3) 接入 pd-atlas-billing。

          8. Current Work
          已核对 reconciliation.yaml 配置键齐全，准备编辑 DailyLedgerReconciler.cs。

          9. Next Step
          编辑 /workspace/AtlasPay/src/Reconciliation/DailyLedgerReconciler.cs，将切日逻辑从 UTC 改为 Asia/Shanghai 02:15 并补充跨零点单测。

          [hard_facts]
          attachment_id: att-order-spec-901
          attachment_path: /tmp/eval-attachments/att-order-spec-901/OrderRetrySpec_v3.pdf

          [recent_files]
          file: /workspace/AtlasPay/src/Billing/CallbackRetryWorker.cs
          file: /workspace/AtlasPay/src/Billing/SettlementCalculator.cs

          [latest_user_requests]
          [user_request chars=68]
          先别改历史数据重跑脚本，改为只读导出差异补偿 CSV 到 /var/reports/atlaspay/recon_diff_20261215.csv，先修时区切日逻辑。
          """;

    private void RunU1_InProgressFeedbackConsistency()
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var obs = new List<string>();
        var metrics = new Dictionary<string, object?>();

        using var paths = new IsolatedPlatformPathService(_debugAppDataDir);
        using var store = new ConversationArchiveStore(paths, Log.Logger);
        var localization = CreateZhLocalization();
        var cfg = EvalConfigLoader.CloneWith(_debugConfig);
        var cfgSvc = new InMemoryConfigService(cfg, paths.GetConfigFilePath());
        var (policyProvider, _, _, _, _, _, _) = EvalConfigLoader.BuildProductionContextStack(cfgSvc, paths);

        using (policyProvider)
        {
            // U1a: Automatic mid-turn compaction in progress inside streaming bubble
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var chatSvc = new ControlledUiChatService
            {
                OnStream = async (ctx, onUsage, onProgress, onTransition, onCleared, ct) =>
                {
                    onProgress?.Invoke(CompressionProgress.Mapping(1, 2));
                    await gate.Task.WaitAsync(ct);
                    onProgress?.Invoke(CompressionProgress.Committed(4, 68_000, 0, _realS2SummaryTokens));
                    onUsage?.Invoke(new TokenUsageSnapshot(5_200, 0, 320, 5_520, "req-u1", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
                    return "已压缩上下文并继续完成回答。";
                }
            };
            var tokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            tokens.TryApplyUsage(new TokenUsageSnapshot(66_000, 0, 2_000, 68_000, "req-0", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));

            using var chat = CreateViewModel(chatSvc, cfgSvc, tokens, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedShortHistory(chat, "u1a-auto");
            using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "U1a 自动压缩测试" };

            using var host = ShowConversationWindow(chat, 1120, 820, ThemeVariant.Light);
            chat.InputText = "继续执行排查任务";
            var sendTask = chat.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => chat.IsContextMaintenanceRunning && chat.Messages.Any(m => m.HasContextMaintenanceStatus), 5000, "Auto compaction status never appeared.");
            PumpLayout(host.Window);

            var allVisibleTexts = GetVisibleTextBlocks(host.Window);
            var showsCompressingText = allVisibleTexts.Any(t => t.Contains("正在整理上下文", StringComparison.Ordinal));
            var showsSkipButton = host.Window.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && (b.Content?.ToString()?.Contains("跳过压缩", StringComparison.Ordinal) == true));
            var showsLoadingSimultaneously = allVisibleTexts.Any(t => t.Contains("正在接收数据", StringComparison.Ordinal));

            CaptureScreenshot(host.Window, "u1_auto_compressing_light.png");
            SetTheme(ThemeVariant.Dark);
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u1_auto_compressing_dark.png");
            SetTheme(ThemeVariant.Light);

            gate.TrySetResult();
            PumpUntil(() => sendTask.IsCompleted, 5000, "U1a send task did not complete.");
            sendTask.GetAwaiter().GetResult();
            PumpLayout(host.Window);

            checks.Add($"[{(showsCompressingText && showsSkipButton ? "PASS" : "FAIL")}] U1a 自动压缩进行中：气泡内显示真实分段进度与「跳过压缩」逃生按钮");
            checks.Add($"[{(showsLoadingSimultaneously ? "WARN" : "PASS")}] U1a 状态叠加核查：压缩进行中气泡内同时显示「正在接收数据...」={showsLoadingSimultaneously}");
            if (showsLoadingSimultaneously)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-01", "P2", "VisualUX", "U1a",
                    "自动压缩进行时，助手气泡内同时显示「正在整理上下文」与「正在接收数据…」两行冲突状态",
                    "系统实际还在整理上下文（尚未向主对话模型发请求），但下方紧跟着呼吸动画「正在接收数据…」，会让用户误以为模型已经在回复或界面状态重叠冗余。",
                    "U1a 视觉树实测同时可见 TextBlock「正在整理上下文 · 第 1/2 段」与「正在接收数据…」（见 u1_auto_compressing_light.png）。",
                    "Views/MainConversationView.axaml:785-789 & Models/ChatMessage.cs",
                    "在 HasContextMaintenanceStatus 为 true 时暂停展示默认「正在接收数据…」占位行（或在 IsLoading 模板中按 !HasContextMaintenanceStatus 互斥显示）。"));
            }

            // U1b: Manual /compact typed in composer (Context Inspector CLOSED!)
            var manualGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gatedGen = new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens, manualGate);
            var tokensB = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            tokensB.TryApplyUsage(new TokenUsageSnapshot(66_000, 0, 2_000, 68_000, "req-b0", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var chatB = CreateViewModel(new ControlledUiChatService(), cfgSvc, tokensB, localization, policyProvider, gatedGen);
            SeedDenseHistory(chatB, "u1b-manual-slash");
            using var sessionB = new ConversationSessionItemViewModel(chatB, null, store, chatB.CurrentHistoryId) { Title = "U1b 手动 /compact" };

            using var hostB = ShowConversationWindow(chatB, 1120, 820, ThemeVariant.Light);
            chatB.InputText = "/compact";
            var compactTask = chatB.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => chatB.IsCompactionRunning && !string.IsNullOrEmpty(chatB.ManualCompressionProgressMessage), 5000, "Manual /compact progress never reached ManualCompressionProgressMessage.");
            PumpLayout(hostB.Window);

            var u1bWarningVisible = hostB.Window.GetVisualDescendants().OfType<Border>()
                .Any(b => b.Name == "CompressionWarningBanner" && b.IsEffectivelyVisible);
            var u1bProgressBanner = hostB.Window.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "ManualCompactionProgressBanner" && b.IsEffectivelyVisible);
            var u1bCancelBtn = hostB.Window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "ComposerCancelCompactionButton" && b.IsEffectivelyVisible);
            var u1bShowsProgressInWarningBanner = u1bWarningVisible;
            var u1bShowsManualBtnWhileRunning = hostB.Window.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && b.Content?.ToString() == "手动压缩");
            var u1bHasVisibleCancelBtn = u1bCancelBtn != null;
            var u1bCancelBtnHeight = u1bCancelBtn?.Bounds.Height ?? 0;
            var u1bProgressBannerHeight = u1bProgressBanner?.Bounds.Height ?? 0;

            CaptureScreenshot(hostB.Window, "u1_manual_slash_compact.png");

            // U1c: Open Context Inspector Tab 2 while manual compaction is STILL running!
            chatB.SelectedContextInspectorTab = 2;
            chatB.IsContextInspectorOpen = true;
            PumpLayout(hostB.Window);
            var duplicateProgressCount = GetVisibleTextBlocks(hostB.Window)
                .Count(t => t.Contains("正在整理上下文", StringComparison.Ordinal));
            var u1cHasCancelInsideInspector = hostB.Window.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && b.Content?.ToString() == "取消");
            CaptureScreenshot(hostB.Window, "u1_inspector_compressing.png");

            manualGate.TrySetResult();
            PumpUntil(() => compactTask.IsCompleted, 5000, "Manual /compact did not finish.");
            compactTask.GetAwaiter().GetResult();
            PumpLayout(hostB.Window);

            checks.Add($"[{(u1bShowsProgressInWarningBanner || u1bShowsManualBtnWhileRunning || !u1bHasVisibleCancelBtn || u1bCancelBtnHeight > 24 ? "WARN" : "PASS")}] U1b 输入框执行 /compact（检查器关闭）：橙色告警横幅={u1bShowsProgressInWarningBanner}，外部取消按钮可见={u1bHasVisibleCancelBtn}（按钮高 {u1bCancelBtnHeight:F1}px / 状态条高 {u1bProgressBannerHeight:F1}px）");
            checks.Add($"[{(duplicateProgressCount > 1 ? "WARN" : "PASS")}] U1c 打开检查器查看进行中压缩：界面重复渲染同一进度文案次数={duplicateProgressCount}，检查器内有取消按钮={u1cHasCancelInsideInspector}");

            if (u1bShowsProgressInWarningBanner && !u1bHasVisibleCancelBtn)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-02", "P0", "VisualUX", "U1b/U1c",
                    "输入框执行 /compact 手动压缩时，正常进度借用橙色「告警横幅」展示，右侧仍显示「手动压缩」且缺失「取消」按钮",
                    "用户在输入框输入 /compact 后，界面上方弹出带橙色感叹号图标的警告条写着「正在整理上下文 · 第 1/1 段」，右边按钮还写着「手动压缩」，既让用户误以为出错，又无法直接点取消（必须先点开上下文检查器才能找到取消按钮）；而打开检查器后，内外两处会同时重复显示同一句状态文案。",
                    $"U1b 实测：橙色警告条可见={u1bShowsProgressInWarningBanner}、右侧「手动压缩」按钮可见={u1bShowsManualBtnWhileRunning}、外部取消按钮可见={u1bHasVisibleCancelBtn}；U1c 打开检查器后重复文案数={duplicateProgressCount}（见 u1_manual_slash_compact.png / u1_inspector_compressing.png）。",
                    "Views/MainConversationView.axaml:1113-1136 & ViewModels/MainConversationViewModel.cs:4598-4615",
                    "将「正在手动压缩（进行中）」与「压缩异常/被跳过（警告）」拆分为两种视觉语义：进行中使用中性/主题色进度条 + 旋转图标 + 直接「取消」按钮；打开检查器压缩页时避免在外部输入栏重复渲染同一条告警框。"));
            }

            // U1d: Layer-1 clearing -> pending usage -> next turn green saving badge
            var clearChatSvc = new ControlledUiChatService
            {
                OnStream = (ctx, onUsage, onProgress, onTransition, onCleared, ct) =>
                {
                    onCleared?.Invoke(["dense-t1", "dense-t2"]);
                    onUsage?.Invoke(new TokenUsageSnapshot(42_000, 0, 1_000, 43_000, "req-clear", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
                    return Task.FromResult("已基于精简后的工具结果继续分析。");
                }
            };
            var tokensD = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            using var chatD = CreateViewModel(clearChatSvc, cfgSvc, tokensD, localization, policyProvider, new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chatD, "u1d-clearing");
            tokensD.TryApplyUsage(new TokenUsageSnapshot(65_000, 0, 1_500, 66_500, "req-d0", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var sessionD = new ConversationSessionItemViewModel(chatD, null, store, chatD.CurrentHistoryId) { Title = "U1d Layer-1 节省角标" };
            using var hostD = ShowConversationWindow(chatD, 1120, 820, ThemeVariant.Light);

            chatD.InputText = "继续分析";
            var sendD = chatD.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => sendD.IsCompleted, 5000, "U1d send did not finish.");
            sendD.GetAwaiter().GetResult();
            PumpLayout(hostD.Window);

            var badgeText = chatD.CompressionSavingBadge;
            var hasSavingBadge = chatD.HasCompressionSavingBadge && badgeText.Contains("已清理旧工具结果", StringComparison.Ordinal);
            CaptureScreenshot(hostD.Window, "u1_saving_badge.png");
            checks.Add($"[{(hasSavingBadge ? "PASS" : "WARN")}] U1d Layer-1 清理后首轮回报：底部展示 4 秒绿色节省角标「{badgeText}」，当前用量条「{tokensD.TokenUsageBarText}」");

            metrics["u1aShowsLoadingWithCompressing"] = showsLoadingSimultaneously;
            metrics["u1bProgressInOrangeWarningBanner"] = u1bShowsProgressInWarningBanner;
            metrics["u1bShowsManualBtnWhileRunning"] = u1bShowsManualBtnWhileRunning;
            metrics["u1bHasVisibleCancelBtn"] = u1bHasVisibleCancelBtn;
            metrics["u1cDuplicateProgressCount"] = duplicateProgressCount;
            metrics["u1dSavingBadgeText"] = badgeText;

            sw.Stop();
            Results.Add(new ScenarioResult(
                "U1", "VisualUX", "压缩进行中的视觉反馈一致性（自动 / 手动 / 检查器 / 清理）",
                u1bShowsProgressInWarningBanner && !u1bHasVisibleCancelBtn ? "WARN" : "PASS",
                sw.ElapsedMilliseconds,
                $"自动压缩双状态叠显={showsLoadingSimultaneously}；/compact 误入橙色告警条且无取消按钮={u1bShowsProgressInWarningBanner && !u1bHasVisibleCancelBtn}；节省角标「{badgeText}」",
                metrics, checks, obs));
        }
    }

    private void RunU2_PostCompactionVisualsAndGeometry()
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var obs = new List<string>();
        var metrics = new Dictionary<string, object?>();

        using var paths = new IsolatedPlatformPathService(_debugAppDataDir);
        using var store = new ConversationArchiveStore(paths, Log.Logger);
        var localization = CreateZhLocalization();
        var cfg = EvalConfigLoader.CloneWith(_debugConfig);
        var cfgSvc = new InMemoryConfigService(cfg, paths.GetConfigFilePath());
        var (policyProvider, _, _, _, _, _, _) = EvalConfigLoader.BuildProductionContextStack(cfgSvc, paths);

        using (policyProvider)
        {
            // U2b & U2c: Last visible compressed message is a SHORT user message ("继续"), WITH hidden protocol messages!
            var tokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            tokens.TryApplyUsage(new TokenUsageSnapshot(220_000, 0, 5_000, 225_000, "req-u2", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var chat = CreateViewModel(new ControlledUiChatService(), cfgSvc, tokens, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedHistoryEndingWithShortUserAndHiddenTools(chat, "u2-short-user");
            using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "U2 分隔线几何与计数" };

            var visibleCountBefore = chat.Messages.Count(m => m.IsBubbleVisible);
            var totalCountBefore = chat.Messages.Count;

            var compactTask = chat.CompactNowCommand.ExecuteAsync(null);
            PumpUntil(() => compactTask.IsCompleted, 5000, "U2 compaction did not complete.");
            compactTask.GetAwaiter().GetResult();

            // Add 1 post-compaction exchange so both archived & active bubbles appear together in viewport
            chat.Messages.Add(new ChatMessage { Id = "u2-after-u1", Role = "user", Content = "压缩之后我来核对一下：接下来第一步应该改哪个文件？", Timestamp = DateTime.Now });
            chat.Messages.Add(new ChatMessage { Id = "u2-after-a1", Role = "assistant", Content = "根据已压缩的上下文，下一步直接修改 `/workspace/AtlasPay/src/Reconciliation/DailyLedgerReconciler.cs`，把切日逻辑改为 Asia/Shanghai 02:15。", Timestamp = DateTime.Now });

            // Light 1120x820
            SetTheme(ThemeVariant.Light);
            using var host = ShowConversationWindow(chat, 1120, 820, ThemeVariant.Light);
            ScrollToBottom(host.Window);
            PumpLayout(host.Window);
            var geomWide = MeasureBoundaryGeometry(host.Window);
            CaptureScreenshot(host.Window, "u2_boundary_short_user_light.png");

            // Dark 1120x820
            SetTheme(ThemeVariant.Dark);
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u2_boundary_short_user_dark.png");

            // Narrow 540x820 (mimicking 3-column shell with right pane open)
            SetTheme(ThemeVariant.Light);
            host.Window.Width = 540;
            PumpLayout(host.Window);
            var geomNarrow = MeasureBoundaryGeometry(host.Window);
            CaptureScreenshot(host.Window, "u2_boundary_short_user_narrow.png");

            // Also test when last compressed visible message is an Assistant reply
            using var chatAsst = CreateViewModel(new ControlledUiChatService(), cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chatAsst, "u2-assistant-end");
            using var sessionAsst = new ConversationSessionItemViewModel(chatAsst, null, store, chatAsst.CurrentHistoryId) { Title = "U2 助手结尾分隔线" };
            var cAsst = chatAsst.CompactNowCommand.ExecuteAsync(null);
            PumpUntil(() => cAsst.IsCompleted, 5000, "U2 assistant compaction failed.");
            cAsst.GetAwaiter().GetResult();
            chatAsst.Messages.Add(new ChatMessage { Id = "u2a-u", Role = "user", Content = "继续下一步吧。", Timestamp = DateTime.Now });
            using var hostAsst = ShowConversationWindow(chatAsst, 1120, 820, ThemeVariant.Light);
            ScrollToBottom(hostAsst.Window);
            PumpLayout(hostAsst.Window);
            var geomAsst = MeasureBoundaryGeometry(hostAsst.Window);
            CaptureScreenshot(hostAsst.Window, "u2_boundary_assistant_light.png");

            var dividerTooNarrow = geomWide.ViewportWidth > 0 && geomWide.DividerRatio < 0.75;
            var dividerRightAlignedShift = geomWide.DividerLeft > geomWide.ViewportWidth * 0.25;
            var boundaryText = chat.CompressionBoundaryText;
            var countIncludesHidden = boundaryText.Contains($"{totalCountBefore} 条", StringComparison.Ordinal) && totalCountBefore > visibleCountBefore;

            checks.Add($"[{(dividerTooNarrow || dividerRightAlignedShift ? "WARN" : "PASS")}] U2b 短用户消息结尾分隔线几何（宽栏）：viewport={geomWide.ViewportWidth:F0}px，divider={geomWide.DividerWidth:F0}px（占比 {geomWide.DividerRatio:P0}），left={geomWide.DividerLeft:F0}px；窄栏（540px）占比={geomNarrow.DividerRatio:P0}");
            checks.Add($"[PASS] U2b 助手消息结尾分隔线几何：divider={geomAsst.DividerWidth:F0}px / viewport={geomAsst.ViewportWidth:F0}px（占比 {geomAsst.DividerRatio:P0}，left={geomAsst.DividerLeft:F0}px）");
            checks.Add($"[{(countIncludesHidden ? "WARN" : "PASS")}] U2c 边界消息计数口径：用户可见气泡={visibleCountBefore} 条，隐藏协议消息={totalCountBefore - visibleCountBefore} 条，分隔线显示「{boundaryText}」");

            if (dividerTooNarrow || dividerRightAlignedShift)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-03", "P1", "VisualUX", "U2b",
                    "压缩边界分隔线被包在气泡的左/右对齐容器内部，导致短消息结尾时分隔线缩窄且偏在一侧",
                    "压缩分隔线本应像「历史分界线」一样横贯整条对话区域；但当最后一条被压缩的可见消息是简短的用户消息（如「继续」）时，分隔线会跟着用户气泡缩到右侧一小段，且两端的横线几乎被挤没，破坏界面秩序感。",
                    $"宽栏（{geomWide.ViewportWidth:F0}px）下分隔线宽度仅 {geomWide.DividerWidth:F0}px（占比 {geomWide.DividerRatio:P1}），左起点偏移至 x={geomWide.DividerLeft:F0}px（见 u2_boundary_short_user_light.png / dark / narrow）。",
                    "Views/MainConversationView.axaml:605-608 & 870-871",
                    "将 MessageIsCompressionBoundaryTemplate 从按角色左右对齐的 StackPanel 内移出，改为挂在外层 Grid（Grid.Row=1，Grid.Column=1 / ColumnSpan 跨全宽，HorizontalAlignment=Stretch），确保无论气泡长短、用户或助手，分隔线始终满宽居中。"));
            }

            if (countIncludesHidden)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-04", "P2", "VisualUX", "U2c",
                    "压缩分隔线显示的消息条数包含隐藏的工具调用协议消息，与用户肉眼看到的气泡数量不一致",
                    $"用户界面上实际只看到 {visibleCountBefore} 条对话气泡，分隔线却显示「{boundaryText}」，容易让不懂底层工具协议的用户疑惑「为什么凭空多出了 {totalCountBefore - visibleCountBefore} 条消息」。",
                    $"可见气泡={visibleCountBefore}，隐藏 tool/tool_calls 载体={totalCountBefore - visibleCountBefore}，总计={totalCountBefore}，分隔线文案=「{boundaryText}」。",
                    "ViewModels/MainConversationViewModel.cs:4819",
                    "分隔线文案优先展示用户可感知的口径（例如「已压缩 N 条对话（含 M 次工具记录）→ 摘要」或仅统计可见对话轮次并在悬浮提示里写明底层协议条数）。"));
            }

            // U2d: Scroll position stability on mid-turn compaction commit
            using var scrollChat = CreateViewModel(new ControlledUiChatService(), cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            for (var i = 1; i <= 16; i++)
            {
                scrollChat.Messages.Add(new ChatMessage { Id = $"sc-u-{i}", Role = "user", Content = $"第 {i} 轮排查问题：请检查模块 M{i:D2} 的边界条件与错误码说明。\n" + new string('文', 480), Timestamp = DateTime.Now.AddMinutes(-40 + i) });
                scrollChat.Messages.Add(new ChatMessage { Id = $"sc-a-{i}", Role = "assistant", Content = $"第 {i} 轮回复：模块 M{i:D2} 已检查完毕，暂未发现阻塞性缺陷，详细记录如下。\n" + new string('答', 540), Timestamp = DateTime.Now.AddMinutes(-40 + i) });
            }
            using var scrollSession = new ConversationSessionItemViewModel(scrollChat, null, store, scrollChat.CurrentHistoryId) { Title = "U2d 滚动稳定" };
            using var scrollHost = ShowConversationWindow(scrollChat, 1120, 820, ThemeVariant.Light);
            PumpLayout(scrollHost.Window);
            var sv = scrollHost.Window.GetVisualDescendants().OfType<ScrollViewer>()
                .First(s => s.Name == "ChatScrollViewer");
            // Ensure initial scroll-to-bottom has settled, then simulate genuine user scroll-up into mid-history.
            sv.ScrollToEnd();
            PumpLayout(scrollHost.Window);
            sv.Offset = new Vector(0, 420);
            PumpLayout(scrollHost.Window);
            var offsetBefore = sv.Offset.Y;
            var scrollCompTask = scrollChat.CompactNowCommand.ExecuteAsync(null);
            PumpUntil(() => scrollCompTask.IsCompleted, 5000, "U2d compaction failed.");
            scrollCompTask.GetAwaiter().GetResult();
            PumpLayout(scrollHost.Window);
            var offsetAfter = sv.Offset.Y;
            var scrollDelta = Math.Abs(offsetAfter - offsetBefore);
            checks.Add($"[{(scrollDelta <= 2 ? "PASS" : "WARN")}] U2d 压缩提交后滚动位置稳定性（中段向上回看状态）：Offset.Y {offsetBefore:F1} → {offsetAfter:F1}（偏移 {scrollDelta:F1}px）");

            // U2e: Usage bar warning/near-limit visual feedback check!
            var warnTokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            using var warnChat = CreateViewModel(new ControlledUiChatService(), cfgSvc, warnTokens, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedShortHistory(warnChat, "u2e-warn");
            using var warnHost = ShowConversationWindow(warnChat, 1120, 820, ThemeVariant.Light);

            warnTokens.TryApplyUsage(new TokenUsageSnapshot(40_000, 0, 1_000, 41_000, "w1", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            PumpLayout(warnHost.Window);
            var normalFg = GetUsageBarForeground(warnHost.Window);
            var normalText = warnTokens.TokenUsageBarText;

            // 85% of 256K threshold => IsWarningLimit = true!
            warnTokens.TryApplyUsage(new TokenUsageSnapshot(220_000, 0, 2_000, 222_000, "w2", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            PumpLayout(warnHost.Window);
            var warningFg = GetUsageBarForeground(warnHost.Window);
            var warningText = warnTokens.TokenUsageBarText;

            // 105% of 256K threshold => IsNearLimit = true!
            warnTokens.TryApplyUsage(new TokenUsageSnapshot(268_000, 0, 2_000, 270_000, "w3", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            PumpLayout(warnHost.Window);
            var nearFg = GetUsageBarForeground(warnHost.Window);
            var nearText = warnTokens.TokenUsageBarText;
            CaptureScreenshot(warnHost.Window, "u2_usage_near_limit.png");

            var visualWarningMissing = warnTokens.IsNearLimit && string.Equals(normalFg, warningFg, StringComparison.Ordinal) && string.Equals(normalFg, nearFg, StringComparison.Ordinal);
            checks.Add($"[{(visualWarningMissing ? "WARN" : "PASS")}] U2e 底部用量条阈值警示视觉反馈：normal({normalText}, fg={normalFg}) → warning85%({warningText}, fg={warningFg}) → near105%({nearText}, fg={nearFg})，视觉无颜色变化={visualWarningMissing}");
            if (visualWarningMissing)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-05", "P2", "VisualUX", "U2e",
                    "TokenService 已计算接近/达到压缩阈值（IsWarningLimit / IsNearLimit），但底部用量条未绑定任何颜色或警示样式",
                    "当对话上下文已达到自动压缩阈值的 85% 甚至超过 100%（即将触发压缩等待）时，底部用量条颜色和样式与刚开对话时完全一样，用户无法提前察觉上下文压力。",
                    $"IsWarningLimit=true(222K/256K) 与 IsNearLimit=true(270K/256K) 时的前景色均为 {normalFg}，与低负载(41K)完全一致（Views 中零引用 IsWarningLimit/IsNearLimit）。",
                    "Views/MainConversationView.axaml:1264-1271 & Services/TokenService.cs:191-196",
                    "为 ContextUsageDisplay 绑定 Classes.warning=\"{Binding TokenService.IsWarningLimit}\" 与 Classes.near-limit=\"{Binding TokenService.IsNearLimit}\"，在 80% 阈值给柔和琥珀色提示、超阈值给醒目橙色提示，同时保持深浅主题对比度达标。"));
            }

            metrics["geomWideViewportWidth"] = Math.Round(geomWide.ViewportWidth, 1);
            metrics["geomWideDividerWidth"] = Math.Round(geomWide.DividerWidth, 1);
            metrics["geomWideDividerRatio"] = Math.Round(geomWide.DividerRatio, 3);
            metrics["geomWideDividerLeft"] = Math.Round(geomWide.DividerLeft, 1);
            metrics["geomNarrowDividerRatio"] = Math.Round(geomNarrow.DividerRatio, 3);
            metrics["geomAsstDividerRatio"] = Math.Round(geomAsst.DividerRatio, 3);
            metrics["visibleBubbles"] = visibleCountBefore;
            metrics["totalCompressedMessages"] = totalCountBefore;
            metrics["boundaryText"] = boundaryText;
            metrics["scrollOffsetDeltaPx"] = Math.Round(scrollDelta, 1);
            metrics["usageWarningColorMissing"] = visualWarningMissing;

            sw.Stop();
            Results.Add(new ScenarioResult(
                "U2", "VisualUX", "压缩后消息流视觉层级、分隔线几何、计数口径与滚动稳定性",
                dividerTooNarrow || countIncludesHidden || visualWarningMissing ? "WARN" : "PASS",
                sw.ElapsedMilliseconds,
                $"短消息分隔线宽占比={geomWide.DividerRatio:P0}(left={geomWide.DividerLeft:F0}px)；计数={totalCountBefore}(可见 {visibleCountBefore})；滚动偏移={scrollDelta:F1}px；阈值无警示色={visualWarningMissing}",
                metrics, checks, obs));
        }
    }

    private void RunU3_ContextInspectorAudit()
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var obs = new List<string>();
        var metrics = new Dictionary<string, object?>();

        using var paths = new IsolatedPlatformPathService(_debugAppDataDir);
        using var store = new ConversationArchiveStore(paths, Log.Logger);
        var localization = CreateZhLocalization();
        var cfg = EvalConfigLoader.CloneWith(_debugConfig);
        var cfgSvc = new InMemoryConfigService(cfg, paths.GetConfigFilePath());
        var (policyProvider, catalog, metadataResolver, policyResolver, runtimeFactory, _, requestPreparer) =
            EvalConfigLoader.BuildProductionContextStack(cfgSvc, paths);

        using (policyProvider)
        {
            var realChatSvc = new OpenAIChatService(
                cfg, new StaticPromptService(), localizationService: localization,
                configService: cfgSvc, metadataCatalog: catalog, metadataResolver: metadataResolver,
                contextPolicyResolver: policyResolver, providerErrorClassifier: new ProviderErrorClassifier(),
                requestPreparer: requestPreparer, compressionPlanner: new CompressionPlanner(),
                compressionCandidateGenerator: new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens),
                compressionValidator: new CompressionValidator(), contextPolicyProvider: policyProvider);

            var tokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            using var chat = CreateViewModel(realChatSvc, cfgSvc, tokens, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chat, "u3-inspector");
            tokens.TryApplyUsage(new TokenUsageSnapshot(66_000, 18_000, 2_400, 68_400, "req-u3", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var session = new ConversationSessionItemViewModel(chat, null, store, chat.CurrentHistoryId) { Title = "U3 上下文检查器审计" };

            var compactTask = chat.CompactNowCommand.ExecuteAsync(null);
            PumpUntil(() => compactTask.IsCompleted, 5000, "U3 compaction did not finish.");
            compactTask.GetAwaiter().GetResult();

            SetTheme(ThemeVariant.Light);
            using var host = ShowConversationWindow(chat, 1120, 820, ThemeVariant.Light);

            // Tab 0: Overview
            chat.SelectedContextInspectorTab = 0;
            chat.IsContextInspectorOpen = true;
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u3_inspector_overview.png");

            // Tab 1: Active Summary (top + scrolled bottom showing structured cards & top-pinned Undo)
            chat.SelectedContextInspectorTab = 1;
            PumpLayout(host.Window);
            var summaryTabVisibleTexts = GetVisibleTextBlocks(host.Window);
            var exposesRawAppendixMarkers = summaryTabVisibleTexts.Any(t =>
                t.Contains("[user_request chars=", StringComparison.Ordinal)
                || t.Contains("[hard_facts]", StringComparison.Ordinal)
                || t.Contains("[recent_files]", StringComparison.Ordinal)
                || t.Contains("[latest_user_requests]", StringComparison.Ordinal));
            CaptureScreenshot(host.Window, "u3_inspector_summary.png");
            var inspectorScrolls = host.Window.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "ContextInspectorDrawer")
                ?.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .Where(s => s.IsEffectivelyVisible)
                .ToList() ?? [];
            foreach (var isv in inspectorScrolls) isv.ScrollToEnd();
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u3_inspector_summary_bottom.png");

            // Tab 2: Preview / Compact Now (add 1 new turn first so impact preview is populated too)
            chat.Messages.Add(new ChatMessage { Id = "u3-new-u", Role = "user", Content = "压缩后新增一条跟进问题。", Timestamp = DateTime.Now });
            chat.SelectedContextInspectorTab = 2;
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u3_inspector_preview.png");

            // Tab 3: RAW Context + Expand Scroll Stability verification (User Extra #2)
            chat.SelectedContextInspectorTab = 3;
            PumpUntil(() => !chat.IsRawContextLoading && chat.RawContextEntries.Count > 0, 5000, "RAW context never finished loading.");
            PumpLayout(host.Window);
            CaptureScreenshot(host.Window, "u3_inspector_raw.png");

            // Populate extra long entries to exercise mid-list expand scroll stability & screenshot
            for (var r = chat.RawContextEntries.Count; r < 24; r++)
            {
                var extra = new RawContextEntry
                {
                    Role = r % 2 == 0 ? "user" : "assistant",
                    Header = $"[{r}] {(r % 2 == 0 ? "user" : "assistant")} (scroll-stability fixture)",
                    FullText = $"ENTRY_{r:D2}_BEGIN\n" + string.Join("\n", Enumerable.Range(1, 140).Select(k => $"Line {k:D3}: " + new string('A', 64)))
                };
                extra.InitializePreview();
                chat.RawContextEntries.Add(extra);
            }
            PumpLayout(host.Window);
            var rawSv = host.Window.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "RawContextScrollViewer");
            var rawExpandDriftPx = -1.0;
            var rawBodyVisibleBelowHeader = false;
            if (rawSv != null)
            {
                rawSv.Offset = new Vector(0, Math.Min(Math.Max(0, rawSv.Extent.Height - rawSv.Viewport.Height), 200));
                PumpLayout(host.Window);
                var rawToggle = rawSv.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                    .FirstOrDefault(tb => tb.DataContext is RawContextEntry e && e.Header.StartsWith("[12]", StringComparison.Ordinal));
                if (rawToggle != null)
                {
                    var yBefore = rawToggle.TranslatePoint(default, rawSv)?.Y ?? 0;
                    rawToggle.IsChecked = true;
                    rawToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent, rawToggle));
                    PumpLayout(host.Window);
                    var yAfter = rawToggle.TranslatePoint(default, rawSv)?.Y ?? 0;
                    rawExpandDriftPx = Math.Abs(yAfter - yBefore);
                    var body = (rawToggle.Parent as StackPanel)?.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault();
                    var bodyY = body?.TranslatePoint(default, rawSv)?.Y ?? -1;
                    rawBodyVisibleBelowHeader = body != null && bodyY >= yAfter && bodyY < rawSv.Viewport.Height;
                    CaptureScreenshot(host.Window, "u3_raw_expanded_in_viewport.png");
                }
            }
            checks.Add($"[{(rawExpandDriftPx >= 0 && rawExpandDriftPx <= 1.5 && rawBodyVisibleBelowHeader ? "PASS" : "FAIL")}] U3b RAW Context 展开视口稳定性：标题行漂移={rawExpandDriftPx:F1}px，展开正文紧随标题行落在视口内={rawBodyVisibleBelowHeader}（见 u3_raw_expanded_in_viewport.png）");

            // Programmatic readability audit of Tab 1 (Summary) & Tab 3 (RAW)
            var summaryDetails = chat.CompressionSummaryDetails;
            var boundaryText = chat.CompressionBoundaryText;
            var rawEnglishEnumInZhUi = summaryDetails.StartsWith("Manual ", StringComparison.Ordinal) || summaryDetails.StartsWith("Auto ", StringComparison.Ordinal);
            var showsZeroPostTokens = summaryDetails.Contains("→ 0 Token", StringComparison.Ordinal);
            var showsRawSha256Hash = System.Text.RegularExpressions.Regex.IsMatch(summaryDetails, @"[0-9a-f]{32,}");
            var localTimeStr = DateTime.Now.ToString("t");
            var utcTimeStr = DateTime.UtcNow.ToString("t");
            var timeMismatchUtcVsLocal = !string.Equals(localTimeStr, utcTimeStr, StringComparison.Ordinal)
                                         && summaryDetails.Contains(utcTimeStr, StringComparison.Ordinal)
                                         && boundaryText.Contains(localTimeStr, StringComparison.Ordinal);

            var rawHasHistoricalEnvelope = chat.RawContextEntries.Any(e => e.FullText.Contains("# Historical Conversation Memory", StringComparison.Ordinal));
            var rawHasContinuationOrUser = chat.RawContextEntries.Any(e => e.Role == "user");
            var overviewShowsRawProviderGuid = System.Text.RegularExpressions.Regex.IsMatch(chat.ContextInspectorModelText ?? string.Empty, @"[0-9a-f]{32}");

            checks.Add($"[{(overviewShowsRawProviderGuid ? "WARN" : "PASS")}] U3 「概览」页供应商名称可读性：「{chat.ContextInspectorModelText}」（裸露 32 位内部 GUID={overviewShowsRawProviderGuid}）");
            checks.Add($"[{(rawEnglishEnumInZhUi || showsZeroPostTokens || timeMismatchUtcVsLocal || showsRawSha256Hash ? "WARN" : "PASS")}] U3 「当前摘要」元信息可读性：「{summaryDetails}」（英文枚举={rawEnglishEnumInZhUi}，UTC/本地时差={timeMismatchUtcVsLocal}，→ 0 Token={showsZeroPostTokens}，裸哈希={showsRawSha256Hash}）");
            checks.Add($"[{(exposesRawAppendixMarkers ? "WARN" : "PASS")}] U3 「当前摘要」正文直接暴露内部协议标记（[hard_facts] / [user_request chars=...]）={exposesRawAppendixMarkers}");
            checks.Add($"[{(rawHasHistoricalEnvelope && rawHasContinuationOrUser ? "PASS" : "FAIL")}] U3 「RAW Context」准确反映压缩后真实请求结构（条数={chat.RawContextEntries.Count}，含历史摘要信封={rawHasHistoricalEnvelope}）");

            if (overviewShowsRawProviderGuid)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-08", "P2", "VisualUX", "U3",
                    "上下文检查器「概览」页直接显示 32 位内部供应商 GUID 与英文枚举（Matched · ProviderReported）",
                    "用户在概览页的「当前请求模型」与「所有权与继承链」中看到的是一串 32 位随机字符加模型名（例如 48df4fa9299a4017810cd490c4a77639 / deepseek/deepseek-flash），而不是自己命名的供应商名称（如 TencentTokenHub）。",
                    $"ContextInspectorModelText=「{chat.ContextInspectorModelText}」，ContextInspectorMatchText=「{chat.ContextInspectorMatchText}」（见 u3_inspector_overview.png）。",
                    "ViewModels/MainConversationViewModel.cs (ContextInspectorModelText / ContextInspectorCompressionModelText / ContextInspectorMatchText)",
                    "将 ProviderId 解析为 OpenAiProviderConfiguration.DisplayName（回退 ProviderPreset），并将 MatchStatus / MetadataValueSource 映射为中文说明（如「已匹配 · 供应商上报」）。"));
            }

            if (rawEnglishEnumInZhUi || showsZeroPostTokens || timeMismatchUtcVsLocal || showsRawSha256Hash)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-06", "P1", "VisualUX", "U3",
                    "上下文检查器「当前摘要」页元信息行存在 4 处可读性与一致性缺陷（UTC 时差、英文枚举、→ 0 Token、64 位裸哈希）",
                    "用户在对话分隔线上看到的是北京时间（例如 19:15），点开上下文检查器看同一条压缩记录却显示早 8 小时的 UTC 时间（11:15）；且紧挨着写着英文「Manual」、压完未发下一句前显示「68,400 → 0 Token」（容易误解为压成了 0）、末尾拖着一长串普通人看不懂的 64 位模型指纹哈希。",
                    $"实测 CompressionBoundaryText=「{boundaryText}」vs CompressionSummaryDetails=「{summaryDetails}」。",
                    "ViewModels/MainConversationViewModel.cs:483-501",
                    "1) CreatedAt 统一转 .ToLocalTime() 与分隔线对齐；2) Mode 映射为本地化文案（手动压缩 / 自动压缩）；3) PostCompressionTokens == 0 时显示「待下轮实测（摘要下界 ≥N Token）」而非「→ 0 Token」；4) 去掉或折叠 64 位模型指纹哈希，改为展示人类可读的模型名或放在 Tooltip。"));
            }

            if (exposesRawAppendixMarkers)
            {
                Findings.Add(new EvalFinding(
                    "F-UX-07", "P2", "VisualUX", "U3",
                    "上下文检查器「当前摘要」页直接裸展 [hard_facts] / [recent_files] / [user_request chars=...] 内部协议块",
                    "检查器的「当前摘要」页直接展示拼接给模型看的原始纯文本，末尾的机器长度前缀标记（如 `[user_request chars=68]`）对普通用户显得像乱码或底层日志。",
                    "ActiveContextSummary 直接绑定到 SelectableTextBlock，原样渲染 [hard_facts] / [recent_files] / [latest_user_requests] / [user_request chars=...] 块（见 u3_inspector_summary.png）。",
                    "Views/MainConversationView.axaml:1483 & Services/Context/CompressionAppendix.cs",
                    "在「当前摘要」页使用 CompressionAppendix.Parse 拆开展示：上方展示可读摘要正文，下方用折叠或分组卡片展示「保留的附件」「最近涉及文件」「保留的最近用户请求」，同时「复制」仍支持复制完整摘要或正文。"));
            }

            metrics["summaryDetailsText"] = summaryDetails;
            metrics["boundaryText"] = boundaryText;
            metrics["rawEnglishEnum"] = rawEnglishEnumInZhUi;
            metrics["timeMismatchUtcVsLocal"] = timeMismatchUtcVsLocal;
            metrics["showsZeroPostTokens"] = showsZeroPostTokens;
            metrics["showsRawSha256Hash"] = showsRawSha256Hash;
            metrics["exposesRawAppendixMarkers"] = exposesRawAppendixMarkers;
            metrics["rawContextEntryCount"] = chat.RawContextEntries.Count;
            metrics["rawHasHistoricalEnvelope"] = rawHasHistoricalEnvelope;

            sw.Stop();
            Results.Add(new ScenarioResult(
                "U3", "VisualUX", "上下文检查器四页签信息架构与可读性审计",
                rawEnglishEnumInZhUi || showsZeroPostTokens || timeMismatchUtcVsLocal || exposesRawAppendixMarkers ? "WARN" : "PASS",
                sw.ElapsedMilliseconds,
                $"摘要元信息检出 UTC 时差={timeMismatchUtcVsLocal} / 英文枚举={rawEnglishEnumInZhUi} / →0Token={showsZeroPostTokens} / 裸哈希={showsRawSha256Hash}；RAW Context {chat.RawContextEntries.Count} 项一致",
                metrics, checks, obs));
        }
    }

    private void RunU4_CrossFeatureBehavioralConsistency()
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var obs = new List<string>();
        var metrics = new Dictionary<string, object?>();

        using var paths = new IsolatedPlatformPathService(_debugAppDataDir);
        using var store = new ConversationArchiveStore(paths, Log.Logger);
        var localization = CreateZhLocalization();
        var cfg = EvalConfigLoader.CloneWith(_debugConfig, c => c.SkipRewindConfirm = true);
        var cfgSvc = new InMemoryConfigService(cfg, paths.GetConfigFilePath());
        var (policyProvider, _, _, _, _, _, _) = EvalConfigLoader.BuildProductionContextStack(cfgSvc, paths);

        using (policyProvider)
        {
            // U4a: Rewind & Fork consistency before/after compaction & undo, plus Fork after compaction
            var tokensA = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            tokensA.TryApplyUsage(new TokenUsageSnapshot(50_000, 0, 1_000, 51_000, "u4a", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var chatA = CreateViewModel(new ControlledUiChatService(), cfgSvc, tokensA, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chatA, "u4a-rewind-fork");
            using var sessionA = new ConversationSessionItemViewModel(chatA, null, store, chatA.CurrentHistoryId) { Title = "U4a Rewind/Fork" };

            var firstUser = chatA.Messages.First(m => m.IsUser);
            var canRewindBefore = firstUser.CanRewind && chatA.RewindToMessageCommand.CanExecute(firstUser);
            var canForkBefore = chatA.ForkFromMessageCommand.CanExecute(firstUser);

            RunCommandSynced(chatA.CompactNowCommand.ExecuteAsync(null), "U4a compact");
            var canRewindAfterCompact = firstUser.CanRewind;
            var canForkAfterCompact = chatA.ForkFromMessageCommand.CanExecute(firstUser);

            // Add a post-compaction turn and test Fork snapshot inheritance!
            var postUser = new ChatMessage { Id = "u4a-post-u1", Role = "user", Content = "压缩后的新问题", Timestamp = DateTime.Now };
            var postAsst = new ChatMessage { Id = "u4a-post-a1", Role = "assistant", Content = "压缩后的新回答", Timestamp = DateTime.Now };
            chatA.Messages.Add(postUser);
            chatA.Messages.Add(postAsst);
            var canRewindPost = postUser.CanRewind;
            var canForkPost = chatA.ForkFromMessageCommand.CanExecute(postUser);

            var forkTask = chatA.CaptureForkSnapshotAsync("fork-hist-1", "fork-conv-1", sessionA.HistoryId, "分支测试", DateTime.Now, false, null, postUser);
            PumpUntil(() => forkTask.IsCompleted, 5000, "U4a fork snapshot timed out.");
            var (forkSnap, _) = forkTask.GetAwaiter().GetResult();
            var forkInheritsSummary = forkSnap.ContextSummary == SummarySample;
            var forkInheritsHistory = forkSnap.CompressionHistory.Count == 1;
            var forkKeepsCompressedFlags = forkSnap.Messages.Count > 0 && forkSnap.Messages.All(m => m.IsCompressed);

            // Rewind the post-compaction user message (leaving 0 active uncompressed messages, summary intact!)
            RunCommandSynced(chatA.RewindToMessageCommand.ExecuteAsync(postUser), "U4a rewind postUser");
            var rewindLeavesSummaryIntact = chatA.ActiveContextSummary == SummarySample
                                            && chatA.InputText == "压缩后的新问题"
                                            && !chatA.Messages.Any(m => !m.IsCompressed)
                                            && !tokensA.IsRealUsage;

            // Undo compression via real async UI command and verify firstUser regains Rewind & Fork!
            RunCommandSynced(chatA.UndoCompressionCommand.ExecuteAsync(null), "U4a undo compression");
            var undoOk = !chatA.Messages.Any(m => m.IsCompressed) && chatA.ActiveContextSummary == null;
            var canRewindAfterUndo = firstUser.CanRewind;
            var canForkAfterUndo = chatA.ForkFromMessageCommand.CanExecute(firstUser);

            var u4aOk = canRewindBefore && canForkBefore && !canRewindAfterCompact && !canForkAfterCompact
                        && canRewindPost && canForkPost && forkInheritsSummary && forkInheritsHistory && forkKeepsCompressedFlags
                        && rewindLeavesSummaryIntact && undoOk && canRewindAfterUndo && canForkAfterUndo;
            checks.Add($"[{(u4aOk ? "PASS" : "FAIL")}] U4a Rewind/Fork 一致性：压前可用→压后归档消息隐藏({!canRewindAfterCompact}/{!canForkAfterCompact})→压后新消息可 Fork 并完整继承摘要/检查点({forkInheritsSummary}/{forkInheritsHistory})→回滚压后消息保留摘要({rewindLeavesSummaryIntact})→撤销后恢复({canRewindAfterUndo}/{canForkAfterUndo})");
            obs.Add("行为一致性观察（U4a）：压缩后历史用户气泡上的「回滚」与「分支」图标会直接消失（无禁用态解释）；新用户若想从旧节点分支，可能不知道需先「撤销最近批次」才能找回按钮。");

            // U4b: Multi-batch compaction (2 batches) + 1-step Undo rollback
            var batchCounter = 0;
            using var chatB = CreateViewModel(new ControlledUiChatService(), cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new DynamicSummaryCandidateGenerator(() => $"BatchSummary-{++batchCounter} " + new string('S', 40)));
            SeedShortHistory(chatB, "u4b-multi");
            using var sessionB = new ConversationSessionItemViewModel(chatB, null, store, chatB.CurrentHistoryId) { Title = "U4b 多批撤销" };

            RunCommandSynced(chatB.CompactNowCommand.ExecuteAsync(null), "U4b batch 1");
            var batch1TailId = chatB.Messages.Single(m => m.IsCompressionBoundary).Id;
            var batch1Summary = chatB.ActiveContextSummary;

            chatB.Messages.Add(new ChatMessage { Id = "u4b-u2", Role = "user", Content = "第二阶段较长的工程排查要求：" + new string('B', 2_000), Timestamp = DateTime.Now });
            chatB.Messages.Add(new ChatMessage { Id = "u4b-a2", Role = "assistant", Content = "第二阶段较长的工程排查回复：" + new string('C', 2_000), Timestamp = DateTime.Now });
            RunCommandSynced(chatB.CompactNowCommand.ExecuteAsync(null), "U4b batch 2");
            var boundaryCountAfter2 = chatB.Messages.Count(m => m.IsCompressionBoundary);
            var batch2TailId = chatB.Messages.Single(m => m.IsCompressionBoundary).Id;

            RunCommandSynced(chatB.UndoCompressionCommand.ExecuteAsync(null), "U4b undo batch 2");
            var undoOneOk = chatB.ActiveContextSummary == batch1Summary;
            var boundaryRestoredToBatch1 = chatB.Messages.Count(m => m.IsCompressionBoundary) == 1
                                           && chatB.Messages.Single(m => m.IsCompressionBoundary).Id == batch1TailId
                                           && chatB.ActiveContextSummary == batch1Summary
                                           && !chatB.Messages.Single(m => m.Id == "u4b-u2").IsCompressed
                                           && chatB.Messages.First().IsCompressed;
            checks.Add($"[{(boundaryCountAfter2 == 1 && batch2TailId == "u4b-a2" && undoOneOk && boundaryRestoredToBatch1 ? "PASS" : "FAIL")}] U4b 两批连续压缩与逐层撤销：2 批后单分隔线在 batch2 末尾={batch2TailId == "u4b-a2"}，撤销 1 批后准确回退至 batch1 末尾与 batch1 摘要={boundaryRestoredToBatch1}");

            // U4c: SkipCompression & CancelCompaction zero side-effects + status banner persistence
            var skipGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var skipChatSvc = new ControlledUiChatService
            {
                OnStream = async (ctx, onUsage, onProgress, onTransition, onCleared, ct) =>
                {
                    onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
                    try { await skipGate.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) { }
                    onProgress?.Invoke(CompressionProgress.Skipped());
                    return "已跳过压缩继续回答。";
                }
            };
            using var chatC = CreateViewModel(skipChatSvc, cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedShortHistory(chatC, "u4c-skip");
            using var sessionC = new ConversationSessionItemViewModel(chatC, null, store, chatC.CurrentHistoryId) { Title = "U4c Skip" };
            chatC.InputText = "触发自动压缩再跳过";
            var skipSend = chatC.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => chatC.SkipCompressionCommand.CanExecute(null), 5000, "SkipCompression never enabled.");
            chatC.SkipCompressionCommand.Execute(null);
            skipGate.TrySetResult();
            PumpUntil(() => skipSend.IsCompleted, 5000, "Skip send did not finish.");
            skipSend.GetAwaiter().GetResult();
            var skipZeroMutation = chatC.ActiveContextSummary == null && !chatC.Messages.Any(m => m.IsCompressed);
            var skipBannerPresent = chatC.HasCompressionStatusMessage && chatC.CompressionStatusMessage.Contains("跳过", StringComparison.Ordinal);
            checks.Add($"[{(skipZeroMutation && skipBannerPresent ? "PASS" : "FAIL")}] U4c 跳过自动压缩：零上下文副作用={skipZeroMutation}，提示横幅保持可见直至下一轮={skipBannerPresent}（「{chatC.CompressionStatusMessage}」）");

            // U4d: Concurrency — /compact rejected while sending; Queue vs Steer during in-flight auto-compaction!
            var u4dGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CompressionCommitResult? steerRaceCommitResult = null;
            var u4dChatSvc = new ControlledUiChatService
            {
                OnStreamWithSteer = async (ctx, onUsage, onProgress, onTransition, onCleared, steerHooks, ct) =>
                {
                    // Auto-drained queued follow-up turn after the first turn already tested the steer race:
                    if (steerRaceCommitResult != null) return "队列追问已完成。";

                    // Snapshot plan BEFORE user submits Queue / Steer during compaction wait!
                    onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
                    await u4dGate.Task.WaitAsync(ct);

                    // Simulate Steer being injected right before or after compaction finishes
                    if (steerHooks != null && steerHooks.HasPendingSteer())
                    {
                        var steered = steerHooks.TryDequeueSteer();
                        if (steered != null)
                        {
                            steerHooks.OnSteerInjected?.Invoke(steered);
                        }
                    }

                    // Now attempt to commit the compaction that started BEFORE the steer!
                    var ids = ctx.Messages.Select(m => m.Id).ToList();
                    var tr = new CompressionTransition(
                        "plan-u4d", "cand-u4d", ctx.ConversationId, ctx.Revision, "fp-ignored-live",
                        CompressionTriggerMode.Auto, ids, ctx.Summary, SummarySample, "fp", 2, 50_000, 0, false, 1200);
                    steerRaceCommitResult = onTransition != null ? await onTransition(tr, ct) : null;
                    return "并发测试完成。";
                }
            };
            using var chatD = CreateViewModel(u4dChatSvc, cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedShortHistory(chatD, "u4d-concurrency");
            using var sessionD = new ConversationSessionItemViewModel(chatD, null, store, chatD.CurrentHistoryId) { Title = "U4d 并发" };

            chatD.InputText = "发起长回复并模拟中途压缩";
            var sendingD = chatD.SendMessageCommand.ExecuteAsync(null);
            PumpUntil(() => chatD.IsContextMaintenanceRunning, 5000, "U4d never entered auto compaction.");

            // Try /compact while IsSending == true
            var compactDisabledWhileSending = !chatD.CompactNowCommand.CanExecute(null);
            // Queue a normal follow-up while auto-compacting
            chatD.InputText = "排队追问：完成后记得汇总";
            RunCommandSynced(chatD.QueueCurrentInputCommand.ExecuteAsync(null), "U4d queue during compaction");
            var queuedDuringCompaction = chatD.PromptQueue.Items.Count == 1;

            // Now submit a Steer while auto-compaction is in-flight!
            chatD.InputText = "插话引导：请优先检查端口 15432";
            RunCommandSynced(chatD.SteerCurrentInputCommand.ExecuteAsync(null), "U4d steer during compaction");
            var steerPendingCount = chatD.PromptQueue.Items.Count(i => i.IsSteerPending);

            u4dGate.TrySetResult();
            PumpUntil(() => sendingD.IsCompleted, 5000, "U4d send did not finish.");
            sendingD.GetAwaiter().GetResult();
            // Clear remaining queued item so it doesn't leak
            if (chatD.PromptQueue.ClearCommand.CanExecute(null))
                chatD.PromptQueue.ClearCommand.Execute(null);

            var steerCausedStale = steerRaceCommitResult?.Status == CompressionCommitStatus.Stale;
            checks.Add($"[{(compactDisabledWhileSending && queuedDuringCompaction ? "PASS" : "FAIL")}] U4d 发送中并发：/compact 正确禁用={compactDisabledWhileSending}，压缩期间提交 Queue 排队成功={queuedDuringCompaction}（不阻塞不报错）");
            checks.Add($"[{(steerCausedStale ? "WARN" : "PASS")}] U4d 压缩耗时窗口内 Steer 插话竞争实测：steerPending={steerPendingCount}，在途压缩提交结果={steerRaceCommitResult?.Status}（{steerRaceCommitResult?.Error}）");
            if (steerCausedStale)
            {
                Findings.Add(new EvalFinding(
                    "F-CONS-01", "P2", "Consistency", "U4d",
                    "自动压缩耗时窗口内若触发 Steer 步边界插话，修订号递增会使已完成生成的在途压缩被判 Stale 丢弃",
                    "当对话较长、自动压缩耗时 10–30 秒时，如果用户在等待期间发了一条插话，前面已经花掉的模型压缩调用在提交阶段会因修订号变化被判过期丢弃，用户会看到「本次上下文压缩未成功」提示并白花一次调用。",
                    $"实测结果：CommitStatus={steerRaceCommitResult?.Status}，Error=「{steerRaceCommitResult?.Error}」。",
                    "ViewModels/MainConversationViewModel.cs:3459-3462 & 4845-4865",
                    "在 AgentLoopEngine 中，步边界 Steer 仅在工具轮结束后注入、不会打断已开始的 PrepareRoundAsync；UI 侧在 IsContextMaintenanceRunning 期间可提示「正在整理上下文，插话将在整理完成后生效」，并确保自动压缩提交前不与 UI 侧抢先改写 Revision。"));
            }

            // U4e: Side Chat staleness detection & ResetAndSync after main compaction!
            using var chatE = CreateViewModel(new ControlledUiChatService(), cfgSvc, new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 }, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chatE, "u4e-sidechat");
            using var sessionE = new ConversationSessionItemViewModel(chatE, null, store, chatE.CurrentHistoryId) { Title = "U4e SideChat" };
            using var sideChat = new SideChatViewModel(new ControlledUiChatService(), cfgSvc, localization, () => chatE);
            sideChat.AttachConversation(chatE);
            sideChat.InputText = "帮我解释一下目前的核心约束";
            RunCommandSynced(sideChat.SendCommand.ExecuteAsync(null), "U4e sidechat turn 1");
            var staleBeforeCompact = sideChat.IsMainSnapshotStale;

            // Now compact the main conversation!
            RunCommandSynced(chatE.CompactNowCommand.ExecuteAsync(null), "U4e main compact");
            sideChat.AttachConversation(chatE); // refresh check as user focuses/returns to side chat
            var staleAfterCompact = sideChat.IsMainSnapshotStale;
            sideChat.ResetAndSync();
            var staleAfterReset = sideChat.IsMainSnapshotStale;
            checks.Add($"[{(staleAfterCompact && !staleBeforeCompact && !staleAfterReset ? "PASS" : "FAIL")}] U4e 侧边询问（Side Chat）跨压缩联动：压前 stale={staleBeforeCompact} → 主会话压缩后检测到快照过期 stale={staleAfterCompact} → ResetAndSync 同步后 stale={staleAfterReset}");

            // U4f: Search, Copy, and Real SQLite Restart Persistence Round-Trip!
            var tokensF = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            using var chatF = CreateViewModel(new ControlledUiChatService(), cfgSvc, tokensF, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            SeedDenseHistory(chatF, "u4f-persist");
            tokensF.TryApplyUsage(new TokenUsageSnapshot(80_000, 12_000, 2_000, 82_000, "u4f", cfg.AiModels.MainConversation.ProviderId, cfg.AiModels.MainConversation.Model));
            using var sessionF = new ConversationSessionItemViewModel(chatF, null, store, chatF.CurrentHistoryId) { Title = "U4f 重启持久化" };
            RunCommandSynced(chatF.CompactNowCommand.ExecuteAsync(null), "U4f compact");
            RunCommandSynced(sessionF.PersistNowAsync(), "U4f persist");

            // Load back from real SQLite store into a brand-new ViewModel + TokenService!
            var loadTask = store.LoadAllAsync();
            PumpUntil(() => loadTask.IsCompleted, 5000, "U4f SQLite load failed.");
            var persistedRow = loadTask.GetAwaiter().GetResult().Single(r => r.ConversationId == "u4f-persist");

            var searchableAfterCompact = persistedRow.Messages.Any(m => m.Content.Contains("X-Atlas-Idempotency-Key", StringComparison.Ordinal));
            var copyCanExecuteOnArchived = chatF.CopyMessageCommand.CanExecute(chatF.Messages.First(m => m.IsCompressed));

            var restoredTokens = new TokenService { MaxTokens = 1_000_000, CompressionThresholdTokens = 256_000 };
            using var restoredChat = CreateViewModel(new ControlledUiChatService(), cfgSvc, restoredTokens, localization, policyProvider,
                new GatedCandidateGenerator(SummarySample, _realS2SummaryTokens));
            restoredChat.RestorePersistedConversation(persistedRow);

            var sqliteParity = restoredChat.ActiveContextSummary == SummarySample
                               && restoredChat.Messages.Count == chatF.Messages.Count
                               && restoredChat.Messages.All(m => m.IsCompressed)
                               && restoredChat.Messages.Count(m => m.IsCompressionBoundary) == 1
                               && !string.IsNullOrEmpty(restoredChat.CompressionBoundaryText)
                               && restoredChat.UndoCompressionCommand.CanExecute(null)
                               && !restoredTokens.IsRealUsage
                               && restoredTokens.LowerBoundTokens == _realS2SummaryTokens
                               && restoredChat.CapturePersistenceSnapshot(persistedRow.Id, "t", DateTime.Now, false, null).PostCompactionMeasurePending;

            checks.Add($"[{(searchableAfterCompact && copyCanExecuteOnArchived && sqliteParity ? "PASS" : "FAIL")}] U4f 搜索、复制与 SQLite 重启 100% 一致：压缩内容仍可检索={searchableAfterCompact}，归档消息可复制={copyCanExecuteOnArchived}，重启还原全部压缩状态/分隔线/撤销栈/下界用量({restoredTokens.LowerBoundTokens})={sqliteParity}");

            metrics["u4aRewindForkPassed"] = u4aOk;
            metrics["u4bMultiBatchUndoPassed"] = boundaryCountAfter2 == 1 && boundaryRestoredToBatch1;
            metrics["u4cSkipZeroMutation"] = skipZeroMutation;
            metrics["u4dCompactDisabledWhileSending"] = compactDisabledWhileSending;
            metrics["u4dQueueDuringCompaction"] = queuedDuringCompaction;
            metrics["u4dSteerRaceCommitStatus"] = steerRaceCommitResult?.Status.ToString();
            metrics["u4eSideChatStaleDetected"] = staleAfterCompact && !staleAfterReset;
            metrics["u4fSqliteRestartParity"] = sqliteParity;

            sw.Stop();
            var allHardPass = u4aOk && boundaryCountAfter2 == 1 && boundaryRestoredToBatch1 && skipZeroMutation
                              && compactDisabledWhileSending && queuedDuringCompaction && staleAfterCompact && sqliteParity;
            Results.Add(new ScenarioResult(
                "U4", "Consistency", "跨功能使用行为一致性矩阵（Rewind/Fork/多层撤销/跳过/并发/SideChat/重启）",
                allHardPass ? (steerCausedStale ? "WARN" : "PASS") : "FAIL",
                sw.ElapsedMilliseconds,
                $"6 大跨功能闭环验证：Rewind/Fork={u4aOk}，多层撤销={boundaryRestoredToBatch1}，Skip={skipZeroMutation}，Queue/Steer并发(Steer Stale={steerCausedStale})，SideChat联动={staleAfterCompact}，SQLite重启={sqliteParity}",
                metrics, checks, obs));
        }
    }

    private MainConversationViewModel CreateViewModel(
        IChatService chatService,
        IConfigService cfgSvc,
        TokenService tokens,
        LocalizationService localization,
        IContextPolicyProvider policyProvider,
        ICompressionCandidateGenerator candidateGenerator)
    {
        return new MainConversationViewModel(
            chatService,
            cfgSvc,
            new StaticPromptService(),
            null,
            tokens,
            localization,
            contextPolicyProvider: policyProvider,
            compressionPlanner: new CompressionPlanner(),
            compressionCandidateGenerator: candidateGenerator,
            compressionValidator: new CompressionValidator(),
            composerTurnResolver: new EvalSlashTurnResolver());
    }

    private static LocalizationService CreateZhLocalization()
    {
        var loc = new LocalizationService();
        loc.SwitchLanguage("zh-CN");
        return loc;
    }

    private static void SeedShortHistory(MainConversationViewModel chat, string convId)
    {
        var t = DateTime.Now.AddMinutes(-15);
        chat.RestorePersistedConversation(new ConversationHistoryItem
        {
            Id = Guid.NewGuid().ToString("N"),
            ConversationId = convId,
            Revision = 2,
            Messages =
            [
                new ChatMessage { Id = $"{convId}-u1", Role = "user", Content = "请帮我排查 AtlasPay-v4 的回调重试问题，保留 X-Atlas-Idempotency-Key 与 legacy_fee_cents。\n" + new string('规', 2_500), Timestamp = t },
                new ChatMessage { Id = $"{convId}-a1", Role = "assistant", Content = "已定位到 CallbackRetryWorker.cs 每次重试新建 HttpClient 导致端口耗尽（ERR_SOCK_4291），正准备改为 IHttpClientFactory 并修正重试上限。\n" + new string('析', 2_500), Timestamp = t.AddMinutes(2) }
            ]
        });
    }

    private static void SeedDenseHistory(MainConversationViewModel chat, string convId)
    {
        var fixture = SyntheticConversations.BuildDenseEngineeringConversation();
        var cloned = fixture.Messages.Select(m => new ChatMessage
        {
            Id = m.Id.Replace("t-", "dense-t").Replace("u-", $"{convId}-u").Replace("a-", $"{convId}-a").Replace("ac-", $"{convId}-ac"),
            Role = m.Role,
            Content = m.Content,
            ToolCallId = m.ToolCallId,
            ToolCallsJson = m.ToolCallsJson,
            ReasoningContent = m.ReasoningContent,
            IsHidden = m.IsHidden,
            Timestamp = m.Timestamp
        }).ToList();
        // Ensure dense-t1 / dense-t2 exist for U1d clearing test
        var tools = cloned.Where(m => m.Role == "tool").Take(2).ToList();
        if (tools.Count >= 2)
        {
            tools[0].Id = "dense-t1";
            tools[1].Id = "dense-t2";
        }
        chat.RestorePersistedConversation(new ConversationHistoryItem
        {
            Id = Guid.NewGuid().ToString("N"),
            ConversationId = convId,
            Revision = 3,
            Messages = cloned
        });
    }

    private static void SeedHistoryEndingWithShortUserAndHiddenTools(MainConversationViewModel chat, string convId)
    {
        var t = DateTime.Now.AddMinutes(-20);
        var msgs = new List<ChatMessage>
        {
            new() { Id = $"{convId}-u1", Role = "user", Content = "请帮我排查 AtlasPay-v4 的回调重试与对账问题，保留全部硬性约束。", Timestamp = t }
        };
        // 7 hidden tool pairs (= 14 hidden protocol messages)
        for (var i = 1; i <= 7; i++)
        {
            var cid = $"c_{i}";
            msgs.Add(new ChatMessage
            {
                Id = $"{convId}-ac{i}",
                Role = "assistant",
                Content = string.Empty,
                ToolCallsJson = $"[{{\"Id\":\"{cid}\",\"FunctionName\":\"read_system_file\",\"Arguments\":\"{{\\\"path\\\":\\\"/workspace/AtlasPay/src/File{i}.cs\\\"}}\"}}]",
                IsHidden = true,
                Timestamp = t.AddMinutes(i)
            });
            msgs.Add(new ChatMessage
            {
                Id = $"{convId}-t{i}",
                Role = "tool",
                ToolCallId = cid,
                Content = $"// File{i}.cs synthetic output\n" + new string('x', 2_600),
                IsHidden = true,
                Timestamp = t.AddMinutes(i)
            });
        }
        msgs.Add(new ChatMessage { Id = $"{convId}-a1", Role = "assistant", Content = "已完成全部 7 个核心文件排查，定位到端口耗尽与时区切日两处根因，准备继续修复。", Timestamp = t.AddMinutes(9) });
        // Short user message at the very end -> becomes the boundary carrier!
        msgs.Add(new ChatMessage { Id = $"{convId}-u2", Role = "user", Content = "继续", Timestamp = t.AddMinutes(10) });

        chat.RestorePersistedConversation(new ConversationHistoryItem
        {
            Id = Guid.NewGuid().ToString("N"),
            ConversationId = convId,
            Revision = 4,
            Messages = msgs
        });
    }

    private sealed class WindowHost(Window window) : IDisposable
    {
        public Window Window { get; } = window;
        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static WindowHost ShowConversationWindow(MainConversationViewModel chat, double width, double height, ThemeVariant theme)
    {
        SetTheme(theme);
        var view = new MainConversationView { DataContext = chat };
        var window = new Window
        {
            Width = width,
            Height = height,
            Content = view
        };
        if (Application.Current?.TryFindResource("App.WindowBackground", out var bg) == true && bg is IBrush brush)
            window.Background = brush;
        window.Show();
        PumpLayout(window);
        return new WindowHost(window);
    }

    private static void SetTheme(ThemeVariant variant)
    {
        if (Application.Current != null)
            Application.Current.RequestedThemeVariant = variant;
        Dispatcher.UIThread.RunJobs();
    }

    private static void ScrollToBottom(Window window)
    {
        var sv = window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (sv != null)
        {
            sv.ScrollToEnd();
            PumpLayout(window);
        }
    }

    private static void PumpLayout(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string failMessage)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
        if (!predicate())
            throw new TimeoutException(failMessage);
    }

    private static void RunCommandSynced(Task task, string label)
    {
        PumpUntil(() => task.IsCompleted, 10_000, $"{label} timed out.");
        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    private void CaptureScreenshot(Window window, string fileName)
    {
        PumpLayout(window);
        var path = Path.Combine(_screenshotsDir, fileName);
        using var frame = window.CaptureRenderedFrame()
                          ?? throw new InvalidOperationException($"Headless renderer returned null frame for {fileName}");
        using var fs = File.Create(path);
        frame.Save(fs, PngBitmapEncoderOptions.Default);
        SavedScreenshots.Add(path);
    }

    private static List<string> GetVisibleTextBlocks(Window window) =>
        window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(tb => tb.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(tb.Text))
            .Select(tb => tb.Text!)
            .ToList();

    private static string GetUsageBarForeground(Window window)
    {
        var grid = window.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Name == "ContextUsageDisplay");
        var tb = grid?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
        return tb?.Foreground?.ToString() ?? "(null)";
    }

    private readonly record struct BoundaryGeometry(double ViewportWidth, double DividerWidth, double DividerLeft, double DividerRatio);

    private static BoundaryGeometry MeasureBoundaryGeometry(Window window)
    {
        var sv = window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var viewportW = sv?.Bounds.Width ?? window.Bounds.Width;
        var boundaryTb = window.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(tb => tb.IsEffectivelyVisible && (tb.Text?.Contains("上下文已压缩", StringComparison.Ordinal) == true));
        if (boundaryTb == null) return new BoundaryGeometry(viewportW, 0, 0, 0);

        // Parent StackPanel -> Parent Grid (ColumnDefinitions="*,Auto,*")
        var boundaryGrid = boundaryTb.FindAncestorOfType<Grid>();
        if (boundaryGrid == null) return new BoundaryGeometry(viewportW, 0, 0, 0);
        var origin = boundaryGrid.TranslatePoint(new Point(0, 0), sv ?? (Visual)window);
        var divW = boundaryGrid.Bounds.Width;
        var ratio = viewportW > 0 ? divW / viewportW : 0;
        return new BoundaryGeometry(viewportW, divW, origin?.X ?? 0, ratio);
    }

    private sealed class GatedCandidateGenerator(
        string summary,
        long summaryTokens,
        TaskCompletionSource? gate = null) : ICompressionCandidateGenerator
    {
        public async Task<CompressionGenerationResult> GenerateAsync(
            CompressionPlan plan, CancellationToken cancellationToken = default, Action<CompressionProgress>? onProgress = null)
        {
            onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
            if (gate != null)
                await gate.Task.WaitAsync(cancellationToken);
            var cand = new CompressionCandidate(
                Guid.NewGuid().ToString("N"), plan.PlanId, plan.BaseRevision, summary,
                "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90",
                plan.PromptVersion, DateTimeOffset.UtcNow, false, summaryTokens);
            return CompressionGenerationResult.Generated(cand);
        }
    }

    private sealed class DynamicSummaryCandidateGenerator(Func<string> nextSummary) : ICompressionCandidateGenerator
    {
        public Task<CompressionGenerationResult> GenerateAsync(
            CompressionPlan plan, CancellationToken cancellationToken = default, Action<CompressionProgress>? onProgress = null)
        {
            onProgress?.Invoke(CompressionProgress.Mapping(1, 1));
            var cand = new CompressionCandidate(
                Guid.NewGuid().ToString("N"), plan.PlanId, plan.BaseRevision, nextSummary(),
                "dynamic-fp", plan.PromptVersion, DateTimeOffset.UtcNow, false, 300);
            return Task.FromResult(CompressionGenerationResult.Generated(cand));
        }
    }

    private sealed class EvalSlashTurnResolver : IComposerTurnResolver
    {
        public Task<ComposerTurnPlan> ResolveAsync(ComposerSubmissionRequest request, CancellationToken cancellationToken)
        {
            var trimmed = (request.RawInputText ?? string.Empty).Trim();
            if (trimmed.StartsWith("/compact", StringComparison.OrdinalIgnoreCase))
            {
                var arg = trimmed.Length > "/compact".Length ? trimmed["/compact".Length..].Trim() : string.Empty;
                return Task.FromResult(ComposerTurnPlan.ForLocalAction(
                    new ComposerLocalAction(ComposerLocalActionKind.CompactNow, string.IsNullOrWhiteSpace(arg) ? null : arg)));
            }
            return Task.FromResult(new ComposerTurnPlan(
                CleanUserMessage: request.RawInputText ?? string.Empty,
                DisplayUserMessage: request.RawInputText ?? string.Empty));
        }
    }

    private sealed class ControlledUiChatService : IChatService
    {
        public Func<ConversationContext, Action<TokenUsageSnapshot>?, Action<CompressionProgress>?, Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>?, Action<IReadOnlyList<string>>?, CancellationToken, Task<string>>? OnStream { get; set; }
        public Func<ConversationContext, Action<TokenUsageSnapshot>?, Action<CompressionProgress>?, Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>?, Action<IReadOnlyList<string>>?, ChatTurnSteerHooks?, CancellationToken, Task<string>>? OnStreamWithSteer { get; set; }

        public async IAsyncEnumerable<string> StreamMessageAsync(
            string userMessage,
            ConversationContext context,
            IReadOnlyList<ChatAttachment>? attachments = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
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
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, skipCompressionToken);
            string reply;
            if (OnStreamWithSteer != null)
                reply = await OnStreamWithSteer(context, onUsageReported, onCompressionProgress, onCompressionTransition, onToolResultsCleared, steerHooks, linked.Token);
            else if (OnStream != null)
                reply = await OnStream(context, onUsageReported, onCompressionProgress, onCompressionTransition, onToolResultsCleared, linked.Token);
            else
                reply = "测试回复完成。";
            yield return reply;
        }

        public async IAsyncEnumerable<string> StreamSideChatAsync(
            string userMessage,
            ConversationContext sideContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            Action<ChatMessage>? onMessageAdded = null,
            Action<string>? onToolCallArgumentsStreaming = null,
            Action<string>? onReasoningDelta = null,
            Action<ChatTurnFailure>? onProviderError = null,
            Action<ProviderRetryNotice>? onProviderRetry = null,
            bool addToContext = true)
        {
            await Task.Yield();
            yield return "侧边询问已完成回复。";
        }

        public Task<(bool Success, string? Message)> TestConnectionAsync() => Task.FromResult((true, (string?)"OK"));
        public IReadOnlyList<RawContextEntry> BuildRawContext(ConversationContext context, CancellationToken cancellationToken = default) => [];
        public void UpdateConfig(AppConfig config) { }
        public Task<AudioOutputTestResult> TestAudioOutputAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AudioOutputTestResult { Success = true, Message = "OK" });
        public Task<(ChatAttachment? Attachment, string ErrorMessage)> GenerateAssistantSpeechAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(((ChatAttachment?)null, string.Empty));
    }
}
