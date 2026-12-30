using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Athena.UI.ViewModels;

public partial class ConversationSessionItemViewModel : ViewModelBase, IDisposable, IConversationCompressionCommitter
{
    private readonly IConversationArchiveStore? _store;
    private readonly ILocalizationService? _localizationService;
    private string _newConversationTitle;
    private CancellationTokenSource? _saveDebounce;
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private bool _metadataTrackingEnabled;
    private MainConversationViewModel? _chat;
    private Func<ConversationHistoryItem, MainConversationViewModel>? _restore;
    private ArchivedConversation? _archive;
    private Task<ConversationHistoryItem>? _preparation;

    /// <summary>手动重命名/分支等显式指定标题后，不再静默覆盖（粘性）。</summary>
    private bool _autoTitleDisabled;

    /// <summary>新建空白会话无需加载历史或重排气泡树，首次选中时跳过加载幕布直接呈现。</summary>
    private bool _skipInitialSwitchVeil;

    internal void MarkSkipInitialSwitchVeil() => _skipInitialSwitchVeil = true;

    internal bool ConsumeSkipInitialSwitchVeil()
    {
        if (!_skipInitialSwitchVeil) return false;
        _skipInitialSwitchVeil = false;
        return true;
    }

    /// <summary>当前消息内容已生成过静默标题；消息一旦变更即失效，下次切换会话时重新生成。</summary>
    private bool _titleGeneratedForContent;

    /// <summary>
    /// 标题归属版本：用户改名或消息内容变化时递增。静默生成的异步回写带上出发时的版本，
    /// 回来时版本不符说明期间标题或内容已经易主，结果作废——只在入口查一次拦不住在飞行中的覆盖。
    /// </summary>
    private int _titleGenerationEpoch;

    public event EventHandler? DeleteRequested;
    public event EventHandler? ForkRequested;
    public event EventHandler? ExportRequested;
    public event EventHandler? PinChanged;
    public event EventHandler<MessageForkRequestedEventArgs>? MessageForkRequested;
    public event EventHandler? NewConversationRequested;

    public ConversationSessionItemViewModel(
        MainConversationViewModel chat,
        WorkspaceProfile? workspace,
        IConversationArchiveStore? store,
        string? historyId = null,
        ILocalizationService? localizationService = null,
        AppMode? sessionMode = null)
        : this(workspace, store, historyId, localizationService, sessionMode ?? chat.SessionMode) => AttachChat(chat);

    internal ConversationSessionItemViewModel(ArchivedConversation history, Func<ConversationHistoryItem, MainConversationViewModel> restore,
        WorkspaceProfile? workspace, IConversationArchiveStore? store, ILocalizationService? localizationService)
        : this(workspace, store, history.Id, localizationService, history.SessionMode)
    {
        _archive = history;
        _restore = restore;
        UpdatedAt = history.UpdatedAt;
    }

