using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services;

/// <summary>
/// 后台异步对话反思调度服务：追踪未反思会话的水位线（<c>AthenaData/reflection_state.json</c>），
/// 在空闲期达到阈值或用户主动请求时备份知识库并运行 <see cref="ConversationReflectionRunner"/>。
/// </summary>
public sealed class ConversationReflectionService : IConversationReflectionService, IDisposable
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IConfigService _configService;
    private readonly IConversationArchiveReader _archiveReader;
    private readonly IKnowledgeBaseService _knowledgeBase;
    private readonly IUserProfileService _userProfile;
    private readonly IPlatformPathService _pathService;
    private readonly ConversationReflectionRunner _runner;
    private readonly ILogger _logger;
    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly object _timerLock = new();
    private Timer? _idleTimer;
    private bool _disposed;

    public ConversationReflectionState State { get; private set; } = new();
    public bool IsRunning => _runLock.CurrentCount == 0;
    public event EventHandler<ConversationReflectionState>? StateChanged;

    public ConversationReflectionService(
        IConfigService configService,
        IConversationArchiveReader archiveReader,
        IKnowledgeBaseService knowledgeBase,
        IUserProfileService userProfile,
        IPlatformPathService pathService,
        ConversationReflectionRunner runner,
        ILogger logger)
    {
        _configService = configService;
        _archiveReader = archiveReader;
        _knowledgeBase = knowledgeBase;
        _userProfile = userProfile;
        _pathService = pathService;
        _runner = runner;
        _logger = logger.ForContext<ConversationReflectionService>();
        _stateFilePath = Path.Combine(_pathService.GetAppDataDirectory(), "reflection_state.json");
        State = LoadState();
    }

    public void NotifyConversationTurnCompleted(string? historyId, long revision)
    {
        if (_disposed) return;
        var config = _configService.Load();
        if (!config.ConversationReflectionEnabled) return;

        lock (_timerLock)
        {
            if (_disposed) return;
            State.UnreflectedTurnsSinceLastRun++;
            SaveState(State);
            _idleTimer?.Dispose();
            _idleTimer = new Timer(_ => _ = TriggerIdleCheckAsync(), null, IdleDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task TriggerIdleCheckAsync()
    {
        try
        {
            await RunIfDueAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Idle conversation reflection check exited with error");
        }
    }

    public async Task<ConversationReflectionState> RunIfDueAsync(CancellationToken cancellationToken = default)
    {
        var config = _configService.Load();
        if (!config.ConversationReflectionEnabled) return State;
        var minTurns = Math.Max(1, config.ConversationReflectionMinTurns);
        if (State.UnreflectedTurnsSinceLastRun < minTurns) return State;
        return await RunCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ConversationReflectionState> RunNowAsync(CancellationToken cancellationToken = default)
        => RunCoreAsync(cancellationToken);

    private async Task<ConversationReflectionState> RunCoreAsync(CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return State;

        try
        {
            var recent = await _archiveReader.QueryDirectoryAsync(limit: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
            var candidates = recent
                .Where(e => !State.ReflectedRevisions.TryGetValue(e.HistoryId, out var seenRev) || e.Revision > seenRev)
                .Take(8)
                .ToList();

            if (candidates.Count == 0)
            {
                State.UnreflectedTurnsSinceLastRun = 0;
                SaveState(State);
                return State;
            }

            _userProfile.EnsureProfileFileExists();
            TryBackupKnowledgeBase();

            var sb = new StringBuilder();
            sb.AppendLine($"KnowledgeBase root: {_knowledgeBase.KnowledgeBasePath}");
            sb.AppendLine($"UserProfile file: {UserProfileService.ProfileFileName}");
            sb.AppendLine("Newly updated conversations since last reflection (use read_conversation with these historyIds):");
            foreach (var c in candidates)
            {
                sb.Append("- historyId=").Append(c.HistoryId)
                  .Append(", mode=").Append(c.SessionMode.ToStorageValue())
                  .Append(", title=\"").Append(c.Title.Replace('"', '\'')).Append('"')
                  .Append(", updated=").AppendLine(c.UpdatedAt.ToString("yyyy-MM-dd HH:mm"));
            }

            var (success, summary) = await _runner.RunAsync(sb.ToString(), cancellationToken).ConfigureAwait(false);
            if (success)
            {
                foreach (var c in candidates)
                {
                    State.ReflectedRevisions[c.HistoryId] = c.Revision;
                }
                State.UnreflectedTurnsSinceLastRun = 0;
                await _userProfile.EnforceBudgetAsync(_userProfile.ProfileFilePath, cancellationToken).ConfigureAwait(false);
                await _knowledgeBase.RefreshVectorCacheAsync().ConfigureAwait(false);
            }

            State.LastRunUtc = DateTimeOffset.UtcNow;
            State.LastSuccess = success;
            State.LastSummary = summary;
            State.TotalRuns++;
            SaveState(State);
            StateChanged?.Invoke(this, State);
            return State;
        }
        finally
        {
            _runLock.Release();
        }
    }

    private void TryBackupKnowledgeBase()
    {
        try
        {
            var kbRoot = _knowledgeBase.KnowledgeBasePath;
            if (!Directory.Exists(kbRoot)) return;
            var backupRoot = Path.Combine(_pathService.GetAppDataDirectory(), "KnowledgeBase.backup");
            Directory.CreateDirectory(backupRoot);
            foreach (var file in Directory.EnumerateFiles(kbRoot, "*.md", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(kbRoot, file);
                var dst = Path.Combine(backupRoot, rel);
                var dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
                File.Copy(file, dst, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pre-reflection KnowledgeBase backup failed");
        }
    }

    private ConversationReflectionState LoadState()
    {
        try
        {
            if (!File.Exists(_stateFilePath)) return new ConversationReflectionState();
            var json = File.ReadAllText(_stateFilePath);
            return JsonSerializer.Deserialize<ConversationReflectionState>(json, JsonOptions) ?? new ConversationReflectionState();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to load reflection_state.json; starting fresh");
            return new ConversationReflectionState();
        }
    }

    private void SaveState(ConversationReflectionState state)
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _stateFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to persist reflection_state.json");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_timerLock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
        _runLock.Dispose();
    }
}
