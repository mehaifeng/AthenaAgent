using Avalonia.Threading;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.ViewModels;

/// <summary>
/// 后台任务状态栏中的单条运行中任务视图模型（纯内存态，不落盘）。
/// </summary>
public sealed partial class BackgroundJobItemViewModel : ObservableObject
{
    private readonly Func<string, Task> _stopHandler;
    private readonly Action<string>? _watchMonitorHandler;

    public BackgroundJobItemViewModel(
        BackgroundJobSnapshot snapshot,
        Func<string, Task> stopHandler,
        string? liveRunId = null,
        Action<string>? watchMonitorHandler = null)
    {
        JobId = snapshot.JobId;
        Kind = snapshot.Kind;
        Title = snapshot.Title;
        DisplayTitle = Kind == BackgroundJobKind.ShellCommand
            ? TerminalCommandTitleParser.ExtractTitle(snapshot.Title)
            : snapshot.Title;
        IsDaemon = snapshot.IsDaemon;
        StartedAtUtc = snapshot.StartedAtUtc;
        LiveRunId = liveRunId;
        _stopHandler = stopHandler;
        _watchMonitorHandler = watchMonitorHandler;
        UpdateElapsed(DateTimeOffset.UtcNow);
    }

    public string JobId { get; }
    public BackgroundJobKind Kind { get; }
    public bool IsShellCommand => Kind == BackgroundJobKind.ShellCommand;
    public bool IsSubAgentBatch => Kind == BackgroundJobKind.SubAgentBatch;
    public string Title { get; }
    public string DisplayTitle { get; }
    public bool IsDaemon { get; }
    public DateTimeOffset StartedAtUtc { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWatchInRightPane))]
    private string? _liveRunId;

    public bool CanWatchInRightPane => IsShellCommand && !string.IsNullOrWhiteSpace(LiveRunId) && _watchMonitorHandler != null;

    internal void AttachLiveRunId(string runId)
    {
        if (!string.IsNullOrWhiteSpace(runId) && !string.Equals(LiveRunId, runId, StringComparison.Ordinal))
        {
            LiveRunId = runId;
        }
    }

    [RelayCommand]
    private void WatchInRightPane()
    {
        if (!string.IsNullOrWhiteSpace(LiveRunId))
            _watchMonitorHandler?.Invoke(LiveRunId);
    }

    [ObservableProperty]
    private string _elapsedText = "0s";

    [ObservableProperty]
    private bool _isStopping;

    public void UpdateElapsed(DateTimeOffset nowUtc)
    {
        var elapsed = nowUtc - StartedAtUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        ElapsedText = elapsed.TotalSeconds < 60
            ? $"{(int)elapsed.TotalSeconds}s"
            : elapsed.TotalHours < 1
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s"
                : $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (IsStopping) return;
        IsStopping = true;
        try
        {
            await _stopHandler(JobId);
        }
        finally
        {
            IsStopping = false;
        }
    }
}

/// <summary>
/// 停靠在输入框上方的会话级后台任务状态栏视图模型：
/// 实时投影当前会话的运行中后台任务，在回合进入被动唤醒等待态（background_job_wait）时明确提示用户，
/// 并支持单条停止或一键停止当前会话的全部后台任务。
/// </summary>
public sealed partial class BackgroundJobBarViewModel : ObservableObject, IDisposable
{
    private readonly IBackgroundJobService? _jobService;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private readonly Action<string>? _openTerminalMonitor;
    private readonly Func<string, string, string> _localize;
    private DispatcherTimer? _elapsedTimer;
    private string _conversationId = string.Empty;
    private bool _disposed;

    public BackgroundJobBarViewModel(
        IBackgroundJobService? jobService,
        Func<string, string, string> localize,
        ILiveTaskStreamService? liveTaskStreams = null,
        Action<string>? openTerminalMonitor = null)
    {
        _jobService = jobService;
        _localize = localize ?? ((_, fallback) => fallback);
        _liveTaskStreams = liveTaskStreams;
        _openTerminalMonitor = openTerminalMonitor;
        if (_jobService != null)
        {
            _jobService.JobUpdated += OnJobUpdated;
        }
        if (_liveTaskStreams != null && _openTerminalMonitor != null)
        {
            _liveTaskStreams.TailUpdated += OnLiveTaskTailUpdated;
        }
    }

