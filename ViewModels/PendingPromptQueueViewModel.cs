using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using Athena.UI.Models.Composer;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>向会话内存队列提交一条待发消息的结果。</summary>
public sealed record PromptEnqueueResult(
    bool Accepted,
    bool DegradedToQueue = false,
    QueuedPromptState EffectiveState = QueuedPromptState.Queued,
    string? FeedbackMessage = null,
    bool IsError = false);

/// <summary>停靠条中单条待发提示词的视图模型（纯内存，不落盘）。</summary>
public sealed partial class QueuedPromptItemViewModel : ObservableObject
{
    private readonly PendingPromptQueueViewModel _owner;
    private readonly Func<string, string, string> _getString;
    private readonly string? _steerBlockedReasonLocKey;
    private readonly string? _steerBlockedDefaultReason;

    internal QueuedPromptItemViewModel(
        PendingPromptQueueViewModel owner,
        Func<string, string, string> getString,
        QueuedPromptSnapshot snapshot,
        QueuedPromptState initialState,
        SteerEligibilityResult eligibility,
        bool isHostSending)
    {
        _owner = owner;
        _getString = getString;
        Id = snapshot.Id;
        RawInputText = snapshot.RawInputText;
        ActiveModeChip = snapshot.ActiveModeChip;
        PendingChips = snapshot.PendingChips;
        EnqueuedAt = snapshot.EnqueuedAt;
        CanSteer = eligibility.CanSteer;
        _steerBlockedReasonLocKey = eligibility.ReasonLocKey;
        _steerBlockedDefaultReason = eligibility.DefaultReason;
        _state = initialState;
        _isHostSending = isHostSending;

        var badgeParts = new List<string>();
        if (ActiveModeChip is not null) badgeParts.Add(ActiveModeChip.Label);
        foreach (var chip in PendingChips) badgeParts.Add(chip.Label);
        BadgesText = string.Join(" · ", badgeParts);
        HasBadges = badgeParts.Count > 0;

        var collapsed = CollapseWhitespace(RawInputText);
        PreviewText = string.IsNullOrEmpty(collapsed) ? BadgesText : collapsed;
        FullTooltipText = HasBadges && !string.IsNullOrEmpty(RawInputText.Trim())
            ? $"[{BadgesText}]\n{RawInputText.Trim()}"
            : (string.IsNullOrEmpty(RawInputText.Trim()) ? BadgesText : RawInputText.Trim());
    }

    public string Id { get; }
    public string RawInputText { get; }
    public ComposerChipItem? ActiveModeChip { get; }
    public IReadOnlyList<ComposerChipItem> PendingChips { get; }
    public DateTime EnqueuedAt { get; }
    public bool CanSteer { get; }
    public string BadgesText { get; }
    public bool HasBadges { get; }
    public string PreviewText { get; }
    public string FullTooltipText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteerPending))]
    [NotifyPropertyChangedFor(nameof(ShowSteerButton))]
    [NotifyPropertyChangedFor(nameof(ShowIndexNumber))]
    private QueuedPromptState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSteerButton))]
    private bool _isHostSending;

    [ObservableProperty]
    private string _displayIndex = "1";

    public bool IsSteerPending => State == QueuedPromptState.SteerPending;
    public bool ShowIndexNumber => !IsSteerPending;
    public bool ShowSteerButton => IsHostSending && !IsSteerPending;

    public string SteerTooltip => CanSteer
        ? _getString("Chat.Queue.Action.Steer", "立即引导")
        : _getString(
            _steerBlockedReasonLocKey ?? "Chat.Queue.SteerBlocked.Command",
            _steerBlockedDefaultReason ?? "需等本轮结束后作为新回合发送");

    public QueuedPromptSnapshot ToSnapshot() =>
        new(Id, RawInputText, ActiveModeChip, PendingChips, EnqueuedAt);

    internal void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(SteerTooltip));
    }

    [RelayCommand]
    private void PromoteToSteer() => _owner.PromoteToSteer(this);

    [RelayCommand]
    private void DemoteToQueue() => _owner.DemoteToQueue(this);

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void Remove() => _owner.RemoveItem(this);

    private static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return Regex.Replace(text.Trim(), @"\s+", " ");
    }
}

/// <summary>
/// 单会话纯内存待发提示词队列子 ViewModel（管理 Queue 排队、SteerPending 置顶引导、
/// 停止/报错自动暂停及线程安全的工具边界出队）。
/// 刻意不复用 <c>MainConversationViewModel.IsQueued</c>（后者专指等待全局模型并发槽位）。
/// </summary>
public sealed partial class PendingPromptQueueViewModel : ObservableObject
{
    public const int MaxItems = 20;

