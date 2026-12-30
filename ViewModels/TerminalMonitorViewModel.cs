using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

/// <summary>
/// 右侧只读终端监视器视图模型：
/// - 绑定单条命令运行流（RunId），挂载期间通过 Pin 保护输出缓冲不被 LRU 淘汰；
/// - 严格只读观察：不提供任何停止按钮或输入写入通道；
/// - 支持搜索过滤、自动换行切换、展开完整命令与工作目录、复制输出/命令、自动跟随滚动与手动回底。
/// </summary>
public sealed partial class TerminalMonitorViewModel : ViewModelBase, IDisposable
{
    private const int MaxDisplayChars = 256 * 1024;
    private const int SilenceThresholdSeconds = 30;

    private readonly ILiveTaskStreamService _streams;
    private readonly ILocalizationService? _localization;
    private readonly Func<string, Task>? _injectedClipboard;
    private Func<string, Task>? _viewClipboard;
    private readonly IDisposable? _pin;
    private readonly object _chunkGate = new();
    private readonly StringBuilder _pendingChunks = new();
    private readonly StringBuilder _fullOutput = new();
    private DispatcherTimer? _elapsedTimer;
    private int _flushScheduled;
    private bool _disposed;

    public TerminalMonitorViewModel(
        string runId,
        ILiveTaskStreamService streams,
        ILocalizationService? localization = null,
        Func<string, Task>? copyToClipboard = null)
    {
        RunId = runId ?? throw new ArgumentNullException(nameof(runId));
        _streams = streams ?? throw new ArgumentNullException(nameof(streams));
        _localization = localization;
        _injectedClipboard = copyToClipboard;

        _pin = _streams.PinForMonitor(runId);

        var snap = _streams.GetRun(runId);
        if (snap != null)
        {
            ApplySnapshotMetadata(snap);
        }
        else
        {
            _displayTitle = "terminal";
            _command = string.Empty;
            _workingDirectory = string.Empty;
            _state = LiveTaskRunState.Succeeded;
            _startedAtUtc = DateTimeOffset.UtcNow;
            _lastOutputAtUtc = _startedAtUtc;
        }

        var initial = _streams.GetBufferedOutput(runId);
        if (!string.IsNullOrEmpty(initial))
        {
            _fullOutput.Append(initial);
            TrimBufferToCap();
        }
        _outputText = _fullOutput.ToString();
        _displayedText = _outputText;

        _streams.ChunkAppended += OnChunkAppended;
        _streams.TailUpdated += OnTailUpdated;
        if (_localization != null)
            _localization.LanguageChanged += OnLanguageChanged;

        UpdateTimingDisplays(DateTimeOffset.UtcNow);
        SyncElapsedTimer();
    }

    public string RunId { get; }

    public event EventHandler? ScrollToBottomRequested;
    public event EventHandler? StatusChanged;

