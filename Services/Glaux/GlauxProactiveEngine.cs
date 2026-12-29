using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 后台自主静默探索与主动关怀引擎：
/// - 消费 <see cref="IGlauxSystemObserver"/> 信号，执行去重冷却、每日次数/Token 预算硬门槛、一键暂停门控、
///   低优先级 Companion 分诊（严守仓库约定：辅助角色不发送 temperature）与隔离静默探索；
/// - 识别高频重复手工指令并在巡检中主动建议转为定时任务；
/// - 遵守勿扰时段与专注免打扰礼仪：期间后台探索可照常记录，仅抑制外部系统通知打断。
/// </summary>
public sealed class GlauxProactiveEngine : IGlauxProactiveEngine
{
    public const string ProactiveNotificationKey = "athena.glaux.proactive";

    private readonly IConfigService _configService;
    private readonly IGlauxSystemObserver _observer;
    private readonly IGlauxAgentService _agentService;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAuditLedger _auditLedger;
    private readonly IGlauxNoteStore _noteStore;
    private readonly ILogger _logger;
    private readonly ISystemNotificationService? _notifications;
    private readonly IAppForegroundProbe? _foregroundProbe;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<GlauxObservedSignal, CancellationToken, Task<bool>>? _triageOverride;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signalGate = new(1, 1);
    private CancellationTokenSource? _lifetime;
    private bool _isRunning;
    private bool _disposed;

    public bool IsRunning => Volatile.Read(ref _isRunning);

    public GlauxProactiveEngine(
        IConfigService configService,
        IGlauxSystemObserver observer,
        IGlauxAgentService agentService,
        IGlauxThreadStore threadStore,
        IGlauxAuditLedger auditLedger,
        IGlauxNoteStore noteStore,
        ILogger logger,
        ISystemNotificationService? notifications = null,
        IAppForegroundProbe? foregroundProbe = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<GlauxObservedSignal, CancellationToken, Task<bool>>? triageOverride = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _agentService = agentService ?? throw new ArgumentNullException(nameof(agentService));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _auditLedger = auditLedger ?? throw new ArgumentNullException(nameof(auditLedger));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxProactiveEngine>();
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _triageOverride = triageOverride;
    }

    public void Start()
    {
        if (_disposed || _isRunning) return;
        _isRunning = true;
        _lifetime = new CancellationTokenSource();
        _observer.SignalObserved += OnSignalObserved;
        _observer.Start();
        _logger.Information("GlauxProactiveEngine started");
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;
        _observer.SignalObserved -= OnSignalObserved;
        _observer.Stop();
        var cts = _lifetime;
        _lifetime = null;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        cts?.Dispose();
        _logger.Information("GlauxProactiveEngine stopped");
    }

    public async Task<GlauxBudgetCheckResult> CheckDailyBudgetAsync(
        DateOnly localDate,
        GlauxConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var usage = await _auditLedger.GetDailyBudgetUsageAsync(localDate, cancellationToken).ConfigureAwait(false);
        var runLimit = Math.Max(0, config.MaxDailyAutonomousRuns);
        var tokLimit = Math.Max(0L, config.MaxDailyAutonomousTokens);

        if (runLimit > 0 && usage.AutonomousRuns >= runLimit)
        {
            return new GlauxBudgetCheckResult(
                Allowed: false,
                RunsUsedToday: usage.AutonomousRuns,
                RunsLimit: runLimit,
                TokensUsedToday: usage.AutonomousTokens,
                TokensLimit: tokLimit,
                DenyReason: $"今日静默探索次数已达上限（{usage.AutonomousRuns}/{runLimit}）");
        }

        if (tokLimit > 0 && usage.AutonomousTokens >= tokLimit)
        {
            return new GlauxBudgetCheckResult(
                Allowed: false,
                RunsUsedToday: usage.AutonomousRuns,
                RunsLimit: runLimit,
                TokensUsedToday: usage.AutonomousTokens,
                TokensLimit: tokLimit,
                DenyReason: $"今日静默探索 Token 预算已达上限（{usage.AutonomousTokens:N0}/{tokLimit:N0}）");
        }

        return new GlauxBudgetCheckResult(
            Allowed: true,
            RunsUsedToday: usage.AutonomousRuns,
            RunsLimit: runLimit,
            TokensUsedToday: usage.AutonomousTokens,
            TokensLimit: tokLimit,
            DenyReason: null);
    }

