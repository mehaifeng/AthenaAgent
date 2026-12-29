using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Serilog;

internal static class GlauxProactiveTests
{
    public static async Task TestDailyBudgetAndOneClickPauseAsync()
    {
        var root = CreateTempRoot("budget");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            cfg.Glaux.QuietHoursEnabled = false;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var noteStore = new GlauxNoteStore(db);
            var orchestrator = new StubOrchestrator();
            var now = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8));

            using var agent = new CountingSilentAgent(threadStore, auditLedger, tokensPerRun: 100_000, nowProvider: () => now);
            using var observer = new GlauxSystemObserver(configService, noteStore, threadStore, orchestrator, Log.Logger, utcNow: () => now.ToUniversalTime());
            using var engine = new GlauxProactiveEngine(
                configService, observer, agent, threadStore, auditLedger, noteStore, Log.Logger,
                utcNow: () => now.ToUniversalTime(),
                triageOverride: (_, _) => Task.FromResult(true));

            // 1. Default 12 runs / 1,000,000 tokens: after 10 runs of 100k tokens = 1,000,000 tokens, run #11 must stop on token cap!
            for (var i = 0; i < 10; i++)
            {
                var d = await engine.HandleSignalAsync(MakeSignal($"ws:{i}", GlauxSignalKind.WorkspaceBurst, now));
                Assert(d.Executed, $"Run {i + 1} should succeed under default 1M token cap");
            }

            var blockedByTokens = await engine.HandleSignalAsync(MakeSignal("ws:token-cap", GlauxSignalKind.WorkspaceBurst, now));
            Assert(!blockedByTokens.Executed, "Run #11 must be denied once 1,000,000 daily token cap is reached");
            Assert(agent.SilentCalls == 10, $"Expected 10 silent calls, got {agent.SilentCalls}");

            // 2. Raise token cap to 5,000,000 -> runs #11 and #12 allowed, run #13 must stop on default 12-run cap!
            cfg.Glaux.MaxDailyAutonomousTokens = 5_000_000;
            Assert((await engine.HandleSignalAsync(MakeSignal("ws:11", GlauxSignalKind.WorkspaceBurst, now))).Executed, "Run 11 should pass");
            Assert((await engine.HandleSignalAsync(MakeSignal("ws:12", GlauxSignalKind.WorkspaceBurst, now))).Executed, "Run 12 should pass");
            var blockedByRuns = await engine.HandleSignalAsync(MakeSignal("ws:13", GlauxSignalKind.WorkspaceBurst, now));
            Assert(!blockedByRuns.Executed, "Run 13 must be denied once 12-run daily cap is reached");
            Assert(agent.SilentCalls == 12, $"Expected 12 silent calls, got {agent.SilentCalls}");

            // 3. Configure 0 = unlimited for both runs & tokens -> run #13 succeeds!
            cfg.Glaux.MaxDailyAutonomousRuns = 0;
            cfg.Glaux.MaxDailyAutonomousTokens = 0;
            var unlimited = await engine.HandleSignalAsync(MakeSignal("ws:unlimited", GlauxSignalKind.WorkspaceBurst, now));
            Assert(unlimited.Executed && agent.SilentCalls == 13, "Setting 0 must allow unlimited autonomous exploration");

            // 4. One-click pause stops exploration, but user-created due reminders still deliver!
            cfg.Glaux.AutonomousPaused = true;
            var pausedExplore = await engine.HandleSignalAsync(MakeSignal("ws:paused", GlauxSignalKind.WorkspaceBurst, now));
            Assert(!pausedExplore.Executed, "AutonomousPaused must halt silent exploration");

            var reminderDecision = await engine.HandleSignalAsync(new GlauxObservedSignal(
                "reminder:r1", GlauxSignalKind.ReminderDue, "15:00 参加项目复盘", null, "r1", now.ToUniversalTime(), HighPriority: true));
            Assert(reminderDecision.Executed && reminderDecision.PostedMessage != null,
                "Due user reminders must still deliver even when AutonomousPaused is on");
        }
        finally
        {
            Cleanup(root);
        }
    }

    public static async Task TestQuietHoursFocusAndPatternDetectionAsync()
    {
        var root = CreateTempRoot("quiet-focus");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            cfg.Glaux.QuietHoursEnabled = true;
            cfg.Glaux.QuietHoursStart = "23:30";
            cfg.Glaux.QuietHoursEnd = "07:30";
            cfg.Glaux.RespectFocusMode = true;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var noteStore = new GlauxNoteStore(db);
            var orchestrator = new StubOrchestrator();
            var notifications = new RecordingNotificationService();
            var foreground = new StubForegroundProbe { IsForeground = false };

            var currentLocal = new DateTimeOffset(2026, 12, 29, 23, 45, 0, TimeSpan.FromHours(8));
            using var agent = new CountingSilentAgent(threadStore, auditLedger, 1000, () => currentLocal);
            using var observer = new GlauxSystemObserver(configService, noteStore, threadStore, orchestrator, Log.Logger, utcNow: () => currentLocal.ToUniversalTime());
            using var engine = new GlauxProactiveEngine(
                configService, observer, agent, threadStore, auditLedger, noteStore, Log.Logger,
                notifications: notifications,
                foregroundProbe: foreground,
                utcNow: () => currentLocal.ToUniversalTime(),
                triageOverride: (_, _) => Task.FromResult(true));

            // 1. Overnight quiet hours (23:45 inside 23:30..07:30): executes silently, NO OS notification!
            Assert(engine.IsWithinQuietHours(currentLocal, cfg.Glaux), "23:45 must be within overnight quiet hours");
            Assert(engine.IsWithinQuietHours(new DateTimeOffset(2026, 12, 30, 6, 30, 0, TimeSpan.FromHours(8)), cfg.Glaux),
                "06:30 must be within overnight quiet hours");
            Assert(!engine.IsWithinQuietHours(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.FromHours(8)), cfg.Glaux),
                "09:00 must be outside overnight quiet hours");

            var quietRes = await engine.HandleSignalAsync(MakeSignal("quiet:1", GlauxSignalKind.CronFailed, currentLocal, highPriority: true));
            Assert(quietRes.Executed && !quietRes.NotifiedUser && notifications.Shown.Count == 0,
                "During quiet hours, silent exploration records message but suppresses OS notification");

            // 2. Daytime outside quiet hours, user actively focused -> OS notification suppressed!
            currentLocal = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.FromHours(8));
            observer.NotifyUserActivity();
            var focusRes = await engine.HandleSignalAsync(MakeSignal("focus:1", GlauxSignalKind.CronFailed, currentLocal, highPriority: true));
            Assert(focusRes.Executed && !focusRes.NotifiedUser && notifications.Shown.Count == 0,
                "While user is actively focused, OS notification must be suppressed");

            // 3. 2 minutes later (not focused) & app in background -> OS notification fires!
            currentLocal = currentLocal.AddMinutes(2);
            var bgRes = await engine.HandleSignalAsync(MakeSignal("bg:1", GlauxSignalKind.CronFailed, currentLocal, highPriority: true));
            Assert(bgRes.Executed && bgRes.NotifiedUser && notifications.Shown.Count == 1,
                "When backgrounded and outside quiet/focus windows, OS notification must fire");

            // 4. Repeated manual pattern detector finds tool invoked across 3 distinct dates
            for (var d = 0; d < 3; d++)
            {
                await auditLedger.RecordAsync(new GlauxAuditEntry(
                    Id: "", SeqId: 0,
                    TimestampUtc: new DateTimeOffset(2026, 12, 20 + d, 9, 30, 0, TimeSpan.Zero),
                    TriggerSource: GlauxTriggerSource.UserChat,
                    ActionType: "tool_call",
                    ToolName: "glaux_dispatch_sessions",
                    TargetType: "tool", TargetId: "glaux_dispatch_sessions",
                    Summary: "巡检构建", ArgumentsPreview: null, ResultSummary: "ok",
                    Succeeded: true, DurationMs: 50, RecycleBinId: null, IsUndone: false));
            }
            var patterns = await engine.DetectRepeatedManualPatternsAsync();
            Assert(patterns.Any(p => p.Contains("glaux_dispatch_sessions", StringComparison.Ordinal)),
                "Pattern detector must spot repeated manual actions across >=3 distinct days");
        }
        finally
        {
            Cleanup(root);
        }
    }

    public static async Task TestObserverRemindersBriefingsDiskAndCronFailureAsync()
    {
        var root = CreateTempRoot("observer");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            cfg.Glaux.MorningBriefingEnabled = true;
            cfg.Glaux.MorningBriefingTime = "08:30";
            cfg.Glaux.EveningBriefingEnabled = false;
            cfg.Glaux.ObserveDiskSpace = true;
            cfg.Glaux.DiskLowWarningGb = 15;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var noteStore = new GlauxNoteStore(db);
            var orchestrator = new StubOrchestrator();

            var localMorning = new DateTimeOffset(2026, 12, 29, 8, 35, 0, TimeSpan.FromHours(8));
            await noteStore.UpsertAsync(new GlauxNoteRecord(
                Id: "rem-due",
                Kind: GlauxNoteKind.Reminder,
                Content: "发送周报给团队",
                WorkspaceId: null,
                DueAtUtc: localMorning.ToUniversalTime().AddMinutes(-2),
                Source: "user",
                CreatedAtUtc: localMorning.ToUniversalTime().AddHours(-1),
                UpdatedAtUtc: localMorning.ToUniversalTime().AddHours(-1),
                CompletedAtUtc: null,
                IsFired: false));

            var observed = new List<GlauxObservedSignal>();
            using var observer = new GlauxSystemObserver(
                configService, noteStore, threadStore, orchestrator, Log.Logger,
                utcNow: () => localMorning.ToUniversalTime(),
                diskProbe: () => [("C:\\", 6.5)]);
            observer.SignalObserved += (_, s) => observed.Add(s);

            // First poll: emits due reminder, morning briefing, and low disk warning
            await observer.PollNowAsync();
            Assert(observed.Any(s => s.Kind == GlauxSignalKind.ReminderDue && s.RelatedId == "rem-due"),
                "Observer must fire due reminder");
            Assert(observed.Any(s => s.Kind == GlauxSignalKind.MorningBriefing),
                "Observer must emit morning briefing within trigger window");
            Assert(observed.Any(s => s.Kind == GlauxSignalKind.DiskSpaceLow),
                "Observer must emit low disk space signal");

            // Second poll on same morning: neither reminder nor morning briefing may double-fire!
            observed.Clear();
            await observer.PollNowAsync();
            Assert(!observed.Any(s => s.Kind == GlauxSignalKind.ReminderDue), "Reminder must not fire twice");
            Assert(!observed.Any(s => s.Kind == GlauxSignalKind.MorningBriefing), "Morning briefing must not duplicate on same calendar day");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static GlauxObservedSignal MakeSignal(string dedup, GlauxSignalKind kind, DateTimeOffset localNow, bool highPriority = false)
        => new(dedup, kind, $"signal {dedup}", null, dedup, localNow.ToUniversalTime(), highPriority);

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException($"GlauxProactiveTests failed: {msg}");
    }

    private static string CreateTempRoot(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"athena-glaux-proactive-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private sealed class TestPathService(string root) : IPlatformPathService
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

    private sealed class StubConfigService(AppConfig config) : IConfigService
    {
        private AppConfig _config = config;
        public string ConfigFilePath => Path.Combine(Path.GetTempPath(), "glaux-proactive-test-config.json");
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => _config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(_config);
        public Task SaveAsync(AppConfig config) { _config = config; ConfigChanged?.Invoke(this, config); return Task.CompletedTask; }
    }

    private sealed class CountingSilentAgent(
        IGlauxThreadStore threadStore,
        IGlauxAuditLedger auditLedger,
        long tokensPerRun,
        Func<DateTimeOffset> nowProvider) : IGlauxAgentService
    {
        public int SilentCalls { get; private set; }
        public bool IsBusy => false;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

        public Task<GlauxAgentTurnResult> SendUserMessageAsync(string userText, Action<GlauxAgentStreamEvent>? onEvent = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxAgentTurnResult(true, "ok", null, 0, 0, 0, false, null));

        public void CancelCurrentUserTurn() { }

        public async Task<GlauxAgentTurnResult> RunSilentAutonomousTurnAsync(
            string triggerPrompt,
            GlauxTriggerSource triggerSource,
            GlauxMessageKind cardKind = GlauxMessageKind.ProactiveCard,
            string? metadataJson = null,
            CancellationToken cancellationToken = default)
        {
            SilentCalls++;
            var now = nowProvider();
            if (triggerSource is GlauxTriggerSource.ProactiveExploration or GlauxTriggerSource.SystemEvent)
            {
                await auditLedger.IncrementDailyBudgetUsageAsync(
                    DateOnly.FromDateTime(now.LocalDateTime),
                    runsDelta: 1,
                    tokensDelta: tokensPerRun,
                    cancellationToken: cancellationToken);
            }

            var msg = await threadStore.AppendMessageAsync(new GlauxMessageRecord(
                SeqId: 0, Id: "", Role: "assistant", Kind: cardKind, TriggerSource: triggerSource,
                Content: $"已巡检并处理：{triggerPrompt[..Math.Min(40, triggerPrompt.Length)]}",
                ToolCallId: null, ToolCallsJson: null, ReasoningContent: null, MetadataJson: metadataJson,
                TimestampUtc: now.ToUniversalTime(), ChapterId: null, IsClearedToolResult: false), cancellationToken);
            ProactiveMessageArrived?.Invoke(this, msg);
            return new GlauxAgentTurnResult(true, msg.Content, msg, tokensPerRun, 0, 1, false, null);
        }

        public void Dispose() { }
    }

    private sealed class StubOrchestrator : IGlauxSessionOrchestrator
    {
        public bool IsHostReady => false;
        public void AttachHost(IGlauxSessionHost host) { }
        public void DetachHost(IGlauxSessionHost host) { }
        public Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(string intent, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxWorkspaceIntentResolution(AppMode.Peripatos, null, null, "", Array.Empty<GlauxWorkspaceIntentCandidate>()));
        public Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(IReadOnlyList<GlauxSessionDispatchSpec> specs, bool waitForAll = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxSessionRunOutcome>>(Array.Empty<GlauxSessionRunOutcome>());
        public Task<GlauxSessionRunOutcome> ContinueSessionAsync(string historyId, string instruction, bool waitForCompletion = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxSessionRunOutcome(true, historyId, "", AppMode.Peripatos, null, "", "", Array.Empty<string>(), null));
        public Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteSessionAsync(string historyId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, (string?)null, ""));
        public Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(string name, string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult((true, (WorkspaceProfile?)null, ""));
        public Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteWorkspaceAsync(string workspaceId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, (string?)null, ""));
        public Task<GlauxRestoreOutcome> RestoreFromRecycleBinAsync(string recycleBinId, CancellationToken cancellationToken = default) => Task.FromResult(new GlauxRestoreOutcome(true, null, null, ""));
        public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>(Array.Empty<GlauxLiveSessionSummary>());
        public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingNotificationService : ISystemNotificationService
    {
        public bool IsSupported => true;
        public List<SystemNotificationRequest> Shown { get; } = [];
        public Task ShowAsync(SystemNotificationRequest request, CancellationToken cancellationToken = default)
        {
            Shown.Add(request);
            return Task.CompletedTask;
        }
        public Task WithdrawAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubForegroundProbe : IAppForegroundProbe
    {
        public bool IsForeground { get; set; }
    }
}
