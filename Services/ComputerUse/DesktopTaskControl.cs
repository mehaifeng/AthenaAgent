using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.ComputerUse;

internal enum DesktopPauseKind
{
    UserTakeover,
    AgentHandoff
}

/// <summary>
/// Coordinates desktop task ownership, cancellable observation generations, active execution budget,
/// and bounded pause/handoff timers so a paused desktop task can never hang past its wall-clock ceiling.
/// </summary>
internal sealed class DesktopTaskControl : IDisposable
{
    internal static readonly TimeSpan DefaultHandoffIdleTimeout = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan DefaultTakeoverIdleTimeout = TimeSpan.FromMinutes(5);

    private readonly object _state = new();
    private readonly SemaphoreSlim _input = new(1, 1);
    private readonly CancellationToken _run;
    private readonly CancellationTokenSource _deadline;
    private readonly Action<string?, DesktopPauseKind> _paused;
    private readonly Action _resumed;
    private readonly TimeSpan _handoffIdleLimit;
    private readonly TimeSpan _takeoverIdleLimit;
    private readonly long _startedAt;
    private readonly TimeSpan _wallClockCeiling;

    private CancellationTokenSource _observation;
    private TaskCompletionSource? _resume;
    private long _activeSince;
    private TimeSpan _remainingActive;
    private int _generation;
    private bool _afterTakeover;
    private bool _disposed;
    private DesktopPauseKind? _pauseKind;
    private string? _pauseReason;

    public DesktopTaskControl(
        CancellationToken run,
        CancellationTokenSource deadline,
        TimeSpan activeLimit,
        Action<string?, DesktopPauseKind> paused,
        Action resumed,
        TimeSpan? handoffIdleLimit = null,
        TimeSpan? wallClockCeiling = null)
    {
        _run = run;
        _observation = CancellationTokenSource.CreateLinkedTokenSource(run);
        _deadline = deadline;
        _paused = paused;
        _resumed = resumed;
        _remainingActive = activeLimit > TimeSpan.Zero ? activeLimit : TimeSpan.FromSeconds(1);
        _handoffIdleLimit = handoffIdleLimit ?? DefaultHandoffIdleTimeout;
        _takeoverIdleLimit = DefaultTakeoverIdleTimeout;
        _wallClockCeiling = wallClockCeiling ?? TimeSpan.FromTicks(Math.Max(
            activeLimit.Ticks * 2,
            activeLimit.Ticks + DefaultTakeoverIdleTimeout.Ticks));
        _startedAt = Stopwatch.GetTimestamp();
        _activeSince = _startedAt;
        _deadline.CancelAfter(_remainingActive);
    }

    public bool IsPaused { get { lock (_state) return _resume != null; } }
    public string? PauseReason { get { lock (_state) return _pauseReason; } }
    public DesktopPauseKind? PauseKind { get { lock (_state) return _pauseKind; } }
    public bool TimedOutWhilePaused { get { lock (_state) return _resume != null && _deadline.IsCancellationRequested; } }

    public bool IsSuperseded(int generation)
    {
        lock (_state)
            return _disposed || _resume != null || _generation != generation || _run.IsCancellationRequested;
    }

    public void Pause(string? reason = null, DesktopPauseKind kind = DesktopPauseKind.UserTakeover)
    {
        lock (_state)
        {
            if (_disposed || _resume != null || _run.IsCancellationRequested) return;
            _remainingActive -= Stopwatch.GetElapsedTime(_activeSince);
            if (_remainingActive <= TimeSpan.Zero)
            {
                _deadline.Cancel();
                return;
            }
            _pauseKind = kind;
            _pauseReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _generation++;
            _afterTakeover = true;
            _observation.Cancel();
            ArmPauseDeadlineLocked(kind);
            _paused(_pauseReason, kind);
        }
    }

    private void ArmPauseDeadlineLocked(DesktopPauseKind kind)
    {
        var wallRemaining = _wallClockCeiling - Stopwatch.GetElapsedTime(_startedAt);
        if (wallRemaining <= TimeSpan.Zero)
        {
            _deadline.Cancel();
            return;
        }
        var idleBudget = kind == DesktopPauseKind.AgentHandoff ? _handoffIdleLimit : _takeoverIdleLimit;
        var next = idleBudget < wallRemaining ? idleBudget : wallRemaining;
        _deadline.CancelAfter(next > TimeSpan.Zero ? next : TimeSpan.FromMilliseconds(50));
    }

    public async Task ResumeAsync(CancellationToken token)
    {
        await _input.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_state)
            {
                if (_disposed || _resume == null || _run.IsCancellationRequested) return;
                var wallRemaining = _wallClockCeiling - Stopwatch.GetElapsedTime(_startedAt);
                if (wallRemaining <= TimeSpan.Zero || _remainingActive <= TimeSpan.Zero)
                {
                    _deadline.Cancel();
                    return;
                }
                var resume = _resume;
                _observation.Dispose();
                _observation = CancellationTokenSource.CreateLinkedTokenSource(_run);
                _resume = null;
                _pauseKind = null;
                _pauseReason = null;
                _activeSince = Stopwatch.GetTimestamp();
                var nextLimit = _remainingActive < wallRemaining ? _remainingActive : wallRemaining;
                _deadline.CancelAfter(nextLimit);
                resume.TrySetResult();
                _resumed();
            }
        }
        finally { _input.Release(); }
    }

    public async Task<(int Generation, CancellationToken Token, bool AfterTakeover)> NextObservationAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (_state)
            {
                token.ThrowIfCancellationRequested();
                if (_resume == null) return (_generation, _observation.Token, _afterTakeover);
                wait = _resume.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public async Task<InputLease?> BeginAgentInputAsync(int generation, CancellationToken token)
    {
        await _input.WaitAsync(token).ConfigureAwait(false);
        lock (_state)
        {
            if (!_disposed && _resume == null && _generation == generation) return new InputLease(_input);
            _input.Release();
            return null;
        }
    }

    public void Dispose()
    {
        lock (_state)
        {
            _disposed = true;
            _observation.Dispose();
            _resume?.TrySetCanceled();
        }
    }

    internal sealed class InputLease(SemaphoreSlim input) : IDisposable
    {
        public void Dispose() => input.Release();
    }
}
