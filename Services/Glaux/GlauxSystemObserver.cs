using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Cron;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 零 Token 本机后台观察器：
/// 监听工作区文件波动、跨模式会话卡顿/失败、定时任务终态、磁盘低剩余空间、用户关注的本机目录、
/// 一次性到点提醒、晨间/收工简报窗口与周期性静默巡检。
/// 所有观察均在本地完成（零 Token 消耗），只向 <see cref="IGlauxProactiveEngine"/> 投递去重信号。
/// </summary>
public sealed class GlauxSystemObserver : IGlauxSystemObserver
{
    private const int WorkspaceBurstThreshold = 6;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkspaceBurstWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SessionStallThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultFocusWindow = TimeSpan.FromSeconds(45);

    private readonly IConfigService _configService;
    private readonly IGlauxNoteStore _noteStore;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxSessionOrchestrator _orchestrator;
    private readonly ILogger _logger;
    private readonly IWorkspaceWatcherService? _workspaceWatcher;
    private readonly CronExecutionWorker? _cronWorker;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<IReadOnlyList<(string DriveName, double FreeGb)>> _diskProbe;

    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _workspaceChangeBuckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HashSet<string>> _watchedDirSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reportedSessions = new(StringComparer.OrdinalIgnoreCase);

    private Timer? _pollTimer;
    private long _lastUserActivityUtcTicks;
    private DateTimeOffset _lastPeriodicExplorationUtc;
    private bool _isRunning;
    private bool _disposed;

    public bool IsRunning => Volatile.Read(ref _isRunning);

    public event EventHandler<GlauxObservedSignal>? SignalObserved;

    public GlauxSystemObserver(
        IConfigService configService,
        IGlauxNoteStore noteStore,
        IGlauxThreadStore threadStore,
        IGlauxSessionOrchestrator orchestrator,
        ILogger logger,
        IWorkspaceWatcherService? workspaceWatcher = null,
        CronExecutionWorker? cronWorker = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<IReadOnlyList<(string DriveName, double FreeGb)>>? diskProbe = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxSystemObserver>();
        _workspaceWatcher = workspaceWatcher;
        _cronWorker = cronWorker;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _diskProbe = diskProbe ?? ProbeLocalDisks;
        _lastPeriodicExplorationUtc = _utcNow();
    }

    public void Start()
    {
        if (_disposed || _isRunning) return;
        _isRunning = true;

        if (_workspaceWatcher != null)
            _workspaceWatcher.Changed += OnWorkspaceFileChanged;
        if (_cronWorker != null)
            _cronWorker.RunCompleted += OnCronRunCompleted;

        _pollTimer = new Timer(_ => _ = SafePollAsync(), null, TimeSpan.FromSeconds(15), DefaultPollInterval);
        _logger.Information("GlauxSystemObserver started");
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;

        _pollTimer?.Dispose();
        _pollTimer = null;

        if (_workspaceWatcher != null)
            _workspaceWatcher.Changed -= OnWorkspaceFileChanged;
        if (_cronWorker != null)
            _cronWorker.RunCompleted -= OnCronRunCompleted;

        _logger.Information("GlauxSystemObserver stopped");
    }

    public void NotifyUserActivity()
    {
        Interlocked.Exchange(ref _lastUserActivityUtcTicks, _utcNow().UtcTicks);
    }

    public bool IsUserActivelyFocused(TimeSpan? activeWindow = null)
    {
        var ticks = Interlocked.Read(ref _lastUserActivityUtcTicks);
        if (ticks <= 0) return false;
        var window = activeWindow ?? DefaultFocusWindow;
        return (_utcNow().UtcTicks - ticks) <= window.Ticks;
    }

