using Avalonia.Threading;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;

namespace Athena.UI.ViewModels;

/// <summary>
/// 多步任务看板中的单条步骤视图模型（纯内存态，不落盘）。
/// </summary>
public sealed class TaskStepItemViewModel
{
    public TaskStepItemViewModel(
        TaskStepItem item,
        bool isPlanPaused,
        Func<string, string, string> localize)
    {
        ArgumentNullException.ThrowIfNull(item);
        Index = item.Index;
        StepNumberText = $"{item.Index}.";
        Title = item.Title;
        Detail = item.Detail ?? string.Empty;
        HasDetail = !string.IsNullOrWhiteSpace(item.Detail);
        Status = item.Status;

        IsPending = item.Status == TaskStepStatus.Pending;
        IsInProgress = item.Status == TaskStepStatus.InProgress;
        IsDone = item.Status == TaskStepStatus.Done;
        IsSkipped = item.Status == TaskStepStatus.Skipped;
        IsFailed = item.Status == TaskStepStatus.Failed;

        IsActivelyRunning = IsInProgress && !isPlanPaused;
        IsPausedInProgress = IsInProgress && isPlanPaused;
        ShowDetail = HasDetail && (IsInProgress || IsFailed || IsSkipped);

        StatusText = item.Status switch
        {
            TaskStepStatus.Done => localize("Chat.TaskPlan.Status.Done", "Done"),
            TaskStepStatus.InProgress => isPlanPaused
                ? localize("Chat.TaskPlan.Status.Paused", "Paused")
                : localize("Chat.TaskPlan.Status.InProgress", "In progress"),
            TaskStepStatus.Skipped => localize("Chat.TaskPlan.Status.Skipped", "Skipped"),
            TaskStepStatus.Failed => localize("Chat.TaskPlan.Status.Failed", "Failed"),
            _ => localize("Chat.TaskPlan.Status.Pending", "Pending")
        };

        TooltipText = HasDetail
            ? $"{Index}. {Title}\n{Detail}"
            : $"{Index}. {Title}";
    }

    public int Index { get; }
    public string StepNumberText { get; }
    public string Title { get; }
    public string Detail { get; }
    public bool HasDetail { get; }
    public bool ShowDetail { get; }
    public TaskStepStatus Status { get; }
    public bool IsPending { get; }
    public bool IsInProgress { get; }
    public bool IsDone { get; }
    public bool IsSkipped { get; }
    public bool IsFailed { get; }
    public bool IsActivelyRunning { get; }
    public bool IsPausedInProgress { get; }
    public string StatusText { get; }
    public string TooltipText { get; }
}

/// <summary>
/// 停靠在输入框上方的会话级多步任务步骤看板视图模型（方案一）：
/// 订阅 <see cref="ITaskPlanService"/> 的不可变快照并投影到主对话 UI；
/// 支持按会话记忆展开/收起偏好、全部完成后自动收成单行绿色完成条、回合中断转暂停态与手动关闭。
/// </summary>
public sealed partial class TaskPlanBarViewModel : ObservableObject, IDisposable
{
    private readonly ITaskPlanService? _taskPlanService;
    private readonly Func<string, string, string> _localize;
    private readonly Dictionary<string, bool> _expandStateByConversation = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskPlanRunState> _lastRunStateByConversation = new(StringComparer.Ordinal);
    private string _conversationId = string.Empty;
    private TaskPlanSnapshot? _currentSnapshot;
    private bool _disposed;

    public TaskPlanBarViewModel(
        ITaskPlanService? taskPlanService,
        Func<string, string, string> localize)
    {
        _taskPlanService = taskPlanService;
        _localize = localize ?? ((_, fallback) => fallback);
        if (_taskPlanService != null)
        {
            _taskPlanService.PlanChanged += OnPlanChanged;
        }
    }

