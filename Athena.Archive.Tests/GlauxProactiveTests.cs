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
    public static async Task TestAlwaysOnProactiveUnlimitedRunsAndCooldownAsync()
    {
        var root = CreateTempRoot("always-on");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var noteStore = new GlauxNoteStore(db);
            var orchestrator = new StubOrchestrator();
            var now = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8));

            using var agent = new CountingSilentAgent(threadStore, nowProvider: () => now);
            using var observer = new GlauxSystemObserver(configService, noteStore, orchestrator, Log.Logger, utcNow: () => now.ToUniversalTime());
            using var engine = new GlauxProactiveEngine(
                configService, observer, agent, threadStore, auditLedger, Log.Logger,
                utcNow: () => now.ToUniversalTime(),
                triageOverride: (_, _) => Task.FromResult(true));

            // 1. 不再有任何每日次数或 Token 硬预算拦截：连续 20 次不同信号均放行
            for (var i = 0; i < 20; i++)
            {
                var d = await engine.HandleSignalAsync(MakeSignal($"ws:{i}", GlauxSignalKind.WorkspaceBurst, now));
                Assert(d.Executed, $"Run {i + 1} must succeed with no daily budget cap");
            }
            Assert(agent.SilentCalls == 20, $"Expected 20 silent calls, got {agent.SilentCalls}");

            // 2. 相同 DedupKey 在冷却窗口内自动去重
            var dup = await engine.HandleSignalAsync(MakeSignal("ws:0", GlauxSignalKind.WorkspaceBurst, now));
            Assert(!dup.Executed, "Duplicate signal within cooldown window must be skipped");

            // 3. 到点一次性提醒直达
            var reminderDecision = await engine.HandleSignalAsync(new GlauxObservedSignal(
                "reminder:r1", GlauxSignalKind.ReminderDue, "15:00 参加项目复盘", null, "r1", now.ToUniversalTime(), HighPriority: true));
            Assert(reminderDecision.Executed && reminderDecision.PostedMessage != null,
                "Due user reminders must deliver immediately");
        }
        finally
        {
            Cleanup(root);
        }
    }

    public static async Task TestBackgroundNotificationsAndPatternDetectionAsync()
    {
        var root = CreateTempRoot("notify-pattern");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
            var threadStore = new GlauxThreadStore(db);
            var auditLedger = new GlauxAuditLedger(db);
            var noteStore = new GlauxNoteStore(db);
            var orchestrator = new StubOrchestrator();
            var notifications = new RecordingNotificationService();
            var foreground = new StubForegroundProbe { IsForeground = true };

            var currentLocal = new DateTimeOffset(2026, 12, 29, 23, 45, 0, TimeSpan.FromHours(8));
            using var agent = new CountingSilentAgent(threadStore, () => currentLocal);
            using var observer = new GlauxSystemObserver(configService, noteStore, orchestrator, Log.Logger, utcNow: () => currentLocal.ToUniversalTime());
            using var engine = new GlauxProactiveEngine(
                configService, observer, agent, threadStore, auditLedger, Log.Logger,
                notifications: notifications,
                foregroundProbe: foreground,
                utcNow: () => currentLocal.ToUniversalTime(),
                triageOverride: (_, _) => Task.FromResult(true));

            // 1. 前台时不弹 OS 通知（交由左下角未读变色律动条提醒）
            var fgRes = await engine.HandleSignalAsync(MakeSignal("fg:1", GlauxSignalKind.CronFailed, currentLocal, highPriority: true));
            Assert(fgRes.Executed && !fgRes.NotifiedUser && notifications.Shown.Count == 0,
                "When app is foreground, OS notification must be skipped in favor of corner ribbon");

            // 2. 切到后台时直接触发 OS 通知（不再有硬编码勿扰时段拦截，深夜作息由 Glaux 自主决断）
            foreground.IsForeground = false;
            var bgRes = await engine.HandleSignalAsync(MakeSignal("bg:1", GlauxSignalKind.CronFailed, currentLocal, highPriority: true));
            Assert(bgRes.Executed && bgRes.NotifiedUser && notifications.Shown.Count == 1,
                "When backgrounded, OS notification must fire whenever Glaux chooses to report");

            // 3. 识别跨 3 个不同日期的重复手工动作，供主动巡检建议转定时任务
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
                    Succeeded: true, DurationMs: 50));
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

    public static async Task TestObserverRemindersAndDiskSpaceAsync()
    {
        var root = CreateTempRoot("observer");
        try
        {
            var paths = new TestPathService(root);
            var cfg = new AppConfig();
            cfg.Glaux.FullAutonomyConfirmed = true;
            cfg.Glaux.ObserveDiskSpace = true;
            cfg.Glaux.DiskLowWarningGb = 15;
            var configService = new StubConfigService(cfg);

            using var db = new GlauxDatabase(paths, Log.Logger);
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
                configService, noteStore, orchestrator, Log.Logger,
                utcNow: () => localMorning.ToUniversalTime(),
                diskProbe: () => [("C:\\", 6.5)]);
            observer.SignalObserved += (_, s) => observed.Add(s);

            await observer.PollNowAsync();
            Assert(observed.Any(s => s.Kind == GlauxSignalKind.ReminderDue && s.RelatedId == "rem-due"),
                "Observer must fire due reminder");
            Assert(observed.Any(s => s.Kind == GlauxSignalKind.DiskSpaceLow),
                "Observer must emit low disk space signal");

            observed.Clear();
            await observer.PollNowAsync();
            Assert(!observed.Any(s => s.Kind == GlauxSignalKind.ReminderDue), "Reminder must not fire twice");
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
        Func<DateTimeOffset> nowProvider) : IGlauxAgentService
    {
        public int SilentCalls { get; private set; }
        public bool IsBusy => false;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

        public void PublishProactiveMessage(GlauxMessageRecord message)
            => ProactiveMessageArrived?.Invoke(this, message);

        public Task<GlauxAgentTurnResult> SendUserMessageAsync(
            string userText,
            Action<GlauxAgentStreamEvent>? onEvent = null,
            IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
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
            var msg = await threadStore.AppendMessageAsync(new GlauxMessageRecord(
                SeqId: 0, Id: "", Role: "assistant", Kind: cardKind, TriggerSource: triggerSource,
                Content: $"已巡检并处理：{triggerPrompt[..Math.Min(40, triggerPrompt.Length)]}",
                ToolCallId: null, ToolCallsJson: null, ReasoningContent: null, MetadataJson: metadataJson,
                TimestampUtc: now.ToUniversalTime(), ChapterId: null, IsClearedToolResult: false), cancellationToken);
            ProactiveMessageArrived?.Invoke(this, msg);
            return new GlauxAgentTurnResult(true, msg.Content, msg, 1000, 0, 1, false, null);
        }

        public void Dispose() { }
    }

    private sealed class StubOrchestrator : IGlauxSessionOrchestrator
    {
        public bool IsHostReady => false;
        public event EventHandler<GlauxDispatchedSessionProgress>? DispatchProgressChanged { add { } remove { } }
        public void AttachHost(IGlauxSessionHost host) { }
        public void DetachHost(IGlauxSessionHost host) { }
        public Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(string intent, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxWorkspaceIntentResolution(AppMode.Peripatos, null, null, "", Array.Empty<GlauxWorkspaceIntentCandidate>()));
        public Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(IReadOnlyList<GlauxSessionDispatchSpec> specs, bool waitForAll = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GlauxSessionRunOutcome>>(Array.Empty<GlauxSessionRunOutcome>());
        public Task<GlauxSessionRunOutcome> ContinueSessionAsync(string historyId, string instruction, bool waitForCompletion = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new GlauxSessionRunOutcome(true, historyId, "", AppMode.Peripatos, null, "", "", Array.Empty<string>(), null));
        public Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<(bool Succeeded, string Message)> DeleteSessionAsync(string historyId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, ""));
        public Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(string name, string directoryPath, CancellationToken cancellationToken = default) => Task.FromResult((true, (WorkspaceProfile?)null, ""));
        public Task<(bool Succeeded, string Message)> DeleteWorkspaceAsync(string workspaceId, string reason, CancellationToken cancellationToken = default) => Task.FromResult((true, ""));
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