    public async Task PollNowAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        if (!await _pollGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            var config = _configService.Load().Glaux;
            if (!config.Enabled || !config.FullAutonomyConfirmed)
                return;

            var nowUtc = _utcNow();
            var localNow = nowUtc.ToLocalTime();

            // 1. 到点一次性提醒（即使暂缓主动探索也会送达用户自己设定的提醒）
            await CheckDueRemindersAsync(nowUtc, cancellationToken).ConfigureAwait(false);

            if (config.AutonomousPaused)
                return;

            // 2. 晨间简报 / 收工小结窗口
            await CheckBriefingWindowAsync(config, localNow, nowUtc, cancellationToken).ConfigureAwait(false);

            if (!config.ProactiveEnabled)
                return;

            // 3. 跨模式活动会话异常（长时间卡审批/追问或失败）
            await CheckLiveSessionsAsync(nowUtc, cancellationToken).ConfigureAwait(false);

            // 4. 磁盘低剩余空间
            if (config.ObserveDiskSpace)
            {
                CheckDiskSpace(config, nowUtc);
            }

            // 5. 用户关注的本机目录新增文件
            CheckWatchedDirectories(config, nowUtc);

            // 6. 周期性温和静默探索（按频率档位触发）
            CheckPeriodicExploration(config, nowUtc);
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "GlauxSystemObserver poll cycle failed");
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task SafePollAsync()
    {
        try
        {
            await PollNowAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "GlauxSystemObserver background tick failed");
        }
    }

    private async Task CheckDueRemindersAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var due = await _noteStore.GetDueRemindersAsync(nowUtc, cancellationToken).ConfigureAwait(false);
        foreach (var note in due)
        {
            await _noteStore.MarkFiredAsync(note.Id, cancellationToken).ConfigureAwait(false);
            Emit(new GlauxObservedSignal(
                DedupKey: $"reminder:{note.Id}",
                Kind: GlauxSignalKind.ReminderDue,
                Summary: note.Content,
                WorkspaceId: note.WorkspaceId,
                RelatedId: note.Id,
                ObservedAtUtc: nowUtc,
                HighPriority: true));
        }
    }

    private async Task CheckBriefingWindowAsync(
        GlauxConfig config,
        DateTimeOffset localNow,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var dateKey = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (config.MorningBriefingEnabled
            && IsWithinBriefingTriggerWindow(localNow, config.MorningBriefingTime))
        {
            var lastMorning = await _threadStore.GetStateValueAsync("briefing.morning.last_date", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(lastMorning, dateKey, StringComparison.Ordinal))
            {
                await _threadStore.SetStateValueAsync("briefing.morning.last_date", dateKey, cancellationToken).ConfigureAwait(false);
                Emit(new GlauxObservedSignal(
                    DedupKey: $"briefing:morning:{dateKey}",
                    Kind: GlauxSignalKind.MorningBriefing,
                    Summary: $"今日晨间简报（{dateKey}）",
                    WorkspaceId: null,
                    RelatedId: dateKey,
                    ObservedAtUtc: nowUtc,
                    HighPriority: true));
            }
        }

        if (config.EveningBriefingEnabled
            && IsWithinBriefingTriggerWindow(localNow, config.EveningBriefingTime))
        {
            var lastEvening = await _threadStore.GetStateValueAsync("briefing.evening.last_date", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(lastEvening, dateKey, StringComparison.Ordinal))
            {
                await _threadStore.SetStateValueAsync("briefing.evening.last_date", dateKey, cancellationToken).ConfigureAwait(false);
                Emit(new GlauxObservedSignal(
                    DedupKey: $"briefing:evening:{dateKey}",
                    Kind: GlauxSignalKind.EveningBriefing,
                    Summary: $"今日收工小结（{dateKey}）",
                    WorkspaceId: null,
                    RelatedId: dateKey,
                    ObservedAtUtc: nowUtc,
                    HighPriority: true));
            }
        }
    }

    private async Task CheckLiveSessionsAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (!_orchestrator.IsHostReady) return;
        var sessions = await _orchestrator.GetLiveSessionsSnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var s in sessions)
        {
            if (s.LastRunFailed)
            {
                var key = $"session:failed:{s.HistoryId}:{s.LastActivityUtc.ToUnixTimeSeconds()}";
                if (ShouldReportSessionKey(key, nowUtc))
                {
                    Emit(new GlauxObservedSignal(
                        DedupKey: key,
                        Kind: GlauxSignalKind.SessionFailed,
                        Summary: $"会话「{s.Title}」（{s.SessionMode}）运行失败或中断",
                        WorkspaceId: s.WorkspaceId,
                        RelatedId: s.HistoryId,
                        ObservedAtUtc: nowUtc,
                        HighPriority: true));
                }
            }
            else if ((s.HasPendingApproval || s.HasPendingClarification)
                     && (nowUtc - s.LastActivityUtc) >= SessionStallThreshold)
            {
                var kindLabel = s.HasPendingApproval ? "等待审批" : "等待追问回答";
                var key = $"session:stalled:{s.HistoryId}:{(s.HasPendingApproval ? "approval" : "clarify")}";
                if (ShouldReportSessionKey(key, nowUtc))
                {
                    Emit(new GlauxObservedSignal(
                        DedupKey: key,
                        Kind: GlauxSignalKind.SessionStalled,
                        Summary: $"会话「{s.Title}」已{kindLabel}超过 {(int)(nowUtc - s.LastActivityUtc).TotalMinutes} 分钟",
                        WorkspaceId: s.WorkspaceId,
                        RelatedId: s.HistoryId,
                        ObservedAtUtc: nowUtc,
                        HighPriority: false));
                }
            }
        }
    }

    private void CheckDiskSpace(GlauxConfig config, DateTimeOffset nowUtc)
    {
        var thresholdGb = Math.Max(1, config.DiskLowWarningGb);
        foreach (var (driveName, freeGb) in _diskProbe())
        {
            if (freeGb < thresholdGb)
            {
                Emit(new GlauxObservedSignal(
                    DedupKey: $"disk:low:{driveName}",
                    Kind: GlauxSignalKind.DiskSpaceLow,
                    Summary: $"磁盘 {driveName} 剩余空间仅剩 {freeGb:0.1} GB（低于阈值 {thresholdGb} GB）",
                    WorkspaceId: null,
                    RelatedId: driveName,
                    ObservedAtUtc: nowUtc,
                    HighPriority: true));
            }
        }
    }

    private void CheckWatchedDirectories(GlauxConfig config, DateTimeOffset nowUtc)
    {
        if (config.WatchedDirectories == null || config.WatchedDirectories.Count == 0)
            return;

        foreach (var dir in config.WatchedDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var currentEntries = Directory.EnumerateFileSystemEntries(dir)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrWhiteSpace(n) && !n!.StartsWith('.'))
                    .Cast<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (!_watchedDirSnapshots.TryGetValue(dir, out var previous))
                {
                    // 首次基线快照不产生告警
                    _watchedDirSnapshots[dir] = currentEntries;
                    continue;
                }

                var added = currentEntries.Except(previous, StringComparer.OrdinalIgnoreCase).Take(8).ToList();
                _watchedDirSnapshots[dir] = currentEntries;

                if (added.Count > 0)
                {
                    Emit(new GlauxObservedSignal(
                        DedupKey: $"watchdir:{dir}:{added.Count}:{string.Join(",", added.Take(3))}",
                        Kind: GlauxSignalKind.WatchedDirectoryChanged,
                        Summary: $"关注目录「{Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}」新增 {added.Count} 个项目：{string.Join("、", added.Take(4))}",
                        WorkspaceId: null,
                        RelatedId: dir,
                        ObservedAtUtc: nowUtc,
                        HighPriority: false));
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "GlauxSystemObserver skipped unreadable watched directory {Dir}", dir);
            }
        }
    }

    private void CheckPeriodicExploration(GlauxConfig config, DateTimeOffset nowUtc)
    {
        var intervalMinutes = config.ProactiveFrequency switch
        {
            GlauxProactiveFrequency.Low => 180,
            GlauxProactiveFrequency.Active => 45,
            _ => 90
        };

        if ((nowUtc - _lastPeriodicExplorationUtc).TotalMinutes < intervalMinutes)
            return;

        _lastPeriodicExplorationUtc = nowUtc;
        Emit(new GlauxObservedSignal(
            DedupKey: $"periodic:{nowUtc:yyyyMMddHH}",
            Kind: GlauxSignalKind.PeriodicExploration,
            Summary: "周期性静默巡检：检查活跃工作区未提交变动、卡顿会话、未完成待办与重复手工习惯",
            WorkspaceId: null,
            RelatedId: null,
            ObservedAtUtc: nowUtc,
            HighPriority: false));
    }

    private void OnWorkspaceFileChanged(object? sender, WorkspaceFileChange change)
    {
        if (!IsRunning) return;
        if (IsNoisyBuildPath(change.FullPath)) return;

        var now = _utcNow();
        var bucket = _workspaceChangeBuckets.GetOrAdd(change.WorkspaceId, _ => new List<DateTimeOffset>());
        var emitBurst = false;
        lock (bucket)
        {
            bucket.RemoveAll(t => (now - t) > WorkspaceBurstWindow);
            bucket.Add(now);
            if (bucket.Count >= WorkspaceBurstThreshold)
            {
                bucket.Clear();
                emitBurst = true;
            }
        }

        if (emitBurst)
        {
            Emit(new GlauxObservedSignal(
                DedupKey: $"ws-burst:{change.WorkspaceId}",
                Kind: GlauxSignalKind.WorkspaceBurst,
                Summary: $"工作区 {change.WorkspaceId}（{change.Root}）短时间内发生了多处文件变动（最近改动：{Path.GetFileName(change.FullPath)}）",
                WorkspaceId: change.WorkspaceId,
                RelatedId: change.Root,
                ObservedAtUtc: now,
                HighPriority: false));
        }
    }

    private void OnCronRunCompleted(object? sender, CronRunCompletedEventArgs e)
    {
        if (!IsRunning) return;
        var now = _utcNow();
        var isFailure = e.State == CronRunState.Failed || e.State == CronRunState.Interrupted;

        Emit(new GlauxObservedSignal(
            DedupKey: $"cron:{e.Task.Id}:{e.Run.RunId}",
            Kind: isFailure ? GlauxSignalKind.CronFailed : GlauxSignalKind.CronCompleted,
            Summary: isFailure
                ? $"定时任务「{e.Task.Name}」执行失败（{e.State}）：{e.Error ?? "未知错误"}"
                : $"定时任务「{e.Task.Name}」执行完成",
            WorkspaceId: e.Task.WorkspaceId,
            RelatedId: e.HistoryId ?? e.Task.Id,
            ObservedAtUtc: now,
            HighPriority: isFailure));
    }

    private bool ShouldReportSessionKey(string key, DateTimeOffset nowUtc)
    {
        if (_reportedSessions.TryGetValue(key, out var last) && (nowUtc - last) < TimeSpan.FromMinutes(30))
            return false;
        _reportedSessions[key] = nowUtc;
        return true;
    }

    private void Emit(GlauxObservedSignal signal)
    {
        try
        {
            SignalObserved?.Invoke(this, signal);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "GlauxSystemObserver listener threw on signal {Kind}", signal.Kind);
        }
    }

    internal static bool IsWithinBriefingTriggerWindow(DateTimeOffset localNow, string? hhmm, int windowMinutes = 15)
    {
        if (!TryParseHourMinute(hhmm, out var target)) return false;
        var nowMinutes = localNow.Hour * 60 + localNow.Minute;
        var targetMinutes = target.Hour * 60 + target.Minute;
        var diff = nowMinutes - targetMinutes;
        return diff >= 0 && diff < windowMinutes;
    }

    internal static bool TryParseHourMinute(string? hhmm, out TimeOnly time)
    {
        if (!string.IsNullOrWhiteSpace(hhmm)
            && TimeOnly.TryParseExact(hhmm.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            return true;
        }
        time = default;
        return false;
    }

    private static bool IsNoisyBuildPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/.git/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<(string DriveName, double FreeGb)> ProbeLocalDisks()
    {
        var list = new List<(string, double)>();
        try
        {
            var homeRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                if (!string.IsNullOrEmpty(homeRoot)
                    && !string.Equals(d.Name, homeRoot, StringComparison.OrdinalIgnoreCase)
                    && !d.Name.Equals("/", StringComparison.Ordinal))
                    continue;
                list.Add((d.Name, d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0)));
            }
        }
        catch
        {
            // 部分沙箱环境可能禁止枚举 DriveInfo，静默跳过
        }
        return list;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _pollGate.Dispose();
    }
}