    public ObservableCollection<TaskStepItemViewModel> Steps { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleTooltipText))]
    private bool _isExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan))]
    [NotifyPropertyChangedFor(nameof(HeaderTitleText))]
    [NotifyPropertyChangedFor(nameof(ProgressCounterText))]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsPaused))]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(ShowDismissButton))]
    private int _snapshotRevision;

    public bool HasPlan => _currentSnapshot is { TotalCount: > 0 };

    public bool IsActive => _currentSnapshot?.RunState == TaskPlanRunState.Active;

    public bool IsPaused => _currentSnapshot?.RunState == TaskPlanRunState.Paused;

    public bool IsCompleted => _currentSnapshot?.RunState == TaskPlanRunState.Completed;

    public bool ShowDismissButton => IsCompleted || IsPaused;

    public string ProgressCounterText => _currentSnapshot is { TotalCount: > 0 } snap
        ? $"{snap.ResolvedCount}/{snap.TotalCount}"
        : string.Empty;

    public double ProgressPercent => _currentSnapshot is { TotalCount: > 0 } snap
        ? Math.Clamp((double)snap.ResolvedCount / snap.TotalCount * 100.0, 0.0, 100.0)
        : 0.0;

    public string HeaderTitleText
    {
        get
        {
            if (_currentSnapshot is not { TotalCount: > 0 } snap)
                return string.Empty;

            if (snap.RunState == TaskPlanRunState.Completed)
            {
                var doneHeading = _localize("Chat.TaskPlan.HeaderCompleted", "Task completed");
                return string.IsNullOrWhiteSpace(snap.Title)
                    ? doneHeading
                    : $"{doneHeading} · {snap.Title}";
            }

            if (snap.RunState == TaskPlanRunState.Paused)
            {
                var focus = snap.ActiveStep ?? snap.FirstFailedStep ?? snap.FirstPendingStep;
                if (focus != null)
                {
                    return string.Format(
                        CultureInfo.CurrentCulture,
                        _localize("Chat.TaskPlan.HeaderPausedStep", "Paused · Step {0}/{1} · {2}"),
                        focus.Index,
                        snap.TotalCount,
                        focus.Title);
                }

                return string.Format(
                    CultureInfo.CurrentCulture,
                    _localize("Chat.TaskPlan.HeaderPaused", "Paused ({0}/{1})"),
                    snap.ResolvedCount,
                    snap.TotalCount);
            }

            if (snap.ActiveStep is { } active)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    _localize("Chat.TaskPlan.HeaderActiveStep", "Step {0}/{1} · {2}"),
                    active.Index,
                    snap.TotalCount,
                    active.Title);
            }

            if (snap.FirstFailedStep is { } failed)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    _localize("Chat.TaskPlan.HeaderFailedStep", "Step {0}/{1} failed · {2}"),
                    failed.Index,
                    snap.TotalCount,
                    failed.Title);
            }

            if (!string.IsNullOrWhiteSpace(snap.Title))
            {
                return snap.Title;
            }

            return string.Format(
                CultureInfo.CurrentCulture,
                _localize("Chat.TaskPlan.HeaderDefault", "Task plan ({0}/{1})"),
                snap.ResolvedCount,
                snap.TotalCount);
        }
    }

    public string ToggleTooltipText => IsExpanded
        ? _localize("Chat.TaskPlan.Collapse", "Collapse steps")
        : _localize("Chat.TaskPlan.Expand", "Expand steps");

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
            ApplySnapshotOnUiThread(_taskPlanService?.GetPlan(_conversationId), isConversationSwitch: true);
        });
    }

    public void RefreshLocalization()
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            RebuildRowsOnUiThread(_currentSnapshot);
            OnPropertyChanged(nameof(HeaderTitleText));
            OnPropertyChanged(nameof(ToggleTooltipText));
        });
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (!HasPlan) return;
        IsExpanded = !IsExpanded;
        if (!string.IsNullOrEmpty(_conversationId))
        {
            _expandStateByConversation[_conversationId] = IsExpanded;
        }
    }

    [RelayCommand]
    private void Dismiss()
    {
        if (string.IsNullOrWhiteSpace(_conversationId)) return;
        _expandStateByConversation.Remove(_conversationId);
        _lastRunStateByConversation.Remove(_conversationId);
        if (_taskPlanService != null)
        {
            _taskPlanService.ClearPlan(_conversationId);
        }
        else
        {
            ApplySnapshotOnUiThread(null, isConversationSwitch: false);
        }
    }

    private void OnPlanChanged(object? sender, TaskPlanChangedEventArgs e)
    {
        if (_disposed) return;
        if (!string.Equals(e.ConversationId, _conversationId, StringComparison.Ordinal))
        {
            // 非当前展示会话的看板被清空时，同步回收其本地折叠记忆；更新态在切换会话时自动投影。
            if (e.Snapshot == null)
            {
                RunOnUiThread(() =>
                {
                    if (_disposed) return;
                    _expandStateByConversation.Remove(e.ConversationId);
                    _lastRunStateByConversation.Remove(e.ConversationId);
                });
            }
            return;
        }

        RunOnUiThread(() =>
        {
            if (_disposed) return;
            if (!string.Equals(e.ConversationId, _conversationId, StringComparison.Ordinal)) return;
            ApplySnapshotOnUiThread(e.Snapshot, isConversationSwitch: false);
        });
    }

    private void ApplySnapshotOnUiThread(TaskPlanSnapshot? snapshot, bool isConversationSwitch)
    {
        _currentSnapshot = snapshot;
        RebuildRowsOnUiThread(snapshot);

        if (snapshot == null || snapshot.TotalCount == 0)
        {
            if (!isConversationSwitch && !string.IsNullOrEmpty(_conversationId))
            {
                _expandStateByConversation.Remove(_conversationId);
                _lastRunStateByConversation.Remove(_conversationId);
            }
            IsExpanded = true;
            SnapshotRevision++;
            return;
        }

        var convKey = _conversationId;
        TaskPlanRunState prevRunState = default;
        var hasPrevRunState = !string.IsNullOrEmpty(convKey)
            && _lastRunStateByConversation.TryGetValue(convKey, out prevRunState);

        bool targetExpanded;
        if (isConversationSwitch)
        {
            // 切回已有会话时，若用户之前手动折叠/展开过则尊重偏好；否则已完成态默认折叠、运行/暂停态默认展开。
            targetExpanded = !string.IsNullOrEmpty(convKey) && _expandStateByConversation.TryGetValue(convKey, out var saved)
                ? saved
                : snapshot.RunState != TaskPlanRunState.Completed;
        }
        else if (snapshot.RunState == TaskPlanRunState.Completed && (!hasPrevRunState || prevRunState != TaskPlanRunState.Completed))
        {
            // 首次进入全部完成态：自动收起为单行绿色完成摘要条（用户之后仍可点开复盘）。
            targetExpanded = false;
        }
        else if (snapshot.RunState == TaskPlanRunState.Active && (!hasPrevRunState || prevRunState == TaskPlanRunState.Completed))
        {
            // 全新任务或从已完成态开启新计划：默认展开展示步骤清单。
            targetExpanded = true;
        }
        else if (!string.IsNullOrEmpty(convKey) && _expandStateByConversation.TryGetValue(convKey, out var manual))
        {
            targetExpanded = manual;
        }
        else
        {
            targetExpanded = snapshot.RunState != TaskPlanRunState.Completed;
        }

        IsExpanded = targetExpanded;
        if (!string.IsNullOrEmpty(convKey))
        {
            _expandStateByConversation[convKey] = targetExpanded;
            _lastRunStateByConversation[convKey] = snapshot.RunState;
        }

        SnapshotRevision++;
    }

    private void RebuildRowsOnUiThread(TaskPlanSnapshot? snapshot)
    {
        Steps.Clear();
        if (snapshot == null) return;

        var isPaused = snapshot.RunState == TaskPlanRunState.Paused;
        foreach (var step in snapshot.Steps)
        {
            Steps.Add(new TaskStepItemViewModel(step, isPaused, _localize));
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
        if (_taskPlanService != null)
        {
            _taskPlanService.PlanChanged -= OnPlanChanged;
        }
    }
}