    private void OnLiveTaskTailUpdated(object? sender, LiveTaskTailUpdate update)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(update.JobId)
            || string.IsNullOrWhiteSpace(update.RunId)
            || string.IsNullOrWhiteSpace(_conversationId)
            || !string.Equals(update.ConversationId, _conversationId, StringComparison.Ordinal))
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (_disposed || !string.Equals(update.ConversationId, _conversationId, StringComparison.Ordinal))
                return;

            var match = ActiveJobs.FirstOrDefault(j =>
                string.Equals(j.JobId, update.JobId, StringComparison.Ordinal));
            match?.AttachLiveRunId(update.RunId);
        });
    }

    private BackgroundJobItemViewModel CreateItem(BackgroundJobSnapshot snapshot)
    {
        var runId = snapshot.Kind == BackgroundJobKind.ShellCommand
            ? _liveTaskStreams?.GetRunByJobId(snapshot.JobId)?.RunId
            : null;
        return new BackgroundJobItemViewModel(snapshot, StopSingleJobAsync, runId, _openTerminalMonitor);
    }

    public ObservableCollection<BackgroundJobItemViewModel> ActiveJobs { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatusText))]
    private bool _isWaitingForWakeup;

    public bool HasActiveJobs => ActiveJobs.Count > 0;

    public bool ShowStopAllButton => ActiveJobs.Count > 1;

    public string HeaderStatusText => IsWaitingForWakeup
        ? string.Format(
            _localize("Chat.BackgroundJobs.HeaderWaiting", "Waiting for background tasks to finish ({0})"),
            ActiveJobs.Count)
        : string.Format(
            _localize("Chat.BackgroundJobs.HeaderRunning", "Background tasks running ({0})"),
            ActiveJobs.Count);

    public void SetConversationId(string? conversationId)
    {
        var normalized = conversationId?.Trim() ?? string.Empty;
        if (string.Equals(_conversationId, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _conversationId = normalized;
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            IsWaitingForWakeup = false;
            RefreshOnUiThread();
        });
    }

    public void SetWaitingForWakeup(bool isWaiting)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            IsWaitingForWakeup = isWaiting;
            RefreshOnUiThread();
        });
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(HeaderStatusText));
    }

    public void Refresh()
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            RefreshOnUiThread();
        });
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        if (_jobService == null || string.IsNullOrWhiteSpace(_conversationId)) return;
        try
        {
            await _jobService.StopConversationJobsAsync(_conversationId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to stop all background jobs for conversation {ConversationId}", _conversationId);
        }
        finally
        {
            Refresh();
        }
    }

    private async Task StopSingleJobAsync(string jobId)
    {
        if (_jobService == null || string.IsNullOrWhiteSpace(_conversationId)) return;
        try
        {
            await _jobService.StopJobAsync(jobId, _conversationId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to stop background job {JobId}", jobId);
        }
        finally
        {
            Refresh();
        }
    }

    private void OnJobUpdated(object? sender, BackgroundJobSnapshot snapshot)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(_conversationId)
            || !string.Equals(snapshot.ConversationId, _conversationId, StringComparison.Ordinal))
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (_disposed) return;
            if (!string.Equals(snapshot.ConversationId, _conversationId, StringComparison.Ordinal))
            {
                return;
            }
            ApplySnapshotOnUiThread(snapshot);
        });
    }

    private void RefreshOnUiThread()
    {
        ActiveJobs.Clear();
        if (_jobService != null && !string.IsNullOrWhiteSpace(_conversationId))
        {
            var running = _jobService.ListJobs(_conversationId)
                .Where(job => !job.IsTerminal)
                .OrderBy(job => job.StartedAtUtc)
                .ToList();
            foreach (var job in running)
            {
                ActiveJobs.Add(CreateItem(job));
            }
        }

        NotifyCollectionStateChanged();
    }

    private void ApplySnapshotOnUiThread(BackgroundJobSnapshot snapshot)
    {
        var existingIndex = -1;
        for (int i = 0; i < ActiveJobs.Count; i++)
        {
            if (string.Equals(ActiveJobs[i].JobId, snapshot.JobId, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (snapshot.IsTerminal)
        {
            if (existingIndex >= 0)
            {
                ActiveJobs.RemoveAt(existingIndex);
                NotifyCollectionStateChanged();
            }
            return;
        }

        if (existingIndex < 0)
        {
            ActiveJobs.Add(CreateItem(snapshot));
            NotifyCollectionStateChanged();
        }
        else
        {
            var existing = ActiveJobs[existingIndex];
            if (existing.IsShellCommand && !existing.CanWatchInRightPane && _openTerminalMonitor != null)
            {
                var resolvedRunId = _liveTaskStreams?.GetRunByJobId(snapshot.JobId)?.RunId;
                if (!string.IsNullOrWhiteSpace(resolvedRunId))
                    ActiveJobs[existingIndex] = CreateItem(snapshot);
            }
            ActiveJobs[existingIndex].UpdateElapsed(DateTimeOffset.UtcNow);
        }
    }

    private void NotifyCollectionStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveJobs));
        OnPropertyChanged(nameof(ShowStopAllButton));
        OnPropertyChanged(nameof(HeaderStatusText));
        SyncElapsedTimer();
    }

    private void SyncElapsedTimer()
    {
        if (ActiveJobs.Count == 0)
        {
            if (_elapsedTimer != null)
            {
                _elapsedTimer.Stop();
            }
            return;
        }

        if (_elapsedTimer == null)
        {
            _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _elapsedTimer.Tick += OnElapsedTimerTick;
        }

        if (!_elapsedTimer.IsEnabled)
        {
            _elapsedTimer.Start();
        }
    }

    private void OnElapsedTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || ActiveJobs.Count == 0)
        {
            _elapsedTimer?.Stop();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var item in ActiveJobs)
        {
            item.UpdateElapsed(now);
        }
    }

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_jobService != null)
        {
            _jobService.JobUpdated -= OnJobUpdated;
        }
        if (_liveTaskStreams != null && _openTerminalMonitor != null)
        {
            _liveTaskStreams.TailUpdated -= OnLiveTaskTailUpdated;
        }

        if (_elapsedTimer != null)
        {
            _elapsedTimer.Stop();
            _elapsedTimer.Tick -= OnElapsedTimerTick;
            _elapsedTimer = null;
        }
    }
}