    private ConversationSessionItemViewModel(WorkspaceProfile? workspace, IConversationArchiveStore? store,
        string? historyId, ILocalizationService? localizationService, AppMode sessionMode)
    {
        Workspace = workspace;
        SessionMode = sessionMode;
        HistoryId = string.IsNullOrWhiteSpace(historyId) ? Guid.NewGuid().ToString() : historyId;
        _store = store;
        _localizationService = localizationService;
        _newConversationTitle = L("Session.Title.NewConversation", "New chat");
        // 新会话初始标题为占位符（"新对话"）；第一条用户消息发出后由 OnMessagesChanged 替换为前 32 字符。
        Title = _newConversationTitle;
        Dispatcher.UIThread.Post(() => _metadataTrackingEnabled = true);
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged += OnLanguageChanged;
        }
    }

    private string L(string key, string fallback)
        => _localizationService?.GetString(key, fallback) ?? fallback;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        var previousPlaceholder = _newConversationTitle;
        _newConversationTitle = L("Session.Title.NewConversation", "New chat");
        if (Title == previousPlaceholder && Title != _newConversationTitle)
        {
            Title = _newConversationTitle;
        }

        // 归档进度/失败文本是在事件到达时固化的快照，这里按状态重新取词。
        if (IsArchivePending && !string.IsNullOrWhiteSpace(ArchiveStatusText))
        {
            ArchiveStatusText = L("History.PendingStatus", "Summarizing");
        }
        else if (IsArchiveFailed && !string.IsNullOrWhiteSpace(ArchiveStatusText))
        {
            ArchiveStatusText = L("Chat.Archive.RetryLater", "Failed to archive the previous chat; will retry later.");
        }

        OnPropertyChanged(nameof(PinActionText));
        OnPropertyChanged(nameof(StatusText));
    }

    private void AttachChat(MainConversationViewModel chat)
    {
        _chat = chat;
        chat.AssignSessionMode(SessionMode);
        chat.PropertyChanged += OnChatPropertyChanged;
        chat.Messages.CollectionChanged += OnMessagesChanged;
        chat.MountedContexts.CollectionChanged += OnMountedContextsChanged;
        chat.PersistenceStateChanged += OnPersistenceStateChanged;
        chat.MessageForkRequested += OnChatMessageForkRequested;
        chat.NewConversationRequested += OnChatNewConversationRequested;
        chat.SessionForkRequested += OnChatSessionForkRequested;
        chat.AttachCompressionCommitter(this);
        OnPropertyChanged(nameof(BoundDirectoryDisplayText));
    }

    public MainConversationViewModel Chat
    {
        get
        {
            if (_chat == null)
            {
                ObjectDisposedException.ThrowIf(_restore == null, this);
                var history = _archive!.Prepared ?? (_preparation is { IsCompletedSuccessfully: true } prepared
                    ? prepared.Result : _archive.Read());
                // 显式命名跨重启保留：磁盘是权威，会话真正加载时回收标记。
                _autoTitleDisabled |= history.TitleIsUserDefined;
                AttachChat(_restore(history));
                _preparation = null;
                _restore = null;
                _archive = null;
            }
            return _chat!;
        }
    }

    internal MainConversationViewModel? LoadedChat => _chat;
    internal IEnumerable<ChatMessage>? SearchableMessages => (IEnumerable<ChatMessage>?)_chat?.Messages ?? _archive?.Prepared?.Messages;
    internal async Task PrepareAsync()
    {
        if (_archive is not { Prepared: null } archive) return;
        try
        {
            await (_preparation ??= Task.Run(() =>
            {
                var item = archive.Read();
                Markup.ChatMarkdownDocuments.PrepareHistory(item);
                return item;
            }));
        }
        catch { _preparation = null; throw; }
    }

    public WorkspaceProfile? Workspace { get; }

    /// <summary>此会话所属应用模式（创建后严格不可互转）。</summary>
    public AppMode SessionMode { get; }

    public string HistoryId { get; }

    public string ConversationId => _archive?.ConversationId ?? Chat.ConversationId;

    public string WorkspaceId => Workspace?.Id ?? string.Empty;

    public string? ForkedFromConversationId { get; init; }

    public string? ForkedFromHistoryId { get; init; }

    public bool IsForked => !string.IsNullOrWhiteSpace(ForkedFromConversationId);

    /// <summary>创建本会话的 cron 任务 ID；定时触发的会话在树中带时钟标记。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScheduledRun))]
    private string? _createdByCronTaskId;

    [ObservableProperty]
    private string? _cronTaskRunId;

    public bool IsScheduledRun => !string.IsNullOrWhiteSpace(CreatedByCronTaskId);

    /// <summary>该会话是否被 Glaux 创建、续跑或接管（侧栏显示 Glaux 猫头鹰标记）。</summary>
    [ObservableProperty]
    private bool _isOperatedByGlaux;

    [ObservableProperty]
    private string _glauxOperationTooltip = "Glaux 操作过";

    public void ApplyGlauxMark(string? note = null)
    {
        IsOperatedByGlaux = true;
        if (!string.IsNullOrWhiteSpace(note))
            GlauxOperationTooltip = note.Trim();
    }

    /// <summary>
    /// 定时运行失败。失败必须始终可见，与任务的 NotifyOnCompletion 无关——
    /// 一个静默失败的定时任务等于没有定时任务。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowScheduledFailureIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _scheduledRunFailed;

    /// <summary>
    /// 分支深度：0=非分支，1=直接分支（父非分支），2=分支的分支，以此类推。
    /// 由会话树构建与分支创建时计算，驱动左侧树的分支图标与索引编号。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForkIcon))]
    [NotifyPropertyChangedFor(nameof(HasForkBadge))]
    [NotifyPropertyChangedFor(nameof(ForkBadgeText))]
    private int _forkDepth;

    /// <summary>是否显示分支图标（任何分支会话都显示，图标旁再视深度追加编号）。</summary>
    public bool ShowForkIcon => ForkDepth > 0 || IsForked;

    /// <summary>分支的分支（深度 ≥ 2）才显示索引编号。</summary>
    public bool HasForkBadge => ForkDepth > 1;

    /// <summary>图标右侧的索引编号文本，如 (1)、(2)……，n = ForkDepth − 1。</summary>
    public string? ForkBadgeText => HasForkBadge ? $"({ForkDepth - 1})" : null;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinActionText))]
    private bool _isPinned;

    public string PinActionText => IsPinned
        ? L("Session.Pin.Unpin", "Unpin")
        : L("Session.Pin.Pin", "Pin");

    partial void OnTitleChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Title = _newConversationTitle;
        }
    }

    /// <summary>切换会话时是否需要在后台静默生成/更新标题。</summary>
    public bool ShouldGenerateTitleSilently => !_autoTitleDisabled && !_titleGeneratedForContent;

    /// <summary>标题由用户显式指定（含分支命名）；跨重启保留。</summary>
    internal bool TitleIsUserDefined => _autoTitleDisabled;

    /// <summary>标题归属版本，见 <see cref="_titleGenerationEpoch"/>。</summary>
    internal int TitleGenerationEpoch => _titleGenerationEpoch;

    /// <summary>静默标题已生成完毕（消息变更时由 <see cref="OnMessagesChanged"/> 重置）。</summary>
    public void MarkSilentTitleGenerated() => _titleGeneratedForContent = true;

    /// <summary>显式指定标题（手动重命名/分支命名）后调用：此后不再静默覆盖。</summary>
    public void DisableSilentTitleGeneration() => _autoTitleDisabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _hasUnreadCompletion;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _wasInterrupted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchivePendingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchiveFailedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _isArchivePending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchivePendingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchiveFailedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _isArchiveFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string _archiveStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowWaitingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowClarificationIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowQueuedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowRunningIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchivePendingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchiveFailedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowScheduledFailureIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _isWaitingForApproval;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusGlyph))]
    [NotifyPropertyChangedFor(nameof(HasStatusIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowClarificationIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowQueuedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowRunningIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchivePendingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowArchiveFailedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowScheduledFailureIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowInterruptedIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowCompletionIndicator))]
    private bool _isWaitingForClarification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdatedAtDisplayText))]
    private DateTime _updatedAt = DateTime.Now;

    private string _relativeTimeText = "now";

    /// <summary>左侧会话行右侧展示的相对时间间隔（now / 5m / 3h / 1d / 123d）。</summary>
    public string RelativeTimeText => _relativeTimeText;

    /// <summary>悬停卡片上展示的最近更新时间（年月日时分，yyyy-MM-dd HH:mm）。</summary>
    public string UpdatedAtDisplayText => ConversationSessionTimeFormatter.FormatUpdatedAt(UpdatedAt);

    /// <summary>悬停卡片上展示的绑定目录/工作区（无绑定工作区且无挂载目录时显示 NULL）。</summary>
    public string BoundDirectoryDisplayText
    {
        get
        {
            IEnumerable<string>? mountedDirectories = _chat != null
                ? _chat.MountedContexts
                    .Where(m => m.Kind == SessionContextMountKind.Directory)
                    .Select(m => string.IsNullOrWhiteSpace(m.TargetPathOrUri) ? m.Label : m.TargetPathOrUri)
                : _archive?.MountedDirectoryPaths;
            return ConversationSessionTimeFormatter.FormatBoundDirectory(Workspace, mountedDirectories);
        }
    }

    partial void OnUpdatedAtChanged(DateTime value)
    {
        RefreshRelativeTime();
    }

    /// <summary>刷新相对时间间隔文本；仅在格式化结果变化时通知绑定。</summary>
    public void RefreshRelativeTime(DateTime? now = null)
    {
        var formatted = ConversationSessionTimeFormatter.FormatRelativeTime(UpdatedAt, now);
        if (string.Equals(_relativeTimeText, formatted, StringComparison.Ordinal)) return;
        _relativeTimeText = formatted;
        OnPropertyChanged(nameof(RelativeTimeText));
    }

    /// <summary>工作区名称或目录变更后刷新悬停卡片展示。</summary>
    public void NotifyWorkspaceMetadataChanged() => OnPropertyChanged(nameof(BoundDirectoryDisplayText));

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _renameText = string.Empty;

    [ObservableProperty]
    private bool _isSearchMatch = true;

    public bool IsRunning => _chat is { IsSending: true, IsQueued: false };

    public bool IsQueued => _chat?.IsQueued == true;

    public bool HasStatusIndicator =>
        IsWaitingForApproval || IsWaitingForClarification || IsQueued || IsRunning || IsArchivePending || IsArchiveFailed
        || ScheduledRunFailed || WasInterrupted || HasUnreadCompletion;

    public bool ShowWaitingIndicator => IsWaitingForApproval;
    public bool ShowClarificationIndicator => !IsWaitingForApproval && IsWaitingForClarification;
    public bool ShowQueuedIndicator => !IsWaitingForApproval && !IsWaitingForClarification && IsQueued;
    public bool ShowRunningIndicator => !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && IsRunning;
    public bool ShowArchivePendingIndicator => !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && !IsRunning && IsArchivePending;
    public bool ShowArchiveFailedIndicator => !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && !IsRunning && !IsArchivePending && IsArchiveFailed;
    public bool ShowScheduledFailureIndicator =>
        !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && !IsRunning && !IsArchivePending && !IsArchiveFailed && ScheduledRunFailed;
    public bool ShowInterruptedIndicator =>
        !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && !IsRunning && !IsArchivePending && !IsArchiveFailed
        && !ScheduledRunFailed && WasInterrupted;
    public bool ShowCompletionIndicator =>
        !IsWaitingForApproval && !IsWaitingForClarification && !IsQueued && !IsRunning && !IsArchivePending && !IsArchiveFailed
        && !ScheduledRunFailed && !WasInterrupted && HasUnreadCompletion;

    public string StatusText => IsWaitingForApproval
        ? L("Session.Status.WaitingForApproval", "Awaiting approval")
        : IsWaitingForClarification
            ? L("Session.Status.WaitingForClarification", "Awaiting your answer")
            : IsQueued
                ? L("Session.Status.Queued", "Queued")
                : IsRunning
                    ? L("Session.Status.Running", "Running")
                    : IsArchivePending
                        ? string.IsNullOrWhiteSpace(ArchiveStatusText)
                            ? L("Session.Status.Archiving", "Archiving…")
                            : ArchiveStatusText
                        : IsArchiveFailed
                            ? string.IsNullOrWhiteSpace(ArchiveStatusText)
                                ? L("Session.Status.ArchiveFailed", "Archive failed; retry pending")
                                : ArchiveStatusText
                            : ScheduledRunFailed
                                ? L("Session.Status.ScheduledRunFailed", "Scheduled run failed")
                                : WasInterrupted
                                    ? L("Session.Status.Interrupted", "Interrupted")
                                    : HasUnreadCompletion
                                        ? L("Session.Status.Completed", "Completed")
                                        : string.Empty;

    public string StatusGlyph => IsWaitingForApproval
        ? "◆"
        : IsWaitingForClarification
            ? "?"
            : IsQueued || IsRunning || IsArchivePending
                ? "●"
                : IsArchiveFailed || ScheduledRunFailed || WasInterrupted
                    ? "!"
                    : HasUnreadCompletion
                        ? "✓"
                        : string.Empty;

    public void SetArchivePending(string statusText)
    {
        ArchiveStatusText = statusText;
        IsArchiveFailed = false;
        IsArchivePending = true;
    }

    public void SetArchiveCompleted()
    {
        IsArchivePending = false;
        IsArchiveFailed = false;
        ArchiveStatusText = string.Empty;
    }

    public void SetArchiveFailed(string statusText)
    {
        ArchiveStatusText = statusText;
        IsArchivePending = false;
        IsArchiveFailed = true;
    }

    partial void OnIsPinnedChanged(bool value)
    {
        if (!_metadataTrackingEnabled) return;
        Chat.MarkPersistenceMetadataChanged();
        ScheduleSave();
        PinChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsSelectedChanged(bool value)
    {
        // 选中即视为"已读"：未读点和失败标记都在这里清掉，这是不抢焦点的设计得以成立的前提——
        // 不打扰的代价是用户只能靠这些标记发现某次定时运行发生过。
        if (value)
        {
            HasUnreadCompletion = false;
            ScheduledRunFailed = false;
        }
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusGlyph));
    }

    /// <summary>
    /// 写入一次 cron 运行的结果。成功是否提示由任务的 notifyOnCompletion 决定，
    /// 失败/中断则无条件显示。
    /// </summary>
    public void ApplyScheduledRunOutcome(CronRunState state, bool notifyOnCompletion)
    {
        switch (state)
        {
            case CronRunState.Succeeded:
                ScheduledRunFailed = false;
                if (notifyOnCompletion && !IsSelected) HasUnreadCompletion = true;
                break;
            case CronRunState.Failed:
            case CronRunState.Interrupted:
                if (!IsSelected) ScheduledRunFailed = true;
                break;
        }
    }

    [RelayCommand]
    private void TogglePinned() => IsPinned = !IsPinned;

    [RelayCommand]
    private void Stop() => Chat.StopResponseCommand.Execute(null);

    [RelayCommand]
    private void Rename(string? title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title.Trim();
            // 手动重命名是用户显式选择，静默标题生成不再覆盖。
            _autoTitleDisabled = true;
            // 在飞行中的静默生成拿的是旧版本，回写时必须作废。
            _titleGenerationEpoch++;
            Chat.MarkPersistenceMetadataChanged();
        }
        ScheduleSave();
    }

    [RelayCommand]
    private void StartRename()
    {
        RenameText = Title;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CommitRename()
    {
        Rename(RenameText);
        IsRenaming = false;
    }

    [RelayCommand]
    private void RequestDelete() => DeleteRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void RequestFork() => ForkRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void RequestExport() => ExportRequested?.Invoke(this, EventArgs.Empty);

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainConversationViewModel.IsSending) or nameof(MainConversationViewModel.IsQueued))
        {
            if (e.PropertyName == nameof(MainConversationViewModel.IsSending) && !Chat.IsSending && !IsSelected)
            {
                HasUnreadCompletion = true;
            }
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsQueued));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusGlyph));
            OnPropertyChanged(nameof(HasStatusIndicator));
            OnPropertyChanged(nameof(ShowQueuedIndicator));
            OnPropertyChanged(nameof(ShowRunningIndicator));
            OnPropertyChanged(nameof(ShowArchivePendingIndicator));
            OnPropertyChanged(nameof(ShowArchiveFailedIndicator));
            OnPropertyChanged(nameof(ShowInterruptedIndicator));
            OnPropertyChanged(nameof(ShowCompletionIndicator));
        }

        if (e.PropertyName == nameof(MainConversationViewModel.InputText)) ScheduleSave();
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdatedAt = DateTime.Now;
        if (Title == _newConversationTitle)
        {
            var firstUserMessage = Chat.Messages.FirstOrDefault(message => message.Role == "user" && !string.IsNullOrWhiteSpace(message.Content));
            if (firstUserMessage != null)
            {
                Title = firstUserMessage.Content.Length > 32
                    ? firstUserMessage.Content[..32] + "…"
                    : firstUserMessage.Content;
            }
        }
        // 消息内容已变化，此前生成的静默标题失效，下次切换会话时重新生成。
        _titleGeneratedForContent = false;
        _titleGenerationEpoch++;
        ScheduleSave();
    }

    private void OnMountedContextsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(BoundDirectoryDisplayText));

    private void OnPersistenceStateChanged(object? sender, EventArgs e)
    {
        if (e is not PersistenceStateChangedEventArgs args || args.TouchUpdatedAt)
        {
            UpdatedAt = DateTime.Now;
        }
        _ = PersistObservedAsync();
    }

    private void OnChatMessageForkRequested(object? sender, MessageForkRequestedEventArgs e) =>
        MessageForkRequested?.Invoke(this, e);

    private void OnChatNewConversationRequested(object? sender, EventArgs e) =>
        NewConversationRequested?.Invoke(this, EventArgs.Empty);

    private void OnChatSessionForkRequested(object? sender, EventArgs e) =>
        ForkRequested?.Invoke(this, EventArgs.Empty);

    private async Task PersistObservedAsync()
    {
        try
        {
            await PersistNowAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Conversation persistence failed: {ex}");
        }
    }

    public async Task PersistNowAsync()
    {
        if (_chat == null || _store == null || (Chat.Messages.Count == 0 && string.IsNullOrWhiteSpace(Chat.InputText))) return;
        ConversationPersistenceSnapshot snapshot;
        if (Dispatcher.UIThread.CheckAccess())
        {
            snapshot = Chat.CapturePersistenceSnapshot(HistoryId, Title, UpdatedAt, IsPinned, Workspace?.Id);
        }
        else
        {
            snapshot = await Dispatcher.UIThread.InvokeAsync(
                () => Chat.CapturePersistenceSnapshot(HistoryId, Title, UpdatedAt, IsPinned, Workspace?.Id));
        }

        var item = ToPersistedItem(snapshot);
        var requestedRevision = item.Revision;
        long committedRevision;
        // 快照已在 UI 线程捕获完成，后续 SQLite 写入无需再回 UI 线程；
        // 加上 ConfigureAwait(false) 避免保存批次串行钉在 UI 线程上。
        await _persistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            committedRevision = await _store.SaveLatestAsync(item).ConfigureAwait(false);
        }
        finally
        {
            _persistGate.Release();
        }

        // 存储层是 revision 的权威。一轮流式回复期间正文是就地追加的，revision 不会推进，
        // 所以这条通道上「磁盘已有同 revision 的旧 payload」是常态，存储层会顺延写入——
        // 内存必须跟上，否则下一次强制保存（创建分支、退出前保存）会带着同一个陈旧
        // revision 再撞一次，而那条路径上的异常就是 2026-09-14 的闪退。
        // 回写放在闸门之外：不必占着本会话的写入闸门去等 UI 线程。
        if (committedRevision != requestedRevision)
        {
            if (Dispatcher.UIThread.CheckAccess()) Chat.SyncPersistedRevision(committedRevision);
            else await Dispatcher.UIThread.InvokeAsync(() => Chat.SyncPersistedRevision(committedRevision));
        }
    }

    public async Task<CompressionCommitResult> CommitCompressionAsync(
        CompressionTransition transition,
        CancellationToken cancellationToken = default)
    {
        if (_store == null)
            return CompressionCommitResult.Failed(
                CompressionCommitStatus.PersistenceUnavailable,
                Chat.Revision,
                "Conversation persistence is unavailable; compression was not applied.");

        var commitUpdatedAt = DateTime.Now;
        (ConversationPersistenceSnapshot? Snapshot, string Error) prepared;
        ConversationHistoryItem? item = null;
        await _persistGate.WaitAsync(cancellationToken);
        try
        {
            // The immutable after-snapshot belongs inside the per-session writer gate. A queued
            // ordinary save or a tool-result publication must not make a pre-captured transition
            // stale while it is waiting for the durable writer.
            cancellationToken.ThrowIfCancellationRequested();
            prepared = Dispatcher.UIThread.CheckAccess()
                ? Chat.PrepareCompressionCommitSnapshot(
                    transition, HistoryId, Title, commitUpdatedAt, IsPinned, Workspace?.Id)
                : await Dispatcher.UIThread.InvokeAsync(() => Chat.PrepareCompressionCommitSnapshot(
                    transition, HistoryId, Title, commitUpdatedAt, IsPinned, Workspace?.Id));
            if (prepared.Snapshot == null)
                return CompressionCommitResult.Failed(
                    CompressionCommitStatus.Stale,
                    Chat.Revision,
                    prepared.Error);

            item = ToPersistedItem(prepared.Snapshot);
            await _store.SaveAsync(item);
        }
        catch (Exception ex)
        {
            return CompressionCommitResult.Failed(
                ex is ConversationRevisionConflictException
                    ? CompressionCommitStatus.Stale
                    : CompressionCommitStatus.PersistenceFailed,
                Chat.Revision,
                ex.Message);
        }
        finally
        {
            _persistGate.Release();
        }

        var committedSnapshot = prepared.Snapshot!;
        var published = Dispatcher.UIThread.CheckAccess()
            ? Chat.PublishCompressionCommit(transition, committedSnapshot.Revision, HistoryId)
            : await Dispatcher.UIThread.InvokeAsync(() =>
                Chat.PublishCompressionCommit(transition, committedSnapshot.Revision, HistoryId));
        if (!published)
        {
            // The durable snapshot is authoritative. If publication raced with an unexpected
            // local mutation, reload exactly what was committed rather than leaving split state.
            if (Dispatcher.UIThread.CheckAccess()) Chat.RestorePersistedConversation(item!);
            else await Dispatcher.UIThread.InvokeAsync(() => Chat.RestorePersistedConversation(item!));
        }
        UpdatedAt = commitUpdatedAt;
        return CompressionCommitResult.Committed(committedSnapshot.Revision);
    }

    public async Task<CompressionCommitResult> CommitUndoCompressionAsync(
        CompressionUndoTransition transition,
        CancellationToken cancellationToken = default)
    {
        if (_store == null)
            return CompressionCommitResult.Failed(
                CompressionCommitStatus.PersistenceUnavailable,
                Chat.Revision,
                "Conversation persistence is unavailable; compression undo was not applied.");

        var commitUpdatedAt = DateTime.Now;
        (ConversationPersistenceSnapshot? Snapshot, string Error) prepared;
        ConversationHistoryItem? item = null;
        await _persistGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepared = Dispatcher.UIThread.CheckAccess()
                ? Chat.PrepareCompressionUndoSnapshot(
                    transition, HistoryId, Title, commitUpdatedAt, IsPinned, Workspace?.Id)
                : await Dispatcher.UIThread.InvokeAsync(() => Chat.PrepareCompressionUndoSnapshot(
                    transition, HistoryId, Title, commitUpdatedAt, IsPinned, Workspace?.Id));
            if (prepared.Snapshot == null)
                return CompressionCommitResult.Failed(
                    CompressionCommitStatus.Stale,
                    Chat.Revision,
                    prepared.Error);

            item = ToPersistedItem(prepared.Snapshot);
            await _store.SaveAsync(item);
        }
        catch (Exception ex)
        {
            return CompressionCommitResult.Failed(
                ex is ConversationRevisionConflictException
                    ? CompressionCommitStatus.Stale
                    : CompressionCommitStatus.PersistenceFailed,
                Chat.Revision,
                ex.Message);
        }
        finally
        {
            _persistGate.Release();
        }

        var committedSnapshot = prepared.Snapshot!;
        var published = Dispatcher.UIThread.CheckAccess()
            ? Chat.PublishCompressionUndo(transition, committedSnapshot.Revision, HistoryId)
            : await Dispatcher.UIThread.InvokeAsync(() =>
                Chat.PublishCompressionUndo(transition, committedSnapshot.Revision, HistoryId));
        if (!published)
        {
            if (Dispatcher.UIThread.CheckAccess()) Chat.RestorePersistedConversation(item!);
            else await Dispatcher.UIThread.InvokeAsync(() => Chat.RestorePersistedConversation(item!));
        }
        UpdatedAt = commitUpdatedAt;
        return CompressionCommitResult.Committed(committedSnapshot.Revision);
    }

    /// <summary>
    /// 落库前把当前生效的标题来源写进快照。普通保存、压缩提交、压缩撤销三条路径都从这里走：
    /// TitleIsUserDefined 只要漏一处，就会把用户的显式命名洗回自动标题。
    /// </summary>
    private ConversationHistoryItem ToPersistedItem(ConversationPersistenceSnapshot snapshot)
    {
        snapshot.TitleIsUserDefined = _autoTitleDisabled;
        return ToHistoryItem(snapshot);
    }

    internal static ConversationHistoryItem ToHistoryItem(ConversationPersistenceSnapshot snapshot)
    {
        return new ConversationHistoryItem
        {
            SchemaVersion = snapshot.SchemaVersion,
            Revision = snapshot.Revision,
            Id = snapshot.HistoryId!,
            ConversationId = snapshot.ConversationId,
            Summary = snapshot.Title,
            TitleIsUserDefined = snapshot.TitleIsUserDefined,
            CreatedAt = snapshot.CreatedAt,
            UpdatedAt = snapshot.UpdatedAt,
            MessageCount = snapshot.Messages.Count(ConversationArchiveStore.IsCountableMessage),
            Messages = snapshot.Messages,
            ContextSummary = snapshot.ContextSummary,
            OrphanedLegacySummary = snapshot.OrphanedLegacySummary,
            CompressionHistory = snapshot.CompressionHistory,
            Anchors = snapshot.Anchors,
            ClearedToolResultIds = snapshot.ClearedToolResultIds,
            TurnWireAppendices = snapshot.TurnWireAppendices,
            WorkspaceKnowledgeState = snapshot.WorkspaceKnowledgeState,
            SessionMode = snapshot.SessionMode,
            MountedContexts = snapshot.MountedContexts,
            UserProfileState = snapshot.UserProfileState,
            LastDeliveredMountDigest = snapshot.LastDeliveredMountDigest,
            LastDeliveredRuntimeStateDigest = snapshot.LastDeliveredRuntimeStateDigest,
            Usage = snapshot.Usage,
            AutoCompactionFloorTokens = snapshot.AutoCompactionFloorTokens,
            PostCompactionMeasurePending = snapshot.PostCompactionMeasurePending,
            PostClearingMeasurePending = snapshot.PostClearingMeasurePending,
            CompactionDueAfterClearing = snapshot.CompactionDueAfterClearing,
            WorkspaceId = snapshot.WorkspaceId,
            Draft = snapshot.Draft,
            IsPinned = snapshot.IsPinned,
            RuntimeStatus = snapshot.RuntimeStatus,
            ForkedFromConversationId = snapshot.ForkedFromConversationId,
            ForkedFromHistoryId = snapshot.ForkedFromHistoryId,
            ForkedAtMessageId = snapshot.ForkedAtMessageId,
            CreatedByCronTaskId = snapshot.CreatedByCronTaskId,
            CronTaskRunId = snapshot.CronTaskRunId,
            ScheduledFiredAt = snapshot.ScheduledFiredAt,
            GlauxMetadata = snapshot.GlauxMetadata
        };
    }

    private void ScheduleSave()
    {
        _saveDebounce?.Cancel();
        _saveDebounce?.Dispose();
        var cts = new CancellationTokenSource();
        _saveDebounce = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, cts.Token);
                await PersistObservedAsync();
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void Dispose()
    {
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged -= OnLanguageChanged;
        }
        _restore = null;
        _archive = null;
        _preparation = null;
        if (_chat != null)
        {
            _chat.PropertyChanged -= OnChatPropertyChanged;
            _chat.Messages.CollectionChanged -= OnMessagesChanged;
            _chat.MountedContexts.CollectionChanged -= OnMountedContextsChanged;
            _chat.PersistenceStateChanged -= OnPersistenceStateChanged;
            _chat.MessageForkRequested -= OnChatMessageForkRequested;
            _chat.NewConversationRequested -= OnChatNewConversationRequested;
            _chat.SessionForkRequested -= OnChatSessionForkRequested;
            _chat.Dispose();
        }
        _saveDebounce?.Cancel();
        _saveDebounce?.Dispose();
        _saveDebounce = null;
        _persistGate.Dispose();

    }
}

