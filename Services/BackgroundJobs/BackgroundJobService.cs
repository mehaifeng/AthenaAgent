using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.BackgroundJobs;

/// <summary>
/// 线程安全、纯内存、有界容量的后台任务管理器（单会话最多 8 并发、保留最近 32 条已完成记录、单任务输出尾缓冲 256 KiB）。
/// </summary>
public sealed class BackgroundJobService : IBackgroundJobService
{
    public const int MaxActiveJobsPerConversation = 8;
    public const int MaxRetainedCompletedPerConversation = 32;
    public const int MaxOutputBufferChars = 256 * 1024;
    public const int SnapshotTailChars = 8_000;
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);
    private readonly object _capacityLock = new();
    private readonly ILogger _logger;
    private int _disposed;

    public BackgroundJobService(ILogger logger)
    {
        _logger = logger.ForContext<BackgroundJobService>();
    }

    public event EventHandler<BackgroundJobSnapshot>? JobUpdated;

    public BackgroundJobSnapshot StartJob(
        string conversationId,
        BackgroundJobKind kind,
        string title,
        Func<IBackgroundJobSink, CancellationToken, Task<BackgroundJobCompletion>> runner,
        Func<string, CancellationToken, Task<bool>>? sendInput = null,
        TimeSpan? timeout = null,
        bool isDaemon = false)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var normalizedConv = NormalizeConversationId(conversationId);
        var normalizedTitle = string.IsNullOrWhiteSpace(title) ? kind.ToString() : title.Trim();
        var jobId = $"job_{Guid.NewGuid():N}"[..16];

        JobEntry entry;
        lock (_capacityLock)
        {
            var activeCount = _jobs.Values.Count(j =>
                string.Equals(j.ConversationId, normalizedConv, StringComparison.Ordinal)
                && !j.IsTerminal);
            if (activeCount >= MaxActiveJobsPerConversation)
            {
                throw new InvalidOperationException(
                    $"Active background job limit reached ({MaxActiveJobsPerConversation}) for this conversation. Wait for or stop an existing job first.");
            }

            PruneCompletedUnsafe(normalizedConv);
            var created = new JobEntry(jobId, normalizedConv, kind, normalizedTitle, sendInput, timeout, isDaemon);
            try
            {
                _jobs[jobId] = created;
                entry = created;
                created = null;
            }
            finally
            {
                created?.Dispose();
            }
        }

        var initial = entry.ToSnapshot();
        RaiseUpdated(initial);

        entry.RunTask = Task.Run(() => ExecuteJobAsync(entry, runner));
        _logger.Information("Background job started: JobId={JobId}, Kind={Kind}, ConversationId={ConversationId}, Title={Title}",
            jobId, kind, normalizedConv, normalizedTitle);
        return initial;
    }

    public IReadOnlyList<BackgroundJobSnapshot> ListJobs(string? conversationId = null)
    {
        IEnumerable<JobEntry> src = _jobs.Values;
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var norm = NormalizeConversationId(conversationId);
            src = src.Where(j => string.Equals(j.ConversationId, norm, StringComparison.Ordinal));
        }

        return src
            .OrderByDescending(j => j.StartedAtUtc)
            .Select(j => j.ToSnapshot())
            .ToArray();
    }

    public BackgroundJobSnapshot? GetJob(string jobId, string? conversationId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return null;
        if (!string.IsNullOrWhiteSpace(conversationId)
            && !string.Equals(entry.ConversationId, NormalizeConversationId(conversationId), StringComparison.Ordinal))
            return null;
        return entry.ToSnapshot();
    }

    public async Task<BackgroundJobSnapshot?> WaitForJobAsync(
        string jobId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? conversationId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return null;
        if (!string.IsNullOrWhiteSpace(conversationId)
            && !string.Equals(entry.ConversationId, NormalizeConversationId(conversationId), StringComparison.Ordinal))
            return null;

        if (!entry.IsTerminal && timeout > TimeSpan.Zero)
        {
            await Task.WhenAny(entry.CompletedTask, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entry.ToSnapshot();
    }

    public async Task<(bool Accepted, string Message)> SendInputAsync(
        string jobId,
        string input,
        CancellationToken cancellationToken,
        string? conversationId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return (false, $"Background job '{jobId}' was not found.");
        if (!string.IsNullOrWhiteSpace(conversationId)
            && !string.Equals(entry.ConversationId, NormalizeConversationId(conversationId), StringComparison.Ordinal))
            return (false, $"Background job '{jobId}' does not belong to the current conversation.");
        if (entry.IsTerminal)
            return (false, $"Background job '{jobId}' has already finished ({entry.State}).");
        if (entry.SendInput == null)
            return (false, $"Background job '{jobId}' ({entry.Kind}) does not accept interactive stdin.");

        try
        {
            var ok = await entry.SendInput(input, cancellationToken).ConfigureAwait(false);
            return ok
                ? (true, $"Sent {input.Length} character(s) to job '{jobId}'.")
                : (false, $"Job '{jobId}' input stream is no longer writable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Failed to send stdin to background job {JobId}", jobId);
            return (false, $"Failed to send input to job '{jobId}': {ex.Message}");
        }
    }

    public async Task<bool> StopJobAsync(string jobId, string? conversationId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return false;
        if (!string.IsNullOrWhiteSpace(conversationId)
            && !string.Equals(entry.ConversationId, NormalizeConversationId(conversationId), StringComparison.Ordinal))
            return false;

        entry.RequestStop();
        var runTask = entry.RunTask;
        if (runTask != null && !runTask.IsCompleted)
        {
            try
            {
                await Task.WhenAny(runTask, Task.Delay(ShutdownDrainTimeout)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Stop drain observed expected job exit exception for {JobId}", jobId);
            }
        }
        return true;
    }

    public async Task StopConversationJobsAsync(string conversationId)
    {
        var norm = NormalizeConversationId(conversationId);
        var targets = _jobs.Values
            .Where(j => string.Equals(j.ConversationId, norm, StringComparison.Ordinal))
            .ToArray();

        foreach (var entry in targets)
        {
            entry.RequestStop();
        }

        var running = targets
            .Select(j => j.RunTask)
            .Where(t => t != null && !t.IsCompleted)
            .Cast<Task>()
            .ToArray();
        if (running.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(running), Task.Delay(ShutdownDrainTimeout)).ConfigureAwait(false);
        }

        foreach (var entry in targets)
        {
            entry.DisposeCtsIfCompleted();
        }

        lock (_capacityLock)
        {
            PruneCompletedUnsafe(norm);
        }
    }

    public IReadOnlyList<BackgroundJobSnapshot> DequeueCompletedNotifications(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return Array.Empty<BackgroundJobSnapshot>();
        var norm = NormalizeConversationId(conversationId);
        List<BackgroundJobSnapshot>? list = null;

        foreach (var entry in _jobs.Values.OrderBy(j => j.FinishedAtUtc ?? DateTimeOffset.MaxValue))
        {
            if (!string.Equals(entry.ConversationId, norm, StringComparison.Ordinal)) continue;
            if (entry.TryMarkNotified(out var snapshot))
            {
                list ??= [];
                list.Add(snapshot);
            }
        }

        return (IReadOnlyList<BackgroundJobSnapshot>?)list ?? Array.Empty<BackgroundJobSnapshot>();
    }

    public bool HasPendingWakeupJobs(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        var norm = NormalizeConversationId(conversationId);
        foreach (var entry in _jobs.Values)
        {
            if (!string.Equals(entry.ConversationId, norm, StringComparison.Ordinal)) continue;
            if (entry.HasUnnotifiedCompletion || (!entry.IsDaemon && !entry.IsTerminal))
                return true;
        }
        return false;
    }

    public async Task<bool> WaitForNextCompletionAsync(
        string conversationId,
        TimeSpan? timeout,
        TimeSpan coalesceWindow,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        var norm = NormalizeConversationId(conversationId);

        DateTimeOffset? deadline = timeout is { } t && t != Timeout.InfiniteTimeSpan
            ? DateTimeOffset.UtcNow + (t < TimeSpan.Zero ? TimeSpan.Zero : t)
            : null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnJobUpdated(object? _, BackgroundJobSnapshot snap)
            {
                if (string.Equals(snap.ConversationId, norm, StringComparison.Ordinal) && snap.IsTerminal)
                    signal.TrySetResult();
            }

            JobUpdated += OnJobUpdated;
            try
            {
                var convEntries = _jobs.Values
                    .Where(j => string.Equals(j.ConversationId, norm, StringComparison.Ordinal))
                    .ToArray();

                if (convEntries.Any(j => j.HasUnnotifiedCompletion))
                {
                    await CoalesceRemainingNonDaemonAsync(norm, coalesceWindow, deadline, cancellationToken).ConfigureAwait(false);
                    return true;
                }

                var runningNonDaemon = convEntries
                    .Where(j => !j.IsDaemon && !j.IsTerminal)
                    .Select(j => j.CompletedTask)
                    .ToArray();
                if (runningNonDaemon.Length == 0)
                    return false;

                var waitCandidates = new Task[runningNonDaemon.Length + 1];
                Array.Copy(runningNonDaemon, waitCandidates, runningNonDaemon.Length);
                waitCandidates[runningNonDaemon.Length] = signal.Task;
                var anyDone = Task.WhenAny(waitCandidates);

                if (deadline is { } dl)
                {
                    var remaining = dl - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero) return false;
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delayTask = Task.Delay(remaining, delayCts.Token);
                    var winner = await Task.WhenAny(anyDone, delayTask).ConfigureAwait(false);
                    delayCts.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (winner == delayTask) return false;
                }
                else
                {
                    await anyDone.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await CoalesceRemainingNonDaemonAsync(norm, coalesceWindow, deadline, cancellationToken).ConfigureAwait(false);
                return true;
            }
            finally
            {
                JobUpdated -= OnJobUpdated;
            }
        }
    }

    private async Task CoalesceRemainingNonDaemonAsync(
        string normalizedConv,
        TimeSpan coalesceWindow,
        DateTimeOffset? deadline,
        CancellationToken cancellationToken)
    {
        if (coalesceWindow <= TimeSpan.Zero) return;

        var remainingTasks = _jobs.Values
            .Where(j => string.Equals(j.ConversationId, normalizedConv, StringComparison.Ordinal)
                        && !j.IsDaemon
                        && !j.IsTerminal)
            .Select(j => j.CompletedTask)
            .ToArray();
        if (remainingTasks.Length == 0) return;

        var window = coalesceWindow;
        if (deadline is { } dl)
        {
            var left = dl - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) return;
            if (left < window) window = left;
        }

        using var coalesceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(Task.WhenAll(remainingTasks), Task.Delay(window, coalesceCts.Token)).ConfigureAwait(false);
        coalesceCts.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task ExecuteJobAsync(
        JobEntry entry,
        Func<IBackgroundJobSink, CancellationToken, Task<BackgroundJobCompletion>> runner)
    {
        BackgroundJobCompletion completion;
        try
        {
            completion = await runner(entry, entry.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var tail = entry.GetSummaryTail(1500);
            if (entry.WasTimedOut)
            {
                var summary = string.IsNullOrWhiteSpace(tail)
                    ? "Background job timed out."
                    : "Background job timed out. Partial output before timing out:\n" + tail;
                completion = new BackgroundJobCompletion(BackgroundJobState.TimedOut, summary);
            }
            else
            {
                var summary = string.IsNullOrWhiteSpace(tail)
                    ? "Background job was cancelled."
                    : "Background job was cancelled. Partial output before stopping:\n" + tail;
                completion = new BackgroundJobCompletion(BackgroundJobState.Cancelled, summary);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Background job {JobId} failed with exception", entry.JobId);
            completion = new BackgroundJobCompletion(BackgroundJobState.Failed, $"Exception: {ex.Message}");
        }

        var finalSnapshot = entry.Complete(completion);
        lock (_capacityLock)
        {
            PruneCompletedUnsafe(entry.ConversationId);
        }
        RaiseUpdated(finalSnapshot);
        _logger.Information("Background job finished: JobId={JobId}, State={State}, ExitCode={ExitCode}",
            entry.JobId, finalSnapshot.State, finalSnapshot.ExitCode);
    }

    private void PruneCompletedUnsafe(string conversationId)
    {
        var completed = _jobs.Values
            .Where(j => string.Equals(j.ConversationId, conversationId, StringComparison.Ordinal) && j.IsTerminal)
            .OrderByDescending(j => j.FinishedAtUtc ?? j.StartedAtUtc)
            .Skip(MaxRetainedCompletedPerConversation)
            .ToArray();

        foreach (var old in completed)
        {
            if (_jobs.TryRemove(old.JobId, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    private void RaiseUpdated(BackgroundJobSnapshot snapshot)
    {
        try
        {
            JobUpdated?.Invoke(this, snapshot);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "BackgroundJobService.JobUpdated listener threw for {JobId}", snapshot.JobId);
        }
    }

    private static string NormalizeConversationId(string? conversationId)
        => string.IsNullOrWhiteSpace(conversationId) ? "(default)" : conversationId.Trim();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var all = _jobs.Values.ToArray();
        foreach (var entry in all)
        {
            // 独立守护进程（isDaemon=true）的生命周期脱离宿主：宿主正常关闭时仅撤掉日志监听，不杀死服务进程；
            // 显式 StopJobAsync / StopConversationJobsAsync 才会真正停止守护进程。
            if (entry.IsDaemon)
                entry.RequestDetachForShutdown();
            else
                entry.RequestStop();
        }

        var running = all
            .Select(j => j.RunTask)
            .Where(t => t != null && !t.IsCompleted)
            .Cast<Task>()
            .ToArray();
        if (running.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(running), Task.Delay(ShutdownDrainTimeout)).ConfigureAwait(false);
        }

        foreach (var entry in all)
        {
            entry.DisposeCtsIfCompleted();
        }
        _jobs.Clear();
    }

    private sealed class JobEntry : IBackgroundJobSink, IDisposable
    {
        private readonly object _lock = new();
        private readonly StringBuilder _output = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DateTimeOffset? _timeoutAt;
        private bool _stopRequested;
        private bool _hostShutdownDetach;
        private bool _notified;
        private bool _ctsDisposed;
        private string _summary = string.Empty;
        private int? _exitCode;

        public JobEntry(
            string jobId,
            string conversationId,
            BackgroundJobKind kind,
            string title,
            Func<string, CancellationToken, Task<bool>>? sendInput,
            TimeSpan? timeout,
            bool isDaemon)
        {
            JobId = jobId;
            ConversationId = conversationId;
            Kind = kind;
            Title = title;
            SendInput = sendInput;
            IsDaemon = isDaemon;
            StartedAtUtc = DateTimeOffset.UtcNow;
            if (timeout is { } t && t > TimeSpan.Zero)
            {
                _timeoutAt = StartedAtUtc + t;
                _cts.CancelAfter(t);
            }
        }

        public string JobId { get; }
        public string ConversationId { get; }
        public BackgroundJobKind Kind { get; }
        public string Title { get; }
        public bool IsDaemon { get; }
        public bool IsHostShutdownDetach
        {
            get { lock (_lock) return _hostShutdownDetach; }
        }
        public Func<string, CancellationToken, Task<bool>>? SendInput { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public DateTimeOffset? FinishedAtUtc { get; private set; }
        public BackgroundJobState State { get; private set; } = BackgroundJobState.Running;
        public bool IsTerminal => State != BackgroundJobState.Running;
        public bool HasUnnotifiedCompletion
        {
            get { lock (_lock) return IsTerminal && !_notified; }
        }
        public CancellationToken Token => _cts.Token;
        public Task CompletedTask => _completed.Task;
        public Task? RunTask { get; set; }
        public bool WasTimedOut => !_stopRequested && _timeoutAt is { } deadline && DateTimeOffset.UtcNow >= deadline;

        public void AppendOutput(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            lock (_lock)
            {
                _output.Append(chunk);
                if (_output.Length > MaxOutputBufferChars)
                {
                    _output.Remove(0, _output.Length - MaxOutputBufferChars);
                }
            }
        }

        public void UpdateSummary(string summary)
        {
            lock (_lock)
            {
                _summary = summary ?? string.Empty;
            }
        }

        public void RequestStop()
        {
            lock (_lock)
            {
                _stopRequested = true;
                if (_ctsDisposed) return;
            }
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { /* Already disposed after exit. */ }
        }

        public void RequestDetachForShutdown()
        {
            lock (_lock)
            {
                _hostShutdownDetach = true;
                _stopRequested = true;
                if (_ctsDisposed) return;
            }
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { /* Already disposed after exit. */ }
        }

        public BackgroundJobSnapshot Complete(BackgroundJobCompletion completion)
        {
            BackgroundJobSnapshot snap;
            lock (_lock)
            {
                State = completion.State == BackgroundJobState.Running
                    ? BackgroundJobState.Succeeded
                    : completion.State;
                FinishedAtUtc = DateTimeOffset.UtcNow;
                _exitCode = completion.ExitCode;
                if (!string.IsNullOrWhiteSpace(completion.Summary))
                {
                    _summary = completion.Summary;
                }
                snap = BuildSnapshotUnsafe();
            }
            _completed.TrySetResult();
            return snap;
        }

        public bool TryMarkNotified(out BackgroundJobSnapshot snapshot)
        {
            lock (_lock)
            {
                if (!IsTerminal || _notified)
                {
                    snapshot = null!;
                    return false;
                }
                _notified = true;
                snapshot = BuildSnapshotUnsafe();
                return true;
            }
        }

        public string GetSummaryTail(int maxChars)
        {
            lock (_lock)
            {
                if (_output.Length == 0) return string.Empty;
                if (_output.Length <= maxChars) return _output.ToString().Trim();
                return "…\n" + _output.ToString(_output.Length - maxChars, maxChars).Trim();
            }
        }

        public BackgroundJobSnapshot ToSnapshot()
        {
            lock (_lock)
            {
                return BuildSnapshotUnsafe();
            }
        }

        public void DisposeCtsIfCompleted()
        {
            lock (_lock)
            {
                if (_ctsDisposed || (RunTask != null && !RunTask.IsCompleted)) return;
                _ctsDisposed = true;
            }
            _cts.Dispose();
        }

        public void Dispose() => DisposeCtsIfCompleted();

        private BackgroundJobSnapshot BuildSnapshotUnsafe()
        {
            var tail = _output.Length <= SnapshotTailChars
                ? _output.ToString()
                : _output.ToString(_output.Length - SnapshotTailChars, SnapshotTailChars);
            return new BackgroundJobSnapshot(
                JobId,
                ConversationId,
                Kind,
                Title,
                State,
                StartedAtUtc,
                FinishedAtUtc,
                _exitCode,
                tail,
                _summary,
                CanSendInput: !IsTerminal && SendInput != null,
                Notified: _notified,
                IsDaemon: IsDaemon);
        }
    }
}