    private readonly object _gate = new();
    private readonly List<SteerMessageInput> _steerReady = new();
    private readonly Func<string, string, string> _getString;
    private readonly Action<QueuedPromptItemViewModel>? _onEditRequested;
    private readonly Action? _onResumeRequested;
    private readonly Action<QueuedPromptItemViewModel>? _onSteerPromoted;
    private bool _isHostSending;

    public PendingPromptQueueViewModel(
        Func<string, string, string> getString,
        Action<QueuedPromptItemViewModel>? onEditRequested = null,
        Action? onResumeRequested = null,
        Action<QueuedPromptItemViewModel>? onSteerPromoted = null)
    {
        _getString = getString ?? throw new ArgumentNullException(nameof(getString));
        _onEditRequested = onEditRequested;
        _onResumeRequested = onResumeRequested;
        _onSteerPromoted = onSteerPromoted;
    }

    public ObservableCollection<QueuedPromptItemViewModel> Items { get; } = new();

    public int Count => Items.Count;
    public bool HasItems => Items.Count > 0;
    public bool HasSteerPending => Items.Any(i => i.IsSteerPending);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPauseButton))]
    [NotifyPropertyChangedFor(nameof(ShowResumeButton))]
    [NotifyPropertyChangedFor(nameof(HeaderStatusText))]
    [NotifyCanExecuteChangedFor(nameof(PauseManuallyCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeCommand))]
    private bool _isPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatusText))]
    private PromptQueuePauseReason _pauseReason;

    public bool ShowPauseButton => HasItems && !IsPaused;
    public bool ShowResumeButton => HasItems && IsPaused;

    public string HeaderStatusText
    {
        get
        {
            var count = Items.Count;
            if (!IsPaused)
            {
                return string.Format(_getString("Chat.Queue.HeaderActive", "待发队列（{0}）"), count);
            }

            return PauseReason switch
            {
                PromptQueuePauseReason.Interrupted => string.Format(
                    _getString("Chat.Queue.HeaderPausedInterrupted", "队列已暂停 · 上次回复已停止（{0}）"), count),
                PromptQueuePauseReason.Failed => string.Format(
                    _getString("Chat.Queue.HeaderPausedFailed", "队列已暂停 · 上次回复失败（{0}）"), count),
                PromptQueuePauseReason.ResolutionError => string.Format(
                    _getString("Chat.Queue.HeaderPausedError", "队列已暂停 · 队首消息无法发送（{0}）"), count),
                _ => string.Format(
                    _getString("Chat.Queue.HeaderPausedManual", "队列已暂停（{0}）"), count)
            };
        }
    }

    public void SetHostSending(bool isSending)
    {
        if (_isHostSending == isSending) return;
        _isHostSending = isSending;
        foreach (var item in Items)
        {
            item.IsHostSending = isSending;
        }
    }

    public PromptEnqueueResult TryEnqueue(
        string? rawInputText,
        ComposerChipItem? activeModeChip,
        IReadOnlyList<ComposerChipItem>? pendingChips,
        bool requestSteer,
        bool hasPendingAttachments = false,
        DateTime? timestamp = null)
    {
        var text = rawInputText ?? string.Empty;
        var chipsCopy = pendingChips is { Count: > 0 }
            ? pendingChips.ToArray()
            : Array.Empty<ComposerChipItem>();

        if (string.IsNullOrWhiteSpace(text) && activeModeChip is null && chipsCopy.Length == 0)
        {
            return new PromptEnqueueResult(false);
        }

        if (Items.Count >= MaxItems)
        {
            var limitMsg = string.Format(
                _getString("Chat.Queue.LimitReached", "待发队列最多保留 {0} 条消息，请先发送或清理后再添加。"),
                MaxItems);
            return new PromptEnqueueResult(false, FeedbackMessage: limitMsg, IsError: true);
        }

        var eligibility = PromptSteerEligibility.Evaluate(text, activeModeChip, chipsCopy, hasPendingAttachments);
        var degraded = requestSteer && !eligibility.CanSteer;
        var effectiveState = requestSteer && eligibility.CanSteer && _isHostSending
            ? QueuedPromptState.SteerPending
            : QueuedPromptState.Queued;

        var snapshot = new QueuedPromptSnapshot(
            Id: Guid.NewGuid().ToString("N"),
            RawInputText: text,
            ActiveModeChip: activeModeChip,
            PendingChips: chipsCopy,
            EnqueuedAt: timestamp ?? DateTime.Now);

        var vm = new QueuedPromptItemViewModel(
            this,
            _getString,
            snapshot,
            effectiveState,
            eligibility,
            _isHostSending);

        if (effectiveState == QueuedPromptState.SteerPending)
        {
            var insertAt = CountSteerPendingPrefix();
            Items.Insert(insertAt, vm);
            lock (_gate)
            {
                _steerReady.Add(new SteerMessageInput(vm.Id, vm.RawInputText.Trim(), vm.EnqueuedAt));
            }
        }
        else
        {
            Items.Add(vm);
        }

        ReindexAndNotify();

        var feedback = degraded
            ? _getString(
                "Chat.Queue.DegradedToQueue",
                "这条消息包含模式、技能或引用，已加入待发队列，将在当前回复结束后发送。")
            : null;
        return new PromptEnqueueResult(
            Accepted: true,
            DegradedToQueue: degraded,
            EffectiveState: effectiveState,
            FeedbackMessage: feedback,
            IsError: false);
    }

    public bool PromoteToSteer(QueuedPromptItemViewModel item)
    {
        if (item is null || !_isHostSending || !item.CanSteer || item.IsSteerPending)
            return false;

        var currentIndex = Items.IndexOf(item);
        if (currentIndex < 0) return false;

        var targetIndex = CountSteerPendingPrefix();
        if (currentIndex != targetIndex)
        {
            Items.Move(currentIndex, targetIndex);
        }

        item.State = QueuedPromptState.SteerPending;
        lock (_gate)
        {
            _steerReady.Add(new SteerMessageInput(item.Id, item.RawInputText.Trim(), item.EnqueuedAt));
        }

        ReindexAndNotify();
        _onSteerPromoted?.Invoke(item);
        return true;
    }

    public bool DemoteToQueue(QueuedPromptItemViewModel item)
    {
        if (item is null || !item.IsSteerPending) return false;

        lock (_gate)
        {
            // 若已被后台工具边界原子取走，避免把已注入的消息退回队列造成重复发送。
            if (_steerReady.RemoveAll(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal)) == 0)
            {
                return false;
            }
        }

        item.State = QueuedPromptState.Queued;
        var currentIndex = Items.IndexOf(item);
        if (currentIndex >= 0)
        {
            var targetIndex = CountSteerPendingPrefix();
            if (currentIndex < targetIndex)
            {
                Items.Move(currentIndex, targetIndex);
            }
        }

        ReindexAndNotify();
        return true;
    }

    public bool RemoveItem(QueuedPromptItemViewModel item)
    {
        if (item is null) return false;
        var index = Items.IndexOf(item);
        if (index < 0) return false;

        if (item.IsSteerPending)
        {
            lock (_gate)
            {
                if (_steerReady.RemoveAll(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal)) == 0)
                {
                    // 已被工具边界取出，正等待 UI 回调收尾。
                    return false;
                }
            }
        }

        Items.RemoveAt(index);
        ResetPauseIfEmpty();
        ReindexAndNotify();
        return true;
    }

    /// <summary>在 Steer 注入完成后由 UI 线程移除对应条目（幂等）。</summary>
    public void RemoveConsumedSteerById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        for (var i = 0; i < Items.Count; i++)
        {
            if (string.Equals(Items[i].Id, id, StringComparison.Ordinal))
            {
                Items.RemoveAt(i);
                ResetPauseIfEmpty();
                ReindexAndNotify();
                return;
            }
        }
    }

    /// <summary>线程安全：探测当前是否存在待注入的 Steer 消息（无副作用）。</summary>
    public bool HasPendingSteer()
    {
        lock (_gate)
        {
            return _steerReady.Count > 0;
        }
    }

    /// <summary>
    /// 线程安全：按 FIFO 原子取出一条待注入的 Steer 消息。
    /// <paramref name="removeFromCollection"/> 在纯单测场景可设为 true；UI 宿主传 false，
    /// 由 <c>OnSteerInjected</c> 在 UI 线程原子完成气泡追加与队列行移除。
    /// </summary>
    public SteerMessageInput? TryDequeueSteer(bool removeFromCollection = false)
    {
        SteerMessageInput next;
        lock (_gate)
        {
            if (_steerReady.Count == 0) return null;
            next = _steerReady[0];
            _steerReady.RemoveAt(0);
        }

        if (removeFromCollection)
        {
            RemoveConsumedSteerById(next.Id);
        }

        return next;
    }

    /// <summary>回合正常结束后取出队首条目（SteerPending 天然排在 Queued 之前）。</summary>
    public QueuedPromptSnapshot? TryDequeueNextForTurn()
    {
        if (IsPaused || Items.Count == 0) return null;
        var head = Items[0];
        if (head.IsSteerPending)
        {
            lock (_gate)
            {
                _steerReady.RemoveAll(s => string.Equals(s.Id, head.Id, StringComparison.Ordinal));
            }
        }

        var snapshot = head.ToSnapshot();
        Items.RemoveAt(0);
        ResetPauseIfEmpty();
        ReindexAndNotify();
        return snapshot;
    }

    /// <summary>队首项在出队解析失败时放回队首，绝不覆盖用户输入框中的新草稿。</summary>
    public void RequeueAtHead(QueuedPromptSnapshot snapshot)
    {
        var eligibility = PromptSteerEligibility.Evaluate(
            snapshot.RawInputText,
            snapshot.ActiveModeChip,
            snapshot.PendingChips,
            hasPendingAttachments: false);
        var vm = new QueuedPromptItemViewModel(
            this,
            _getString,
            snapshot,
            QueuedPromptState.Queued,
            eligibility,
            _isHostSending);
        Items.Insert(0, vm);
        ReindexAndNotify();
    }

    /// <summary>
    /// 取出指定条目（id 为 null 时取最后一条，供输入框空态按 ↑ 撤回）用于编辑。
    /// </summary>
    public QueuedPromptSnapshot? TryTakeForEdit(string? id = null)
    {
        if (Items.Count == 0) return null;
        var target = string.IsNullOrWhiteSpace(id)
            ? Items[^1]
            : Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
        if (target is null) return null;

        if (target.IsSteerPending)
        {
            lock (_gate)
            {
                if (_steerReady.RemoveAll(s => string.Equals(s.Id, target.Id, StringComparison.Ordinal)) == 0)
                {
                    return null;
                }
            }
        }

        var snapshot = target.ToSnapshot();
        Items.Remove(target);
        ResetPauseIfEmpty();
        ReindexAndNotify();
        return snapshot;
    }

    /// <summary>
    /// 暂停队列并保留全部条目；未消费的 SteerPending 降级回 Queued，同时保持原队首优先顺序。
    /// </summary>
    public void Pause(PromptQueuePauseReason reason)
    {
        lock (_gate)
        {
            _steerReady.Clear();
        }

        foreach (var item in Items)
        {
            if (item.IsSteerPending)
            {
                item.State = QueuedPromptState.Queued;
            }
        }

        if (Items.Count == 0)
        {
            IsPaused = false;
            PauseReason = PromptQueuePauseReason.None;
        }
        else
        {
            PauseReason = reason == PromptQueuePauseReason.None ? PromptQueuePauseReason.Manual : reason;
            IsPaused = true;
        }

        ReindexAndNotify();
    }

    [RelayCommand(CanExecute = nameof(ShowPauseButton))]
    private void PauseManually() => Pause(PromptQueuePauseReason.Manual);

    [RelayCommand(CanExecute = nameof(ShowResumeButton))]
    public void Resume()
    {
        if (!HasItems)
        {
            IsPaused = false;
            PauseReason = PromptQueuePauseReason.None;
            return;
        }

        IsPaused = false;
        PauseReason = PromptQueuePauseReason.None;
        ReindexAndNotify();
        _onResumeRequested?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(HasItems))]
    public void Clear()
    {
        lock (_gate)
        {
            _steerReady.Clear();
        }

        Items.Clear();
        IsPaused = false;
        PauseReason = PromptQueuePauseReason.None;
        ReindexAndNotify();
    }

    public void RefreshLocalizedText()
    {
        foreach (var item in Items)
        {
            item.RefreshLocalizedText();
        }

        OnPropertyChanged(nameof(HeaderStatusText));
    }

    internal void RequestEdit(QueuedPromptItemViewModel item)
        => _onEditRequested?.Invoke(item);

    private int CountSteerPendingPrefix()
    {
        var count = 0;
        while (count < Items.Count && Items[count].IsSteerPending) count++;
        return count;
    }

    private void ResetPauseIfEmpty()
    {
        if (Items.Count == 0 && (IsPaused || PauseReason != PromptQueuePauseReason.None))
        {
            IsPaused = false;
            PauseReason = PromptQueuePauseReason.None;
        }
    }

    private void ReindexAndNotify()
    {
        var queueIndex = 1;
        foreach (var item in Items)
        {
            if (!item.IsSteerPending)
            {
                item.DisplayIndex = queueIndex.ToString();
                queueIndex++;
            }
        }

        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasSteerPending));
        OnPropertyChanged(nameof(ShowPauseButton));
        OnPropertyChanged(nameof(ShowResumeButton));
        OnPropertyChanged(nameof(HeaderStatusText));
        PauseManuallyCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }
}