    [ObservableProperty] private string _displayTitle = "terminal";
    [ObservableProperty] private string _command = string.Empty;
    [ObservableProperty] private string _workingDirectory = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    [NotifyPropertyChangedFor(nameof(IsSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(IsCancelledOrTimedOut))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private LiveTaskRunState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private int? _exitCode;

    [ObservableProperty] private bool _isDaemon;
    [ObservableProperty] private DateTimeOffset _startedAtUtc;
    [ObservableProperty] private DateTimeOffset _lastOutputAtUtc;
    [ObservableProperty] private DateTimeOffset? _finishedAtUtc;

    [ObservableProperty] private string _elapsedText = "0s";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSilenceHint))]
    private string _silenceHintText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyOutput))]
    private string _outputText = string.Empty;

    [ObservableProperty] private string _displayedText = string.Empty;

    [ObservableProperty] private bool _isCommandExpanded;
    [ObservableProperty] private bool _isSearchVisible;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private string _filterMatchSummary = string.Empty;
    [ObservableProperty] private bool _wordWrap = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowJumpToBottom))]
    private bool _followTail = true;

    public bool IsRunning => State == LiveTaskRunState.Running;
    public bool IsSucceeded => State == LiveTaskRunState.Succeeded;
    public bool IsFailed => State is LiveTaskRunState.Failed or LiveTaskRunState.TimedOut;
    public bool IsCancelledOrTimedOut => State is LiveTaskRunState.Cancelled or LiveTaskRunState.TimedOut;
    public bool HasSilenceHint => !string.IsNullOrEmpty(SilenceHintText);
    public bool IsEmptyOutput => string.IsNullOrEmpty(OutputText);
    public bool ShowJumpToBottom => !FollowTail && !IsEmptyOutput;
    public bool HasWorkingDirectory => !string.IsNullOrWhiteSpace(WorkingDirectory);

    public string StatusText => State switch
    {
        LiveTaskRunState.Running => L("RightPane.TerminalMonitor.StatusRunning", "Running"),
        LiveTaskRunState.Succeeded => ExitCode.HasValue
            ? string.Format(L("RightPane.TerminalMonitor.StatusSucceededCode", "Done ({0})"), ExitCode.Value)
            : L("RightPane.TerminalMonitor.StatusSucceeded", "Done"),
        LiveTaskRunState.Failed => ExitCode.HasValue
            ? string.Format(L("RightPane.TerminalMonitor.StatusFailedCode", "Failed ({0})"), ExitCode.Value)
            : L("RightPane.TerminalMonitor.StatusFailed", "Failed"),
        LiveTaskRunState.TimedOut => L("RightPane.TerminalMonitor.StatusTimedOut", "Timed out"),
        LiveTaskRunState.Cancelled => L("RightPane.TerminalMonitor.StatusCancelled", "Stopped"),
        _ => string.Empty
    };

    public string WaitingOutputPlaceholder => IsRunning
        ? L("RightPane.TerminalMonitor.WaitingOutput", "Command started; waiting for output…")
        : L("RightPane.TerminalMonitor.NoOutput", "This command produced no output.");

    internal void SetClipboardHandler(Func<string, Task>? handler) => _viewClipboard = handler;

    partial void OnFilterTextChanged(string value)
    {
        RebuildDisplayedText();
    }

    partial void OnOutputTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowJumpToBottom));
    }

    partial void OnStateChanged(LiveTaskRunState value)
    {
        OnPropertyChanged(nameof(WaitingOutputPlaceholder));
        SyncElapsedTimer();
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleCommandExpanded() => IsCommandExpanded = !IsCommandExpanded;

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchVisible = !IsSearchVisible;
        if (!IsSearchVisible && !string.IsNullOrEmpty(FilterText))
            FilterText = string.Empty;
    }

    [RelayCommand]
    private void ClearFilter() => FilterText = string.Empty;

    [RelayCommand]
    private void ToggleWordWrap() => WordWrap = !WordWrap;

    [RelayCommand]
    private void JumpToBottom()
    {
        FollowTail = true;
        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task CopyOutputAsync() => CopyTextAsync(OutputText);

    [RelayCommand]
    private Task CopyCommandAsync() => CopyTextAsync(Command);

    private async Task CopyTextAsync(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var handler = _injectedClipboard ?? _viewClipboard;
        if (handler == null) return;
        try
        {
            await handler(text);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to copy text from terminal monitor");
        }
    }

    private void OnChunkAppended(object? sender, LiveTaskChunkEvent e)
    {
        if (_disposed || !string.Equals(e.RunId, RunId, StringComparison.Ordinal)) return;
        if (string.IsNullOrEmpty(e.TextChunk)) return;

        lock (_chunkGate)
        {
            _pendingChunks.Append(e.TextChunk);
            if (_pendingChunks.Length > MaxDisplayChars)
                _pendingChunks.Remove(0, _pendingChunks.Length - MaxDisplayChars);
        }

        if (System.Threading.Interlocked.Exchange(ref _flushScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(FlushPendingChunksOnUiThread, DispatcherPriority.Background);
        }
    }

    private void FlushPendingChunksOnUiThread()
    {
        System.Threading.Interlocked.Exchange(ref _flushScheduled, 0);
        if (_disposed) return;

        string delta;
        lock (_chunkGate)
        {
            if (_pendingChunks.Length == 0) return;
            delta = _pendingChunks.ToString();
            _pendingChunks.Clear();
        }

        _fullOutput.Append(delta);
        TrimBufferToCap();
        OutputText = _fullOutput.ToString();
        LastOutputAtUtc = DateTimeOffset.UtcNow;
        SilenceHintText = string.Empty;
        RebuildDisplayedText();

        if (FollowTail)
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnTailUpdated(object? sender, LiveTaskTailUpdate e)
    {
        if (_disposed || !string.Equals(e.RunId, RunId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var snap = _streams.GetRun(RunId);
            if (snap != null)
            {
                ApplySnapshotMetadata(snap);
                UpdateTimingDisplays(DateTimeOffset.UtcNow);
            }
        });
    }

    private void ApplySnapshotMetadata(LiveTaskRunSnapshot snap)
    {
        DisplayTitle = snap.DisplayTitle;
        Command = snap.Command;
        if (!string.Equals(WorkingDirectory, snap.WorkingDirectory, StringComparison.Ordinal))
        {
            WorkingDirectory = snap.WorkingDirectory;
            OnPropertyChanged(nameof(HasWorkingDirectory));
        }
        IsDaemon = snap.IsDaemon;
        StartedAtUtc = snap.StartedAtUtc;
        LastOutputAtUtc = snap.LastOutputAtUtc;
        FinishedAtUtc = snap.FinishedAtUtc;
        ExitCode = snap.ExitCode;
        State = snap.State;
    }

    private void TrimBufferToCap()
    {
        if (_fullOutput.Length <= MaxDisplayChars) return;
        var excess = _fullOutput.Length - MaxDisplayChars;
        var nl = -1;
        for (var i = excess; i < Math.Min(_fullOutput.Length, excess + 512); i++)
        {
            if (_fullOutput[i] == '\n') { nl = i + 1; break; }
        }
        _fullOutput.Remove(0, nl > 0 ? nl : excess);
    }

    private void RebuildDisplayedText()
    {
        var filter = FilterText?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            DisplayedText = OutputText;
            FilterMatchSummary = string.Empty;
            return;
        }

        if (string.IsNullOrEmpty(OutputText))
        {
            DisplayedText = string.Empty;
            FilterMatchSummary = string.Format(L("RightPane.TerminalMonitor.MatchCount", "{0} matching lines"), 0);
            return;
        }

        var lines = OutputText.Split('\n');
        var matched = new List<string>();
        foreach (var line in lines)
        {
            if (line.Contains(filter, StringComparison.OrdinalIgnoreCase))
                matched.Add(line);
        }
        DisplayedText = string.Join('\n', matched);
        FilterMatchSummary = string.Format(L("RightPane.TerminalMonitor.MatchCount", "{0} matching lines"), matched.Count);
    }

    private void SyncElapsedTimer()
    {
        if (_disposed) return;
        if (IsRunning)
        {
            if (_elapsedTimer == null)
            {
                _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _elapsedTimer.Tick += (_, _) =>
                {
                    if (_disposed) return;
                    UpdateTimingDisplays(DateTimeOffset.UtcNow);
                };
            }
            if (!_elapsedTimer.IsEnabled)
                _elapsedTimer.Start();
        }
        else
        {
            _elapsedTimer?.Stop();
            UpdateTimingDisplays(FinishedAtUtc ?? DateTimeOffset.UtcNow);
        }
    }

    internal void UpdateTimingDisplays(DateTimeOffset nowUtc)
    {
        var end = IsRunning ? nowUtc : (FinishedAtUtc ?? nowUtc);
        var elapsed = end - StartedAtUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        ElapsedText = FormatDuration(elapsed);

        if (IsRunning)
        {
            var silent = nowUtc - LastOutputAtUtc;
            SilenceHintText = silent.TotalSeconds >= SilenceThresholdSeconds
                ? string.Format(L("Tool.LiveSilenceHint", "No output for {0}"), FormatDuration(silent))
                : string.Empty;
        }
        else
        {
            SilenceHintText = string.Empty;
        }
    }

    internal static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalSeconds < 60)
            return $"{(int)elapsed.TotalSeconds}s";
        if (elapsed.TotalHours < 1)
            return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
        return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(WaitingOutputPlaceholder));
            UpdateTimingDisplays(DateTimeOffset.UtcNow);
            if (!string.IsNullOrWhiteSpace(FilterText))
                RebuildDisplayedText();
        });
    }

    private string L(string key, string fallback) =>
        _localization?.GetString(key, fallback) ?? fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _elapsedTimer?.Stop();
        _elapsedTimer = null;
        _streams.ChunkAppended -= OnChunkAppended;
        _streams.TailUpdated -= OnTailUpdated;
        if (_localization != null)
            _localization.LanguageChanged -= OnLanguageChanged;
        _pin?.Dispose();
    }
}
