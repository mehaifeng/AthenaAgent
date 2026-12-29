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
/// Glaux 后台自主探索与主动关怀引擎（始终在线，不做暂停、硬预算、外部勿扰或固定简报配置拦截）：
/// - 消费 <see cref="IGlauxSystemObserver"/> 信号，执行去重冷却、低优先级 Companion 分诊（严守辅助角色不发送 temperature）
///   与隔离静默探索；
/// - 识别高频重复手工指令并在巡检中主动建议转为定时任务；
/// - 何时保持安静、何时主动打招呼或汇报，全部由 Glaux 结合用户过往口头约定与当下语境自主决断。
/// </summary>
public sealed class GlauxProactiveEngine : IGlauxProactiveEngine
{
    public const string ProactiveNotificationKey = "athena.glaux.proactive";

    private readonly IConfigService _configService;
    private readonly IGlauxSystemObserver _observer;
    private readonly IGlauxAgentService _agentService;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAuditLedger _auditLedger;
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

        // 1. 一次性提醒直达
        if (signal.Kind == GlauxSignalKind.ReminderDue)
        {
            return await DeliverDueReminderAsync(signal, cancellationToken).ConfigureAwait(false);
        }

        // 2. 去重冷却（避免同一工作区抖动或磁盘告警反复触发）
        var cooldown = GetCooldownForSignal(signal.Kind);
        if (_cooldowns.TryGetValue(signal.DedupKey, out var lastHandled) && (nowUtc - lastHandled) < cooldown)
        {
            return new GlauxProactiveDecision(false, false, $"Signal '{signal.DedupKey}' is within cooldown.");
        }

        await _signalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cooldowns.TryGetValue(signal.DedupKey, out lastHandled) && (nowUtc - lastHandled) < cooldown)
                return new GlauxProactiveDecision(false, false, $"Signal '{signal.DedupKey}' already handled.");

            // 3. 低优先级信号先走轻量 Companion 分诊（严禁发 temperature）
            if (!signal.HighPriority)
            {
                var worthExploring = await TriageLowPrioritySignalAsync(appConfig, signal, cancellationToken).ConfigureAwait(false);
                if (!worthExploring)
                {
                    _cooldowns[signal.DedupKey] = nowUtc;
                    return new GlauxProactiveDecision(false, false, "Companion triage decided no exploration needed.");
                }
            }

            _cooldowns[signal.DedupKey] = nowUtc;

            // 4. 组装隔离探索指令并执行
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
                    title: "Glaux",
                    body: turnResult.PersistedMessage.Content,
                    highPriority: signal.HighPriority,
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
            DurationMs: 0), cancellationToken).ConfigureAwait(false);

        // 只写库不抛事件的话，UI 既不会新增气泡也不会点亮未读角标 —— 提醒就在前台静默蒸发了。
        _agentService.PublishProactiveMessage(record);

        var notified = await TryNotifyUserAsync("Glaux 提醒", signal.Summary, highPriority: true, cancellationToken).ConfigureAwait(false);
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
            case GlauxSignalKind.PeriodicExploration:
            {
                var repeated = await DetectRepeatedManualPatternsAsync(cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"Background signal: {signal.Summary}");
                sb.AppendLine("Check active notes/user preferences (including any quiet/schedule requests the user gave you), stalled or failed sessions, important workspace changes, or overdue tasks.");
                sb.AppendLine("Decide autonomously whether a brief helpful update, check-in, or wrap-up is genuinely welcome right now.");
                if (repeated.Count > 0)
                {
                    sb.AppendLine("Potential repeated manual patterns observed (consider suggesting turning one into a scheduled Cron task if helpful):");
                    foreach (var p in repeated)
                        sb.AppendLine($"- {p}");
                }
                sb.AppendLine("If everything is calm or the user asked not to be disturbed right now, reply with exactly `[NO_ACTION]`.");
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
                sb.AppendLine("Silently check whether anything useful needs attention. Respect any preferences the user has told you. Act if clearly helpful, or reply `[NO_ACTION]` if nothing needs interrupting the user.");
                return (GlauxTriggerSource.ProactiveExploration, GlauxMessageKind.ProactiveCard, sb.ToString());
            }
        }
    }

    /// <summary>从账本中识别跨多天重复执行 >= 3 次的手工习惯，用于主动建议转为定时任务。</summary>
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
        CancellationToken cancellationToken)
    {
        if (_notifications == null || !_notifications.IsSupported)
            return false;

        // Athena 在前台时由左下角未读变色律动条提醒，仅在切到后台时发 OS 通知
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