    public bool IsWithinQuietHours(DateTimeOffset localTime, GlauxConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.QuietHoursEnabled) return false;
        if (!GlauxSystemObserver.TryParseHourMinute(config.QuietHoursStart, out var start)
            || !GlauxSystemObserver.TryParseHourMinute(config.QuietHoursEnd, out var end))
            return false;

        var nowMin = localTime.Hour * 60 + localTime.Minute;
        var startMin = start.Hour * 60 + start.Minute;
        var endMin = end.Hour * 60 + end.Minute;

        if (startMin == endMin) return false;
        return startMin < endMin
            ? nowMin >= startMin && nowMin < endMin
            : nowMin >= startMin || nowMin < endMin;
    }

    public async Task<GlauxProactiveDecision> HandleSignalAsync(
        GlauxObservedSignal signal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var appConfig = _configService.Load();
        var config = appConfig.Glaux;
        if (!config.Enabled || !config.FullAutonomyConfirmed)
            return new GlauxProactiveDecision(false, false, "Glaux is disabled or not yet confirmed.");

        var nowUtc = _utcNow();
        var localNow = nowUtc.ToLocalTime();

        // 1. 一次性提醒直达（不受暂停自主探索或每日静默预算限制，这是用户亲手设定的提醒）
        if (signal.Kind == GlauxSignalKind.ReminderDue)
        {
            return await DeliverDueReminderAsync(signal, config, localNow, cancellationToken).ConfigureAwait(false);
        }

        if (config.AutonomousPaused)
            return new GlauxProactiveDecision(false, false, "Glaux autonomous activity is paused.");

        var isBriefing = signal.Kind is GlauxSignalKind.MorningBriefing or GlauxSignalKind.EveningBriefing;
        if (!isBriefing && !config.ProactiveEnabled)
            return new GlauxProactiveDecision(false, false, "Glaux proactivity is disabled.");

        // 2. 去重冷却（避免同一工作区抖动或磁盘告警反复触发）
        var cooldown = GetCooldownForSignal(signal.Kind);
        if (_cooldowns.TryGetValue(signal.DedupKey, out var lastHandled) && (nowUtc - lastHandled) < cooldown)
        {
            return new GlauxProactiveDecision(false, false, $"Signal '{signal.DedupKey}' is within cooldown.");
        }

        // 3. 每日静默探索次数与 Token 预算硬闸门（0 = 不限；默认 12 次 / 1,000,000 tokens）
        if (!isBriefing)
        {
            var budget = await CheckDailyBudgetAsync(DateOnly.FromDateTime(localNow.DateTime), config, cancellationToken).ConfigureAwait(false);
            if (!budget.Allowed)
            {
                _logger.Information("Glaux skipped autonomous signal {Kind}: {Reason}", signal.Kind, budget.DenyReason);
                return new GlauxProactiveDecision(false, false, budget.DenyReason ?? "Daily autonomous budget reached.");
            }
        }

        await _signalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 二次复核冷却与预算（串行门内）
            if (_cooldowns.TryGetValue(signal.DedupKey, out lastHandled) && (nowUtc - lastHandled) < cooldown)
                return new GlauxProactiveDecision(false, false, $"Signal '{signal.DedupKey}' already handled.");

            if (!isBriefing)
            {
                var budgetRecheck = await CheckDailyBudgetAsync(DateOnly.FromDateTime(localNow.DateTime), config, cancellationToken).ConfigureAwait(false);
                if (!budgetRecheck.Allowed)
                    return new GlauxProactiveDecision(false, false, budgetRecheck.DenyReason ?? "Daily autonomous budget reached.");
            }

            // 4. 低优先级信号先走轻量 Companion 分诊（严禁发 temperature）
            if (!signal.HighPriority && !isBriefing)
            {
                var worthExploring = await TriageLowPrioritySignalAsync(appConfig, signal, cancellationToken).ConfigureAwait(false);
                if (!worthExploring)
                {
                    _cooldowns[signal.DedupKey] = nowUtc;
                    return new GlauxProactiveDecision(false, false, "Companion triage decided no exploration needed.");
                }
            }

            _cooldowns[signal.DedupKey] = nowUtc;

            // 5. 组装隔离探索指令并执行
            var (triggerSource, cardKind, prompt) = await BuildTriggerPromptAsync(signal, cancellationToken).ConfigureAwait(false);
            var turnResult = await _agentService.RunSilentAutonomousTurnAsync(
                prompt,
                triggerSource,
                cardKind,
                metadataJson: null,
                cancellationToken).ConfigureAwait(false);

            var notified = false;
            if (turnResult.Succeeded && turnResult.PersistedMessage != null)
            {
                notified = await TryNotifyUserAsync(
                    title: isBriefing ? "Glaux 简报" : "Glaux",
                    body: turnResult.PersistedMessage.Content,
                    highPriority: signal.HighPriority,
                    config: config,
                    localNow: localNow,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return new GlauxProactiveDecision(
                Executed: turnResult.Succeeded,
                NotifiedUser: notified,
                Reason: turnResult.Succeeded
                    ? (turnResult.PersistedMessage != null ? "Actionable update posted." : "Silent exploration finished with [NO_ACTION].")
                    : (turnResult.Error ?? "Silent turn failed."),
                PostedMessage: turnResult.PersistedMessage);
        }
        finally
        {
            _signalGate.Release();
        }
    }

    private async Task<GlauxProactiveDecision> DeliverDueReminderAsync(
        GlauxObservedSignal signal,
        GlauxConfig config,
        DateTimeOffset localNow,
        CancellationToken cancellationToken)
    {
        var text = $"到点提醒：{signal.Summary}";
        var record = await _threadStore.AppendMessageAsync(new GlauxMessageRecord(
            SeqId: 0,
            Id: Guid.NewGuid().ToString("N"),
            Role: "assistant",
            Kind: GlauxMessageKind.ProactiveCard,
            TriggerSource: GlauxTriggerSource.ScheduledTask,
            Content: text,
            ToolCallId: null,
            ToolCallsJson: null,
            ReasoningContent: null,
            MetadataJson: null,
            TimestampUtc: _utcNow(),
            ChapterId: null,
            IsClearedToolResult: false), cancellationToken).ConfigureAwait(false);

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: Guid.NewGuid().ToString("N"),
            SeqId: 0,
            TimestampUtc: _utcNow(),
            TriggerSource: GlauxTriggerSource.ScheduledTask,
            ActionType: "reminder_fired",
            ToolName: null,
            TargetType: "note",
            TargetId: signal.RelatedId,
            Summary: text,
            ArgumentsPreview: null,
            ResultSummary: "delivered",
            Succeeded: true,
            DurationMs: 0,
            RecycleBinId: null,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        var notified = await TryNotifyUserAsync("Glaux 提醒", signal.Summary, highPriority: true, config, localNow, cancellationToken).ConfigureAwait(false);
        return new GlauxProactiveDecision(true, notified, "Reminder delivered.", record);
    }

    private async Task<bool> TriageLowPrioritySignalAsync(
        AppConfig appConfig,
        GlauxObservedSignal signal,
        CancellationToken cancellationToken)
    {
        if (_triageOverride != null)
        {
            return await _triageOverride(signal, cancellationToken).ConfigureAwait(false);
        }

        EffectiveOpenAiModel effective;
        try
        {
            effective = OpenAiModelRuntimeFactory.Resolve(appConfig, AiModelRole.Companion);
        }
        catch
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return true;
        }

        try
        {
            var client = OpenAiModelRuntimeFactory.CreateClient(effective, Math.Min(appConfig.Timeout, 30));
            var chatClient = client.GetChatClient(effective.Model);
            // 严守仓库约定：Companion 属于辅助角色，effective.Temperature 恒为 null，绝不传 temperature。
            var options = new ChatCompletionOptions
            {
                Temperature = (float?)effective.Temperature,
                MaxOutputTokenCount = 32
            };

            var response = await chatClient.CompleteChatAsync(
                [
                    OpenAI.Chat.ChatMessage.CreateSystemMessage("You triage background signals for Glaux. Reply YES if this warrants a brief silent autonomous check, or NO if it is routine noise."),
                    OpenAI.Chat.ChatMessage.CreateUserMessage($"Signal kind: {signal.Kind}\nSummary: {signal.Summary}")
                ],
                options,
                cancellationToken).ConfigureAwait(false);

            var reply = string.Concat(response.Value.Content.Select(p => p.Text)).Trim();
            return reply.StartsWith("YES", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Companion triage failed; defaulting to allow exploration");
            return true;
        }
    }

    private async Task<(GlauxTriggerSource Source, GlauxMessageKind Kind, string Prompt)> BuildTriggerPromptAsync(
        GlauxObservedSignal signal,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        switch (signal.Kind)
        {
            case GlauxSignalKind.MorningBriefing:
            {
                var notes = await _noteStore.ListAsync(includeCompleted: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                sb.AppendLine("Generate a concise, plain-language morning briefing for the user.");
                sb.AppendLine("Check pending notes/reminders, recent cron task outcomes, and any notable unfinished items. Keep it scannable (under 8 bullets).");
                if (notes.Count > 0)
                {
                    sb.AppendLine("Active notes/reminders:");
                    foreach (var n in notes.Take(10))
                        sb.AppendLine($"- [{n.Kind}] {n.Content}");
                }
                return (GlauxTriggerSource.Briefing, GlauxMessageKind.BriefingCard, sb.ToString());
            }
            case GlauxSignalKind.EveningBriefing:
            {
                var recentAudit = await _auditLedger.QueryAsync(limit: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
                sb.AppendLine("Generate a concise end-of-day recap for the user.");
                sb.AppendLine("Summarize what was completed today, any remaining loose ends or uncommitted changes worth noting, and tomorrow's top reminders.");
                if (recentAudit.Count > 0)
                {
                    sb.AppendLine("Recent Glaux actions today:");
                    foreach (var a in recentAudit.Take(10))
                        sb.AppendLine($"- {a.Summary}");
                }
                return (GlauxTriggerSource.Briefing, GlauxMessageKind.BriefingCard, sb.ToString());
            }
            case GlauxSignalKind.PeriodicExploration:
            {
                var repeated = await DetectRepeatedManualPatternsAsync(cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"Background signal: {signal.Summary}");
                sb.AppendLine("Silently check if there are stalled/failed sessions, important workspace changes, or overdue tasks worth acting on or summarizing.");
                if (repeated.Count > 0)
                {
                    sb.AppendLine("Potential repeated manual patterns observed (consider suggesting turning one into a scheduled Cron task if helpful):");
                    foreach (var p in repeated)
                        sb.AppendLine($"- {p}");
                }
                sb.AppendLine("If nothing actionable is found, reply with exactly `[NO_ACTION]`.");
                return (GlauxTriggerSource.ProactiveExploration, GlauxMessageKind.ProactiveCard, sb.ToString());
            }
            case GlauxSignalKind.CronFailed:
            case GlauxSignalKind.SessionFailed:
            case GlauxSignalKind.DiskSpaceLow:
            {
                sb.AppendLine($"High-priority system signal: {signal.Summary}");
                if (!string.IsNullOrWhiteSpace(signal.WorkspaceId))
                    sb.AppendLine($"WorkspaceId: {signal.WorkspaceId}");
                if (!string.IsNullOrWhiteSpace(signal.RelatedId))
                    sb.AppendLine($"RelatedId: {signal.RelatedId}");
                sb.AppendLine("Inspect the root cause directly, take safe corrective action if clear, and report concisely in plain language.");
                return (GlauxTriggerSource.SystemEvent, GlauxMessageKind.SystemEventCard, sb.ToString());
            }
            default:
            {
                sb.AppendLine($"Observed local event ({signal.Kind}): {signal.Summary}");
                if (!string.IsNullOrWhiteSpace(signal.WorkspaceId))
                    sb.AppendLine($"WorkspaceId: {signal.WorkspaceId}");
                sb.AppendLine("Silently check whether anything useful needs attention. Act if clearly helpful, or reply `[NO_ACTION]` if nothing needs interrupting the user.");
                return (GlauxTriggerSource.ProactiveExploration, GlauxMessageKind.ProactiveCard, sb.ToString());
            }
        }
    }

    /// <summary>从账本与对话历史中识别跨多天重复执行 >= 3 次的手工习惯，用于主动建议转为定时任务。</summary>
    internal async Task<IReadOnlyList<string>> DetectRepeatedManualPatternsAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _auditLedger.QueryAsync(GlauxTriggerSource.UserChat, limit: 120, cancellationToken: cancellationToken).ConfigureAwait(false);
        var groups = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.ToolName))
            .GroupBy(e => e.ToolName!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Tool = g.Key,
                DistinctDays = g.Select(x => x.TimestampUtc.ToLocalTime().Date).Distinct().Count(),
                Total = g.Count()
            })
            .Where(x => x.DistinctDays >= 3 && x.Total >= 3)
            .OrderByDescending(x => x.Total)
            .Take(3)
            .Select(x => $"{x.Tool}（近来在 {x.DistinctDays} 个不同日期共手动触发 {x.Total} 次）")
            .ToList();
        return groups;
    }

    private async Task<bool> TryNotifyUserAsync(
        string title,
        string body,
        bool highPriority,
        GlauxConfig config,
        DateTimeOffset localNow,
        CancellationToken cancellationToken)
    {
        if (_notifications == null || !_notifications.IsSupported)
            return false;

        // 勿扰时段或专注打字期间：不弹系统通知打断
        if (IsWithinQuietHours(localNow, config))
            return false;

        if (config.RespectFocusMode && _observer.IsUserActivelyFocused())
            return false;

        // 前台时用户已能看到左下角 L 边框微亮，仅在后台切走时发 OS 通知
        if (_foregroundProbe?.IsForeground == true)
            return false;

        var preview = body.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (preview.Length > 140) preview = preview[..140] + "…";

        try
        {
            await _notifications.ShowAsync(new SystemNotificationRequest
            {
                Title = title,
                Body = preview,
                Urgency = highPriority ? SystemNotificationUrgency.Critical : SystemNotificationUrgency.Normal,
                Key = ProactiveNotificationKey
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to post Glaux OS notification");
            return false;
        }
    }

    private void OnSignalObserved(object? sender, GlauxObservedSignal signal)
    {
        var token = _lifetime?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await HandleSignalAsync(signal, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.Warning(ex, "GlauxProactiveEngine failed to handle signal {Kind}", signal.Kind);
            }
        }, CancellationToken.None);
    }

    private static TimeSpan GetCooldownForSignal(GlauxSignalKind kind) => kind switch
    {
        GlauxSignalKind.DiskSpaceLow => TimeSpan.FromHours(4),
        GlauxSignalKind.WorkspaceBurst => TimeSpan.FromMinutes(20),
        GlauxSignalKind.SessionStalled => TimeSpan.FromMinutes(30),
        GlauxSignalKind.WatchedDirectoryChanged => TimeSpan.FromMinutes(10),
        GlauxSignalKind.PeriodicExploration => TimeSpan.FromMinutes(30),
        GlauxSignalKind.MorningBriefing or GlauxSignalKind.EveningBriefing => TimeSpan.FromHours(12),
        _ => TimeSpan.FromMinutes(5)
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _signalGate.Dispose();
    }
}