public partial class WorkspaceConversationGroupViewModel : ViewModelBase
{
    /// <summary>分组默认收起时最多展示的会话条数；超出时显示底部“展开n个会话”/“Show N More”文字按钮。</summary>
    public const int CollapsedVisibleLimit = 6;

    /// <summary>注入全局对话的"历史目录"回退路径，菜单"在文件夹中显示"/"复制路径"会用到它。</summary>
    private readonly string _globalDirectoryPath;
    private readonly ILocalizationService? _localizationService;
    private readonly HashSet<ConversationSessionItemViewModel> _trackedSessions = new();
    private int _deferVisibleSyncDepth;
    private bool _visibleSyncDirty;
    private bool _disposed;

    public WorkspaceConversationGroupViewModel(
        WorkspaceProfile? workspace,
        string globalDirectoryPath = "",
        ILocalizationService? localizationService = null)
    {
        Workspace = workspace;
        _globalDirectoryPath = globalDirectoryPath;
        _localizationService = localizationService;
        Name = workspace?.Name ?? L("MainWindow.Launcher.GlobalChat", "Global chat");
        IsExpanded = true;
        Conversations.CollectionChanged += OnConversationsCollectionChanged;
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged += OnLanguageChanged;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Workspace == null)
        {
            Name = L("MainWindow.Launcher.GlobalChat", "Global chat");
        }
        OnPropertyChanged(nameof(OverflowToggleText));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Conversations.CollectionChanged -= OnConversationsCollectionChanged;
        DetachAllTrackedSessions();
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged -= OnLanguageChanged;
        }
    }

    private string L(string key, string fallback)
        => _localizationService?.GetString(key, fallback) ?? fallback;

    public WorkspaceProfile? Workspace { get; }

    public bool IsWorkspace => Workspace != null;

    /// <summary>
    /// 分组图标的契约 key（Styles/AppIcons.axaml）。工作区是一个真实目录，画文件夹；
    /// 全局对话没有归属目录，画收件箱，两者在树里一眼可分。
    /// </summary>
    public string IconKey => IsWorkspace ? "AthenaIconWorkspace" : "AthenaIconWorkspaceUnfiled";

    [ObservableProperty]
    private string _name;

    public string DirectoryPath => Workspace?.DirectoryPath ?? _globalDirectoryPath;

    /// <summary>工作区文件夹找不到了（被移动、改名或删除）：菜单上的"重新定位"就是为这种情况准备的。</summary>
    public bool IsDirectoryMissing => Workspace != null && !System.IO.Directory.Exists(Workspace.DirectoryPath);

    /// <summary>重新定位落盘之后，由外壳调用：目录变了，名字与 Id 不变。</summary>
    public void NotifyRelocated()
    {
        OnPropertyChanged(nameof(DirectoryPath));
        OnPropertyChanged(nameof(IsDirectoryMissing));
        foreach (var session in Conversations)
            session.NotifyWorkspaceMetadataChanged();
    }

    public System.Collections.ObjectModel.ObservableCollection<ConversationSessionItemViewModel> Conversations { get; } = new();

    /// <summary>当前在左侧分组中实际展示的会话条目（遵循搜索匹配与 6 条收起上限）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ConversationSessionItemViewModel> VisibleConversations { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverflowToggleText))]
    private bool _isShowingAllConversations;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverflowToggleText))]
    private int _hiddenConversationCount;

    [ObservableProperty]
    private bool _hasOverflowConversations;

    public string OverflowToggleText => IsShowingAllConversations
        ? L("MainWindow.Group.ShowLess", "Show Less")
        : string.Format(L("MainWindow.Group.ShowMore", "Show {0} More"), HiddenConversationCount);

    partial void OnIsShowingAllConversationsChanged(bool value) => SyncVisibleConversations();

    [RelayCommand]
    private void ToggleShowAllConversations()
    {
        if (!HasOverflowConversations) return;
        IsShowingAllConversations = !IsShowingAllConversations;
    }

    /// <summary>在批量填充或过滤期间暂停逐条重建可见列表，离开作用域后统一刷新一次。</summary>
    public IDisposable DeferVisibleSync()
    {
        _deferVisibleSyncDepth++;
        return new VisibleSyncScope(this);
    }

    /// <summary>确保指定会话在当前分组内可见（需要时展开分组与超出 6 条的折叠列表）。</summary>
    public void EnsureSessionVisible(ConversationSessionItemViewModel session)
    {
        if (!IsExpanded) IsExpanded = true;
        if (VisibleConversations.Contains(session)) return;
        if (Conversations.Contains(session) && HasOverflowConversations && !IsShowingAllConversations)
            IsShowingAllConversations = true;
    }

    private void OnConversationsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            DetachAllTrackedSessions();
            foreach (var session in Conversations)
                AttachTrackedSession(session);
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (ConversationSessionItemViewModel oldSession in e.OldItems)
                {
                    if (!Conversations.Contains(oldSession))
                        DetachTrackedSession(oldSession);
                }
            }
            if (e.NewItems != null)
            {
                foreach (ConversationSessionItemViewModel newSession in e.NewItems)
                    AttachTrackedSession(newSession);
            }
        }

        SyncVisibleConversations();
    }

    private void AttachTrackedSession(ConversationSessionItemViewModel session)
    {
        if (_trackedSessions.Add(session))
            session.PropertyChanged += OnSessionPropertyChanged;
    }

    private void DetachTrackedSession(ConversationSessionItemViewModel session)
    {
        if (_trackedSessions.Remove(session))
            session.PropertyChanged -= OnSessionPropertyChanged;
    }

    private void DetachAllTrackedSessions()
    {
        foreach (var session in _trackedSessions)
            session.PropertyChanged -= OnSessionPropertyChanged;
        _trackedSessions.Clear();
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationSessionItemViewModel.IsSearchMatch))
            SyncVisibleConversations();
    }

    private bool _isSyncingVisibleConversations;

    private void SyncVisibleConversations()
    {
        if (_deferVisibleSyncDepth > 0)
        {
            _visibleSyncDirty = true;
            return;
        }
        if (_isSyncingVisibleConversations) return;

        _isSyncingVisibleConversations = true;
        try
        {
            _visibleSyncDirty = false;

            if (Conversations.Count <= CollapsedVisibleLimit && IsShowingAllConversations)
            {
                IsShowingAllConversations = false;
            }

            var matching = new List<ConversationSessionItemViewModel>(Conversations.Count);
            foreach (var session in Conversations)
            {
                if (session.IsSearchMatch)
                    matching.Add(session);
            }

            var totalMatching = matching.Count;
            var hasOverflow = totalMatching > CollapsedVisibleLimit;
            var targetCount = !hasOverflow || IsShowingAllConversations
                ? totalMatching
                : CollapsedVisibleLimit;

            var target = new List<ConversationSessionItemViewModel>(targetCount);
            for (var i = 0; i < targetCount; i++)
                target.Add(matching[i]);

            var targetSet = new HashSet<ConversationSessionItemViewModel>(target);
            for (var i = VisibleConversations.Count - 1; i >= 0; i--)
            {
                if (!targetSet.Contains(VisibleConversations[i]))
                    VisibleConversations.RemoveAt(i);
            }

            for (var i = 0; i < target.Count; i++)
            {
                var desired = target[i];
                if (i < VisibleConversations.Count && ReferenceEquals(VisibleConversations[i], desired))
                    continue;

                var existingIndex = VisibleConversations.IndexOf(desired);
                if (existingIndex >= 0)
                    VisibleConversations.Move(existingIndex, i);
                else
                    VisibleConversations.Insert(i, desired);
            }

            HasOverflowConversations = hasOverflow;
            HiddenConversationCount = hasOverflow && !IsShowingAllConversations
                ? totalMatching - CollapsedVisibleLimit
                : 0;
        }
        finally
        {
            _isSyncingVisibleConversations = false;
        }
    }

    private sealed class VisibleSyncScope(WorkspaceConversationGroupViewModel owner) : IDisposable
    {
        private WorkspaceConversationGroupViewModel? _owner = owner;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _owner, null);
            if (target == null) return;
            target._deferVisibleSyncDepth = Math.Max(0, target._deferVisibleSyncDepth - 1);
            if (target._deferVisibleSyncDepth == 0 && target._visibleSyncDirty)
                target.SyncVisibleConversations();
        }
    }

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSearchMatch = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorkspaceMenu))]
    private bool _isRenaming;

    /// <summary>工作区三点菜单仅在非重命名态显示，避免与重命名确认按钮在同列重叠。</summary>
    public bool ShowWorkspaceMenu => IsWorkspace && !IsRenaming;

    [ObservableProperty]
    private string _renameText = string.Empty;

    public event EventHandler? RenameCommitted;
    public event EventHandler? RevealRequested;
    public event EventHandler? CopyPathRequested;
    public event EventHandler? ContextSettingsRequested;
    public event EventHandler? RelocateRequested;
    public event EventHandler? DeleteRequested;

    [RelayCommand]
    private void StartRename()
    {
        if (!IsWorkspace) return;
        RenameText = Name;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CommitRename()
    {
        if (!IsWorkspace || string.IsNullOrWhiteSpace(RenameText))
        {
            IsRenaming = false;
            return;
        }

        Name = RenameText.Trim();
        Workspace!.Name = Name;
        IsRenaming = false;
        foreach (var session in Conversations)
            session.NotifyWorkspaceMetadataChanged();
        RenameCommitted?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestReveal()
    {
        // 全局对话也有自己的目录（AthenaData/history），菜单的"在文件夹中显示"应当对所有 group 都可用。
        RevealRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestCopyPath()
    {
        CopyPathRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestContextSettings()
    {
        if (IsWorkspace) ContextSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestRelocate()
    {
        if (IsWorkspace) RelocateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (IsWorkspace) DeleteRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;
}
