using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ClientModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Models.SideChat;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Athena.UI.Services.SideChat;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using Athena.UI.Services;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LiveMarkdown.Avalonia;
using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text;

namespace Athena.UI.ViewModels;

/// <summary>会话持久化状态变更通知参数：区分对话内容变更（需刷新 UpdatedAt）与纯元数据变更（标题/置顶等不改动 UpdatedAt）。</summary>
public sealed class PersistenceStateChangedEventArgs(bool touchUpdatedAt) : EventArgs
{
    public bool TouchUpdatedAt { get; } = touchUpdatedAt;
}

public partial class MainConversationViewModel : ViewModelBase, IDisposable
{
    /// <summary>
    /// 累计推理文本里的回合隔断。界面上每轮思考已经各自成段，这份累计文本只服务于
    /// 上下文回放与压缩，因此不再掺装饰性分隔线——那是给人看的，模型只需要知道换了一轮。
    /// </summary>
    private const string ReasoningRoundSeparator = "\n\n";

    private readonly IChatService? _chatService;
    private readonly IConfigService? _configService;
    private readonly IPromptService? _promptService;
    private readonly IFunctionRegistry? _functionRegistry;
    private readonly ITokenService? _tokenService;
    private readonly ILocalizationService? _localizationService;
    private readonly ISystemNotificationService? _notifications;
    private readonly IAppForegroundProbe? _foregroundProbe;
    private readonly ExecutionTimelineService? _executionTimelines;
    private readonly EmbeddedBrowserViewModel? _browser;
    private readonly IComposerTurnResolver? _composerTurnResolver;
    private readonly AppConfigurationSession? _configurationSession;
    private readonly ToolApprovalModePickerViewModel? _approvalModePicker;
    private readonly IBackgroundJobService? _backgroundJobService;
    private readonly ITaskPlanService? _taskPlanService;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private readonly IUserProfileService? _userProfileService;
    private readonly IConversationReflectionService? _reflectionService;
    private readonly IMcpToolHost? _mcpToolHost;
    private readonly List<ToolCallEntry> _runningToolEntries = new();
    private DispatcherTimer? _runningToolElapsedTimer;

    /// <summary>用户手动点击工具行或后台任务栏的监视图标，请求在右侧工作栏以只读终端监视器打开对应运行流。</summary>
    public event EventHandler<string>? TerminalMonitorRequested;

    /// <summary>输入框快捷命令（/、$、@）与芯片条编排器。</summary>
    public ComposerCommandViewModel ComposerCommands { get; }

    /// <summary>单会话纯内存待发提示词队列（Queue 默认排队 / Steer 步边界引导）。</summary>
    public PendingPromptQueueViewModel PromptQueue { get; }

    /// <summary>单会话纯内存后台任务状态栏（展示运行中任务、被动唤醒等待态与停止控制）。</summary>
    public BackgroundJobBarViewModel BackgroundJobs { get; }

    /// <summary>单会话纯内存多步任务步骤看板（输入框上方停靠，展示阶段进展、折叠与中断态）。</summary>
    public TaskPlanBarViewModel TaskPlan { get; }

    /// <summary>当前会话是否正挂起等待工具审批或结构化澄清（由窗口 ViewModel 同步，用于 Steer 提示）。</summary>
    public bool IsWaitingForUserInteraction { get; set; }

    private readonly DoubleEscapeStopStateMachine _stopEscapeState = new();
    private DispatcherTimer? _stopEscapeTimer;
    private bool _isDrainingPromptQueue;

    /// <summary>Used only by the view's non-modal timeline window; the service contains no UI types.</summary>
    public ExecutionTimelineService? ExecutionTimelines => _executionTimelines;
    public ILocalizationService? TimelineLocalization => _localizationService;
    private readonly IAttachmentStoreService? _attachmentStoreService;
    private readonly ISystemAudioService? _systemAudioService;
    // Cancels in-flight system (afplay/aplay/powershell) playback so Stop can
    // actually terminate the external process — pausing the libvlc player does
    // nothing for system-provider audio.
    private CancellationTokenSource? _systemAudioCts;
    // Tracks which attachment is currently playing. When a new clip starts, a
    // new ID is written. The stale finally block of the *previous* clip checks
    // this before clearing state — preventing it from undoing the new clip's
    // IsPlaying=true.
    private string? _playingAttachmentId;
    // Session-scoped cancellation for background TTS. Multiple messages may
    // generate audio concurrently (auto after a reply, or manual on demand),
    // so generations are NOT single-flight — sending a new message must not
    // kill the previous message's audio. Rewind / fork / conversation-switch
    // cancel + replace this token to abort every in-flight generation whose
    // target message or session is going away.
    private CancellationTokenSource _audioSessionCts = new();
    private readonly IConversationArchiveService? _archiveService;
    private readonly IImageGenerationSessionService? _imageGenerationSessionService;
    private readonly IScreenCaptureService? _screenCaptureService;
    private readonly IWorkspaceService? _workspaceService;
    private readonly IConversationSessionAccessor? _sessionAccessor;
    private readonly IUserInteractionService? _userInteractionService;
    private readonly ConversationExecutionCoordinator? _executionCoordinator;
    private readonly IContextPolicyProvider? _contextPolicyProvider;
    private readonly ICompressionPlanner? _compressionPlanner;
    private readonly ICompressionCandidateGenerator? _compressionCandidateGenerator;
    private readonly ICompressionValidator? _compressionValidator;
    private IConversationCompressionCommitter? _compressionCommitter;
    private EffectiveContextPolicySnapshot? _effectiveContextPolicy;
    private bool _policyRefreshPending;
    private string _requestContentIdentity = string.Empty;
    private readonly ILogger _logger = Log.ForContext<MainConversationViewModel>();
    private bool _disposed;
    private bool _pendingEmptyLogoEntrance;
    private bool _emptyLogoEntranceConsumed;

    public bool IsDisposed => _disposed;

    /// <summary>请求空白会话播放一次性 Logo 入场动效时通知已挂载视图。</summary>
    internal event EventHandler? EmptyLogoEntranceRequested;

    /// <summary>标记本空白会话下次呈现时播放一次 5 秒 Logo 入场动效（纯内存一次性，不持久化）。</summary>
    internal void RequestEmptyLogoEntrance()
    {
        if (_emptyLogoEntranceConsumed || Messages.Count > 0) return;
        _pendingEmptyLogoEntrance = true;
        EmptyLogoEntranceRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>消费一次性入场动效标记；仅首次启动或新建空白会话返回 true，切回旧空会话不再重播。</summary>
    internal bool TryConsumeEmptyLogoEntrance()
    {
        if (!_pendingEmptyLogoEntrance || _emptyLogoEntranceConsumed || Messages.Count > 0)
            return false;
        _pendingEmptyLogoEntrance = false;
        _emptyLogoEntranceConsumed = true;
        return true;
    }

    internal bool HasPendingEmptyLogoEntrance => _pendingEmptyLogoEntrance && !_emptyLogoEntranceConsumed && Messages.Count == 0;

    /// <summary>响应封口、压缩和撤销等需要立即持久化的语义状态变化。</summary>
    public event EventHandler? PersistenceStateChanged;

    /// <summary>
    /// 消息级分支请求。会话 ViewModel 只负责校验并转发，实际分支由外层会话项转发给
    /// 窗口 ViewModel 执行（持久化父会话、创建新分支会话并插入会话树）。
    /// </summary>
    public event EventHandler<MessageForkRequestedEventArgs>? MessageForkRequested;

    /// <summary>斜杠命令 /new 请求外壳在当前工作区组新建空白会话。</summary>
    public event EventHandler? NewConversationRequested;

    /// <summary>斜杠命令 /fork 请求外壳分支当前完整会话。</summary>
    public event EventHandler? SessionForkRequested;

    /// <summary>补全选中后通知视图更新文本框光标位置并保持焦点。</summary>
    public event EventHandler<ComposerTextEditRequestedEventArgs>? InputEditRequested;

    // 工具轮封口后置位，使下一段阶段性正文另起一个 Markdown 段（工具组置顶后不再天然分隔相邻文本）。
    private bool _forceNewAssistantTextSegment;

    // 本轮流式正文是否已经落进某个 Markdown 段。工具轮封口据此决定要不要补建段——
    // 不能用「最后一段是不是 Markdown」来判断：正文之后又来一段思考时最后一段是思考段，
    // 于是本轮正文会被再补一份，气泡里出现两句一模一样的话。
    private bool _activeTextMaterialized;

    // 批量恢复消息期间抑制 CollectionChanged 的逐条重算，灌完统一算一次
    private bool _isBulkLoadingMessages;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(QueueCurrentInputCommand))]
    [NotifyCanExecuteChangedFor(nameof(SteerCurrentInputCommand))]
    [NotifyPropertyChangedFor(nameof(ShowBusySendButtons))]
    [NotifyPropertyChangedFor(nameof(CanSteerCurrentDraft))]
    private string _inputText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(QueueCurrentInputCommand))]
    [NotifyCanExecuteChangedFor(nameof(SteerCurrentInputCommand))]
    [NotifyCanExecuteChangedFor(nameof(RewindToMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(ForkFromMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopResponseCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoCompressionCommand))]
    [NotifyPropertyChangedFor(nameof(CanToggleRawContext))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    [NotifyPropertyChangedFor(nameof(ShowBusySendButtons))]
    [NotifyPropertyChangedFor(nameof(CanSteerCurrentDraft))]
    [NotifyPropertyChangedFor(nameof(ActivityStatusText))]
    [NotifyCanExecuteChangedFor(nameof(CompactNowCommand))]
    private bool _isSending;

    [ObservableProperty]
    private bool _isStopEscapeArmed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivityStatusText))]
    private bool _isQueued;

    partial void OnIsSendingChanged(bool value)
    {
        Pet.SetConversationActivity(value, IsQueued);
        SyncPetFileAcceptance();
        PromptQueue.SetHostSending(value);
        // 新一轮开始时清零本轮工具计数；收尾时一次性汇总给养成服务。
        if (value) _turnToolCallCount = 0;
        // 流式期间压缩页的影响说明被清空过（见 InvalidateCompressionPreview），一轮结束时补算。
        else
        {
            DisarmStopEscape();
            InvalidateCompressionPreview();
        }
    }

    partial void OnIsQueuedChanged(bool value)
        => Pet.SetConversationActivity(IsSending, value);

    partial void OnIsCompressingChanged(bool value)
    {
        SyncPetFileAcceptance();
        QueueCurrentInputCommand.NotifyCanExecuteChanged();
        SteerCurrentInputCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsResettingChanged(bool value)
    {
        SyncPetFileAcceptance();
        QueueCurrentInputCommand.NotifyCanExecuteChanged();
        SteerCurrentInputCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 宠物只在会话真的能收附件时才接住拖进来的文件；否则拖放效果就该是"不接受"，
    /// 而不是接住之后无声无息地丢掉。
    /// </summary>
    private void SyncPetFileAcceptance() => Pet.CanAcceptFiles = CanAcceptAttachments;

    /// <summary>本轮已完成的工具调用数。</summary>
    private int _turnToolCallCount;

    public string ActivityStatusText => IsQueued
        ? GetString("Session.Activity.Queued", "Queued")
        : IsSending
            ? GetString("Session.Activity.Running", "Running")
            : GetString("Session.Activity.Ready", "Ready");

    public string ConversationId => _conversationId;

    public string? CurrentHistoryId => _currentHistoryId;

    public long Revision => _revision;

    public string? ActiveContextSummary => _activeContextSummary;

    public string? OrphanedLegacySummary => _orphanedLegacySummary;

    public bool HasActiveContextSummary => !string.IsNullOrWhiteSpace(_activeContextSummary);

    public bool HasOrphanedLegacySummary => !string.IsNullOrWhiteSpace(_orphanedLegacySummary);

    public string? ForkedFromConversationId => _forkedFromConversationId;

    public string? ForkedFromHistoryId => _forkedFromHistoryId;

    public string? ForkedAtMessageId => _forkedAtMessageId;

    /// <summary>创建本会话的 cron 任务 ID；普通会话为 null。</summary>
    public string? CreatedByCronTaskId => _createdByCronTaskId;

    /// <summary>对应的那一次 cron 运行 ID。</summary>
    public string? CronTaskRunId => _cronTaskRunId;

    /// <summary>该次 cron 触发的计划时刻（UTC）；手动运行为 null。</summary>
    public DateTimeOffset? ScheduledFiredAt => _scheduledFiredAt;

    public bool IsScheduledRun => !string.IsNullOrWhiteSpace(_createdByCronTaskId);

    /// <summary>Glaux 操作标记元数据（会话级）。</summary>
    public GlauxConversationMetadata? GlauxMetadata => _glauxMetadata;
    public bool IsOperatedByGlaux => _glauxMetadata?.OperatedByGlaux == true;

    public void MarkOperatedByGlaux(string operationKind, string? note = null)
    {
        var now = DateTimeOffset.UtcNow;
        _glauxMetadata ??= new GlauxConversationMetadata();
        _glauxMetadata.OperatedByGlaux = true;
        _glauxMetadata.FirstOperatedAtUtc ??= now;
        _glauxMetadata.LastOperatedAtUtc = now;
        _glauxMetadata.LastOperationKind = string.IsNullOrWhiteSpace(operationKind) ? "operated" : operationKind.Trim();
        if (!string.IsNullOrWhiteSpace(note))
            _glauxMetadata.LastOperationNote = note.Trim();
        OnPropertyChanged(nameof(GlauxMetadata));
        OnPropertyChanged(nameof(IsOperatedByGlaux));
        MarkPersistenceMetadataChanged();
    }

    private void RecordGlauxDispatchedMessage(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var now = DateTimeOffset.UtcNow;
        _glauxMetadata ??= new GlauxConversationMetadata();
        _glauxMetadata.OperatedByGlaux = true;
        _glauxMetadata.FirstOperatedAtUtc ??= now;
        _glauxMetadata.LastOperatedAtUtc = now;
        _glauxMetadata.DispatchedMessageIds ??= new List<string>();
        if (!_glauxMetadata.DispatchedMessageIds.Contains(messageId, StringComparer.Ordinal))
        {
            _glauxMetadata.DispatchedMessageIds.Add(messageId);
        }
        OnPropertyChanged(nameof(GlauxMetadata));
        OnPropertyChanged(nameof(IsOperatedByGlaux));
        MarkPersistenceMetadataChanged();
    }

    private GlauxConversationMetadata? CaptureGlauxMetadata(IEnumerable<string> survivingMessageIds)
        => _glauxMetadata?.Clone(survivingMessageIds);

    /// <summary>
    /// 打上 cron 溯源标记。必须在会话创建后、第一次持久化之前调用，
    /// 否则第一版快照会以普通会话落库，重启后就再也认不出它是定时产物。
    /// </summary>
    public void MarkAsScheduledRun(string cronTaskId, string cronTaskRunId, DateTimeOffset? scheduledFiredAt)
    {
        _createdByCronTaskId = cronTaskId;
        _cronTaskRunId = cronTaskRunId;
        _scheduledFiredAt = scheduledFiredAt;
        OnPropertyChanged(nameof(CreatedByCronTaskId));
        OnPropertyChanged(nameof(CronTaskRunId));
        OnPropertyChanged(nameof(ScheduledFiredAt));
        OnPropertyChanged(nameof(IsScheduledRun));
        MarkPersistenceMetadataChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleRawContext))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    private bool _isResetting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(RewindToMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(ForkFromMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoCompressionCommand))]
    [NotifyPropertyChangedFor(nameof(CanToggleRawContext))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    [NotifyCanExecuteChangedFor(nameof(CompactNowCommand))]
    [NotifyPropertyChangedFor(nameof(IsCompactionRunning))]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompactionProgress))]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompressionWarning))]
    private bool _isCompressing;

    /// <summary>
    /// 手动压缩进行中的实时阶段文案（中性进度条，与 <see cref="CompressionStatusMessage"/> 告警通道严格分离）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualCompressionProgressMessage))]
    private string _manualCompressionProgressMessage = string.Empty;

    public bool HasManualCompressionProgressMessage => !string.IsNullOrWhiteSpace(ManualCompressionProgressMessage);

    /// <summary>
    /// 压缩未成功/被跳过时的常驻提示。以前只汇进默认关闭的 Context Inspector 警告块，
    /// 等于没有出口；现在直接挂在输入框上方，因为上下文仍然超阈值，下一轮会撞同一堵墙。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompressionStatusMessage))]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompressionWarning))]
    private string _compressionStatusMessage = string.Empty;

    public bool HasCompressionStatusMessage => !string.IsNullOrWhiteSpace(CompressionStatusMessage);

    /// <summary>输入框上方是否显示「手动压缩进行中」中性进度条（检查器已停在「压缩预览」页时不在外部重复展示）。</summary>
    public bool ShowComposerCompactionProgress => IsCompactionRunning
        && !(IsContextInspectorOpen && SelectedContextInspectorTab == 2);

    /// <summary>输入框上方是否显示「压缩未成功/已跳过/已取消」告警条（进行中或检查器已停在「压缩预览」页时隐藏）。</summary>
    public bool ShowComposerCompressionWarning => HasCompressionStatusMessage
        && !IsCompactionRunning
        && !(IsContextInspectorOpen && SelectedContextInspectorTab == 2);

    /// <summary>压缩刚提交时在用量条旁短暂出现的徽标，回答「刚才那段等待换来了什么」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompressionSavingBadge))]
    private string _compressionSavingBadge = string.Empty;

    public bool HasCompressionSavingBadge => !string.IsNullOrWhiteSpace(CompressionSavingBadge);

    /// <summary>压缩边界分隔线上的说明文字（条数与时间）。</summary>
    [ObservableProperty]
    private string _compressionBoundaryText = string.Empty;

    /// <summary>正在自动压缩，且尚未提交——只有此时「跳过压缩」才有意义。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipCompressionCommand))]
    private bool _isContextMaintenanceRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachmentStatusMessage))]
    private string _attachmentStatusMessage = string.Empty;

    [ObservableProperty]
    private string _currentTheme = "Dark";

    [ObservableProperty]
    private string _themeIcon = "Moon"; // "Moon"=当前Dark点一下切Light, "Sun"=当前Light点一下切Dark

    // 调试：原始上下文（发送给主模型的 raw 消息）视图开关与内容。
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    private bool _isRawContextView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompactionProgress))]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompressionWarning))]
    private bool _isContextInspectorOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompactionProgress))]
    [NotifyPropertyChangedFor(nameof(ShowComposerCompressionWarning))]
    private int _selectedContextInspectorTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompressionImpactPreview))]
    private string _compressionImpactPreview = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompressionPreviewStatus))]
    private string _compressionPreviewStatus = string.Empty;

    [ObservableProperty]
    private bool _isRawContextLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRawContextStatus))]
    private string _rawContextStatus = string.Empty;

    [ObservableProperty]
    private string _rawContextSnapshotInfo = string.Empty;

    /// <summary>调试：原始上下文按消息拆分的条目（避免单一大文本框选择卡顿）。</summary>
    public ObservableCollection<RawContextEntry> RawContextEntries { get; } = new();

    public bool HasCompressionImpactPreview => !string.IsNullOrWhiteSpace(CompressionImpactPreview);
    public bool HasCompressionPreviewStatus => !string.IsNullOrWhiteSpace(CompressionPreviewStatus);
    public bool HasRawContextStatus => !string.IsNullOrWhiteSpace(RawContextStatus);

    /// <summary>仅当对话流处于「完成」态（非发送/压缩/解析/重置）时，才允许切换 raw 视图。</summary>
    public bool CanToggleRawContext => !IsSending && !IsCompressing && !IsResetting;

    /// <summary>仅在聊天处于可发送状态时接受选择、粘贴或拖放附件。</summary>
    public bool CanAcceptAttachments => !IsSending && !IsCompressing && !IsResetting;

    private bool HasComposerSubmittableContent =>
        !string.IsNullOrWhiteSpace(InputText)
        || PendingAttachments.Count > 0
        || ComposerCommands.HasPendingMcpPrompt
        || ComposerCommands.IsReviewModeActive;

    /// <summary>回复进行中且输入区有可提交内容时，并排显示排队与立即引导按钮；输入为空时只保留停止按钮。</summary>
    public bool ShowBusySendButtons => IsSending && HasComposerSubmittableContent;

    /// <summary>当前草稿是否满足立即引导资格（不满足时按 Steer 会自动降级到队列并提示）。</summary>
    public bool CanSteerCurrentDraft => IsSending
        && PromptSteerEligibility.Evaluate(
            InputText,
            ComposerCommands.ActiveModeChip,
            ComposerCommands.PendingChips,
            PendingAttachments.Count > 0).CanSteer;

    public string StopButtonTooltip =>
        GetString("Chat.BtnStopWithEsc", "停止回复（连按两次 Esc）");

    public string SteerButtonTooltip =>
        string.Format(
            GetString("Chat.Queue.SteerTooltip", "立即引导（{0}），当前步骤完成后发给助手调整方向"),
            OperatingSystem.IsMacOS() ? "⌘+Enter" : "Ctrl+Enter");

    public BulkObservableCollection<ChatMessage> Messages { get; } = new();

    public ObservableCollection<ChatAttachment> PendingAttachments { get; } = new();

    public bool HasPendingAttachments => PendingAttachments.Count > 0;

    public bool HasAttachmentStatusMessage => !string.IsNullOrWhiteSpace(AttachmentStatusMessage);

    public string ContextTokensInfo => _tokenService?.HasVisibleUsage != true
        ? GetString("Chat.Context.Unanchored", "Context usage will appear after the provider reports Usage.")
        : _tokenService.IsRealUsage
            ? _tokenService.TokenInfoText
            : _tokenService.LowerBoundTokens > 0
                ? _tokenService.TokenInfoText
                : GetString("Chat.Context.UsagePending", "— (measured on the next request)");

    public string ContextUsageTooltip
    {
        get
        {
            if (_tokenService?.HasVisibleUsage != true) return ContextTokensInfo;
            var threshold = Math.Min(_tokenService.CompressionThresholdTokens, _tokenService.MaxTokens);
            if (threshold <= 0) return ContextTokensInfo;
            if (!_tokenService.IsRealUsage)
            {
                return string.Format(
                    GetString("Chat.Context.UsagePendingWithThreshold", "{0} · auto-compression threshold {1}"),
                    ContextTokensInfo,
                    FormatCompactTokenLabel(threshold));
            }

            if (_tokenService.CurrentTokens >= threshold)
            {
                return string.Format(
                    GetString("Chat.Context.UsageOverThreshold", "Current context {0} · auto-compression threshold ({1}) reached"),
                    ContextTokensInfo,
                    FormatCompactTokenLabel(threshold));
            }

            var remaining = Math.Max(0, threshold - _tokenService.CurrentTokens);
            return string.Format(
                GetString("Chat.Context.UsageRemainingToThreshold", "Current context {0} · {2} remaining before auto-compression ({1})"),
                ContextTokensInfo,
                FormatCompactTokenLabel(threshold),
                FormatCompactTokenLabel(remaining));
        }
    }

    public ITokenService? TokenService => _tokenService;

    public string ContextInspectorModelText => _effectiveContextPolicy == null
        ? GetString("Settings.Context.Unconfigured", "Not configured")
        : $"{ResolveProviderDisplayName(_effectiveContextPolicy.ProviderId)} / {_effectiveContextPolicy.ExternalModelId}";

    public string ContextInspectorMatchText => _effectiveContextPolicy == null
        ? "—"
        : $"{FormatModelMatchStatus(_effectiveContextPolicy.Metadata.Match.Status)} · {FormatMetadataValueSource(_effectiveContextPolicy.Metadata.ContextWindowTokens.Source)}";

    public string ContextInspectorPolicyText => _effectiveContextPolicy == null
        ? "—"
        : _effectiveContextPolicy.Policy.BudgetSummary;

    public string ContextInspectorUsageText => _tokenService?.HasVisibleUsage != true
        ? GetString("Chat.Context.Unanchored", "Context usage will appear after the provider first reports Usage.")
        : _tokenService.IsRealUsage
            ? $"{_tokenService.CurrentTokens:N0} / {_tokenService.MaxTokens:N0}"
            : _tokenService.LowerBoundTokens > 0
                ? $"≥{_tokenService.LowerBoundTokens:N0} / {_tokenService.MaxTokens:N0}"
                : GetString("Chat.Context.UsagePending", "— (measured on the next request)");

    public string ContextInspectorUsageDetails => _tokenService?.HasVisibleUsage == true
        ? string.Format(
            GetString("ContextInspector.Usage.ReportedDetails", "Cached input {0:N0} · Last Usage {1}"),
            _tokenService.CachedInputTokens,
            _tokenService.State.LastUsageAt?.ToLocalTime().ToString("g") ?? "—")
        : string.Empty;

    public string ContextInspectorWorkspaceText => CurrentWorkspace == null
        ? GetString("ContextInspector.Workspace.App", "App defaults (no Workspace override)")
        : string.Format(
            GetString("ContextInspector.Workspace.Chain", "{0} · Workspace → App → model metadata"),
            CurrentWorkspace.Name);

    public string ContextInspectorCompressionModelText
    {
        get
        {
            var role = _configService?.Load().AiModels.ContextCompression;
            return role == null || string.IsNullOrWhiteSpace(role.Model)
                ? GetString("Settings.Context.Unconfigured", "Not configured")
                : $"{ResolveProviderDisplayName(role.ProviderId)} / {role.Model}";
        }
    }

    public string ContextInspectorWarningsText
    {
        get
        {
            var warnings = new List<string>();
            var metadataWarnings = _effectiveContextPolicy?.Metadata.Warnings ?? [];
            // 「未匹配」与「按默认窗口假设」通常同时成立，说的是同一件事；元数据已经给出
            // 假设码时不再多列一行（Distinct 去不掉两句不同措辞的重复）。
            if (_effectiveContextPolicy?.Metadata.Match.Status == ModelMatchStatus.Unmatched
                && !metadataWarnings.Contains(ModelWarnings.UnknownModelAssumption))
                warnings.Add(GetString("ContextInspector.Warning.UnknownModel", "Unmatched model: using the 1M / 256K assumption."));
            // 诊断码不能直接进界面：ContextCapClampedToModel 这类裸标识符对用户毫无意义。
            warnings.AddRange(metadataWarnings.Select(code => ModelWarnings.Describe(code, GetString)));
            if (_effectiveContextPolicy != null)
                warnings.AddRange(_effectiveContextPolicy.Policy.Warnings
                    .Select(code => ModelWarnings.Describe(code, GetString)));
            if (!string.IsNullOrWhiteSpace(CompressionStatusMessage)) warnings.Add(CompressionStatusMessage);
            return string.Join(Environment.NewLine, warnings.Distinct(StringComparer.Ordinal));
        }
    }

    public bool HasContextInspectorWarnings => !string.IsNullOrWhiteSpace(ContextInspectorWarningsText);

    public string CompressionSummaryDetails
    {
        get
        {
            if (_compressionHistory.Count == 0) return string.Empty;
            var checkpoint = _compressionHistory.Peek();
            var modeText = checkpoint.Mode == CompressionTriggerMode.Manual
                ? GetString("ContextInspector.Summary.ModeManual", "Manual")
                : GetString("ContextInspector.Summary.ModeAuto", "Automatic");
            var localTime = checkpoint.CreatedAt.ToLocalTime();
            var modelLabel = ResolveCompressionModelLabel(checkpoint.CompressionModelFingerprint);

            if (checkpoint.PostCompressionTokens > 0)
            {
                return string.Format(
                    GetString(
                        "ContextInspector.Summary.Details",
                        "{0} · {1:g} · {2} messages · {3:N0} → {4:N0} tokens · {5}"),
                    modeText,
                    localTime,
                    checkpoint.Batch.Count,
                    checkpoint.PreCompressionTokens,
                    checkpoint.PostCompressionTokens,
                    modelLabel);
            }

            if (checkpoint.PreCompressionTokens > 0)
            {
                return checkpoint.SummaryTokens > 0
                    ? string.Format(
                        GetString(
                            "ContextInspector.Summary.DetailsPendingWithBound",
                            "{0} · {1:g} · {2} messages · {3:N0} → measured on next request (summary ≈{4:N0} tokens) · {5}"),
                        modeText,
                        localTime,
                        checkpoint.Batch.Count,
                        checkpoint.PreCompressionTokens,
                        checkpoint.SummaryTokens,
                        modelLabel)
                    : string.Format(
                        GetString(
                            "ContextInspector.Summary.DetailsPending",
                            "{0} · {1:g} · {2} messages · {3:N0} → measured on next request · {4}"),
                        modeText,
                        localTime,
                        checkpoint.Batch.Count,
                        checkpoint.PreCompressionTokens,
                        modelLabel);
            }

            return checkpoint.SummaryTokens > 0
                ? string.Format(
                    GetString(
                        "ContextInspector.Summary.DetailsPendingNoPreWithBound",
                        "{0} · {1:g} · {2} messages · summary ≈{3:N0} tokens (full usage measured on next request) · {4}"),
                    modeText,
                    localTime,
                    checkpoint.Batch.Count,
                    checkpoint.SummaryTokens,
                    modelLabel)
                : string.Format(
                    GetString(
                        "ContextInspector.Summary.DetailsPendingNoPre",
                        "{0} · {1:g} · {2} messages · usage measured on next request · {3}"),
                    modeText,
                    localTime,
                    checkpoint.Batch.Count,
                    modelLabel);
        }
    }

    private CompressionAppendix.Parsed _parsedActiveSummary = new(string.Empty, [], [], []);
    private IReadOnlyList<string> _activeSummaryHardFacts = [];
    private IReadOnlyList<string> _activeSummaryRecentFiles = [];
    private IReadOnlyList<SummaryUserRequestItem> _activeSummaryLatestUserRequests = [];

    public string ActiveSummaryProse => _parsedActiveSummary.Prose;
    public bool HasActiveSummaryProse => !string.IsNullOrWhiteSpace(_parsedActiveSummary.Prose);
    public IReadOnlyList<string> ActiveSummaryHardFacts => _activeSummaryHardFacts;
    public bool HasActiveSummaryHardFacts => _activeSummaryHardFacts.Count > 0;
    public string ActiveSummaryHardFactsTitle => string.Format(
        GetString("ContextInspector.Summary.HardFactsTitle", "Preserved attachments ({0})"),
        _activeSummaryHardFacts.Count);

    public IReadOnlyList<string> ActiveSummaryRecentFiles => _activeSummaryRecentFiles;
    public bool HasActiveSummaryRecentFiles => _activeSummaryRecentFiles.Count > 0;
    public string ActiveSummaryRecentFilesTitle => string.Format(
        GetString("ContextInspector.Summary.RecentFilesTitle", "Recent files ({0})"),
        _activeSummaryRecentFiles.Count);

    public IReadOnlyList<SummaryUserRequestItem> ActiveSummaryLatestUserRequests => _activeSummaryLatestUserRequests;
    public bool HasActiveSummaryLatestUserRequests => _activeSummaryLatestUserRequests.Count > 0;
    public string ActiveSummaryLatestUserRequestsTitle => string.Format(
        GetString("ContextInspector.Summary.LatestRequestsTitle", "Preserved recent user requests ({0})"),
        _activeSummaryLatestUserRequests.Count);

    public event EventHandler? CompressionBoundaryChanging;
    public event EventHandler? CompressionBoundaryChanged;

    private string ResolveProviderDisplayName(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return GetString("Settings.Context.Unconfigured", "Not configured");

        var config = _configService?.Load();
        var provider = config?.AiModels.Providers.FirstOrDefault(p =>
            string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (provider != null)
        {
            if (!string.IsNullOrWhiteSpace(provider.DisplayName))
                return provider.DisplayName.Trim();
            if (!string.IsNullOrWhiteSpace(provider.ProviderPreset)
                && !string.Equals(provider.ProviderPreset, "Custom", StringComparison.OrdinalIgnoreCase))
                return provider.ProviderPreset.Trim();
        }
        return providerId;
    }

    private string ResolveCompressionModelLabel(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return GetString("Settings.Context.Unconfigured", "Not configured");

        var isSha256Hex = fingerprint.Length == 64
            && fingerprint.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
        if (!isSha256Hex)
            return fingerprint;

        var config = _configService?.Load();
        if (config != null)
        {
            var role = config.AiModels.ContextCompression;
            var provider = config.AiModels.Providers.FirstOrDefault(p =>
                string.Equals(p.Id, role.ProviderId, StringComparison.OrdinalIgnoreCase));
            if (provider != null && !string.IsNullOrWhiteSpace(role.Model))
            {
                var baseUrl = provider.BaseUrl ?? string.Empty;
                foreach (var candidateUrl in new[] { baseUrl, baseUrl.TrimEnd('/') }.Distinct(StringComparer.Ordinal))
                {
                    var material = string.Join('\u001f', provider.ProviderPreset, candidateUrl, role.Model);
                    var currentFp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
                    if (string.Equals(currentFp, fingerprint, StringComparison.OrdinalIgnoreCase))
                        return role.Model;
                }
            }
        }

        return $"#{fingerprint[..8]}";
    }

    private string FormatModelMatchStatus(ModelMatchStatus status) => status switch
    {
        ModelMatchStatus.Matched => GetString("ContextInspector.Match.Matched", "Matched model catalog"),
        ModelMatchStatus.Ambiguous => GetString("ContextInspector.Match.Ambiguous", "Ambiguous catalog match"),
        ModelMatchStatus.Unmatched => GetString("ContextInspector.Match.Unmatched", "Not in catalog"),
        ModelMatchStatus.PinnedModelMissing => GetString("ContextInspector.Match.PinnedModelMissing", "Pinned catalog entry missing"),
        ModelMatchStatus.CustomOnly => GetString("ContextInspector.Match.CustomOnly", "Custom configuration"),
        _ => status.ToString()
    };

    private string FormatMetadataValueSource(MetadataValueSource source) => source switch
    {
        MetadataValueSource.UserOverride => GetString("ContextInspector.Source.UserOverride", "User override"),
        MetadataValueSource.ProviderReported => GetString("ContextInspector.Source.ProviderReported", "Provider reported"),
        MetadataValueSource.PinnedCatalog => GetString("ContextInspector.Source.PinnedCatalog", "Pinned catalog entry"),
        MetadataValueSource.AutomaticCatalog => GetString("ContextInspector.Source.AutomaticCatalog", "Catalog auto-matched"),
        MetadataValueSource.ApplicationDefault => GetString("ContextInspector.Source.ApplicationDefault", "App default"),
        _ => source.ToString()
    };

    private static string FormatCompactTokenLabel(long tokens)
    {
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000d:0.#}M";
        if (tokens >= 1_000) return $"{tokens / 1_000d:0.#}K";
        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    private void RebuildActiveSummarySections()
    {
        _parsedActiveSummary = CompressionAppendix.Parse(_activeContextSummary);
        _activeSummaryHardFacts = _parsedActiveSummary.HardFacts
            .Select(anchor => $"{anchor.Kind}: {anchor.Value}")
            .ToArray();
        _activeSummaryRecentFiles = _parsedActiveSummary.RecentFiles.ToArray();
        _activeSummaryLatestUserRequests = _parsedActiveSummary.UserRequests
            .Select(req => new SummaryUserRequestItem(
                req.Text,
                req.IsTruncated
                    ? string.Format(
                        GetString("ContextInspector.Summary.RequestTruncated", "(originally {0:N0} chars; head and tail kept)"),
                        req.OriginalChars)
                    : string.Empty))
            .ToArray();

        OnPropertyChanged(nameof(ActiveSummaryProse));
        OnPropertyChanged(nameof(HasActiveSummaryProse));
        OnPropertyChanged(nameof(ActiveSummaryHardFacts));
        OnPropertyChanged(nameof(HasActiveSummaryHardFacts));
        OnPropertyChanged(nameof(ActiveSummaryHardFactsTitle));
        OnPropertyChanged(nameof(ActiveSummaryRecentFiles));
        OnPropertyChanged(nameof(HasActiveSummaryRecentFiles));
        OnPropertyChanged(nameof(ActiveSummaryRecentFilesTitle));
        OnPropertyChanged(nameof(ActiveSummaryLatestUserRequests));
        OnPropertyChanged(nameof(HasActiveSummaryLatestUserRequests));
        OnPropertyChanged(nameof(ActiveSummaryLatestUserRequestsTitle));
    }

    [ObservableProperty]
    private string _currentModelName = string.Empty;

    /// <summary>模型名旁边的推理强度选择；只在内置模型目录列出了可选档位时可见。</summary>
    public ReasoningEffortPickerViewModel ReasoningEffortPicker { get; }

    public string InputPlaceholder => GetString("Chat.InputPlaceholder", "Type a message…");

    private ConversationContext _currentContext = new();
    private CancellationTokenSource? _responseCts;

    /// <summary>只取消自动压缩、不取消整轮请求的令牌源，每轮发送重建一次。</summary>
    private CancellationTokenSource? _compressionSkipCts;
    /// <summary>用量条徽标的代次，用来让后到的隐藏任务不误伤新一次压缩的徽标。</summary>
    private int _compressionBadgeGeneration;
    private CancellationTokenSource? _rawContextCts;
    private readonly SemaphoreSlim _conversationTransitionLock = new(1, 1);
    private int _conversationEpoch;

    // 记录当前加载的历史对话 ID，如果是新对话则为空
    private string? _currentHistoryId;

    // 记录加载历史时的初始签名，用于判断是否发生了修改
    private string? _initialConversationSignature;
    private string _conversationId = Guid.NewGuid().ToString("N");
    private long _revision;

    // 当前会话的上下文压缩摘要（唯一真源；TokenService.CompressionPreview 仅作设置页展示镜像）。
    private string? _activeContextSummary;
    private string? _orphanedLegacySummary;

    // fork 元数据：当前会话若是从其他会话 fork 出的分支，归档时随快照持久化
    private string? _forkedFromConversationId;
    private string? _forkedFromHistoryId;
    private string? _forkedAtMessageId;

    // cron 溯源元数据：本会话若由定时任务触发，归档时随快照持久化，重启后据此恢复时钟标记
    private string? _createdByCronTaskId;
    private string? _cronTaskRunId;
    private DateTimeOffset? _scheduledFiredAt;
    private GlauxConversationMetadata? _glauxMetadata;

    // 会话内压缩撤销栈：每次压缩入栈一个检查点，撤销时弹出还原。切换/重置会话时清空。
    private readonly Stack<CompressionCheckpoint> _compressionHistory = new();

    // 供应商回报的真实用量锚点。会话级真源，随快照落盘；UpdateConversationContext 会反复
    // 重建消息列表，但测量结果必须跨重建、跨回溯、跨重启存活。
    private List<ContextAnchorRecord> _contextAnchors = new();

    // 已被「工具结果清理」换成占位说明的工具消息 ID。会话级真源，只增不减（回退/压缩时只裁掉
    // 已不在请求里的 ID），随快照落盘；提示缓存因此只在清理发生的那一刻变一次。
    private List<string> _clearedToolResultIds = new();

    // 绑定在目标 user 消息 ID 上的不可变请求侧附录（/plan 等模式指令、退出过渡、$skill 引导、
    // workspace.md 增量、@引用与 MCP 扩展块）。会话级状态，随快照落盘，保护跨回合 KV 缓存且不污染气泡。
    private Dictionary<string, string> _turnWireAppendices = new(StringComparer.Ordinal);

    // 会话级固定的工作区知识基线与最近投递哈希；随快照落盘，防止修改 workspace.md 击穿 SystemChatMessage。
    private SessionWorkspaceKnowledgeState? _workspaceKnowledgeState;

    // 漫游模式（Peripatos）锁定的个人画像基线，以及最近一次投递给模型的挂载/运行态摘要。
    private SessionUserProfileState? _userProfileState;
    private string? _lastDeliveredMountDigest;
    private string? _lastDeliveredRuntimeStateDigest;
    private string? _lastDeliveredTaskPlanDigest;

    // 每轮结束从请求上下文取回压缩防抖状态，随会话保存，也带入下一轮请求。
    private long _autoCompactionFloorTokens;
    private bool _postCompactionMeasurePending;
    // 清理之后是否还在等第一次实测、以及那次实测是否要求下一次直接全量压缩（见 ConversationContext）。
    private bool _postClearingMeasurePending;
    private bool _compactionDueAfterClearing;

    private CancellationTokenSource? _compactNowCts;

    // 压缩前最后一次实测值；压缩后的第一次 usage 到达时用来算节省了多少，用完即清。
    private long? _pendingSavingBadgeBaseline;

    // 上面这个基线是「工具结果清理」留下的（而不是压缩）。清理不进检查点栈，也不该写回栈顶检查点，
    // 角标措辞也不同；任何一次压缩提交或会话恢复都会重新 Arm/覆盖它。
    private bool _pendingSavingBadgeIsClearing;

    private sealed record CompressionCheckpoint(
        string CompressionId,
        long AppliedRevision,
        string? PreviousSummary,
        string? AppliedSummary,
        IReadOnlyList<ChatMessage> Batch,
        DateTime CreatedAt,
        CompressionTriggerMode Mode = CompressionTriggerMode.Manual,
        string SummaryAfterHash = "",
        string CompressionModelFingerprint = "",
        int PromptVersion = 1,
        long PreCompressionTokens = 0,
        long PostCompressionTokens = 0,
        long SummaryTokens = 0,
        bool UsedLocalFallback = false);

    /// <summary>子代理编排器（供 RAW 旁的 Sub-Agents 弹出小镇绑定）。</summary>
    public ISubAgentOrchestrator? Orchestrator { get; }

    /// <summary>当前会话的常驻猫头鹰；只投影运行状态，不拥有任何工具执行权限。</summary>
    public VirtualPetViewModel Pet { get; }

    /// <summary>子代理"小镇"居中弹窗是否展开。</summary>
    [ObservableProperty]
    private bool _isSubAgentPopupOpen;

    /// <summary>小镇当前猫头鹰总数（Sub-Agents 按钮右下角角标）。</summary>
    [ObservableProperty]
    private int _subAgentCount;

    /// <summary>是否有猫头鹰在镇上（角标可见性）。</summary>
    [ObservableProperty]
    private bool _hasSubAgents;

    /// <summary>是否至少一只猫头鹰在干活（Pending/Running），驱动按钮的持续涟漪特效。</summary>
    [ObservableProperty]
    private bool _hasRunningSubAgents;

    // 已挂 State 监听的猫头鹰集合；集合变更时全量对账（Reset 拿不到旧项，无法逐项退订）。
    private readonly HashSet<ISubAgentProgress> _trackedSubAgents = new();

    private void OnActiveSubAgentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var agents = Orchestrator?.ActiveAgents;
        if (agents == null) return;

        foreach (var stale in _trackedSubAgents.Where(a => !agents.Contains(a)).ToList())
        {
            stale.PropertyChanged -= OnSubAgentStatePropertyChanged;
            _trackedSubAgents.Remove(stale);
        }
        foreach (var agent in agents)
        {
            if (_trackedSubAgents.Add(agent))
            {
                agent.PropertyChanged += OnSubAgentStatePropertyChanged;
            }
        }

        RefreshSubAgentIndicators();
    }

    private void OnSubAgentStatePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SubAgentViewModel.State)) RefreshSubAgentIndicators();
    }

    private void RefreshSubAgentIndicators()
    {
        var agents = Orchestrator?.ActiveAgents;
        SubAgentCount = agents?.Count ?? 0;
        HasSubAgents = SubAgentCount > 0;
        HasRunningSubAgents = agents?.Any(a => a.State is SubAgentState.Pending or SubAgentState.Running) == true;
        Pet.SetSubAgentsRunning(HasRunningSubAgents);

        // 整批谢幕：最后一只结束（完成/出错/取消/超时）后延时 2s，
        // 先播淡出动画再统一移出小镇；期间若有新批次派入则取消。
        if (HasSubAgents && !HasRunningSubAgents)
        {
            _subAgentClearTimer ??= CreateSubAgentClearTimer();
            if (!_subAgentClearTimer.IsEnabled) _subAgentClearTimer.Start();
        }
        else
        {
            _subAgentClearTimer?.Stop();
        }
    }

    private DispatcherTimer? _subAgentClearTimer;

    private DispatcherTimer CreateSubAgentClearTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var agents = Orchestrator?.ActiveAgents;
            if (agents == null || agents.Count == 0 || HasRunningSubAgents) return;

            // Finish the non-blocking visual tail (arrival action, return flight and success)
            // before the batch curtain call. Sample even while the popup is closed, where
            // the presentation timer is deliberately stopped.
            foreach (var agent in agents.OfType<SubAgentViewModel>())
                agent.AdvanceAnimation(SubAgentViewModel.AnimationNow);
            if (agents.OfType<SubAgentViewModel>().Any(agent => agent.HasPendingOwlPresentation))
            {
                timer.Start();
                return;
            }

            // IsVanishing 是纯展示态（淡出动画），不在 ISubAgentProgress 上——
            // 本类属于展示层，认识具体呈现类型是允许的；服务层不认识才是重点。
            foreach (var agent in agents.OfType<SubAgentViewModel>())
            {
                agent.IsVanishing = true;
            }
            // 等淡出动画（0.45s）播完再真正移除。
            DispatcherTimer.RunOnce(() => Orchestrator?.ClearCompleted(), TimeSpan.FromMilliseconds(500));
        };
        return timer;
    }

    [RelayCommand]
    private void ToggleSubAgentPopup() => IsSubAgentPopupOpen = !IsSubAgentPopupOpen;

    [RelayCommand]
    private void CloseSubAgentPopup() => IsSubAgentPopupOpen = false;

    /// <summary>此会话所属应用模式（Peripatos / Ergasterion），创建后不可互转。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeripatosSession))]
    [NotifyPropertyChangedFor(nameof(ShowMountBar))]
    private AppMode _sessionMode = AppMode.Ergasterion;

    public bool IsPeripatosSession => SessionMode == AppMode.Peripatos;

    /// <summary>会话级动态挂载的目录/资源列表（漫游模式随时 0..N 追加与移除）。</summary>
    public ObservableCollection<SessionContextMount> MountedContexts { get; } = new();

    public bool HasMountedContexts => MountedContexts.Count > 0;

    public bool ShowMountBar => SessionMode == AppMode.Peripatos || MountedContexts.Count > 0;

    partial void OnSessionModeChanged(AppMode value)
    {
        _currentContext.SessionMode = value;
        RefreshContextInspectorProperties();
    }

    /// <summary>由外壳在创建/恢复会话时固定模式归属（严格不可互转）。</summary>
    public void AssignSessionMode(AppMode mode)
    {
        SessionMode = mode;
        _currentContext.SessionMode = mode;
    }

    public IReadOnlyList<string> GetMountedDirectoryPaths()
        => MountedContexts
            .Where(m => m.Kind == SessionContextMountKind.Directory && !string.IsNullOrWhiteSpace(m.TargetPathOrUri))
            .Select(m => m.TargetPathOrUri)
            .ToArray();

    [RelayCommand]
    private async Task PickAndMountFolderAsync()
    {
        var owner = GetMainWindow();
        var storageProvider = owner?.StorageProvider;
        if (storageProvider == null) return;

        var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = GetString("AppMode.MountBar.PickFolderTitle", "选择要追加到当前会话的本地目录"),
            AllowMultiple = true
        });
        MountDroppedFolders(folders);
    }

    public void MountDroppedFolders(IReadOnlyList<IStorageFolder> folders)
    {
        if (folders == null || folders.Count == 0) return;
        var mounted = 0;
        string? lastError = null;
        foreach (var folder in folders)
        {
            var localPath = folder.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath)) continue;
            if (TryMountDirectory(localPath, out var error))
            {
                mounted++;
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                lastError = error;
            }
        }

        if (mounted > 0)
        {
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Feedback.MountedFolders", "已追加 {0} 个目录到当前会话上下文。"), mounted),
                isError: false);
        }
        else if (!string.IsNullOrWhiteSpace(lastError))
        {
            ComposerCommands.ShowFeedback(lastError, isError: true);
        }
    }

    public bool TryMountDirectory(string rawPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = GetString("Composer.Error.MountPathRequired", "请指定要挂载的本地目录路径，例如：/mount ~/Documents");
            return false;
        }

        var expanded = ExpandHomePath(rawPath.Trim().Trim('"').Trim('\''));
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex)
        {
            error = string.Format(GetString("Composer.Error.MountInvalidPath", "目录路径无效：{0}"), ex.Message);
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            error = string.Format(GetString("Composer.Error.MountDirMissing", "目录不存在：{0}"), fullPath);
            return false;
        }

        var cfg = _configService?.Load();
        if (cfg != null && SensitiveLocations.From(cfg.FileSystemPolicy, _configService?.ConfigFilePath).Match(fullPath, null) is not null)
        {
            error = string.Format(GetString("Composer.Error.MountSensitiveBlocked", "出于安全策略限制，禁止挂载受保护目录：{0}"), fullPath);
            return false;
        }

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (MountedContexts.Any(m => m.Kind == SessionContextMountKind.Directory
                                     && string.Equals(m.TargetPathOrUri, fullPath, comparison)))
        {
            return true;
        }

        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var label = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(label)) label = fullPath;

        MountedContexts.Add(new SessionContextMount(
            Id: Guid.NewGuid().ToString("N"),
            Kind: SessionContextMountKind.Directory,
            Label: label,
            TargetPathOrUri: fullPath,
            MountedAtUtc: DateTimeOffset.UtcNow));

        SyncMountedContextsToContext();
        MarkPersistenceStateChanged();
        return true;
    }

    [RelayCommand]
    private void UnmountContext(SessionContextMount? mount)
    {
        if (mount == null) return;
        if (MountedContexts.Remove(mount))
        {
            SyncMountedContextsToContext();
            MarkPersistenceStateChanged();
        }
    }

    public bool TryUnmountByTarget(string? target, out int removedCount)
    {
        removedCount = 0;
        if (MountedContexts.Count == 0) return false;

        if (string.IsNullOrWhiteSpace(target)
            || string.Equals(target.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.Trim(), "*", StringComparison.Ordinal))
        {
            removedCount = MountedContexts.Count;
            MountedContexts.Clear();
            SyncMountedContextsToContext();
            MarkPersistenceStateChanged();
            return true;
        }

        var trimmed = target.Trim().Trim('"').Trim('\'');
        var expanded = ExpandHomePath(trimmed);
        string? normalized = null;
        try { normalized = Path.GetFullPath(expanded); } catch { }

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = MountedContexts.Where(m =>
            string.Equals(m.Label, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.TargetPathOrUri, trimmed, comparison)
            || (normalized != null && string.Equals(m.TargetPathOrUri, normalized, comparison)))
            .ToList();

        if (matches.Count == 0) return false;
        foreach (var item in matches)
        {
            MountedContexts.Remove(item);
            removedCount++;
        }
        SyncMountedContextsToContext();
        MarkPersistenceStateChanged();
        return true;
    }

    private void ReplaceMountedContexts(IEnumerable<SessionContextMount>? mounts)
    {
        MountedContexts.Clear();
        if (mounts != null)
        {
            foreach (var mount in mounts)
            {
                MountedContexts.Add(mount with { });
            }
        }
        SyncMountedContextsToContext();
    }

    private void SyncMountedContextsToContext()
    {
        _currentContext.MountedContexts = MountedContexts.Select(m => m with { }).ToList();
        OnPropertyChanged(nameof(HasMountedContexts));
        OnPropertyChanged(nameof(ShowMountBar));
    }

    private static string ExpandHomePath(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }
        return path;
    }

    #region Workspace

    /// <summary>此会话在会话树中所属的工作区。</summary>
    [ObservableProperty]
    private WorkspaceProfile? _currentWorkspace;

    partial void OnCurrentWorkspaceChanged(WorkspaceProfile? value)
    {
        if (_workspaceKnowledgeState != null
            && !string.Equals(_workspaceKnowledgeState.WorkspaceId, value?.Id, StringComparison.Ordinal))
        {
            _workspaceKnowledgeState = null;
            _currentContext.WorkspaceKnowledgeState = null;
        }
        _currentContext.WorkspaceId = value?.Id;
        _currentContext.WorkspaceDirectoryPath = value?.DirectoryPath;
        _currentContext.WorkspaceKnowledgeFilePath = value == null
            ? null
            : _workspaceService?.GetKnowledgeFilePath(value);
        OnPropertyChanged(nameof(ContextTokensInfo));
        InvalidateCompressionPreview();
        RefreshContextInspectorProperties();
        if (!IsSending) RefreshEffectiveContextPolicy();
        else _policyRefreshPending = true;
    }

    /// <summary>由三栏会话宿主在创建/恢复会话时设置固定工作区归属。</summary>
    public void AssignWorkspace(WorkspaceProfile? workspace) => CurrentWorkspace = workspace;

    /// <summary>
    /// 预填输入框并要求聚焦（游戏模式的"退回 = 追加一条修改要求"、委托板的建议）。不发送：发不发由人决定，
    /// 发消息仍然只走输入框这一条路径。已有草稿时接在后面另起一行，不覆盖用户写了一半的话。
    /// </summary>
    public void PrefillInput(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        InputText = string.IsNullOrWhiteSpace(InputText) ? text : InputText.TrimEnd() + "\n" + text;
        InputFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>视图据此把焦点交给输入框（光标放到末尾）。</summary>
    public event EventHandler? InputFocusRequested;

    /// <summary>
    /// 工作区被重新定位之后由外壳调用：同一个工作区对象换了目录，Id 不变，<see cref="CurrentWorkspace"/>
    /// 的变更通知不会触发，上下文里缓存的目录要在这里跟着换，下一次请求才会告诉模型新的位置。
    /// </summary>
    public void RefreshWorkspaceDirectory()
    {
        _currentContext.WorkspaceDirectoryPath = CurrentWorkspace?.DirectoryPath;
    }

    #endregion

    /// <summary>
    /// 设计器 / 单元测试用的空壳构造。生产装配走 <see cref="ChatSessionFactory"/>，
    /// 那条路径上每个依赖都是非空的。
    ///
    /// 依赖之所以保留可空，是因为测试要能只装配它这次真正关心的那几个协作者——
    /// 强行全非空只会逼出 20 多套完整依赖图，让测试更难写也更易碎。代价是
    /// 接错线不会在装配期爆炸，而是让功能"安静地不发生"；<see cref="MissingCriticalDependencies"/>
    /// 就是用来补回那个信号的：构造时把缺口记进日志，生产路径上它必须为空。
    /// </summary>
    public MainConversationViewModel() : this(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null) { }

    /// <summary>
    /// 生产装配必需、但本实例上缺失的依赖名。设计器/测试构造会有值；
    /// 经 <see cref="ChatSessionFactory"/> 装配出来的实例必须为空集。
    /// </summary>
    public IReadOnlyList<string> MissingCriticalDependencies { get; private set; } = [];

    // 缺了这些，界面还在但对应功能整块不工作：发不出消息、读不到配置、
    // 调不了工具、算不出上下文余量。它们是"接错线"与"功能没开"之间的分界。
    private void RecordMissingCriticalDependencies()
    {
        var missing = new List<string>();
        if (_chatService == null) missing.Add(nameof(IChatService));
        if (_configService == null) missing.Add(nameof(IConfigService));
        if (_promptService == null) missing.Add(nameof(IPromptService));
        if (_functionRegistry == null) missing.Add(nameof(IFunctionRegistry));
        if (_tokenService == null) missing.Add(nameof(ITokenService));
        if (_localizationService == null) missing.Add(nameof(ILocalizationService));
        MissingCriticalDependencies = missing;

        if (missing.Count > 0)
        {
            // 设计器/测试构造走到这里是正常的；生产启动日志里出现这行就是组合根接错了。
            Log.Warning(
                "MainConversationViewModel constructed without {Count} production dependency/dependencies: {Missing}. "
                + "Expected only for designer or test construction.",
                missing.Count, string.Join(", ", missing));
        }
    }

    public MainConversationViewModel(
        IChatService? chatService,
        IConfigService? configService,
        IPromptService? promptService,
        IFunctionRegistry? functionRegistry,
        ITokenService? tokenService,
        ILocalizationService? localizationService,
        IAttachmentStoreService? attachmentStoreService = null,
        ISystemAudioService? systemAudioService = null,
        IConversationArchiveService? archiveService = null,
        IImageGenerationSessionService? imageGenerationSessionService = null,
        IScreenCaptureService? screenCaptureService = null,
        ISubAgentOrchestrator? subAgentOrchestrator = null,
        IWorkspaceService? workspaceService = null,
        IConversationSessionAccessor? sessionAccessor = null,
        IUserInteractionService? userInteractionService = null,
        ConversationExecutionCoordinator? executionCoordinator = null,
        IContextPolicyProvider? contextPolicyProvider = null,
        ICompressionPlanner? compressionPlanner = null,
        ICompressionCandidateGenerator? compressionCandidateGenerator = null,
        ICompressionValidator? compressionValidator = null,
        IVirtualPetProgressionService? petProgressionService = null,
        IPetChatterService? petChatterService = null,
        ISystemNotificationService? notifications = null,
        IAppForegroundProbe? foregroundProbe = null,
        ExecutionTimelineService? executionTimelines = null,
        EmbeddedBrowserViewModel? browser = null,
        IComposerSuggestionService? composerSuggestionService = null,
        IComposerTurnResolver? composerTurnResolver = null,
        IMcpPromptHost? mcpPromptHost = null,
        AppConfigurationSession? configurationSession = null,
        ToolApprovalModePickerViewModel? approvalModePicker = null,
        IBackgroundJobService? backgroundJobService = null,
        IUserProfileService? userProfileService = null,
        IConversationReflectionService? reflectionService = null,
        IMcpToolHost? mcpToolHost = null,
        ITaskPlanService? taskPlanService = null,
        ILiveTaskStreamService? liveTaskStreams = null)
    {
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        _executionTimelines = executionTimelines;
        _browser = browser;
        _composerTurnResolver = composerTurnResolver;
        _configurationSession = configurationSession;
        _approvalModePicker = approvalModePicker;
        _backgroundJobService = backgroundJobService;
        _taskPlanService = taskPlanService;
        _liveTaskStreams = liveTaskStreams;
        if (_liveTaskStreams != null)
            _liveTaskStreams.TailUpdated += OnLiveTaskTailUpdated;
        _userProfileService = userProfileService;
        _reflectionService = reflectionService;
        _mcpToolHost = mcpToolHost;
        if (_executionTimelines != null) _executionTimelines.EnabledChanged += OnExecutionTimelineEnabledChanged;
        // 宠物是装饰件，缺了它不该拖垮会话装配——但"缺"必须是显式选择的另一条路径，
        // 而不是一堆 null 条件调用（见 CLAUDE.md「Review Rules」第 1 条）。
        Pet = petProgressionService != null && petChatterService != null
            ? new VirtualPetViewModel(petProgressionService, petChatterService, localizationService)
            : VirtualPetViewModel.CreateDetached(localizationService);
        Pet.FilesDropped += OnPetFilesDropped;
        Pet.HideRequested += OnPetHideRequested;
        Pet.CanAcceptFiles = CanAcceptAttachments;
        Orchestrator = subAgentOrchestrator;
        if (Orchestrator != null)
        {
            Orchestrator.ActiveAgents.CollectionChanged += OnActiveSubAgentsChanged;
            OnActiveSubAgentsChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
        _chatService = chatService;
        _configService = configService;
        ReasoningEffortPicker = new ReasoningEffortPickerViewModel(configService, GetString);
        ComposerCommands = new ComposerCommandViewModel(
            composerSuggestionService,
            mcpPromptHost,
            GetString,
            BuildComposerQueryContext,
            ExecuteImmediateComposerActionAsync,
            ApplyComposerTextEdit);
        ComposerCommands.ChipsChanged += OnComposerChipsChanged;
        PromptQueue = new PendingPromptQueueViewModel(
            GetString,
            onEditRequested: item => TryRecallQueuedPromptToComposer(item.Id),
            onResumeRequested: () => SchedulePromptQueueDrain(Volatile.Read(ref _conversationEpoch)),
            onSteerPromoted: _ => NotifySteerWaitingIfNeeded());
        BackgroundJobs = new BackgroundJobBarViewModel(
            _backgroundJobService,
            GetString,
            _liveTaskStreams,
            RequestOpenTerminalMonitor);
        BackgroundJobs.SetConversationId(_conversationId);
        TaskPlan = new TaskPlanBarViewModel(_taskPlanService, GetString);
        TaskPlan.SetConversationId(_conversationId);
        _promptService = promptService;
        _functionRegistry = functionRegistry;
        _tokenService = tokenService;
        if (_tokenService is INotifyPropertyChanged tokenNotify)
        {
            tokenNotify.PropertyChanged += OnTokenServicePropertyChanged;
        }
        _localizationService = localizationService;
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged += OnLanguageChanged;
        }
        _attachmentStoreService = attachmentStoreService;
        _systemAudioService = systemAudioService;
        _archiveService = archiveService;
        _imageGenerationSessionService = imageGenerationSessionService;
        _screenCaptureService = screenCaptureService;
        _workspaceService = workspaceService;
        _sessionAccessor = sessionAccessor;
        _userInteractionService = userInteractionService;
        _executionCoordinator = executionCoordinator;
        _contextPolicyProvider = contextPolicyProvider;
        _compressionPlanner = compressionPlanner;
        _compressionCandidateGenerator = compressionCandidateGenerator;
        _compressionValidator = compressionValidator;
        RecordMissingCriticalDependencies();
        if (_contextPolicyProvider != null)
            _contextPolicyProvider.EffectivePolicyChanged += OnEffectivePolicyChanged;

        // Initialize from config
        if (_configService != null)
        {
            var config = _configService.Load();
            Pet.ApplySettings(config);
            CurrentModelName = config.AiModels.MainConversation.Model;
            _requestContentIdentity = ComputeRequestContentIdentity(config);
            CurrentTheme = config.Theme;
            ThemeIcon = config.Theme == "Dark" ? "Moon" : "Sun";
        }

        RefreshEffectiveContextPolicy();

        // 监听全局主题变更（来自应用设置或其他入口），同步按钮状态
        App.ThemeChanged += OnThemeChanged;
        Messages.CollectionChanged += OnMessagesCollectionChanged;

        // 监听配置变更（如在扩展页开启/关闭语音合成）：刷新各气泡「生成语音」按钮显隐。
        if (_configService != null)
        {
            _configService.ConfigChanged += OnConfigChanged;
        }

        PendingAttachments.CollectionChanged += OnPendingAttachmentsCollectionChanged;

        RestoreDraftIfNeeded();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Pet.RefreshLocalization();
        PromptQueue.RefreshLocalizedText();
        BackgroundJobs.RefreshLocalization();
        TaskPlan.RefreshLocalization();
        RefreshToolCallSummaries();
        ReasoningEffortPicker.Refresh(_effectiveContextPolicy?.Metadata);
        OnPropertyChanged(nameof(StopButtonTooltip));
        OnPropertyChanged(nameof(SteerButtonTooltip));
        OnPropertyChanged(nameof(ContextTokensInfo));
        OnPropertyChanged(nameof(ContextUsageTooltip));
        RefreshCompressionBoundary();
        RebuildActiveSummarySections();
        RefreshContextInspectorProperties();
        if (IsContextInspectorOpen && SelectedContextInspectorTab == 3 && !IsRawContextLoading)
        {
            _ = RefreshRawContextAsync();
        }
    }

    private void OnTokenServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ITokenService.TokenInfoText)
            or nameof(ITokenService.CurrentTokens)
            or nameof(ITokenService.MaxTokens)
            or nameof(ITokenService.CompressionThresholdTokens)
            or nameof(ITokenService.LowerBoundTokens)
            or nameof(ITokenService.MeasurementKind)
            or nameof(ITokenService.HasVisibleUsage))
        {
            OnPropertyChanged(nameof(ContextUsageTooltip));
        }
    }

    partial void OnCompressionStatusMessageChanged(string value)
        => RefreshContextInspectorProperties();

    private void OnThemeChanged(string theme)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            CurrentTheme = theme;
            ThemeIcon = theme == "Dark" ? "Moon" : "Sun";
        });
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed || _isBulkLoadingMessages) return;
        _revision++;
        InvalidateCompressionPreview();
        OnPropertyChanged(nameof(ContextTokensInfo));
        UpdateBubbleButtonVisibility(e.Action == NotifyCollectionChangedAction.Add ? e.NewItems?.Cast<ChatMessage>() : null);
        RefreshContextInspectorProperties();
    }

    private void OnConfigChanged(object? sender, AppConfig config)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var nextContentIdentity = ComputeRequestContentIdentity(config);
            if (!string.Equals(_requestContentIdentity, nextContentIdentity, StringComparison.Ordinal)
                && _tokenService?.HasVisibleUsage == true)
            {
                _tokenService.MarkPending(_revision);
            }
            _requestContentIdentity = nextContentIdentity;
            Pet.ApplySettings(config);
            InvalidateCompressionPreview();
            CurrentModelName = config.AiModels.MainConversation.Model;
            // 回合进行中策略刷新会推迟，档位这一行不能跟着等：刚点的选择得马上显示出来。
            ReasoningEffortPicker.Refresh(_effectiveContextPolicy?.Metadata);
            UpdateBubbleButtonVisibility();
            OnPropertyChanged(nameof(ContextTokensInfo));
            RefreshContextInspectorProperties();
        });
    }

    private void OnExecutionTimelineEnabledChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) UpdateBubbleButtonVisibility();
        });
    }

    private void OnEffectivePolicyChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (IsSending)
            {
                _policyRefreshPending = true;
                return;
            }
            RefreshEffectiveContextPolicy();
        });
    }

    private void RefreshEffectiveContextPolicy()
    {
        if (_contextPolicyProvider == null) return;
        try
        {
            var previous = _effectiveContextPolicy;
            _effectiveContextPolicy = _contextPolicyProvider.Resolve(CurrentWorkspace?.ContextPolicyOverride);
            if (_tokenService != null && _effectiveContextPolicy != null)
            {
                if (previous != null
                    && (!string.Equals(previous.ProviderId, _effectiveContextPolicy.ProviderId, StringComparison.Ordinal)
                        || !string.Equals(previous.ExternalModelId, _effectiveContextPolicy.ExternalModelId, StringComparison.Ordinal)
                        || !string.Equals(previous.Metadata.TokenizerHint, _effectiveContextPolicy.Metadata.TokenizerHint, StringComparison.Ordinal))
                    && _tokenService.HasVisibleUsage)
                {
                    _tokenService.MarkPending(_revision);
                }
                _tokenService.MaxTokens = checked((int)Math.Min(
                    _effectiveContextPolicy.Policy.AvailableInputBudgetTokens,
                    int.MaxValue));
                _tokenService.CompressionThresholdTokens = _effectiveContextPolicy.Policy.CompressionThresholdTokens;
            }
            ReasoningEffortPicker.Refresh(_effectiveContextPolicy?.Metadata);
            OnPropertyChanged(nameof(ContextTokensInfo));
            InvalidateCompressionPreview();
            RefreshContextInspectorProperties();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Idle session effective context policy refresh failed");
        }
    }

    private string ComputeRequestContentIdentity(AppConfig config)
        => string.Join('|',
            config.EnableMcp,
            config.EnableSkills,
            config.OfficeToolsMode,
            _functionRegistry?.GetToolDefinitions().Count() ?? 0,
            _promptService?.GetPrompt(PromptType.MainPersona).GetHashCode(StringComparison.Ordinal) ?? 0);

    private void OnPendingAttachmentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(ShowBusySendButtons));
        OnPropertyChanged(nameof(CanSteerCurrentDraft));
        SendMessageCommand.NotifyCanExecuteChanged();
        QueueCurrentInputCommand.NotifyCanExecuteChanged();
        SteerCurrentInputCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSendMessage))]
    private async Task SendMessageAsync()
    {
        if (string.IsNullOrWhiteSpace(InputText)
            && PendingAttachments.Count == 0
            && !ComposerCommands.HasAnyChips)
        {
            return;
        }

        // 1) 通过统一解析管线处理内置命令、$ Skills、@ 引用与 MCP Prompt/Resource。
        if (_composerTurnResolver is null)
        {
            await SendResolvedTurnAsync(InputText, InputText, null, TurnToolPolicy.Default, Array.Empty<string>(), null);
            return;
        }

        ComposerTurnPlan plan;
        try
        {
            plan = await _composerTurnResolver.ResolveAsync(BuildComposerSubmissionRequest(InputText), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Composer turn resolution failed");
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Error.ResolveFailed", "解析输入指令或引用失败：{0}"), ex.Message),
                isError: true);
            return;
        }

        if (plan.IsLocalAction)
        {
            await ExecuteLocalComposerActionAsync(plan.LocalAction!, clearInputOnSuccess: true);
            return;
        }

        if (plan.IsError)
        {
            ComposerCommands.ShowFeedback(plan.ValidationError!, isError: true);
            return;
        }

        await SendResolvedTurnAsync(
            plan.CleanUserMessage,
            plan.DisplayUserMessage,
            plan.ActiveTurnDirective,
            plan.TurnToolPolicy,
            plan.ExplicitSkillNames ?? Array.Empty<string>(),
            plan.ActiveTurnUserAppendix);
    }

    private async Task SendResolvedTurnAsync(
        string cleanUserMessage,
        string displayUserMessage,
        string? activeTurnDirective,
        TurnToolPolicy turnToolPolicy,
        IReadOnlyList<string> explicitSkillNames,
        string? activeTurnUserAppendix,
        bool clearComposerInput = true)
    {
        // 只是给宠物台词一个"现在在聊什么"的线索；仅在模型台词开启时才会随请求发出。
        Pet.SetTopicHint(cleanUserMessage);
        List<ChatAttachment> attachments;
        if (clearComposerInput)
        {
            attachments = PendingAttachments.Select(CloneAttachmentForMessage).ToList();
            InputText = string.Empty;
            PendingAttachments.Clear();
            AttachmentStatusMessage = string.Empty;
            ComposerCommands.ClearPendingTurnState();
        }
        else
        {
            // 自动出队发送时绝不清空用户此刻正在输入框里继续起草的新草稿与芯片。
            attachments = new List<ChatAttachment>();
        }

        var previousTurnWasReadOnly = turnToolPolicy == TurnToolPolicy.Default && WasPreviousUserTurnReadOnly();
        // 新一轮用户消息发车前先清理上一轮已全部完成的绿色完成条，使下方任务看板状态增量与界面所见完全一致；
        // 已完成自动收场不算用户手动关闭，同步清零上次投递指纹避免误报「已被用户关闭」。
        if (_taskPlanService?.ClearCompletedPlan(_conversationId) == true)
        {
            _lastDeliveredTaskPlanDigest = string.Empty;
        }
        var (workspaceKnowledgeUpdated, updatedWorkspaceKnowledge) = PrepareWorkspaceKnowledgeForTurn();
        var (userProfileUpdated, updatedUserProfile) = PrepareUserProfileForTurn();
        var sessionContextDelta = PrepareSessionContextDeltaForTurn();
        var runtimeStateDelta = PrepareRuntimeStateDeltaForTurn();
        var taskPlanStateDelta = PrepareTaskPlanStateDeltaForTurn();
        var enableSkills = _configService?.Load().EnableSkills ?? true;
        var compiledAppendix = TurnWireAppendixBuilder.Build(
            activeTurnDirective: activeTurnDirective,
            previousTurnWasReadOnly: previousTurnWasReadOnly,
            explicitSkillNames: explicitSkillNames,
            enableSkills: enableSkills,
            workspaceKnowledgeUpdated: workspaceKnowledgeUpdated,
            updatedWorkspaceKnowledge: updatedWorkspaceKnowledge,
            activeTurnUserAppendix: activeTurnUserAppendix,
            userProfileUpdated: userProfileUpdated,
            updatedUserProfile: updatedUserProfile,
            sessionContextDelta: sessionContextDelta,
            runtimeStateDelta: runtimeStateDelta,
            taskPlanStateDelta: taskPlanStateDelta);

        var userMessage = new ChatMessage
        {
            Role = "user",
            Content = displayUserMessage,
            Attachments = new ObservableCollection<ChatAttachment>(attachments),
            Timestamp = DateTime.Now
        };
        Messages.Add(userMessage);

        if (!string.IsNullOrWhiteSpace(compiledAppendix))
        {
            _turnWireAppendices[userMessage.Id] = compiledAppendix;
        }
        _currentContext.TurnToolPolicy = turnToolPolicy;

        UpdateConversationContext();
        // 新用户消息只往上下文末尾追加：上一次实测值仍是这次请求的精确下界，回复期间继续显示它，
        // 直到本轮第一次 usage 到达覆盖。只有压缩/清理/撤销/回退这类改写才降为待测。

        // 先让出 UI 线程跑一次渲染，确保用户气泡立即出现，再去做后续较重的请求准备
        // （例如构建请求和读取配置），避免准备请求时挡住气泡渲染。
        await Task.Yield();

        await GetAiResponseAsync(cleanUserMessage, addToContext: false);
    }

    private bool WasPreviousUserTurnReadOnly()
    {
        for (var i = Messages.Count - 1; i >= 0; i--)
        {
            var candidate = Messages[i];
            if (candidate.IsCompressed
                || candidate.IsHidden
                || !string.Equals(candidate.Role, "user", StringComparison.Ordinal))
            {
                continue;
            }

            return _turnWireAppendices.TryGetValue(candidate.Id, out var prevAppendix)
                   && TurnWireAppendixBuilder.HasReadOnlyTurnMode(prevAppendix);
        }

        return false;
    }

    /// <summary>
    /// 固定本会话首次观测到的工作区知识基线，避免中途编辑 <c>workspace.md</c> 改写 SystemChatMessage
    /// 导致整段历史 KV 缓存击穿；后续回合若文件内容变更，改由本回合消息尾增量投递。
    /// </summary>
    private (bool Updated, string? UpdatedContent) PrepareWorkspaceKnowledgeForTurn()
    {
        var workspace = CurrentWorkspace;
        if (workspace == null || _workspaceService == null || string.IsNullOrWhiteSpace(workspace.Id))
        {
            return (false, null);
        }

        var budget = workspace.ContextPolicyOverride?.WorkspaceKnowledgeCharBudget
                     ?? _configService?.Load().WorkspaceKnowledgeCharBudget
                     ?? AppConfig.DefaultWorkspaceKnowledgeCharBudget;
        if (budget <= 0)
        {
            return (false, null);
        }

        var knowledgePath = _currentContext.WorkspaceKnowledgeFilePath
                            ?? _workspaceService.GetKnowledgeFilePath(workspace);
        var liveContent = _workspaceService.BuildWorkspaceKnowledgeContext(workspace.Id, knowledgePath, budget);
        var liveHash = TurnWireAppendixBuilder.ComputeContentHash(liveContent);

        if (_workspaceKnowledgeState == null
            || !string.Equals(_workspaceKnowledgeState.WorkspaceId, workspace.Id, StringComparison.Ordinal))
        {
            _workspaceKnowledgeState = new SessionWorkspaceKnowledgeState(workspace.Id, liveContent, liveHash);
            return (false, null);
        }

        if (string.Equals(_workspaceKnowledgeState.LastDeliveredHash, liveHash, StringComparison.Ordinal))
        {
            return (false, null);
        }

        _workspaceKnowledgeState = _workspaceKnowledgeState with { LastDeliveredHash = liveHash };
        return (true, liveContent);
    }

    private (bool Updated, string? UpdatedContent) PrepareUserProfileForTurn()
    {
        if (SessionMode != AppMode.Peripatos || _userProfileService == null)
        {
            return (false, null);
        }

        var budget = _configService?.Load().UserProfileCharBudget ?? AppConfig.DefaultUserProfileCharBudget;
        if (budget <= 0)
        {
            return (false, null);
        }

        var liveContent = _userProfileService.BuildUserProfileContext(budget);
        var liveHash = _userProfileService.ComputeContentHash(liveContent);

        if (_userProfileState == null)
        {
            _userProfileState = new SessionUserProfileState(liveContent, liveHash);
            return (false, null);
        }

        if (string.Equals(_userProfileState.LastDeliveredHash, liveHash, StringComparison.Ordinal))
        {
            return (false, null);
        }

        _userProfileState = _userProfileState with { LastDeliveredHash = liveHash };
        return (true, liveContent);
    }

    private string? PrepareSessionContextDeltaForTurn()
    {
        var currentDigest = AppModeExtensions.ComputeMountDigest(MountedContexts);
        var previousDigest = _lastDeliveredMountDigest ?? string.Empty;
        if (string.Equals(currentDigest, previousDigest, StringComparison.Ordinal))
        {
            return null;
        }

        _lastDeliveredMountDigest = currentDigest;
        return RuntimeSelfStateBuilder.BuildSessionContextMountsDelta(MountedContexts);
    }

    private string? PrepareRuntimeStateDeltaForTurn()
    {
        var config = _configService?.Load();
        if (config == null) return null;

        var connectedServers = _mcpToolHost?
            .ListTools()
            .Select(t => t.Server)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var activeJobs = _backgroundJobService?.ListJobs(_conversationId)
            .Count(j => j.State == BackgroundJobState.Running) ?? 0;

        var (payload, digest) = RuntimeSelfStateBuilder.BuildVolatileRuntimeState(
            approvalMode: config.ToolApprovalMode,
            connectedMcpServers: connectedServers,
            activeBackgroundJobs: activeJobs,
            webSearchEnabled: config.WebSearchEnabled);

        if (string.Equals(_lastDeliveredRuntimeStateDigest, digest, StringComparison.Ordinal))
        {
            return null;
        }

        _lastDeliveredRuntimeStateDigest = digest;
        return payload;
    }

    private string? PrepareTaskPlanStateDeltaForTurn()
    {
        if (_taskPlanService == null || string.IsNullOrWhiteSpace(_conversationId))
            return null;

        var snapshot = _taskPlanService.GetPlan(_conversationId);
        var digest = TaskPlanContextFormatter.ComputeDigest(snapshot);
        var previous = _lastDeliveredTaskPlanDigest ?? string.Empty;
        if (string.Equals(digest, previous, StringComparison.Ordinal))
            return null;

        var hadPrevious = !string.IsNullOrEmpty(previous);
        _lastDeliveredTaskPlanDigest = digest;
        return TaskPlanContextFormatter.FormatWireState(snapshot, hadPrevious);
    }

    private ComposerQueryContext BuildComposerQueryContext(string text, int caretIndex)
    {
        var effortOptions = ReasoningEffortPicker.Choices
            .Select(c => new ComposerEffortOption(c.Value, c.Label, c.IsSelected))
            .ToArray();
        var approvalOptions = _approvalModePicker?.Modes
            .Select(m => new ComposerApprovalOption(m.Mode, m.Mode.ToString().ToLowerInvariant(), m.Title, m.Description, m.IsSelected))
            .ToArray() ?? Array.Empty<ComposerApprovalOption>();

        return new ComposerQueryContext(
            Text: text,
            CaretIndex: caretIndex,
            WorkspaceDirectoryPath: CurrentWorkspace?.DirectoryPath,
            IsSending: IsSending,
            IsEffortAvailable: ReasoningEffortPicker.IsAvailable,
            EffortOptions: effortOptions,
            ApprovalOptions: approvalOptions,
            MountedDirectories: GetMountedDirectoryPaths());
    }

    private ComposerSubmissionRequest BuildComposerSubmissionRequest(string rawInput)
    {
        var effortOptions = ReasoningEffortPicker.Choices
            .Select(c => new ComposerEffortOption(c.Value, c.Label, c.IsSelected))
            .ToArray();
        return new ComposerSubmissionRequest(
            RawInputText: rawInput,
            ActiveModeChip: ComposerCommands.ActiveModeChip,
            PendingChips: ComposerCommands.PendingChips.ToArray(),
            HasPendingAttachments: PendingAttachments.Count > 0,
            WorkspaceId: CurrentWorkspace?.Id,
            WorkspaceDirectoryPath: CurrentWorkspace?.DirectoryPath,
            IsSending: IsSending,
            IsCompressing: IsCompressing,
            IsEffortAvailable: ReasoningEffortPicker.IsAvailable,
            EffortOptions: effortOptions,
            MountedDirectories: GetMountedDirectoryPaths());
    }

    private ComposerSubmissionRequest BuildComposerSubmissionRequest(QueuedPromptSnapshot snapshot)
    {
        var effortOptions = ReasoningEffortPicker.Choices
            .Select(c => new ComposerEffortOption(c.Value, c.Label, c.IsSelected))
            .ToArray();
        return new ComposerSubmissionRequest(
            RawInputText: snapshot.RawInputText,
            ActiveModeChip: snapshot.ActiveModeChip,
            PendingChips: snapshot.PendingChips,
            HasPendingAttachments: false,
            WorkspaceId: CurrentWorkspace?.Id,
            WorkspaceDirectoryPath: CurrentWorkspace?.DirectoryPath,
            IsSending: false,
            IsCompressing: IsCompressing,
            IsEffortAvailable: ReasoningEffortPicker.IsAvailable,
            EffortOptions: effortOptions,
            MountedDirectories: GetMountedDirectoryPaths());
    }

    private void ApplyComposerTextEdit(string newText, int newCaretIndex, bool requeryAfterApply)
    {
        InputText = newText;
        InputEditRequested?.Invoke(this, new ComposerTextEditRequestedEventArgs(newCaretIndex, requeryAfterApply));
        if (requeryAfterApply)
        {
            ComposerCommands.UpdateFromInput(newText, newCaretIndex);
        }
    }

    private void OnComposerChipsChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ShowBusySendButtons));
        OnPropertyChanged(nameof(CanSteerCurrentDraft));
        SendMessageCommand.NotifyCanExecuteChanged();
        QueueCurrentInputCommand.NotifyCanExecuteChanged();
        SteerCurrentInputCommand.NotifyCanExecuteChanged();
    }

    private Task ExecuteImmediateComposerActionAsync(ComposerLocalAction action)
        => ExecuteLocalComposerActionAsync(action, clearInputOnSuccess: false);

    private async Task ExecuteLocalComposerActionAsync(ComposerLocalAction action, bool clearInputOnSuccess)
    {
        switch (action.Kind)
        {
            case ComposerLocalActionKind.CompactNow:
                if (!CanCompactNow())
                {
                    ComposerCommands.ShowFeedback(GetString("Composer.Disabled.WhileSending", "当前忙碌中，暂无法执行压缩。"), isError: true);
                    return;
                }
                if (clearInputOnSuccess) InputText = string.Empty;
                ComposerCommands.DismissPopup();
                await CompactNowWithFocusAsync(action.Argument);
                return;

            case ComposerLocalActionKind.NewConversation:
                if (clearInputOnSuccess) InputText = string.Empty;
                ComposerCommands.ClearPendingTurnState();
                NewConversationRequested?.Invoke(this, EventArgs.Empty);
                return;

            case ComposerLocalActionKind.ForkConversation:
                if (IsSending || IsCompressing)
                {
                    ComposerCommands.ShowFeedback(GetString("Composer.Error.CannotForkWhileBusy", "发送或压缩进行中暂不可分支会话。"), isError: true);
                    return;
                }
                if (clearInputOnSuccess) InputText = string.Empty;
                ComposerCommands.DismissPopup();
                SessionForkRequested?.Invoke(this, EventArgs.Empty);
                return;

            case ComposerLocalActionKind.SwitchModel:
                if (IsSending)
                {
                    ComposerCommands.ShowFeedback(GetString("Composer.Disabled.WhileSending", "回复进行中不可切换模型。"), isError: true);
                    return;
                }
                await ExecuteSwitchModelAsync(action.Argument ?? string.Empty, action.SecondaryArgument ?? string.Empty, clearInputOnSuccess);
                return;

            case ComposerLocalActionKind.SetReasoningEffort:
                await ExecuteSetReasoningEffortAsync(action.Argument ?? string.Empty, clearInputOnSuccess);
                return;

            case ComposerLocalActionKind.SetApprovalMode:
                await ExecuteSetApprovalModeAsync(action.Argument ?? string.Empty, clearInputOnSuccess);
                return;

            case ComposerLocalActionKind.OpenInspector:
                if (clearInputOnSuccess) InputText = string.Empty;
                ComposerCommands.DismissPopup();
                if (int.TryParse(action.Argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tabIndex)
                    && tabIndex is >= 0 and <= 3)
                {
                    SelectedContextInspectorTab = tabIndex;
                }
                IsContextInspectorOpen = true;
                return;

            case ComposerLocalActionKind.MountDirectory:
                if (string.IsNullOrWhiteSpace(action.Argument))
                {
                    if (clearInputOnSuccess) InputText = string.Empty;
                    ComposerCommands.DismissPopup();
                    await PickAndMountFolderAsync();
                    return;
                }
                if (TryMountDirectory(action.Argument, out var mountError))
                {
                    if (clearInputOnSuccess) InputText = string.Empty;
                    ComposerCommands.DismissPopup();
                    ComposerCommands.ShowFeedback(
                        string.Format(GetString("Composer.Feedback.MountAdded", "已挂载目录到当前会话：{0}"), action.Argument.Trim()),
                        isError: false);
                }
                else
                {
                    ComposerCommands.ShowFeedback(mountError ?? GetString("Composer.Error.MountInvalidPath", "挂载目录失败。"), isError: true);
                }
                return;

            case ComposerLocalActionKind.UnmountDirectory:
                if (TryUnmountByTarget(action.Argument, out var removed))
                {
                    if (clearInputOnSuccess) InputText = string.Empty;
                    ComposerCommands.DismissPopup();
                    ComposerCommands.ShowFeedback(
                        string.Format(GetString("Composer.Feedback.MountRemoved", "已移除 {0} 个会话挂载上下文。"), removed),
                        isError: false);
                }
                else
                {
                    ComposerCommands.ShowFeedback(
                        GetString("Composer.Error.UnmountNotFound", "当前会话没有匹配的已挂载上下文。"),
                        isError: true);
                }
                return;
        }
    }

    private async Task ExecuteSwitchModelAsync(string providerId, string modelId, bool clearInputOnSuccess)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
            return;

        try
        {
            if (_configurationSession is not null)
            {
                var main = _configurationSession.Current.AiModels.MainConversation;
                var modelChanged = !string.Equals(main.ProviderId, providerId, StringComparison.Ordinal)
                    || !string.Equals(main.Model, modelId, StringComparison.Ordinal);
                main.ProviderId = providerId;
                main.Model = modelId;
                if (modelChanged) main.ReasoningEffort = null;
                await _configurationSession.SaveNowAsync();
            }
            else if (_configService is not null)
            {
                var config = _configService.Load();
                var main = config.AiModels.MainConversation;
                var modelChanged = !string.Equals(main.ProviderId, providerId, StringComparison.Ordinal)
                    || !string.Equals(main.Model, modelId, StringComparison.Ordinal);
                main.ProviderId = providerId;
                main.Model = modelId;
                if (modelChanged) main.ReasoningEffort = null;
                await _configService.SaveAsync(config);
            }
            else
            {
                ComposerCommands.ShowFeedback(GetString("Composer.Error.ConfigUnavailable", "配置服务不可用，无法切换模型。"), isError: true);
                return;
            }

            if (clearInputOnSuccess) InputText = string.Empty;
            ComposerCommands.DismissPopup();
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Feedback.ModelSwitched", "已切换主对话模型：{0}"), modelId),
                isError: false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Switching main model via /model failed");
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Error.ModelSwitchFailed", "切换模型失败：{0}"), ex.Message),
                isError: true);
        }
    }

    private async Task ExecuteSetReasoningEffortAsync(string effortName, bool clearInputOnSuccess)
    {
        if (!Enum.TryParse<ReasoningEffort>(effortName, ignoreCase: true, out var effort)
            || !ReasoningEffortPicker.IsAvailable
            || ReasoningEffortPicker.Choices.All(c => c.Value != effort))
        {
            ComposerCommands.ShowFeedback(GetString("Composer.Disabled.EffortUnavailable", "当前模型不支持该推理强度档位。"), isError: true);
            return;
        }

        if (clearInputOnSuccess) InputText = string.Empty;
        ComposerCommands.DismissPopup();
        await ReasoningEffortPicker.SelectCommand.ExecuteAsync(effort);
        ComposerCommands.ShowFeedback(
            string.Format(GetString("Composer.Feedback.EffortSwitched", "已切换推理强度：{0}"), ReasoningEffortPicker.Label),
            isError: false);
    }

    private async Task ExecuteSetApprovalModeAsync(string modeName, bool clearInputOnSuccess)
    {
        if (_approvalModePicker is null)
        {
            ComposerCommands.ShowFeedback(GetString("Composer.Error.ApprovalUnavailable", "审批模式选择器不可用。"), isError: true);
            return;
        }

        if (!Enum.TryParse<ToolApprovalMode>(modeName, ignoreCase: true, out var mode))
        {
            ComposerCommands.ShowFeedback(GetString("Composer.Error.ApprovalInvalid", "无效的审批模式。"), isError: true);
            return;
        }

        var option = _approvalModePicker.Modes.FirstOrDefault(m => m.Mode == mode);
        if (option is null) return;

        if (clearInputOnSuccess) InputText = string.Empty;
        ComposerCommands.DismissPopup();
        await _approvalModePicker.SelectCommand.ExecuteAsync(option);
        if (_approvalModePicker.SelectedMode.Mode == mode)
        {
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Feedback.ApprovalSwitched", "工具审批模式已切换为：{0}"), _approvalModePicker.SelectedMode.Title),
                isError: false);
        }
    }

    private bool CanSendMessage() => CanAcceptAttachments && !_isDrainingPromptQueue && HasComposerSubmittableContent;

    private bool CanEnqueuePrompt() =>
        IsSending
        && !IsCompressing
        && !IsResetting
        && PendingAttachments.Count == 0
        && HasComposerSubmittableContent;

    private bool CanStopResponse() => IsSending;

    private bool CanModifyMessages() => !IsSending && !IsCompressing;

    [RelayCommand(CanExecute = nameof(CanEnqueuePrompt))]
    private Task QueueCurrentInputAsync() => SubmitWhileSendingAsync(requestSteer: false);

    [RelayCommand(CanExecute = nameof(CanEnqueuePrompt))]
    private Task SteerCurrentInputAsync() => SubmitWhileSendingAsync(requestSteer: true);

    private async Task SubmitWhileSendingAsync(bool requestSteer)
    {
        if (!CanEnqueuePrompt()) return;

        var rawInput = InputText ?? string.Empty;
        if (ComposerTurnResolver.TryExtractLeadingSlashCommand(rawInput.Trim(), out var cmdToken, out _)
            && ComposerBuiltInCommands.FindByToken(cmdToken) is { IsTurnMode: false } builtIn)
        {
            if (!builtIn.AllowWhileSending)
            {
                ComposerCommands.ShowFeedback(
                    GetString("Composer.Disabled.WhileSending", "回复进行中不可执行该命令。"),
                    isError: true);
                return;
            }

            if (_composerTurnResolver is not null)
            {
                ComposerTurnPlan plan;
                try
                {
                    plan = await _composerTurnResolver.ResolveAsync(BuildComposerSubmissionRequest(rawInput), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Immediate composer command resolution failed while sending");
                    ComposerCommands.ShowFeedback(
                        string.Format(GetString("Composer.Error.ResolveFailed", "解析输入指令或引用失败：{0}"), ex.Message),
                        isError: true);
                    return;
                }

                if (plan.IsLocalAction)
                {
                    await ExecuteLocalComposerActionAsync(plan.LocalAction!, clearInputOnSuccess: true);
                    return;
                }

                if (plan.IsError)
                {
                    ComposerCommands.ShowFeedback(plan.ValidationError!, isError: true);
                    return;
                }
            }
        }

        var result = PromptQueue.TryEnqueue(
            rawInput,
            ComposerCommands.ActiveModeChip,
            ComposerCommands.PendingChips,
            requestSteer: requestSteer,
            hasPendingAttachments: PendingAttachments.Count > 0);

        if (!result.Accepted)
        {
            if (!string.IsNullOrWhiteSpace(result.FeedbackMessage))
            {
                ComposerCommands.ShowFeedback(result.FeedbackMessage, result.IsError);
            }
            return;
        }

        InputText = string.Empty;
        ComposerCommands.ClearPendingTurnState();

        if (result.DegradedToQueue && !string.IsNullOrWhiteSpace(result.FeedbackMessage))
        {
            ComposerCommands.ShowFeedback(result.FeedbackMessage, isError: false);
        }
        else if (result.EffectiveState == QueuedPromptState.SteerPending)
        {
            NotifySteerWaitingIfNeeded();
        }
    }

    private void NotifySteerWaitingIfNeeded()
    {
        if (IsContextMaintenanceRunning)
        {
            ComposerCommands.ShowFeedback(
                GetString("Chat.Queue.SteerWaitingCompaction", "正在整理上下文，你的引导将在整理完成后发给助手。"),
                isError: false);
            return;
        }
        if (!IsWaitingForUserInteraction) return;
        ComposerCommands.ShowFeedback(
            GetString("Chat.Queue.SteerWaitingInteraction", "已标记为立即引导，待你处理完当前确认后就会发给助手。"),
            isError: false);
    }

    /// <summary>
    /// 从待发队列撤回一条消息到输入框编辑（<paramref name="itemId"/> 为 null 时取最后一条，供空态按 ↑ 调用）。
    /// 若当前输入框已有未发送草稿/芯片/附件，则拒绝覆盖并给出温和提示。
    /// </summary>
    public bool TryRecallQueuedPromptToComposer(string? itemId = null)
    {
        if (!PromptQueue.HasItems) return false;
        if (!string.IsNullOrEmpty(InputText) || ComposerCommands.HasAnyChips || PendingAttachments.Count > 0)
        {
            ComposerCommands.ShowFeedback(
                GetString("Chat.Queue.RecallRequiresEmptyInput", "输入框里还有未发送的内容，请先清空后再撤回编辑。"),
                isError: false);
            return false;
        }

        var snapshot = PromptQueue.TryTakeForEdit(itemId);
        if (snapshot is null) return false;

        ComposerCommands.RestorePendingTurnState(snapshot.ActiveModeChip, snapshot.PendingChips);
        ApplyComposerTextEdit(snapshot.RawInputText, snapshot.RawInputText.Length, requeryAfterApply: false);
        InputFocusRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void SchedulePromptQueueDrain(int epoch)
    {
        if (_disposed || _isDrainingPromptQueue || !IsCurrentConversationEpoch(epoch) || PromptQueue.IsPaused || !PromptQueue.HasItems)
            return;

        Dispatcher.UIThread.Post(() =>
            AsyncEventGuard.Run(() => DrainNextQueuedPromptAsync(epoch), nameof(DrainNextQueuedPromptAsync)));
    }

    private async Task DrainNextQueuedPromptAsync(int epoch)
    {
        if (_isDrainingPromptQueue) return;

        _isDrainingPromptQueue = true;
        SendMessageCommand.NotifyCanExecuteChanged();
        try
        {
            while (!_disposed
                && IsCurrentConversationEpoch(epoch)
                && !IsSending
                && !IsCompressing
                && !IsResetting
                && !PromptQueue.IsPaused)
            {
                var snapshot = PromptQueue.TryDequeueNextForTurn();
                if (snapshot is null) break;

                await ExecuteQueuedPromptSnapshotAsync(snapshot, epoch);
            }
        }
        finally
        {
            _isDrainingPromptQueue = false;
            SendMessageCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task ExecuteQueuedPromptSnapshotAsync(QueuedPromptSnapshot snapshot, int epoch)
    {
        if (_composerTurnResolver is null)
        {
            await SendResolvedTurnAsync(
                snapshot.RawInputText,
                snapshot.RawInputText,
                null,
                TurnToolPolicy.Default,
                Array.Empty<string>(),
                null,
                clearComposerInput: false);
            return;
        }

        ComposerTurnPlan plan;
        try
        {
            plan = await _composerTurnResolver.ResolveAsync(BuildComposerSubmissionRequest(snapshot), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Queued prompt resolution failed");
            PromptQueue.RequeueAtHead(snapshot);
            PromptQueue.Pause(PromptQueuePauseReason.ResolutionError);
            ComposerCommands.ShowFeedback(
                string.Format(GetString("Composer.Error.ResolveFailed", "解析输入指令或引用失败：{0}"), ex.Message),
                isError: true);
            return;
        }

        if (!IsCurrentConversationEpoch(epoch) || _disposed) return;

        if (plan.IsLocalAction)
        {
            await ExecuteLocalComposerActionAsync(plan.LocalAction!, clearInputOnSuccess: false);
            return;
        }

        if (plan.IsError)
        {
            PromptQueue.RequeueAtHead(snapshot);
            PromptQueue.Pause(PromptQueuePauseReason.ResolutionError);
            ComposerCommands.ShowFeedback(plan.ValidationError!, isError: true);
            return;
        }

        await SendResolvedTurnAsync(
            plan.CleanUserMessage,
            plan.DisplayUserMessage,
            plan.ActiveTurnDirective,
            plan.TurnToolPolicy,
            plan.ExplicitSkillNames ?? Array.Empty<string>(),
            plan.ActiveTurnUserAppendix,
            clearComposerInput: false);
    }

    /// <summary>
    /// 连按两次 Esc 停止当前回复的 KeyDown 入口：
    /// 第 1 次显示 1.5 秒提示并进入预备态；窗口内第 2 次触发停止。
    /// 返回 true 表示本次按键已被消费（含长按重复忽略态）。
    /// </summary>
    public bool HandleEscapeStopKeyDown()
    {
        if (!IsSending || _disposed)
        {
            DisarmStopEscape();
            return false;
        }

        var outcome = _stopEscapeState.OnEscapeKeyDown();
        switch (outcome)
        {
            case DoubleEscapeOutcome.Armed:
                IsStopEscapeArmed = true;
                _stopEscapeTimer ??= new DispatcherTimer(
                    _stopEscapeState.Window,
                    DispatcherPriority.Background,
                    (_, _) => DisarmStopEscape());
                _stopEscapeTimer.Stop();
                _stopEscapeTimer.Start();
                return true;

            case DoubleEscapeOutcome.Confirmed:
                DisarmStopEscape();
                StopResponse();
                return true;

            default:
                // 长按首次 Esc 触发的重复 KeyDown：保持提示不误停，同时吃掉事件避免冒泡副作用。
                return IsStopEscapeArmed;
        }
    }

    public void HandleEscapeStopKeyUp() => _stopEscapeState.OnEscapeKeyUp();

    public void DisarmStopEscape()
    {
        _stopEscapeTimer?.Stop();
        _stopEscapeState.Disarm();
        if (IsStopEscapeArmed)
        {
            IsStopEscapeArmed = false;
        }
    }

    private void FinalizeTimelineInBackground(ExecutionTimelineCollector? collector, ExecutionTimelineState state, long endedAt)
    {
        if (collector is null || _executionTimelines is null) return;
        var service = _executionTimelines;
        _ = Task.Run(async () =>
        {
            try
            {
                await service.CompleteAsync(collector, state, endedAt);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Pre-steer execution timeline finalization failed; the reply is unaffected");
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanStopResponse))]
    private void StopResponse()
    {
        if (!IsSending) return;
        DisarmStopEscape();
        _logger.Information("User requested to stop the current reply");
        _responseCts?.Cancel();
        StopAllConversationBackgroundJobs(_conversationId);
    }

    private void StopAllConversationBackgroundJobs(string? conversationId)
    {
        if (_backgroundJobService == null || string.IsNullOrWhiteSpace(conversationId)) return;
        // StopConversationJobsAsync 在首个 await 之前即同步对所有作业调用 RequestStop()，
        // 这里立即发出停止信号并在后台收尾清理，不阻塞 UI 线程。
        var task = _backgroundJobService.StopConversationJobsAsync(conversationId);
        _ = task.ContinueWith(
            t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    _logger.Warning(t.Exception.GetBaseException(),
                        "Failed to stop background jobs for conversation {ConversationId}", conversationId);
                }
                BackgroundJobs.Refresh();
            },
            TaskScheduler.Default);
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        CurrentTheme = CurrentTheme == "Dark" ? "Light" : "Dark";
        ThemeIcon = CurrentTheme == "Dark" ? "Moon" : "Sun";
        App.SetTheme(CurrentTheme);
        if (_configService != null)
        {
            var config = _configService.Load();
            config.Theme = CurrentTheme;
            _ = _configService.SaveAsync(config);
        }
    }

    partial void OnIsRawContextViewChanged(bool value)
    {
        if (value)
        {
            IsContextInspectorOpen = true;
            SelectedContextInspectorTab = 3;
            IsRawContextView = false;
        }
    }

    partial void OnIsContextInspectorOpenChanged(bool value)
    {
        if (value)
        {
            RefreshContextInspectorProperties();
            if (SelectedContextInspectorTab == 2) RefreshCompressionImpact();
            if (SelectedContextInspectorTab == 3) _ = RefreshRawContextAsync();
            return;
        }
        _rawContextCts?.Cancel();
    }

    partial void OnSelectedContextInspectorTabChanged(int value)
    {
        if (!IsContextInspectorOpen) return;
        if (value == 2) RefreshCompressionImpact();
        if (value == 3) _ = RefreshRawContextAsync();
    }

    [RelayCommand]
    private void ToggleContextInspector()
        => IsContextInspectorOpen = !IsContextInspectorOpen;

    [RelayCommand]
    private void CloseContextInspector()
        => IsContextInspectorOpen = false;

    /// <summary>
    /// 压缩页的本地影响说明：会压多少条、多少字符、其中多少条是已清理的工具结果。纯本地规划，零模型调用。
    /// 页面上唯一的动作是「立即压缩」——旧的「刷新本地 Plan → 生成候选 → 应用」三步与它重复，已删除；
    /// 压完不满意，用「撤销压缩」回到原样。
    /// </summary>
    private void RefreshCompressionImpact()
    {
        if (_compressionPlanner == null || _contextPolicyProvider == null)
        {
            CompressionImpactPreview = string.Empty;
            CompressionPreviewStatus = GetString(
                "ContextInspector.Preview.Unavailable",
                "Transactional compression is unavailable.");
            return;
        }

        var main = _effectiveContextPolicy ?? _contextPolicyProvider.Resolve(CurrentWorkspace?.ContextPolicyOverride);
        var compression = _contextPolicyProvider.ResolveRole(AiModelRole.ContextCompression);
        if (main == null || compression == null)
        {
            CompressionImpactPreview = string.Empty;
            CompressionPreviewStatus = GetString(
                "ContextInspector.Preview.ModelUnavailable",
                "Compression model policy is unavailable.");
            return;
        }

        UpdateConversationContext();
        var result = _compressionPlanner.CreatePlan(new CompressionPlanRequest(
            _conversationId,
            _revision,
            ComputeCompressionContextFingerprint(),
            CompressionTriggerMode.Manual,
            _activeContextSummary,
            Messages.ToList(),
            LastMeasuredTokens(),
            main.Policy.SummaryMaxTokens,
            main.Policy,
            compression.Policy,
            FocusInstruction: CompactFocusText,
            ClearedToolResultIds: _clearedToolResultIds));
        if (result.Plan == null)
        {
            CompressionImpactPreview = string.Empty;
            CompressionPreviewStatus = FormatPlanFailure(result.Reason);
            return;
        }

        CompressionImpactPreview = string.Format(
            GetString(
                "ContextInspector.Preview.ImpactFormat",
                "Will compress {0} messages ({1:N0} characters, {2} of them already-cleared tool results) into a summary; summary limit {3:N0} tokens."),
            result.Plan.CompressMessageIds.Count,
            CompressionValidator.MeasureMaterialChars(result.Plan.Material),
            result.Plan.ClearedToolResultIds?.Count ?? 0,
            result.Plan.SummaryMaxTokens);
        CompressionPreviewStatus = string.Empty;
    }

    [RelayCommand]
    private async Task RefreshRawContextAsync()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _rawContextCts, cts)?.Cancel();
        IsRawContextLoading = true;
        RawContextStatus = string.Empty;
        RawContextEntries.Clear();

        if (_chatService == null)
        {
            RawContextStatus = GetString("Chat.Raw.ServiceUnavailable", "Chat service is unavailable.");
            IsRawContextLoading = false;
            return;
        }

        UpdateConversationContext();
        var snapshot = _currentContext.Clone();
        var revision = _revision;
        var fingerprint = ComputeCompressionContextFingerprint();
        try
        {
            var entries = await Task.Run(() => _chatService.BuildRawContext(snapshot, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!IsContextInspectorOpen
                || revision != _revision
                || !string.Equals(fingerprint, ComputeCompressionContextFingerprint(), StringComparison.Ordinal))
            {
                RawContextStatus = GetString("ContextInspector.Raw.Stale", "RAW snapshot became stale; refresh it.");
                return;
            }
            foreach (var entry in entries) RawContextEntries.Add(entry);
            RawContextSnapshotInfo = $"{DateTime.Now:g} · RequestFormat v1 · Revision {revision} · {fingerprint[..Math.Min(16, fingerprint.Length)]}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            RawContextStatus = GetString("ContextInspector.Raw.Cancelled", "RAW context build cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to build RAW context");
            RawContextStatus = string.Format(
                GetString("ContextInspector.Raw.Failed", "Failed to build RAW context: {0}"),
                ex.Message);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _rawContextCts, null, cts);
            cts.Dispose();
            IsRawContextLoading = false;
        }
    }

    [RelayCommand]
    private void CancelRawContextBuild() => _rawContextCts?.Cancel();

    [RelayCommand]
    private void CopyContextText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            _ = TopLevel.GetTopLevel(desktop.MainWindow)?.Clipboard?.SetTextAsync(text);
    }

    /// <summary>
    /// 会话内容或策略变了：压缩页正开着且没有在发送时就地重算影响说明（本地、零成本）；
    /// 否则先清空，等页面再次打开或这一轮结束时重算——流式期间逐条重算会白白序列化整段会话。
    /// </summary>
    private void InvalidateCompressionPreview()
    {
        if (IsContextInspectorOpen && SelectedContextInspectorTab == 2 && !IsSending && !IsCompressing)
            RefreshCompressionImpact();
        else
            CompressionImpactPreview = string.Empty;
    }

    private void RefreshContextInspectorProperties()
    {
        OnPropertyChanged(nameof(ContextUsageTooltip));
        OnPropertyChanged(nameof(ContextInspectorModelText));
        OnPropertyChanged(nameof(ContextInspectorMatchText));
        OnPropertyChanged(nameof(ContextInspectorPolicyText));
        OnPropertyChanged(nameof(ContextInspectorUsageText));
        OnPropertyChanged(nameof(ContextInspectorUsageDetails));
        OnPropertyChanged(nameof(ContextInspectorWorkspaceText));
        OnPropertyChanged(nameof(ContextInspectorCompressionModelText));
        OnPropertyChanged(nameof(ContextInspectorWarningsText));
        OnPropertyChanged(nameof(HasContextInspectorWarnings));
        OnPropertyChanged(nameof(CompressionSummaryDetails));
        OnPropertyChanged(nameof(ClearedToolResultsText));
        OnPropertyChanged(nameof(HasClearedToolResults));
    }

    /// <summary>
    /// 回滚到该条用户消息之前：删除该消息及其后所有内容，消息文本与附件回填输入区。
    /// 不保存被丢弃的对话，属破坏性操作，默认需确认。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanModifyMessages))]
    private async Task RewindToMessageAsync(ChatMessage? message)
    {
        if (message == null || message.Role != "user") return;

        int msgIndex = Messages.IndexOf(message);
        if (msgIndex < 0) return;

        var config = _configService?.Load();
        if (config?.SkipRewindConfirm != true)
        {
            var vm = new ConfirmDialogViewModel
            {
                Title = GetString("Chat.RewindConfirm.Title", "回滚确认"),
                Message = GetString("Chat.RewindConfirm.Message", "回滚将删除这条消息及其后的所有对话内容且不保存，消息内容将回填到输入框，是否继续？"),
                ConfirmText = GetString("Chat.RewindConfirm.Yes", "是"),
                CancelText = GetString("Chat.RewindConfirm.No", "否")
            };

            var dialog = new Views.ConfirmDialog(vm);
            var owner = GetMainWindow();
            if (owner == null) return;
            await dialog.ShowDialog(owner);

            if (vm.Result != true) return;

            if (vm.ShouldNotAskAgain && _configService != null)
            {
                var cfg = await _configService.LoadAsync();
                cfg.SkipRewindConfirm = true;
                await _configService.SaveAsync(cfg);
            }
        }

        // 回缩会移除后续（含刚生成的助手）消息：先取消后台语音生成并止播，
        // 避免语音挂到即将被删除的消息上或继续为已撤回内容播放。
        CancelPendingAudio();

        // 目标消息自身的附件回收到输入区（不删物理文件）；超出挂载上限的部分只能放弃并清理
        RestoreAttachmentsToPending(message.Attachments.ToList());
        message.Attachments.Clear();

        var removedWorkspaceKnowledgeUpdate = false;
        var removedUserProfileUpdate = false;
        var removedMountUpdate = false;
        var removedRuntimeStateUpdate = false;
        while (Messages.Count > msgIndex)
        {
            var removed = Messages[msgIndex];
            if (_turnWireAppendices.TryGetValue(removed.Id, out var removedAppendix))
            {
                if (removedAppendix.Contains(TurnWireAppendixBuilder.WorkspaceKnowledgeUpdatedOpenTag, StringComparison.Ordinal))
                    removedWorkspaceKnowledgeUpdate = true;
                if (removedAppendix.Contains(TurnWireAppendixBuilder.UserProfileUpdatedOpenTag, StringComparison.Ordinal))
                    removedUserProfileUpdate = true;
                if (removedAppendix.Contains(TurnWireAppendixBuilder.SessionContextUpdatedOpenTag, StringComparison.Ordinal))
                    removedMountUpdate = true;
                if (removedAppendix.Contains(TurnWireAppendixBuilder.RuntimeStateUpdatedOpenTag, StringComparison.Ordinal))
                    removedRuntimeStateUpdate = true;
            }
            DeleteMessageAttachments(removed);
            Messages.RemoveAt(msgIndex);
        }

        if (Messages.Count == 0)
        {
            _workspaceKnowledgeState = null;
            _userProfileState = null;
            _lastDeliveredMountDigest = null;
            _lastDeliveredRuntimeStateDigest = null;
        }
        else
        {
            if (removedWorkspaceKnowledgeUpdate && _workspaceKnowledgeState != null)
            {
                _workspaceKnowledgeState = _workspaceKnowledgeState with
                {
                    LastDeliveredHash = TurnWireAppendixBuilder.ComputeContentHash(_workspaceKnowledgeState.PinnedContent)
                };
            }
            if (removedUserProfileUpdate && _userProfileState != null)
            {
                _userProfileState = _userProfileState with
                {
                    LastDeliveredHash = TurnWireAppendixBuilder.ComputeContentHash(_userProfileState.PinnedContent)
                };
            }
            if (removedMountUpdate) _lastDeliveredMountDigest = null;
            if (removedRuntimeStateUpdate) _lastDeliveredRuntimeStateDigest = null;
        }

        InputText = message.Content;
        _taskPlanService?.ClearPlan(_conversationId);
        _lastDeliveredTaskPlanDigest = null;

        UpdateConversationContext();
        await ReconcileImageGenerationSessionAsync();
        // 回滚从请求中裁掉了后续消息，等待下一次 usage 重新测量。
        MarkContextUsagePending();
        UpdateBubbleButtonVisibility();
        _logger.Information("Conversation rolled back to before message {MessageId}", message.Id);
    }

    /// <summary>
    /// 从该条用户消息处发起分支请求：本会话不做任何原地修改，仅校验后触发
    /// <see cref="MessageForkRequested"/>。实际分支由外层会话项转发、窗口 ViewModel 执行：
    /// 先持久化父会话，再创建全新分支会话（保留 fork 点之前上下文、附件物理克隆、
    /// fork 点消息回填输入区），插入会话树并选中。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanForkFromMessage))]
    private void ForkFromMessage(ChatMessage? message)
    {
        if (message == null || !CanForkFromMessage(message)) return;
        MessageForkRequested?.Invoke(this, new MessageForkRequestedEventArgs(message));
    }

    // 消息级分支仅在「可回滚的 user 消息、非发送/压缩中」时可用。分支创建本身在
    // MainWindowViewModel 以「先持久化父会话、再建全新分支会话」的安全模式执行，
    // 本会话 ViewModel 不再承担身份切换/消息截断，避免分支覆盖父历史行。
    private bool CanForkFromMessage(ChatMessage? message) =>
        message != null
        && message.Role == "user"
        && message.CanRewind
        && !message.IsCompressed
        && !IsSending
        && !IsCompressing;

    /// <summary>
    /// 把一批附件挂回输入区待发送列表；超出上限的部分按需清理物理文件并提示。
    /// internal：新分支会话由 MainWindowViewModel 创建，需要回填 fork 点附件克隆。
    /// </summary>
    internal void RestoreAttachmentsToPending(IReadOnlyList<ChatAttachment> attachments, bool deleteOverflowFiles = false)
    {
        if (attachments.Count == 0) return;

        foreach (var attachment in attachments)
        {
            attachment.IsPlaying = false;
            PendingAttachments.Add(attachment);
        }
    }

    private async Task<List<ChatAttachment>> CloneAttachmentsForForkAsync(IReadOnlyList<ChatAttachment> attachments)
    {
        var clones = new List<ChatAttachment>(attachments.Count);
        if (_attachmentStoreService == null)
        {
            return clones;
        }

        foreach (var attachment in attachments)
        {
            var clone = await _attachmentStoreService.CloneStoredAttachmentAsync(attachment);
            clone.PreviewImage = attachment.PreviewImage;
            clones.Add(clone);
        }

        return clones;
    }

    /// <summary>
    /// fork 时把父会话的图像生成会话复制到分支的新 conversationId 下，
    /// 并把续作链路的文件指针改到分支自己的附件克隆上。
    /// </summary>
    private async Task CopyImageSessionForForkAsync(
        string parentConversationId,
        string targetConversationId,
        IReadOnlyDictionary<string, ChatAttachment> clonedById)
    {
        if (_imageGenerationSessionService == null) return;

        var parentSnapshot = await _imageGenerationSessionService.CreateSnapshotAsync(parentConversationId);
        if (parentSnapshot == null) return;

        var branchSnapshot = new ImageGenerationSessionSnapshot
        {
            ConversationId = targetConversationId,
            HistoryId = null,
            ActiveLineageId = parentSnapshot.ActiveLineageId,
            CreatedAt = parentSnapshot.CreatedAt,
            UpdatedAt = DateTime.Now,
            Turns = parentSnapshot.Turns.Select(turn => new ImageGenerationTurnRecord
            {
                Id = turn.Id,
                LineageId = turn.LineageId,
                ParentTurnId = turn.ParentTurnId,
                Prompt = turn.Prompt,
                RevisedPrompt = turn.RevisedPrompt,
                AttachmentId = turn.AttachmentId,
                FileName = turn.FileName,
                StoredPath = clonedById.TryGetValue(turn.AttachmentId, out var clone)
                    ? clone.StoredPath ?? turn.StoredPath
                    : turn.StoredPath,
                MimeType = turn.MimeType,
                ContinuityMode = turn.ContinuityMode,
                ContinuityStatus = turn.ContinuityStatus,
                Warning = turn.Warning,
                CreatedAt = turn.CreatedAt
            }).ToList()
        };

        await _imageGenerationSessionService.PersistSnapshotAsync(branchSnapshot);
    }

    [RelayCommand]
    private void CopyMessage(ChatMessage? message)
    {
        if (message != null)
        {
            if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var clipboard = TopLevel.GetTopLevel(desktop.MainWindow)?.Clipboard;
                clipboard?.SetTextAsync(message.Content ?? string.Empty);
                _logger.Debug("Copying message content to clipboard");
            }
        }
    }

    [RelayCommand]
    private async Task OpenImageAttachmentAsync(ChatAttachment? attachment)
    {
        if (attachment == null || !attachment.IsImage || string.IsNullOrWhiteSpace(attachment.StoredPath))
        {
            return;
        }

        if (_userInteractionService != null)
            await _userInteractionService.ShowImagePreviewAsync(attachment);
    }

    /// <summary>
    /// 打开 Markdown 气泡中的超链接：http/https 走系统浏览器，
    /// file:// 本地文件优先在右侧文件编辑区打开（全局对话无工作区也可）。
    /// 其他 scheme 一律忽略，防止注入。
    /// </summary>
    [RelayCommand]
    private async Task OpenMarkdownLinkAsync(LinkClickedEventArgs? args)
    {
        if (args?.HRef is { IsAbsoluteUri: true } uri) await OpenMarkdownLinkUriAsync(uri);
    }

    /// <summary>
    /// Markdown 链接统一分派，本地文件交给工作台，网页交给内置浏览器。
    /// </summary>
    [RelayCommand]
    private async Task OpenMarkdownLinkUriAsync(Uri? href)
    {
        if (href is not { IsAbsoluteUri: true } uri) return;
        if (uri.Scheme == Uri.UriSchemeFile)
        {
            await OpenLocalFileAsync(uri.LocalPath);
            return;
        }
        if (uri.Scheme is "http" or "https" && _browser is not null)
            await _browser.OpenLinkAsync(uri);
    }

    [RelayCommand]
    private void OpenMarkdownLinkInSystemBrowser(Uri? href) => _browser?.OpenLinkInSystemBrowser(href);

    /// <summary>
    /// 右键菜单：本地文件“打开方式”——系统选择可用应用打开。
    /// </summary>
    [RelayCommand]
    private async Task OpenMarkdownLinkWithAsync(Uri? href)
    {
        if (href is not { IsAbsoluteUri: true } || href.Scheme != Uri.UriSchemeFile) return;
        await OpenWithSystemPickerAsync(href.LocalPath);
    }

    /// <summary>
    /// 右键菜单：复制本地文件路径或网络链接地址。
    /// </summary>
    [RelayCommand]
    private async Task CopyMarkdownLinkAddressAsync(Uri? href)
    {
        string? text = href is { IsAbsoluteUri: true }
            ? href.Scheme == Uri.UriSchemeFile ? href.LocalPath : href.AbsoluteUri
            : null;
        if (text == null) return;

        var clipboard = GetMainWindow()?.Clipboard;
        if (clipboard != null) await clipboard.SetTextAsync(text);
    }

    /// <summary>
    /// 右键菜单：在系统文件管理器中显示本地文件。
    /// </summary>
    [RelayCommand]
    private void RevealMarkdownLink(Uri? href)
    {
        if (href is not { IsAbsoluteUri: true } || href.Scheme != Uri.UriSchemeFile) return;
        RevealInFolder(href.LocalPath);
    }

    /// <summary>
    /// 在应用内文件编辑区打开本地文件（全局对话无工作区也可打开）；文件不存在时回退系统默认应用。
    /// </summary>
    private async Task OpenLocalFileAsync(string path)
    {
        var workbench = App.Services?.GetService(typeof(WorkspaceWorkbenchViewModel)) as WorkspaceWorkbenchViewModel;
        if (workbench != null && File.Exists(path))
        {
            await workbench.OpenFileByPathAsync(path);
            return;
        }
        LaunchExternally(path);
    }

    /// <summary>
    /// 交给系统默认应用打开本地文件。
    /// </summary>
    private void LaunchExternally(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
            _logger.Information("Opened externally: {Target}", target);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to open externally: {Target}", target);
        }
    }

    /// <summary>
    /// “打开方式”：Windows 弹系统打开方式对话框；macOS 用 osascript 弹系统应用选择器后 open -a；
    /// Linux 无系统选择器，退化为默认应用打开。
    /// </summary>
    private async Task OpenWithSystemPickerAsync(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { Verb = "openas", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to show open-with picker for {Path}", path);
            }
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var script = $"choose application with prompt \"{GetString("Chat.Link.OpenWith.Prompt", "Choose an application to open this file")}\"";
                var psi = new ProcessStartInfo("osascript")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add(script);
                using var process = Process.Start(psi);
                if (process == null) return;

                var output = (await process.StandardOutput.ReadToEndAsync()).Trim().Trim('"');
                await process.WaitForExitAsync();
                if (process.ExitCode != 0 || output.Length == 0) return;
                // 输出可能是 application "TextEdit" 前缀、应用名（TextEdit）或应用路径
                // （/System/Applications/TextEdit.app），open -a 对后两者都接受。
                if (output.StartsWith("application ", StringComparison.Ordinal))
                    output = output["application ".Length..].Trim().Trim('"');
                if (output.Length == 0) return;
                var open = new ProcessStartInfo("open") { UseShellExecute = true };
                open.ArgumentList.Add("-a");
                open.ArgumentList.Add(output);
                open.ArgumentList.Add(path);
                Process.Start(open);
                _logger.Information("Opened {Path} with app {App} via macOS picker", path, output);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to run open-with picker for {Path}", path);
            }
            return;
        }

        LaunchExternally(path);
    }

    /// <summary>
    /// 在系统文件管理器中选中并显示文件。
    /// </summary>
    private void RevealInFolder(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"-R \"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{dir}\"") { UseShellExecute = true });
            _logger.Information("Revealed in folder: {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to reveal in folder: {Path}", path);
        }
    }

    /// <summary>
    /// 获取主窗口用于弹窗
    /// </summary>
    private Window? GetMainWindow()
    {
        if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }
        return null;
    }

    [RelayCommand]
    private async Task AttachFileAsync()
    {
        if (!CanAcceptAttachments) return;

        if (_attachmentStoreService == null)
        {
            AttachmentStatusMessage = GetString("Chat.Attach.ServiceUnavailable", "Attachment service is unavailable.");
            return;
        }

        var owner = GetMainWindow();
        var storageProvider = owner?.StorageProvider;
        if (storageProvider == null)
        {
            AttachmentStatusMessage = GetString("Chat.Attach.NoStorageProvider", "File picker is unavailable.");
            return;
        }

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = GetString("Chat.Attach.SelectFiles", "Select files"),
            AllowMultiple = true
        });

        await AddStorageFilesAsync(files);
    }

    [RelayCommand]
    private void RemovePendingAttachment(ChatAttachment? attachment)
    {
        if (attachment == null) return;

        if (PendingAttachments.Remove(attachment))
        {
            _attachmentStoreService?.DeleteStoredAttachment(attachment);
            ReleaseAttachmentPreviews([attachment]);
            AttachmentStatusMessage = string.Empty;
            SendMessageCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// 在后台将文档附件解析为 Markdown 文本（上传 + 轮询），并实时更新卡片状态。
    /// 解析完成前会阻止发送，确保附带的文档内容随消息一并送达 AI。
    /// </summary>

    /// <summary>宠物叼来一批文件：和拖到输入区完全等价，只是入口不同。</summary>
    private void OnPetFilesDropped(object? sender, IReadOnlyList<IStorageFile> files)
        => AsyncEventGuard.Run(() => AddStorageFilesAsync(files), nameof(OnPetFilesDropped));

    /// <summary>宠物菜单里的"先不看它"。宠物自己不碰配置，写盘由会话代劳。</summary>
    private void OnPetHideRequested(object? sender, EventArgs e)
    {
        if (_configService == null) return;
        var config = _configService.Load();
        if (!config.VirtualPetEnabled) return;
        config.VirtualPetEnabled = false;
        Pet.IsEnabled = false;
        _ = _configService.SaveAsync(config);
    }

    public async Task AddStorageFilesAsync(IEnumerable<IStorageFile> files)
    {
        if (_attachmentStoreService == null || !CanAcceptAttachments) return;

        try
        {
            var imported = await _attachmentStoreService.ImportFilesAsync(files);
            foreach (var attachment in imported)
            {
                PendingAttachments.Add(attachment);
            }
            AttachmentStatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to add attachment");
            AttachmentStatusMessage = ToAttachmentErrorMessage(ex);
        }
    }

    private bool _isCapturingScreenshot;

    // Windows 异步回退路径的后台剪贴板轮询；新一次截图启动时取消旧轮询。
    private CancellationTokenSource? _screenshotBackgroundPollCts;

    /// <summary>
    /// 调用系统原生截图工具，将返回的图片作为待发送附件。
    /// </summary>
    /// <param name="mode">
    /// "keep" = 截图时保留本窗口（可截 AthenaAgent 自身）；其余值（含 null）= 截图时隐藏本窗口（截其它内容）。
    /// </param>
    [RelayCommand]
    private async Task CaptureScreenshotAsync(string? mode)
    {
        if (_isCapturingScreenshot) return;
        if (IsSending || IsCompressing) return;

        if (_screenCaptureService == null || !_screenCaptureService.IsSupported)
        {
            AttachmentStatusMessage = GetString("Chat.Screenshot.Unsupported", "Screenshot is not supported on this platform.");
            return;
        }

        var mainWindow = GetMainWindow();
        if (mainWindow?.Clipboard is not { } clipboard)
        {
            AttachmentStatusMessage = GetString("Chat.Screenshot.Failed", "Failed to capture screenshot.");
            return;
        }

        // 默认隐藏窗口；mode == "keep" 时保留窗口，从而可以截到 AthenaAgent 自身。
        var hideWindow = !string.Equals(mode, "keep", StringComparison.OrdinalIgnoreCase);

        // 若上一次异步回退路径的后台轮询仍在运行，先取消，避免其抢走本次结果或误还原窗口。
        _screenshotBackgroundPollCts?.Cancel();
        _screenshotBackgroundPollCts = null;

        _isCapturingScreenshot = true;
        var previousState = mainWindow.WindowState;
        var minimized = false;
        var handedOffToBackground = false;

        void RestoreWindow()
        {
            if (!minimized) return;
            mainWindow.WindowState = previousState;
            mainWindow.Activate();
            minimized = false;
        }

        try
        {
            AttachmentStatusMessage = string.Empty;

            // 以"清空剪贴板 → 截图 → 读取新位图"判定结果，避免误取旧剪贴板内容。
            try { await clipboard.ClearAsync(); } catch { /* 某些平台清空可能失败，忽略 */ }

            // 隐藏模式：最小化窗口以免遮挡截图目标；保留模式：原样显示，让截图浮层覆盖在窗口之上。
            if (hideWindow)
            {
                mainWindow.WindowState = WindowState.Minimized;
                await Task.Delay(250); // 等待最小化动画完成
                minimized = true;
            }

            var capture = await _screenCaptureService.LaunchInteractiveAsync();
            if (capture.ImagePath is { } imagePath)
            {
                RestoreWindow();
                using var screenshot = await mainWindow.StorageProvider.TryGetFileFromPathAsync(imagePath);
                if (screenshot == null)
                {
                    AttachmentStatusMessage = GetString("Chat.Screenshot.Failed", "Failed to capture screenshot.");
                    return;
                }

                await AddStorageFilesAsync([screenshot]);
                return;
            }

            var launch = capture.Status;
            if (launch == ScreenCaptureLaunchResult.EndedWithoutImage)
            {
                AttachmentStatusMessage = GetString("Chat.Screenshot.NoImage", "The screenshot ended without an image.");
                return;
            }

            if (launch == ScreenCaptureLaunchResult.Failed || launch == ScreenCaptureLaunchResult.Unsupported)
            {
                AttachmentStatusMessage = GetString("Chat.Screenshot.Failed", "Failed to capture screenshot.");
                return;
            }

            if (launch == ScreenCaptureLaunchResult.Cancelled)
            {
                // 用户在截图工具中取消：立即结束、即时恢复按钮。个别工具的退出码语义
                // 不完全可靠（可能先复制再非零退出），补一次快速读取兜底。
                RestoreWindow();
                var quick = await clipboard.TryGetBitmapAsync();
                if (quick != null)
                {
                    await AddClipboardBitmapAsync(quick);
                }
                return;
            }

            if (launch == ScreenCaptureLaunchResult.CompletedBlocking)
            {
                // 截图交互已结束（mac/linux，以及 Windows 监听到覆盖层进程退出）：
                // 立即还原窗口，用短促快轮询容忍剪贴板写入延迟；成功时通常首次即命中，
                // 取消时最多 ~1.5 秒即恢复按钮。
                RestoreWindow();
                Bitmap? bitmap = null;
                for (var i = 0; i < 10 && bitmap == null; i++)
                {
                    bitmap = await clipboard.TryGetBitmapAsync();
                    if (bitmap == null)
                    {
                        await Task.Delay(150);
                    }
                }

                if (bitmap != null)
                {
                    await AddClipboardBitmapAsync(bitmap);
                }
                return;
            }

            // 异步型（Windows 未捕获到覆盖层进程的回退路径）：完成时机未知，把长轮询
            // 移入后台任务并立即归还命令，让按钮即时恢复可用；窗口保持隐藏，直到后台
            // 取回图片（或超时/被新一次截图接管）再还原。
            var cts = new CancellationTokenSource();
            _screenshotBackgroundPollCts = cts;
            handedOffToBackground = true;
            _ = PollScreenshotClipboardInBackgroundAsync(clipboard, RestoreWindow, cts);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Screenshot capture failed");
            AttachmentStatusMessage = GetString("Chat.Screenshot.Failed", "Failed to capture screenshot.");
        }
        finally
        {
            if (!handedOffToBackground)
            {
                RestoreWindow();
            }
            _isCapturingScreenshot = false;
        }
    }

    /// <summary>
    /// Windows 异步回退路径的后台剪贴板长轮询：不占用截图命令（按钮已恢复可用），
    /// 取到图片或超时后再还原窗口；若被新一次截图取消，则窗口交由新流程管理。
    /// </summary>
    private async Task PollScreenshotClipboardInBackgroundAsync(
        IClipboard clipboard, Action restoreWindow, CancellationTokenSource cts)
    {
        try
        {
            Bitmap? bitmap = null;
            for (var i = 0; i < 200 && bitmap == null; i++)
            {
                if (cts.IsCancellationRequested) return;
                bitmap = await clipboard.TryGetBitmapAsync();
                if (bitmap == null)
                {
                    await Task.Delay(300, cts.Token);
                }
            }

            restoreWindow();
            if (bitmap != null)
            {
                await AddClipboardBitmapAsync(bitmap);
            }
        }
        catch (OperationCanceledException)
        {
            // 被新一次截图接管，静默退出。
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Background polling of screenshot clipboard failed");
        }
        finally
        {
            if (ReferenceEquals(_screenshotBackgroundPollCts, cts))
            {
                _screenshotBackgroundPollCts = null;
            }
            cts.Dispose();
        }
    }

    public async Task AddClipboardBitmapAsync(Bitmap bitmap)
    {
        if (_attachmentStoreService == null || !CanAcceptAttachments) return;

        try
        {
            var attachment = await _attachmentStoreService.ImportBitmapAsync(
                bitmap,
                $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            PendingAttachments.Add(attachment);
            AttachmentStatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to paste image");
            AttachmentStatusMessage = ToAttachmentErrorMessage(ex);
        }
    }

    /// <summary>
    /// 在本会话里执行一次 cron 计划指令。
    ///
    /// 这里没有"忙则推迟"的分支：每次 cron 触发都开一个全新会话，本实例刚被创建，
    /// 结构上不可能正在发送或压缩。旧实现里那套 Busy 排队逻辑正是为"往当前会话插消息"
    /// 服务的，随该设计一并去掉。
    /// </summary>
    public async Task<TaskExecutionResult> RunScheduledInstructionAsync(string instruction, CancellationToken cancellationToken = default)
    {
        if (_chatService == null || _promptService == null)
        {
            _logger.Warning("Ignoring scheduled instruction: chat or prompt service is not initialized");
            return TaskExecutionResult.Failed("Chat service or prompt service is not available.");
        }

        if (string.IsNullOrWhiteSpace(instruction))
        {
            return TaskExecutionResult.Failed("The scheduled instruction is empty.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        _logger.Information("Running scheduled instruction in conversation {ConversationId}", _conversationId);

        var scheduledPrompt = _promptService.GetProactiveMessagePrompt(instruction, DateTime.Now);

        // 多数 LLM API 不允许消息序列以 System 结尾，因此计划指令作为一条“隐藏的用户消息”注入：
        // 上下文里有它，UI 里看不见它。
        Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = scheduledPrompt,
            IsHidden = true,
            Timestamp = DateTime.Now
        });

        UpdateConversationContext();

        // addToContext 为 false：上面已手动入列并刷新过上下文。
        return await GetAiResponseAsync(string.Empty, addToContext: false, scheduledInstruction: instruction);
    }

    /// <summary>
    /// 在本会话里执行一次由 Glaux 派发或续跑的任务指令：
    /// 与后台定时任务的隐藏注入不同，Glaux 派发的消息以可见的「Glaux」角色气泡呈现在对话流中，
    /// 随后由 Athena 执行并回复。
    /// </summary>
    public async Task<TaskExecutionResult> RunGlauxInstructionAsync(string instruction, CancellationToken cancellationToken = default)
    {
        if (_chatService == null)
        {
            _logger.Warning("Ignoring Glaux instruction: chat service is not initialized");
            return TaskExecutionResult.Failed("Chat service is not available.");
        }

        var trimmed = instruction?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return TaskExecutionResult.Failed("The Glaux instruction is empty.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        _logger.Information("Running Glaux dispatched instruction in conversation {ConversationId}", _conversationId);

        var glauxMessage = new ChatMessage
        {
            Role = "user",
            Content = trimmed,
            IsHidden = false,
            IsGlauxSender = true,
            Timestamp = DateTime.Now
        };
        Messages.Add(glauxMessage);
        RecordGlauxDispatchedMessage(glauxMessage.Id);
        UpdateConversationContext();

        // 仍通过 scheduledInstruction 走无人值守审批边界，避免后台派发在交互确认上无限挂起。
        return await GetAiResponseAsync(string.Empty, addToContext: false, scheduledInstruction: trimmed);
    }

    /// <summary>
    /// 一轮回复收尾时把不在场的用户叫回来。
    ///
    /// 定时会话在这里被排除：它有自己的完成通知，那条知道任务名和成败，
    /// 比一句「Athena 已回复」有用得多——而计划运行同样会流经这段代码，
    /// 不排除的话一次 cron 触发就会连弹两条。
    /// </summary>
    private void NotifyAssistantReplied(string content)
    {
        if (_notifications == null || IsScheduledRun) return;
        // 人就在跟前，气泡本身就是通知。
        if (_foregroundProbe?.IsForeground ?? false) return;

        var title = _localizationService?.GetString("Notification.AssistantTitle", "Athena has replied")
                    ?? "Athena has replied";

        // 不 await：通知后端要拉起子进程，回合收尾不该等它。
        // ShowAsync 自身不抛，长度也由服务统一截断。
        _ = _notifications.ShowAsync(new SystemNotificationRequest
        {
            Title = title,
            Body = content,
            Urgency = SystemNotificationUrgency.Normal,
            // 按会话取键：同一个会话在用户离开期间又回了一轮就替换掉上一条，
            // 但两个不同会话各自回完是两件事，不该互相顶掉。
            Key = "athena.reply:" + _conversationId
        });
    }

    private void BeginConversationTransition()
    {
        Interlocked.Increment(ref _conversationEpoch);
        DisarmStopEscape();
        PromptQueue.Clear();
        _responseCts?.Cancel();
        _rawContextCts?.Cancel();
        IsContextInspectorOpen = false;
        CancelPendingAudio();
        FinalizePendingAssistantMessages();
        IsSending = false;
        UpdateConversationContext();
        OnPropertyChanged(nameof(ContextTokensInfo));
        UpdateBubbleButtonVisibility();
    }

    private void ResetConversationForRestore()
    {
        ReleaseAttachmentPreviews(Messages.SelectMany(message => message.Attachments));
        DisarmStopEscape();
        PromptQueue.Clear();
        InputText = string.Empty;
        ClearPendingAttachments(deleteStoredFiles: true);
        if (_imageGenerationSessionService != null)
        {
            _imageGenerationSessionService.DeleteAsync(_conversationId).GetAwaiter().GetResult();
        }
        var previousConversationId = _conversationId;
        StopAllConversationBackgroundJobs(previousConversationId);
        _taskPlanService?.ClearPlan(previousConversationId);
        _currentContext.Reset();
        _conversationId = Guid.NewGuid().ToString("N");
        _currentContext.ConversationId = _conversationId;
        BackgroundJobs.SetConversationId(_conversationId);
        TaskPlan.SetConversationId(_conversationId);
        _currentHistoryId = null;
        _initialConversationSignature = null;
        _revision = 0;
        _forkedFromConversationId = null;
        _forkedFromHistoryId = null;
        _forkedAtMessageId = null;
        // 重置等于开一段全新对话；沿用旧的 cron 溯源会让新内容被错误地归到那次触发名下。
        _createdByCronTaskId = null;
        _cronTaskRunId = null;
        _scheduledFiredAt = null;
        _glauxMetadata = null;
        OnPropertyChanged(nameof(GlauxMetadata));
        OnPropertyChanged(nameof(IsOperatedByGlaux));

        _compressionHistory.Clear();
        _contextAnchors = new List<ContextAnchorRecord>();
        _clearedToolResultIds = new List<string>();
        _turnWireAppendices = new Dictionary<string, string>(StringComparer.Ordinal);
        _workspaceKnowledgeState = null;
        _userProfileState = null;
        _lastDeliveredMountDigest = null;
        _lastDeliveredRuntimeStateDigest = null;
        _lastDeliveredTaskPlanDigest = null;
        ReplaceMountedContexts(null);
        _currentContext.SessionMode = SessionMode;
        _autoCompactionFloorTokens = 0;
        _postCompactionMeasurePending = false;
        _postClearingMeasurePending = false;
        _compactionDueAfterClearing = false;
        _pendingSavingBadgeBaseline = null;
        _pendingSavingBadgeIsClearing = false;
        SetActiveContextSummary(null);
        SetOrphanedLegacySummary(null);
        UndoCompressionCommand.NotifyCanExecuteChanged();

        _archiveService?.DeleteDraft();
        // 新会话：清空真实用量锚点，避免沿用上一会话的过时数值。
        _tokenService?.ResetUsage();
        UpdateConversationContext();
        OnPropertyChanged(nameof(ContextTokensInfo));
        UpdateBubbleButtonVisibility();
    }

    private void FinalizePendingAssistantMessages()
    {
        foreach (var message in Messages.Where(m => m.Role == "assistant" && m.IsLoading).ToList())
        {
            var shouldRemove = !ConversationPersistenceHelper.ShouldPersistMessage(message);
            message.IsLoading = false;
            message.ToolExecutionSummary = string.Empty;

            if (shouldRemove)
            {
                DeleteMessageAttachments(message);
                Messages.Remove(message);
            }
        }
    }

    private bool IsCurrentConversationEpoch(int epoch)
    {
        return epoch == Volatile.Read(ref _conversationEpoch);
    }

    private async Task<TaskExecutionResult> GetAiResponseAsync(string input, bool addToContext = true, string? scheduledInstruction = null)
    {
        if (_chatService == null)
        {
            return TaskExecutionResult.Failed("Chat service is not available.");
        }

        var epoch = Volatile.Read(ref _conversationEpoch);
        _responseCts?.Dispose();
        var responseCts = new CancellationTokenSource();
        _responseCts = responseCts;
        var cancellationToken = responseCts.Token;
        // 与 responseCts 分开：跳过压缩只作废这一次压缩，本轮请求照常发出。
        _compressionSkipCts?.Dispose();
        var compressionSkipCts = new CancellationTokenSource();
        _compressionSkipCts = compressionSkipCts;
        // 上一轮遗留的压缩提示不该冒充本轮的结论。
        CompressionStatusMessage = string.Empty;
        var requestContext = _currentContext.Clone();
        // 瞬态只读策略仅作用于本次 requestContext，克隆后立即从持久会话上下文清除，
        // 保证无论成功、失败还是取消，都绝不会泄漏到下一回合。
        _currentContext.TurnToolPolicy = TurnToolPolicy.Default;
        requestContext.ScheduledInstruction = scheduledInstruction;
        requestContext.ConversationId = _conversationId;
        requestContext.Revision = _revision;
        var requestContentIdentityAtStart = _requestContentIdentity;
        var outcome = TaskExecutionResult.Succeeded();

        // API/供应商故障不会抛出来——错误文本是当作正文流进气泡的，流本身正常收尾。
        // 只看异常的话这一轮就是「成功」：cron 因此把一次上游故障记成 succeeded 并弹了
        // 「已完成」通知，而流水线其实停在半路。这个字段是那条被吞掉的失败信号。
        ChatTurnFailure? providerFailure = null;

        // 新一轮对话开始时自动收场上一轮已全部完成的绿色完成条；未完成的暂停看板则保留供续跑。
        _taskPlanService?.ClearCompletedPlan(_conversationId);

        IsSending = true;
        ConversationExecutionCoordinator.Lease? executionLease = null;
        IDisposable? repositoryTurn = null;
        _forceNewAssistantTextSegment = false;
        _activeTextMaterialized = false;
        var modelSettings = _configService?.Load().AiModels.MainConversation;
        // 总用时的起点就是气泡出现的那一刻——含并发排队的等待在内，那也是用户实打实在等。
        // 用单调时间戳而不是 Timestamp 相减：改系统时钟或跨 DST 能把一次回答算成负数。
        var turnStartedAt = Stopwatch.GetTimestamp();
        var assistantMsg = new ChatMessage
        {
            Role = "assistant",
            Content = string.Empty,
            Timestamp = DateTime.Now,
            ProviderId = modelSettings?.ProviderId,
            ModelId = modelSettings?.Model,
            IsLoading = true,
            IsStreaming = true
        };
        ExecutionTimelineCollector? executionTimeline = null;
        try
        {
            executionTimeline = _executionTimelines?.TryBegin(assistantMsg.Id, turnStartedAt, DateTimeOffset.UtcNow);
            if (_executionTimelines is null && _configService?.Load().ExecutionAnalysisEnabled == true)
                _logger.Warning("Execution analysis is enabled but no timeline service is wired; the reply continues without a trace");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Execution analysis could not start; the reply continues without a trace");
        }
        Messages.Add(assistantMsg);
        requestContext.Revision = _revision;

        // 推理流式状态机：非 null = 本回合正在流式接收推理文本，增量都写进这一段。
        // 新一轮推理首个增量到达时另起一段并按设置自动展开；
        // 回合结束时（onMessageAdded 到达）收起该段，下一轮推理再新起一段。
        ChatMessageSegment? activeReasoning = null;

        // 该思考段之后已经有正文落地。供应商在同一回合里交错输出「思考 → 正文 → 思考」时，
        // 后半段思考绝不能续写 activeReasoning：那个框排在正文上方，续写等于把「看完正文
        // 之后才想的事」倒插回正文前面，气泡的时间顺序当场错乱。置位后另起一段接在末尾。
        var reasoningSealedByText = false;

        try
        {
            if (_executionCoordinator != null)
            {
                var queueSpan = executionTimeline?.Begin(ExecutionTimelineLane.System,
                    ExecutionTimelineKind.ConversationQueue, "conversation_queue") ?? 0;
                IsQueued = true;
                try
                {
                    repositoryTurn = await _executionCoordinator.RepositoryActivity.EnterTurnAsync(
                        requestContext.WorkspaceDirectoryPath, cancellationToken);
                    executionLease = await _executionCoordinator.AcquireAsync(_conversationId, cancellationToken);
                }
                finally
                {
                    executionTimeline?.End(queueSpan, cancellationToken.IsCancellationRequested
                        ? ExecutionTimelineState.Cancelled : ExecutionTimelineState.Succeeded);
                    IsQueued = false;
                }
            }

            var steerHooks = new ChatTurnSteerHooks(
                HasPendingSteer: () => PromptQueue.HasPendingSteer(),
                TryDequeueSteer: () => PromptQueue.TryDequeueSteer(removeFromCollection: false),
                OnSteerInjected: steer =>
                {
                    ExecutionTimelineCollector? ApplySteerSplit()
                    {
                        if (!IsCurrentConversationEpoch(epoch) || _disposed) return null;

                        var steerNow = Stopwatch.GetTimestamp();
                        var previousBubble = assistantMsg;
                        var previousTimeline = executionTimeline;

                        activeReasoning = EndReasoningRound(activeReasoning);
                        CollapseStreamingReasoning(previousBubble);
                        CommitActiveBubbleRound(previousBubble);
                        // 本工具轮及此前每轮推理均已保存在前置隐藏 assistant(tool_calls) 消息中；
                        // 封口时清空累计副本，防止 UpdateConversationContext 重复回放一条空正文助手消息，
                        // 同时完整保留所有可见 Segments（思考、阶段正文、工具调用、生成图片）。
                        previousBubble.ReasoningContent = null;
                        previousBubble.DurationMs = (long)Stopwatch.GetElapsedTime(turnStartedAt, steerNow).TotalMilliseconds;
                        previousBubble.IsLoading = false;
                        previousBubble.IsComposingFileText = false;
                        previousBubble.IsStreaming = false;
                        previousBubble.ToolExecutionSummary = string.Empty;
                        previousBubble.ContextMaintenanceStatus = string.Empty;

                        if (string.IsNullOrWhiteSpace(previousBubble.Content)
                            && string.IsNullOrEmpty(previousBubble.ToolCallsJson)
                            && string.IsNullOrEmpty(previousBubble.ReasoningContent)
                            && !previousBubble.HasSegments
                            && previousBubble.Attachments.Count == 0
                            && string.IsNullOrWhiteSpace(previousBubble.AudioErrorMessage))
                        {
                            Messages.Remove(previousBubble);
                        }

                        FinalizeTimelineInBackground(previousTimeline, ExecutionTimelineState.Succeeded, steerNow);

                        var steerBubble = new ChatMessage
                        {
                            Id = steer.Id,
                            Role = "user",
                            Content = steer.Content,
                            Timestamp = steer.Timestamp
                        };
                        Messages.Add(steerBubble);
                        PromptQueue.RemoveConsumedSteerById(steer.Id);
                        Pet.SetTopicHint(steer.Content);

                        var nextBubble = new ChatMessage
                        {
                            Role = "assistant",
                            Content = string.Empty,
                            Timestamp = DateTime.Now,
                            ProviderId = modelSettings?.ProviderId,
                            ModelId = modelSettings?.Model,
                            IsLoading = true,
                            IsStreaming = true
                        };

                        turnStartedAt = steerNow;
                        activeReasoning = null;
                        reasoningSealedByText = false;
                        _activeTextMaterialized = false;
                        _forceNewAssistantTextSegment = false;

                        ExecutionTimelineCollector? nextTimeline = null;
                        try
                        {
                            nextTimeline = _executionTimelines?.TryBegin(nextBubble.Id, steerNow, DateTimeOffset.UtcNow);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(ex, "Post-steer execution analysis could not start; the reply continues without a trace");
                        }

                        assistantMsg = nextBubble;
                        executionTimeline = nextTimeline;
                        Messages.Add(nextBubble);
                        UpdateConversationContext();
                        MarkPersistenceStateChanged();
                        // 必须在 MarkPersistenceStateChanged() 递增 _revision 之后同步回 requestContext，
                        // 防止下一轮触发 Layer-2 自动压缩时因修订号差 1 被判 Stale。
                        requestContext.Revision = _revision;
                        return nextTimeline;
                    }

                    return Dispatcher.UIThread.CheckAccess()
                        ? ApplySteerSplit()
                        : Dispatcher.UIThread.Invoke(ApplySteerSplit);
                });

            await foreach (var contentDelta in _chatService.StreamMessageAsync(
                input,
                requestContext,
                cancellationToken: cancellationToken,
                onMessageAdded: msg =>
                {
                    if (!IsCurrentConversationEpoch(epoch))
                    {
                        return;
                    }

                    if (msg.Role == "assistant" && !string.IsNullOrEmpty(msg.ToolCallsJson))
                    {
                        // 真实的工具调用回合保存在隐藏消息里，并插入到活动气泡之前，
                        // 保证最终回复气泡始终在 Messages 末尾、排在 tool_call/tool 之后。
                        msg.IsHidden = true;
                        InsertBeforeActiveBubble(assistantMsg, msg);

                        // 把本轮的阶段性正文固化为可见段并清空 Content（去重），保留所有可见段
                        CommitActiveBubbleRound(assistantMsg);

                        // 本回合推理结束：收起该思考段（下一轮推理开始时另起一段）。
                        activeReasoning = EndReasoningRound(activeReasoning);

                        // 为本轮的每个工具调用追加一行「执行中」。
                        // 先补工具行、再关闭 loading：切换过程中气泡始终有可见内容承接，避免空气泡塌缩。
                        assistantMsg.ToolExecutionSummary = string.Empty;
                        AddToolCallEntries(assistantMsg, msg.ToolCallsJson);
                        assistantMsg.IsComposingFileText = false;
                        assistantMsg.IsLoading = false;
                    }
                    else if (msg.Role == "assistant" && !string.IsNullOrEmpty(msg.ReasoningContent))
                    {
                        if (activeReasoning != null)
                        {
                            // 推理增量已在 onReasoningDelta 实时流入该段，此处只做回合收尾。
                            activeReasoning = EndReasoningRound(activeReasoning);
                        }
                        else
                        {
                            // 非流式到达（供应商只在回合末尾给整段推理）：补一段，保持收起。
                            // 跨工具轮累计：每个回合的思考都值得保留（工具执行前的推理往往最有信息量）。
                            AppendReasoningSegment(assistantMsg, msg.ReasoningContent, expanded: false);
                            assistantMsg.ReasoningContent = string.IsNullOrEmpty(assistantMsg.ReasoningContent)
                                ? msg.ReasoningContent
                                : assistantMsg.ReasoningContent + ReasoningRoundSeparator + msg.ReasoningContent;
                        }
                    }
                    else if (msg.Role == "assistant" && msg.Attachments.Count > 0)
                    {
                        var attachments = msg.Attachments
                            .Select(CloneAttachmentForMessage)
                            .ToList();

                        foreach (var attachment in attachments)
                        {
                            assistantMsg.Attachments.Add(attachment);
                        }

                        assistantMsg.NotifyAttachmentsChanged();

                        var generatedImageAttachments = attachments
                            .Where(attachment => attachment.IsImage)
                            .ToList();

                        if (generatedImageAttachments.Count > 0)
                        {
                            EnsureSegmentLayout(assistantMsg);

                            foreach (var attachment in generatedImageAttachments)
                            {
                                assistantMsg.Segments.Add(new ChatMessageSegment
                                {
                                    Kind = ChatMessageSegmentKind.GeneratedImage,
                                    AttachmentId = attachment.Id,
                                    Attachment = attachment
                                });
                            }

                            assistantMsg.NotifySegmentsChanged();
                        }

                        if (!string.IsNullOrWhiteSpace(msg.OutputAudioReferenceId))
                        {
                            assistantMsg.OutputAudioReferenceId = msg.OutputAudioReferenceId;
                        }

                        if (!string.IsNullOrWhiteSpace(msg.AudioErrorMessage))
                        {
                            assistantMsg.AudioErrorMessage = msg.AudioErrorMessage;
                        }

                        assistantMsg.IsLoading = false;

                        var audioAttachment = attachments.FirstOrDefault(attachment => attachment.IsAudio);
                        if (audioAttachment != null)
                        {
                            TryAutoPlayAssistantAudio(audioAttachment, assistantMsg);
                        }
                    }
                    else if (msg.Role == "assistant" && (!string.IsNullOrWhiteSpace(msg.AudioErrorMessage) || !string.IsNullOrWhiteSpace(msg.OutputAudioReferenceId)))
                    {
                        assistantMsg.OutputAudioReferenceId = msg.OutputAudioReferenceId;
                        assistantMsg.AudioErrorMessage = msg.AudioErrorMessage;
                        assistantMsg.IsLoading = false;
                    }
                    else if (msg.Role == "tool")
                    {
                        InsertBeforeActiveBubble(assistantMsg, msg);

                        // 把工具结果回填到对应卡片（按 ToolCallId 匹配），并标记成功/失败
                        var toolSucceeded = CompleteToolCallEntry(assistantMsg, msg.ToolCallId, msg.ToolName, msg.Content);
                        var nextRunningTool = assistantMsg.Segments
                            .Where(segment => segment.IsToolCallGroup)
                            .SelectMany(segment => segment.ToolCalls)
                            .FirstOrDefault(tool => tool.IsRunning)?.Name;
                        Pet.FinishTool(toolSucceeded != false, nextRunningTool);
                        _turnToolCallCount++;

                        // 工具执行完毕，等待大模型下一步指示——保留思考动画
                        assistantMsg.ToolExecutionSummary = string.Empty;
                        assistantMsg.IsComposingFileText = false;
                        assistantMsg.IsLoading = true;
                        // 工具结果同样只是追加：保留本轮刚测到的 usage，下一轮 API 回报时再覆盖。
                        UpdateConversationContext();
                    }
                    else if (msg.Role == "user" && msg.IsHidden)
                    {
                        // 空闲被动唤醒（如 <background_job_completed>）前若活动气泡已流出阶段性正文，
                        // 先把该段正文固化为隐藏 assistant 消息置于通知之前，使持久消息序列与回合内线序逐字节一致。
                        if (!string.IsNullOrWhiteSpace(assistantMsg.Content))
                        {
                            var preWakeupAssistant = new ChatMessage
                            {
                                Role = "assistant",
                                Content = assistantMsg.Content,
                                IsHidden = true,
                                Timestamp = msg.Timestamp
                            };
                            InsertBeforeActiveBubble(assistantMsg, preWakeupAssistant);
                            CommitActiveBubbleRound(assistantMsg);
                            activeReasoning = EndReasoningRound(activeReasoning);
                        }

                        InsertBeforeActiveBubble(assistantMsg, msg);
                        UpdateConversationContext();
                    }
                    requestContext.Revision = _revision;
                },
                onUsageReported: usage =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsCurrentConversationEpoch(epoch) || _tokenService == null) return;
                        var currentRole = _configService?.Load().AiModels.MainConversation;
                        if (_tokenService.TryApplyUsage(
                                usage,
                                currentRole?.ProviderId,
                                currentRole?.Model,
                                _revision))
                        {
                            if (_pendingSavingBadgeBaseline is { } before)
                            {
                                var clearing = _pendingSavingBadgeIsClearing;
                                _pendingSavingBadgeBaseline = null;
                                _pendingSavingBadgeIsClearing = false;
                                var saved = before - _tokenService.CurrentTokens;
                                // 把这次实测的压缩后用量写回检查点并落盘：4 秒的角标会消失，
                                // 但「上次压缩省了多少」是一个持久事实，检查器应当一直显示得出来。
                                // 清理没有检查点：栈顶是更早的压缩，写回去就把别人的数字改了。
                                if (!clearing)
                                    RecordMeasuredPostCompressionTokens(_tokenService.CurrentTokens, before);
                                ShowCompressionSavingBadge(saved, clearing);
                            }
                            OnPropertyChanged(nameof(ContextTokensInfo));
                            RefreshContextInspectorProperties();
                        }
                        else
                        {
                            _logger.Warning(
                                "UsageObserved/Rejected RequestId={RequestId} Provider={ProviderId} Model={Model}",
                                usage.RequestId, usage.ProviderId, usage.ModelId);
                        }
                    });
                },
                onToolCallArgumentsStreaming: functionName =>
                {
                    if (!IsCurrentConversationEpoch(epoch))
                    {
                        return;
                    }

                    // 工具调用参数已经开始输出，说明当前推理阶段已结束：
                    // 立即先收起（未手动切换时）再关流式态，避免在 onMessageAdded 到来前先解除 MaxHeight 全展开再折叠。
                    if (activeReasoning != null)
                    {
                        FinishReasoningStreaming(activeReasoning);
                    }

                    if (functionName != "write_system_file" && functionName != "modify_system_file") return;

                    assistantMsg.IsComposingFileText = true;
                    assistantMsg.IsLoading = true;
                },
                onReasoningDelta: delta =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;

                    if (activeReasoning == null || reasoningSealedByText)
                    {
                        // 新一段思考开始：在已到达的正文/工具段之后另起一个思考段，
                        // 之后的增量都追加进这一段；给模型回放的累计文本另加隔断。
                        // 上一段（若有）就地收尾：同一时刻只留一个展开着的思考框。
                        activeReasoning = EndReasoningRound(activeReasoning);
                        if (!string.IsNullOrEmpty(assistantMsg.ReasoningContent))
                        {
                            assistantMsg.ReasoningContent += ReasoningRoundSeparator;
                        }

                        activeReasoning = AppendReasoningSegment(
                            assistantMsg,
                            string.Empty,
                            expanded: _configService?.Load().AutoExpandReasoning ?? true,
                            appending: true);
                        reasoningSealedByText = false;
                    }

                    // 每个推理增量都会重新点亮灯泡；若供应商交错输出正文与推理，也能正确恢复动画。
                    activeReasoning.IsAppending = true;
                    activeReasoning.Text += delta;
                    assistantMsg.ReasoningContent += delta;
                },
                addToContext: addToContext,
                onCompressionTransition: (transition, token) =>
                    CommitAutomaticCompressionAsync(
                        transition,
                        epoch,
                        requestContentIdentityAtStart,
                        token),
                onContextWarning: warning =>
                {
                    if (IsCurrentConversationEpoch(epoch)) CompressionStatusMessage = warning;
                },
                onCompressionProgress: progress =>
                {
                    executionTimeline?.ObserveCompression(progress);
                    ApplyCompressionProgress(progress, assistantMsg, epoch);
                },
                skipCompressionToken: compressionSkipCts.Token,
                onAnchorObserved: anchor =>
                {
                    if (IsCurrentConversationEpoch(epoch)) OnContextAnchorObserved(anchor);
                },
                onProviderError: failure =>
                {
                    if (IsCurrentConversationEpoch(epoch)) providerFailure = failure;
                },
                onToolResultsCleared: ids =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;

                    // 旧工具结果在请求里被换成占位说明。集合只增不减，存档原文不动，所以不需要事务和撤销栈，
                    // 记下 ID、标记需要持久化就够了；用量显示降为近似态，等下一轮 Usage 重锚。
                    _clearedToolResultIds = ToolResultClearing.Merge(_clearedToolResultIds, ids);
                    _currentContext.ClearedToolResultIds = _clearedToolResultIds;
                    // 清理是静默的：不给提示，用户只会看到用量凭空掉下来。基线必须在 MarkContextUsagePending
                    // 之前取，之后显示的数字就不再是上一次实测了；差值等下一次 usage 到达时算，同压缩角标。
                    // 同一轮里随后若又提交了全量压缩，Committed 会以更早的基线覆盖这里。
                    ArmCompressionSavingBadge(LastMeasuredTokens(), clearing: true);
                    MarkContextUsagePending();
                    RefreshContextInspectorProperties();
                    MarkPersistenceStateChanged();
                    requestContext.Revision = _revision;
                },
                onPtcProgress: progress =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsCurrentConversationEpoch(epoch)) PtcProgressProjection.Apply(assistantMsg, progress);
                    });
                },
                executionTimeline: executionTimeline,
                steerHooks: steerHooks,
                onBackgroundJobWaitChanged: isWaiting =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;
                    BackgroundJobs.SetWaitingForWakeup(isWaiting);
                },
                onProviderRetry: notice =>
                {
                    if (!IsCurrentConversationEpoch(epoch)) return;

                    // 上一次尝试的思考就地封口：重试写出来的是另一段推理，混进同一个框里
                    // 会读成一段自相矛盾的独白，而中断这件事就此消失不见。
                    activeReasoning = EndReasoningRound(activeReasoning);
                    if (!string.IsNullOrEmpty(assistantMsg.ReasoningContent))
                    {
                        assistantMsg.ReasoningContent += ReasoningRoundSeparator;
                    }

                    // 借工具状态行说话：它就在气泡里，正文一到就会被既有逻辑清掉。
                    assistantMsg.IsLoading = true;
                    assistantMsg.ToolExecutionSummary = string.Format(
                        GetString("Chat.Retry.Pending", "The provider interrupted this reply; retrying ({0}/{1})…"),
                        notice.Attempt,
                        notice.MaxAttempts);
                }))
            {
                if (!IsCurrentConversationEpoch(epoch))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(contentDelta))
                {
                    // 正文开始追加，说明本段推理已结束：立即先收起（未手动切换时）再关流式态，
                    // 保留 activeReasoning 引用直到回合收尾，避免 onMessageAdded 重复补建思考段。
                    if (activeReasoning != null)
                    {
                        FinishReasoningStreaming(activeReasoning);
                        // 正文已经排在这段思考之后，这段就此封口：再来的推理增量另起一段。
                        reasoningSealedByText = true;
                    }

                    // 先写入正文、再关闭 loading：切换过程中气泡始终有可见内容承接，避免空气泡塌缩。
                    assistantMsg.ToolExecutionSummary = string.Empty; // 开始输出正式回复，隐藏工具调用状态
                    assistantMsg.IsComposingFileText = false;
                    assistantMsg.Content += contentDelta;
                    AppendAssistantMarkdownSegment(assistantMsg, contentDelta);
                    assistantMsg.IsLoading = false; // 收到文字后停止 loading 动画
                }
            }

            if (!IsCurrentConversationEpoch(epoch))
            {
                return TaskExecutionResult.Interrupted("Conversation context changed.");
            }

            // OpenAIChatService 在用户点击停止时会吞掉 OperationCanceledException 并正常结束枚举，
            // 这里显式把取消态翻成 Interrupted，确保宠物反馈、时间线与队列暂停语义一致。
            if (cancellationToken.IsCancellationRequested)
            {
                outcome = TaskExecutionResult.Interrupted("Response was interrupted.");
            }
            // 流是正常收尾的，但这一轮什么也没做成。不在这里翻面，cron 就会把一次
            // 供应商故障记成 succeeded——错误原文同时进运行记录，省得回头翻日志。
            else if (providerFailure != null)
            {
                outcome = TaskExecutionResult.Failed(providerFailure.Message);
            }

            UpdateConversationContext();

            // 队列中还有待自动连发的下一条消息时，不在中间回合重复闪图标或弹系统通知。
            var willAutoDrainNext = !cancellationToken.IsCancellationRequested
                && providerFailure == null
                && outcome.Outcome == TaskExecutionOutcome.Succeeded
                && PromptQueue.HasItems
                && !PromptQueue.IsPaused;

            // 回复结束触发图标闪烁
            if (!willAutoDrainNext && string.IsNullOrEmpty(assistantMsg.ToolCallsJson) && !string.IsNullOrEmpty(assistantMsg.Content))
            {
                App.StartTrayFlashing();
                NotifyAssistantReplied(assistantMsg.Content);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (IsCurrentConversationEpoch(epoch))
            {
                _logger.Information("Current reply stopped");
            }
            outcome = TaskExecutionResult.Interrupted("Response was interrupted.");
        }
        catch (Exception ex)
        {
            if (!IsCurrentConversationEpoch(epoch))
            {
                return TaskExecutionResult.Interrupted("Conversation context changed.");
            }

            _logger.Error(ex, "Get AI response failed");
            assistantMsg.IsLoading = false;
            assistantMsg.IsComposingFileText = false;
            assistantMsg.ToolExecutionSummary = string.Empty;
            assistantMsg.Content = ToChatErrorMessage(ex);
            outcome = TaskExecutionResult.Failed(ex.Message);
        }
        finally
        {
            var turnEndedAt = Stopwatch.GetTimestamp();
            executionLease?.Dispose();
            repositoryTurn?.Dispose();
            if (ReferenceEquals(_responseCts, responseCts))
            {
                _responseCts = null;
            }

            responseCts.Dispose();
            if (ReferenceEquals(_compressionSkipCts, compressionSkipCts))
            {
                _compressionSkipCts = null;
            }

            compressionSkipCts.Dispose();
            // 本轮已经结束，压缩与被动等待都不可能还在跑：无论会话是否被切走都必须复位，
            // 否则「跳过压缩」或「等待后台任务」提示会永久亮在那里。
            IsContextMaintenanceRunning = false;
            BackgroundJobs.SetWaitingForWakeup(false);
            _taskPlanService?.MarkTurnEnded(requestContext.ConversationId);

            var shouldScheduleQueueDrain = false;
            if (IsCurrentConversationEpoch(epoch))
            {
                DisarmStopEscape();
                // 总用时在这里盖章而不是在成功分支里：成功、用户按停止、供应商报错都从这个 finally 过，
                // 而「刚才等了多久」恰恰是被停止和报错的那两轮最想知道的事。
                assistantMsg.DurationMs = (long)Stopwatch.GetElapsedTime(turnStartedAt, turnEndedAt).TotalMilliseconds;

                // 回复生命周期结束：先落内容态，最后统一撤下 loading/streaming 生命线，气泡去留由下方清理判定。
                assistantMsg.IsLoading = false;
                assistantMsg.IsComposingFileText = false;
                assistantMsg.IsStreaming = false;
                assistantMsg.ToolExecutionSummary = string.Empty;
                assistantMsg.ContextMaintenanceStatus = string.Empty;

                // 输出结束（成功/停止/报错均经此）：收起仍展开着的思考段，尊重用户手动操作
                CollapseStreamingReasoning(assistantMsg);

                // 自动压缩可能在这一轮里提交过：把防抖门槛从请求上下文读回，下一轮才带得上。
                _autoCompactionFloorTokens = requestContext.AutoCompactionFloorTokens;
                _postCompactionMeasurePending = requestContext.PostCompactionMeasurePending;
                _postClearingMeasurePending = requestContext.PostClearingMeasurePending;
                _compactionDueAfterClearing = requestContext.CompactionDueAfterClearing;

                // Cleanup the empty main assistant message if it didn't generate any text and didn't call tools directly
                if (string.IsNullOrWhiteSpace(assistantMsg.Content)
                    && string.IsNullOrEmpty(assistantMsg.ToolCallsJson)
                    && string.IsNullOrEmpty(assistantMsg.ReasoningContent)
                    && !assistantMsg.HasSegments)
                {
                    if (assistantMsg.Attachments.Count == 0 && string.IsNullOrWhiteSpace(assistantMsg.AudioErrorMessage))
                    {
                        Messages.Remove(assistantMsg);
                    }
                }

                UpdateConversationContext();
                await ReconcileImageGenerationSessionAsync();
                IsSending = false;
                Pet.CompleteResponse(
                    outcome.Outcome == TaskExecutionOutcome.Succeeded,
                    outcome.Outcome == TaskExecutionOutcome.Interrupted,
                    _turnToolCallCount);
                if (_policyRefreshPending)
                {
                    _policyRefreshPending = false;
                    RefreshEffectiveContextPolicy();
                }
                OnPropertyChanged(nameof(ContextTokensInfo));
                UpdateBubbleButtonVisibility();
                MarkPersistenceStateChanged();

                // 文本回复已结束、发送态已解除：语音在后台异步生成，不阻塞任何交互。
                // 仅对成功产出正文、非报错/中断的终态气泡生成语音。
                if (outcome.Outcome == TaskExecutionOutcome.Succeeded
                    && !string.IsNullOrWhiteSpace(assistantMsg.Content)
                    && string.IsNullOrEmpty(assistantMsg.ToolCallsJson)
                    && Messages.Contains(assistantMsg))
                {
                    _ = RunAudioGenerationAsync(assistantMsg, epoch, forcePlay: false);
                }

                // 干净完成一轮交互后通知异步对话反思服务（后台防抖并检查轮次阈值，绝不阻塞当前回复）。
                if (outcome.Outcome == TaskExecutionOutcome.Succeeded
                    && providerFailure == null
                    && !cancellationToken.IsCancellationRequested)
                {
                    _reflectionService?.NotifyConversationTurnCompleted(_currentHistoryId ?? _conversationId, _revision);
                }

                // 中断或失败时暂停队列并保留所有待发项；仅在干净成功且未暂停时自动调度下一条。
                if (cancellationToken.IsCancellationRequested || outcome.Outcome == TaskExecutionOutcome.Interrupted)
                {
                    if (PromptQueue.HasItems)
                    {
                        PromptQueue.Pause(PromptQueuePauseReason.Interrupted);
                    }
                }
                else if (providerFailure != null || outcome.Outcome == TaskExecutionOutcome.Failed)
                {
                    if (PromptQueue.HasItems)
                    {
                        PromptQueue.Pause(PromptQueuePauseReason.Failed);
                    }
                }
                else if (PromptQueue.HasItems && !PromptQueue.IsPaused)
                {
                    shouldScheduleQueueDrain = true;
                }
            }
            if (executionTimeline != null && _executionTimelines != null)
            {
                // Optional analysis must never change the reply's outcome. The snapshot is
                // persisted asynchronously after UI state is released and errors stay visible.
                try
                {
                    var state = cancellationToken.IsCancellationRequested || outcome.Outcome == TaskExecutionOutcome.Interrupted || !IsCurrentConversationEpoch(epoch)
                        ? ExecutionTimelineState.Cancelled
                        : outcome.Outcome == TaskExecutionOutcome.Failed || providerFailure != null
                            ? ExecutionTimelineState.Failed : ExecutionTimelineState.Succeeded;
                    await _executionTimelines.CompleteAsync(executionTimeline, state, turnEndedAt);
                }
                catch (Exception ex) { _logger.Warning(ex, "Execution timeline finalization failed; the reply is unaffected"); }
            }

            if (shouldScheduleQueueDrain && !_disposed && IsCurrentConversationEpoch(epoch))
            {
                SchedulePromptQueueDrain(epoch);
            }
        }

        return outcome;
    }

    /// <summary>
    /// 设置当前会话的压缩摘要（唯一真源），并同步到 TokenService 的展示镜像。
    /// </summary>
    private void SetActiveContextSummary(string? summary)
    {
        _activeContextSummary = string.IsNullOrEmpty(summary) ? null : summary;
        if (_tokenService != null)
        {
            _tokenService.CompressionPreview = _activeContextSummary ?? string.Empty;
        }
        RebuildActiveSummarySections();
        OnPropertyChanged(nameof(ActiveContextSummary));
        OnPropertyChanged(nameof(HasActiveContextSummary));
        OnPropertyChanged(nameof(CompressionSummaryDetails));
        RefreshContextInspectorProperties();
    }

    private void SetOrphanedLegacySummary(string? summary)
    {
        _orphanedLegacySummary = string.IsNullOrWhiteSpace(summary) ? null : summary;
        OnPropertyChanged(nameof(OrphanedLegacySummary));
        OnPropertyChanged(nameof(HasOrphanedLegacySummary));
        RefreshContextInspectorProperties();
    }

    private void MarkPersistenceStateChanged()
    {
        _revision++;
        PersistenceStateChanged?.Invoke(this, new PersistenceStateChangedEventArgs(touchUpdatedAt: true));
    }

    /// <summary>
    /// 标记仅元数据变更（如后台静默生成标题、手动重命名、置顶、Glaux/定时标记等）：
    /// 递增修订号并触发落库，但不刷新会话列表右侧的更新时间。
    /// </summary>
    public void MarkPersistenceMetadataChanged()
    {
        _revision++;
        PersistenceStateChanged?.Invoke(this, new PersistenceStateChangedEventArgs(touchUpdatedAt: false));
    }

    /// <summary>
    /// 把内存 revision 对齐到存储层实际写入的那个值。
    ///
    /// 一轮流式回复期间正文是就地追加的（<c>assistantMsg.Content += contentDelta</c>），
    /// 没有集合变化，<c>_revision</c> 因此原地不动，而 payload 一直在变。普通保存
    /// 通道遇到「同 revision、不同 payload」时会顺延一个 revision 写入，内存必须跟上，
    /// 否则下一次强制保存仍会带着同一个陈旧 revision 撞上去。
    ///
    /// 只前进不后退：落后的通知（乱序回来的旧保存）不得把 revision 拉回去，那会让压缩
    /// 协议的 BaseRevision 校验失去意义。
    /// </summary>
    public void SyncPersistedRevision(long committedRevision)
    {
        if (committedRevision > _revision) _revision = committedRevision;
    }

    public void AttachCompressionCommitter(IConversationCompressionCommitter committer)
    {
        _compressionCommitter = committer;
    }

    public ConversationPersistenceSnapshot CapturePersistenceSnapshot(
        string historyId,
        string title,
        DateTime updatedAt,
        bool isPinned,
        string? workspaceId)
    {
        var messages = Messages
            .Where(ConversationPersistenceHelper.ShouldPersistMessage)
            .Select(ConversationPersistenceHelper.CloneMessage)
            .ToList();
        return new ConversationPersistenceSnapshot
        {
            ConversationId = _conversationId,
            HistoryId = historyId,
            Revision = _revision,
            Title = title,
            CreatedAt = messages.FirstOrDefault()?.Timestamp ?? updatedAt,
            UpdatedAt = updatedAt,
            ContextSummary = _activeContextSummary,
            OrphanedLegacySummary = _orphanedLegacySummary,
            CompressionHistory = CaptureCompressionHistory(),
            Anchors = CaptureAnchors(),
            ClearedToolResultIds = CaptureClearedToolResultIds(),
            TurnWireAppendices = TurnWireAppendixBuilder.CaptureForPersistence(_turnWireAppendices),
            WorkspaceKnowledgeState = _workspaceKnowledgeState,
            SessionMode = SessionMode,
            MountedContexts = MountedContexts.Count == 0 ? null : MountedContexts.Select(m => m with { }).ToList(),
            UserProfileState = _userProfileState,
            LastDeliveredMountDigest = _lastDeliveredMountDigest,
            LastDeliveredRuntimeStateDigest = _lastDeliveredRuntimeStateDigest,
            Usage = _tokenService?.CaptureRecord(),
            AutoCompactionFloorTokens = _autoCompactionFloorTokens,
            PostCompactionMeasurePending = _postCompactionMeasurePending,
            PostClearingMeasurePending = _postClearingMeasurePending,
            CompactionDueAfterClearing = _compactionDueAfterClearing,
            ForkedFromConversationId = _forkedFromConversationId,
            ForkedFromHistoryId = _forkedFromHistoryId,
            ForkedAtMessageId = _forkedAtMessageId,
            CreatedByCronTaskId = _createdByCronTaskId,
            CronTaskRunId = _cronTaskRunId,
            ScheduledFiredAt = _scheduledFiredAt,
            GlauxMetadata = CaptureGlauxMetadata(messages.Select(message => message.Id)),
            Messages = messages,
            WorkspaceId = workspaceId,
            Draft = InputText,
            IsPinned = isPinned,
            RuntimeStatus = IsSending ? "interrupted" : "idle"
        };
    }

    /// <summary>
    /// 为分支会话捕获一份快照（**不做 fork 相关的身份/消息变更**，仅按既定模式
    /// <see cref="FinalizePendingAssistantMessages"/> 冻结未定型助手消息）：
    /// <paramref name="forkPointMessage"/> 为空时全量复制，否则只保留 fork 点之前的消息
    /// （fork 点消息回填为 Draft，其附件克隆作为待发送附件返回）。所有保留附件均物理克隆，
    /// 图像生成会话复制到 <paramref name="forkConversationId"/> 下。
    /// 父会话必须先由调用方持久化。
    /// </summary>
    public async Task<(ConversationPersistenceSnapshot Snapshot, IReadOnlyList<ChatAttachment> PendingAttachmentClones)>
        CaptureForkSnapshotAsync(
            string forkHistoryId,
            string forkConversationId,
            string? forkedFromHistoryId,
            string title,
            DateTime updatedAt,
            bool isPinned,
            string? workspaceId,
            ChatMessage? forkPointMessage = null)
    {
        FinalizePendingAssistantMessages();

        IEnumerable<ChatMessage> keptSource = Messages;
        if (forkPointMessage != null)
        {
            int forkIndex = Messages.IndexOf(forkPointMessage);
            if (forkIndex < 0)
            {
                throw new ArgumentException("fork 点消息不在当前会话中", nameof(forkPointMessage));
            }

            keptSource = Messages.Take(forkIndex);
        }

        var keptClones = new List<ChatMessage>();
        var clonedById = new Dictionary<string, ChatAttachment>(StringComparer.Ordinal);
        foreach (var original in keptSource)
        {
            if (!ConversationPersistenceHelper.ShouldPersistMessage(original))
            {
                continue;
            }

            var clone = ConversationPersistenceHelper.CloneMessage(original);
            if (_attachmentStoreService != null)
            {
                for (int i = 0; i < clone.Attachments.Count; i++)
                {
                    var physical = await _attachmentStoreService.CloneStoredAttachmentAsync(original.Attachments[i]);
                    physical.PreviewImage = original.Attachments[i].PreviewImage;
                    clone.Attachments[i] = physical;
                    clonedById[physical.Id] = physical;
                }
            }

            clone.ResolveSegmentAttachments();
            keptClones.Add(clone);
        }

        var pendingClones = forkPointMessage == null
            ? new List<ChatAttachment>()
            : await CloneAttachmentsForForkAsync(forkPointMessage.Attachments.ToList());

        await CopyImageSessionForForkAsync(_conversationId, forkConversationId, clonedById);

        var snapshot = new ConversationPersistenceSnapshot
        {
            ConversationId = forkConversationId,
            HistoryId = forkHistoryId,
            Revision = 0,
            Title = title,
            // "父标题 · 分支" 是显式命名；重启后也不许静默标题生成改写。
            TitleIsUserDefined = true,
            CreatedAt = keptClones.FirstOrDefault()?.Timestamp ?? updatedAt,
            UpdatedAt = updatedAt,
            ContextSummary = _activeContextSummary,
            OrphanedLegacySummary = _orphanedLegacySummary,
            CompressionHistory = CaptureCompressionHistory(),
            Anchors = CaptureAnchors(),
            ClearedToolResultIds = CaptureClearedToolResultIds(keptClones.Select(message => message.Id)),
            TurnWireAppendices = TurnWireAppendixBuilder.CaptureForPersistence(_turnWireAppendices, keptClones.Select(message => message.Id)),
            WorkspaceKnowledgeState = _workspaceKnowledgeState,
            SessionMode = SessionMode,
            MountedContexts = MountedContexts.Count == 0 ? null : MountedContexts.Select(m => m with { }).ToList(),
            UserProfileState = _userProfileState,
            LastDeliveredMountDigest = _lastDeliveredMountDigest,
            LastDeliveredRuntimeStateDigest = _lastDeliveredRuntimeStateDigest,
            ForkedFromConversationId = _conversationId,
            ForkedFromHistoryId = forkedFromHistoryId,
            ForkedAtMessageId = forkPointMessage?.Id,
            GlauxMetadata = CaptureGlauxMetadata(keptClones.Select(message => message.Id)),
            Messages = keptClones,
            WorkspaceId = workspaceId,
            Draft = forkPointMessage?.Content ?? string.Empty,
            IsPinned = isPinned,
            RuntimeStatus = "idle"
        };

        return (snapshot, pendingClones);
    }

    /// <summary>快照锚点账本。裁剪已由 <see cref="UpdateConversationContext"/> 统一负责。</summary>
    private List<ContextAnchorRecord> CaptureAnchors() => new(_contextAnchors);

    /// <summary>快照已清理集合；从未清理过则为 null（落盘时整个字段省掉）。可选的 ID 范围用于分叉只带走保留下来的消息。</summary>
    private List<string>? CaptureClearedToolResultIds(IEnumerable<string>? liveMessageIds = null)
    {
        var ids = liveMessageIds == null
            ? _clearedToolResultIds
            : ToolResultClearing.Prune(_clearedToolResultIds, liveMessageIds);
        return ids.Count == 0 ? null : new List<string>(ids);
    }

    /// <summary>收下一次新测量。前缀内容是否仍匹配由 ContextAnchorLedger 在使用时用摘要校验。</summary>
    private void OnContextAnchorObserved(ContextAnchorRecord anchor)
    {
        _contextAnchors = ContextAnchorLedger.Append(_contextAnchors, anchor);
        _currentContext.Anchors = _contextAnchors;
    }

    private List<CompressionCheckpointRecord> CaptureCompressionHistory()
    {
        return _compressionHistory
            .Reverse()
            .Select(checkpoint => new CompressionCheckpointRecord
            {
                CompressionId = checkpoint.CompressionId,
                AppliedRevision = checkpoint.AppliedRevision,
                MessageIds = checkpoint.Batch.Select(message => message.Id).ToList(),
                SummaryBefore = checkpoint.PreviousSummary,
                SummaryAfter = checkpoint.AppliedSummary,
                SummaryAfterHash = checkpoint.SummaryAfterHash,
                Mode = checkpoint.Mode,
                CompressionModelFingerprint = checkpoint.CompressionModelFingerprint,
                PromptVersion = checkpoint.PromptVersion,
                PreCompressionTokens = checkpoint.PreCompressionTokens,
                PostCompressionTokens = checkpoint.PostCompressionTokens,
                SummaryTokens = checkpoint.SummaryTokens,
                UsedLocalFallback = checkpoint.UsedLocalFallback,
                CreatedAt = checkpoint.CreatedAt
            })
            .ToList();
    }

    private void UpdateConversationContext()
    {
        _currentContext.Clear();
        _currentContext.ConversationId = _conversationId;
        _currentContext.Revision = _revision;
        _currentContext.Anchors = _contextAnchors;

        // 赋予当前的压缩摘要（如果有）——读会话级真源，而非 UI 单例
        _currentContext.SetSummary(string.IsNullOrEmpty(_activeContextSummary) ? null : _activeContextSummary);

        foreach (var msg in Messages)
        {
            // 已被压缩归档的消息不再进入发送给大模型的 context.messages 列表
            if (msg.IsCompressed)
            {
                if (msg.Role == "user" && !msg.IsHidden)
                    _currentContext.RecordApprovalUserRequest(msg.Content);
                continue;
            }

            if (msg.Role == "user")
            {
                _currentContext.AddUserMessage(msg.Content, msg.Timestamp, msg.Attachments, msg.Id, isUserAuthored: !msg.IsHidden);
            }
            else if (msg.Role == "assistant")
            {
                // 仅添加有内容的助手消息
                if (!string.IsNullOrEmpty(msg.Content)
                    || !string.IsNullOrEmpty(msg.ToolCallsJson)
                    || !string.IsNullOrEmpty(msg.ReasoningContent)
                    || msg.Attachments.Count > 0
                    || !string.IsNullOrEmpty(msg.OutputAudioReferenceId))
                {
                    _currentContext.AddAssistantMessage(
                        msg.Content,
                        msg.ToolCallsJson,
                        msg.ReasoningContent,
                        msg.Attachments,
                        msg.OutputAudioReferenceId,
                        msg.Id);
                }
            }
            else if (msg.Role == "tool")
            {
                _currentContext.AddToolMessage(msg.Content, msg.ToolCallId, msg.Id);
            }
        }

        // 回溯、分支、压缩提交都会裁掉消息：长于当前上下文的测量已无意义。前缀内容是否仍逐条
        // 一致由 ContextAnchorLedger 取用时以摘要校验，这里只做廉价的长度裁剪。所有重建上下文
        // 的路径都汇聚到这里，因此不必在每个调用点各自裁一遍。
        _contextAnchors = ContextAnchorLedger.TrimTo(_contextAnchors, _currentContext.Messages.Count);
        _currentContext.Anchors = _contextAnchors;
        // 同理裁剪已清理集合：回退/分叉截掉的、全量压缩吃掉的消息都不在 context.Messages 里了。
        _clearedToolResultIds = ToolResultClearing.Prune(_clearedToolResultIds, _currentContext.Messages.Select(message => message.Id));
        _currentContext.ClearedToolResultIds = _clearedToolResultIds;
        // 请求侧附录按全量 Messages 裁剪（保留已压缩消息条目以支持压缩撤销无损恢复；回退删除的消息立即清理）。
        _turnWireAppendices = TurnWireAppendixBuilder.Prune(_turnWireAppendices, Messages.Select(message => message.Id));
        _currentContext.TurnWireAppendices = new Dictionary<string, string>(_turnWireAppendices, StringComparer.Ordinal);
        _currentContext.WorkspaceKnowledgeState = _workspaceKnowledgeState;
        _currentContext.SessionMode = SessionMode;
        _currentContext.MountedContexts = MountedContexts.Select(m => m with { }).ToList();
        _currentContext.UserProfileState = _userProfileState;
        _currentContext.LastDeliveredMountDigest = _lastDeliveredMountDigest;
        _currentContext.LastDeliveredRuntimeStateDigest = _lastDeliveredRuntimeStateDigest;
        _currentContext.AutoCompactionFloorTokens = _autoCompactionFloorTokens;
        _currentContext.PostCompactionMeasurePending = _postCompactionMeasurePending;
        _currentContext.PostClearingMeasurePending = _postClearingMeasurePending;
        _currentContext.CompactionDueAfterClearing = _compactionDueAfterClearing;
    }

    /// <summary>
    /// 为右侧「侧边询问」采集当前主对话的只读协议安全快照（必须在 UI 线程调用）。
    /// 不修改 <see cref="_currentContext"/>，不触碰持久化修订号，也不影响正在运行的主对话。
    /// </summary>
    internal SideChatBaseSnapshot CaptureSideChatSnapshot()
    {
        var projectedMessages = BuildSideChatMessageProjection();
        var source = new SideChatSnapshotSource(
            ConversationId: _conversationId,
            Revision: _revision,
            Summary: string.IsNullOrEmpty(_activeContextSummary) ? null : _activeContextSummary,
            WorkspaceId: _currentContext.WorkspaceId,
            WorkspaceDirectoryPath: _currentContext.WorkspaceDirectoryPath,
            WorkspaceKnowledgeFilePath: _currentContext.WorkspaceKnowledgeFilePath,
            WorkspaceKnowledgeState: _workspaceKnowledgeState,
            ScheduledInstruction: _currentContext.ScheduledInstruction,
            ClearedToolResultIds: _clearedToolResultIds,
            TurnWireAppendices: _turnWireAppendices,
            Messages: projectedMessages);
        return SideChatSnapshotBuilder.BuildProtocolSafeSnapshot(source);
    }

    /// <summary>计算当前主对话已闭合边界进度指纹，供侧边询问检测是否需要提示“主对话已更新”。</summary>
    internal (long Revision, int CompletedCount, string? LastCompletedId) GetSideChatProgressFingerprint()
        => SideChatSnapshotBuilder.ComputeProgressFingerprint(_revision, BuildSideChatMessageProjection());

    /// <summary>将侧边询问的结论插入主对话输入框（不自动发送，保留用户既有草稿）。</summary>
    internal void InsertTextFromSideChat(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var trimmed = text.Trim();
        InputText = string.IsNullOrWhiteSpace(InputText)
            ? trimmed
            : InputText.TrimEnd() + "\n\n" + trimmed;
    }

    private List<SideChatSnapshotMessage> BuildSideChatMessageProjection()
    {
        var list = new List<SideChatSnapshotMessage>(Messages.Count);
        foreach (var msg in Messages)
        {
            list.Add(new SideChatSnapshotMessage(
                Id: msg.Id,
                Role: msg.Role,
                Content: msg.Content,
                Timestamp: msg.Timestamp,
                ToolCallsJson: msg.ToolCallsJson,
                ReasoningContent: msg.ReasoningContent,
                ToolCallId: msg.ToolCallId,
                OutputAudioReferenceId: msg.OutputAudioReferenceId,
                Attachments: msg.Attachments,
                IsHidden: msg.IsHidden,
                IsCompressed: msg.IsCompressed,
                IsInFlight: msg.IsStreaming || msg.IsLoading));
        }
        return list;
    }

    private async Task ReconcileImageGenerationSessionAsync()
    {
        if (_imageGenerationSessionService == null)
        {
            return;
        }

        var survivingAttachmentIds = Messages
            .SelectMany(msg => msg.Attachments)
            .Where(attachment => attachment.IsImage)
            .Select(attachment => attachment.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        await _imageGenerationSessionService.ReconcileAsync(_conversationId, survivingAttachmentIds);
    }

    /// <summary>恢复归档中的用量记录，模型指纹不匹配时由 TokenService 置为待测。</summary>
    private void RestoreUsage(ConversationUsageRecord? record)
    {
        var role = _configService?.Load().AiModels.MainConversation;
        _tokenService?.RestoreRecord(
            record,
            _revision,
            role == null ? null : Athena.UI.Services.TokenService.FormatModelFingerprint(role.ProviderId, role.Model));
    }

    /// <summary>请求前缀改写后等待下一次 usage，可保留供应商实测摘要的 token 下界。</summary>
    private void MarkContextUsagePending(long lowerBoundTokens = 0)
    {
        _tokenService?.MarkPending(_revision);
        if (_tokenService != null && lowerBoundTokens > 0)
        {
            _tokenService.LowerBoundTokens = lowerBoundTokens;
        }
        OnPropertyChanged(nameof(ContextTokensInfo));
    }

    private void UpdateBubbleButtonVisibility(IEnumerable<ChatMessage>? changed = null)
    {
        // 语音功能开关回填到每条消息，驱动「生成语音」按钮显隐。
        // 放在早退之前：发送/压缩中也应保持该状态正确。
        var config = _configService?.Load();
        var canRewind = !IsSending && !IsCompressing;
        foreach (var msg in changed ?? Messages)
        {
            msg.CanRewind = canRewind && !msg.IsCompressed && msg.IsUser;
            msg.AudioFeatureEnabled = config?.ChatAudioEnabled == true;
            msg.ExecutionAnalysisEnabled = config?.ExecutionAnalysisEnabled == true;
        }
        if (!canRewind || Messages.Count == 0) return;

        // CanRewind 是逐消息状态，变化时需手动刷新命令可用性（IsSending/IsCompressing
        // 已通过 NotifyCanExecuteChangedFor 自动刷新）。
        ForkFromMessageCommand.NotifyCanExecuteChanged();
    }

    public async Task RefreshSettingsAsync()
    {
        if (_configService != null)
        {
            _ = await _configService.LoadAsync();
            RefreshEffectiveContextPolicy();
            OnPropertyChanged(nameof(ContextTokensInfo));
        }
    }

    /// <summary>
    /// 立即把全部未压缩的历史压成一份摘要（手动入口，不看阈值）。<paramref name="focus"/> 是用户填的「本次侧重」，
    /// 作为附加指示交给压缩模型；成败都写进 <see cref="CompressionStatusMessage"/>。
    /// </summary>
    public async Task InternalCompressContextAsync(string? focus = null, CancellationToken cancellationToken = default)
    {
        if (_configService == null) return;
        // 取消语义不能取决于「这份材料恰好可不可压」：规划期可能直接返回「没有可压缩的历史」，
        // 若不在入口先检查，一个已取消的令牌会静默走完并正常返回。
        cancellationToken.ThrowIfCancellationRequested();

        IsCompressing = true;
        CompressionStatusMessage = string.Empty;
        try
        {
            if (_compressionPlanner == null
                || _compressionCandidateGenerator == null
                || _compressionValidator == null)
            {
                CompressionStatusMessage = GetString("ContextInspector.Preview.Unavailable", "Transactional compression is unavailable.");
                return;
            }
            if (_compressionCommitter == null)
            {
                CompressionStatusMessage = GetString("Audio.StorageUnavailable", "Storage unavailable; the operation was not applied.");
                return;
            }
            var main = _effectiveContextPolicy ?? _contextPolicyProvider?.Resolve(CurrentWorkspace?.ContextPolicyOverride);
            var compression = _contextPolicyProvider?.ResolveRole(AiModelRole.ContextCompression);
            if (main == null || compression == null)
            {
                CompressionStatusMessage = GetString("ContextInspector.Preview.ModelUnavailable", "Compression model policy is unavailable.");
                return;
            }

            UpdateConversationContext();
            var fingerprint = ComputeCompressionContextFingerprint();
            var preMeasured = LastMeasuredTokens();
            var planResult = _compressionPlanner.CreatePlan(new CompressionPlanRequest(
                _conversationId,
                _revision,
                fingerprint,
                CompressionTriggerMode.Manual,
                _activeContextSummary,
                Messages.ToList(),
                preMeasured,
                main.Policy.SummaryMaxTokens,
                main.Policy,
                compression.Policy,
                FocusInstruction: focus,
                ClearedToolResultIds: _clearedToolResultIds));
            if (planResult.Plan == null)
            {
                CompressionStatusMessage = FormatPlanFailure(planResult.Reason);
                return;
            }

            // 生成器在线程池上回报进度；状态行属于 UI，要回到 UI 线程再写。
            var generated = await _compressionCandidateGenerator.GenerateAsync(
                planResult.Plan,
                cancellationToken,
                progress => Dispatcher.UIThread.Post(() => ApplyManualCompressionProgress(progress)));
            if (generated.Candidate == null)
            {
                CompressionStatusMessage = FormatCompressionFailure(
                    "ContextInspector.Preview.Failed", "Candidate generation failed: {0}", generated.Error);
                return;
            }
            var validation = _compressionValidator.Validate(planResult.Plan, generated.Candidate, cancellationToken);
            if (!validation.IsValid)
            {
                CompressionStatusMessage = FormatCompressionFailure(
                    "ContextInspector.Preview.Rejected", "The candidate failed validation: {0}", validation.Error);
                return;
            }

            var transition = new CompressionTransition(
                planResult.Plan.PlanId,
                generated.Candidate.CandidateId,
                _conversationId,
                planResult.Plan.BaseRevision,
                planResult.Plan.BaseContextFingerprint,
                planResult.Plan.TriggerMode,
                planResult.Plan.CompressMessageIds,
                planResult.Plan.ExistingSummary,
                generated.Candidate.Summary,
                generated.Candidate.CompressionModelFingerprint,
                generated.Candidate.PromptVersion,
                planResult.Plan.PreCompressionTokens,
                0,
                generated.Candidate.UsedLocalFallback,
                generated.Candidate.SummaryTokens);
            var committed = await _compressionCommitter.CommitCompressionAsync(transition, cancellationToken);
            if (!committed.IsCommitted)
            {
                CompressionStatusMessage = FormatCompressionFailure(
                    "ContextInspector.Preview.ApplyFailed",
                    "Apply failed and the conversation is unchanged: {0}",
                    committed.Error);
                return;
            }
            CompressionStatusMessage = string.Empty;
            ArmCompressionSavingBadge(transition.PreCompressionTokens);
            _logger.Information("Transactional context compression committed: Revision={Revision}, Messages={Count}",
                committed.Revision, transition.MessageIds.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        finally
        {
            IsCompressing = false;
        }
    }

    /// <summary>检查器里「本次侧重」的输入框。只在手动压缩时作为附加指示交给压缩模型，不落盘。</summary>
    [ObservableProperty]
    private string _compactFocusText = string.Empty;

    /// <summary>手动压缩正在进行（可取消）。</summary>
    public bool IsCompactionRunning => IsCompressing && _compactNowCts != null;

    /// <summary>
    /// 检查器「立即压缩」：不看阈值，把全部未压缩的历史压成一份摘要。运行中可取消（<see cref="CancelCompactionCommand"/>），
    /// 取消时对话原样不动；结果与失败原因写进 <see cref="CompressionStatusMessage"/>。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCompactNow))]
    private Task CompactNowAsync() => CompactNowWithFocusAsync(CompactFocusText);

    private async Task CompactNowWithFocusAsync(string? focusText)
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _compactNowCts, cts)?.Cancel();
        ManualCompressionProgressMessage = GetString("Chat.Context.CompressingDefault", "Condensing context…");
        OnPropertyChanged(nameof(IsCompactionRunning));
        OnPropertyChanged(nameof(ShowComposerCompactionProgress));
        OnPropertyChanged(nameof(ShowComposerCompressionWarning));
        try
        {
            await InternalCompressContextAsync(focusText ?? string.Empty, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            CompressionStatusMessage = GetString(
                "ContextInspector.Preview.Cancelled",
                "Candidate generation cancelled; conversation unchanged.");
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _compactNowCts, null, cts);
            cts.Dispose();
            ManualCompressionProgressMessage = string.Empty;
            OnPropertyChanged(nameof(IsCompactionRunning));
            OnPropertyChanged(nameof(ShowComposerCompactionProgress));
            OnPropertyChanged(nameof(ShowComposerCompressionWarning));
            RefreshContextInspectorProperties();
            InvalidateCompressionPreview();
        }
    }

    private bool CanCompactNow() => !IsSending && !IsCompressing && !IsResetting;

    [RelayCommand]
    private void CancelCompaction() => _compactNowCts?.Cancel();

    private void ApplyManualCompressionProgress(CompressionProgress progress)
    {
        if (!IsCompressing) return;
        switch (progress.Phase)
        {
            case CompressionProgressPhase.Mapping:
                ManualCompressionProgressMessage = string.Format(
                    GetString("Chat.Context.Compressing", "Condensing context · part {0}/{1}"),
                    progress.Index,
                    progress.Total);
                break;
            case CompressionProgressPhase.Reducing:
                ManualCompressionProgressMessage = string.Format(
                    GetString("Chat.Context.Reducing", "Merging summaries · layer {0}"),
                    progress.Depth);
                break;
        }
    }

    /// <summary>
    /// 规划失败的说法。「没有可压缩的历史」与「对话较短暂无需压缩」单独成句——它们不是故障，
    /// 避免在短对话里白耗模型费用后再弹技术报错。
    /// </summary>
    private string FormatPlanFailure(string reason)
    {
        if (string.Equals(reason, CompressionPlanner.NoHistoryReason, StringComparison.Ordinal))
            return GetString("ContextInspector.Preview.NothingToCompress", "There is no history to compress.");
        if (string.Equals(reason, CompressionPlanner.HistoryTooShortReason, StringComparison.Ordinal))
            return GetString("ContextInspector.Preview.TooShort", "This conversation is still short and does not need compression yet.");
        return FormatCompressionFailure(
            "ContextInspector.Preview.PlanUnavailable", "No compression plan could be built: {0}", reason);
    }

    /// <summary>概览页：已被清理的旧工具结果有几条、请求里因此少了多少字符；没有清理过则为空。</summary>
    public string ClearedToolResultsText
    {
        get
        {
            var summary = ToolResultClearing.Summarize(_currentContext.Messages, _clearedToolResultIds);
            return summary.Count == 0
                ? string.Empty
                : string.Format(
                    GetString(
                        "ContextInspector.Overview.ClearedToolResults",
                        "{0} old tool results cleared (≈{1:N0} characters saved)"),
                    summary.Count,
                    summary.SavedChars);
        }
    }

    public bool HasClearedToolResults => !string.IsNullOrEmpty(ClearedToolResultsText);

    public (ConversationPersistenceSnapshot? Snapshot, string Error) PrepareCompressionCommitSnapshot(
        CompressionTransition transition,
        string historyId,
        string title,
        DateTime updatedAt,
        bool isPinned,
        string? workspaceId)
    {
        if (transition.ConversationId != _conversationId
            || transition.BaseRevision != _revision
            || !string.Equals(transition.BaseContextFingerprint, ComputeCompressionContextFingerprint(), StringComparison.Ordinal)
            || !string.Equals(transition.SummaryBefore, _activeContextSummary, StringComparison.Ordinal))
            return (null, "Compression plan is stale.");
        if (transition.MessageIds.Count == 0
            || transition.MessageIds.Distinct(StringComparer.Ordinal).Count() != transition.MessageIds.Count)
            return (null, "Compression transition contains invalid message identities.");

        var snapshot = CapturePersistenceSnapshot(historyId, title, updatedAt, isPinned, workspaceId);
        var byId = snapshot.Messages.ToDictionary(message => message.Id, StringComparer.Ordinal);
        foreach (var id in transition.MessageIds)
        {
            if (!byId.TryGetValue(id, out var message) || message.IsCompressed)
                return (null, "Compression plan message set is stale or incomplete.");
            message.IsCompressed = true;
        }
        snapshot.Revision = transition.BaseRevision + 1;
        snapshot.ContextSummary = transition.SummaryAfter;
        // 全量压缩已重写 SystemChatMessage，顺带释放陈旧工作区知识基线，下次请求重固定最新磁盘内容。
        snapshot.WorkspaceKnowledgeState = null;
        snapshot.CompressionHistory.Add(CreateCheckpointRecord(transition, snapshot.Revision));
        if (snapshot.CompressionHistory.Count > 20)
            snapshot.CompressionHistory = snapshot.CompressionHistory.TakeLast(20).ToList();
        return (snapshot, string.Empty);
    }

    /// <summary>
    /// 把自动压缩的阶段回报翻译成界面状态。只有 Map/Reduce 会写状态行——规划与校验是
    /// 本地瞬时操作，报给界面只会闪一下，反而像故障。
    /// </summary>
    private void ApplyCompressionProgress(CompressionProgress progress, ChatMessage assistantMsg, int epoch)
    {
        if (!IsCurrentConversationEpoch(epoch)) return;
        switch (progress.Phase)
        {
            case CompressionProgressPhase.Mapping:
                IsContextMaintenanceRunning = true;
                assistantMsg.ContextMaintenanceStatus = string.Format(
                    GetString("Chat.Context.Compressing", "Condensing context · part {0}/{1}"),
                    progress.Index,
                    progress.Total);
                break;
            case CompressionProgressPhase.Reducing:
                IsContextMaintenanceRunning = true;
                assistantMsg.ContextMaintenanceStatus = string.Format(
                    GetString("Chat.Context.Reducing", "Merging summaries · layer {0}"),
                    progress.Depth);
                break;
            case CompressionProgressPhase.Committed:
                IsContextMaintenanceRunning = false;
                assistantMsg.ContextMaintenanceStatus = string.Empty;
                ArmCompressionSavingBadge(progress.TokensBefore);
                // 自动压缩是在本轮中途提交的，下一次响应的 usage 很快会重新锚定；在那之前
                // 用摘要的实测大小给出下界，免得用量条在重建请求的那一瞬闪回一个空横杠。
                MarkContextUsagePending(progress.SummaryTokens);
                break;
            case CompressionProgressPhase.Skipped:
                IsContextMaintenanceRunning = false;
                assistantMsg.ContextMaintenanceStatus = string.Empty;
                CompressionStatusMessage = GetString(
                    "Chat.Context.CompressionSkipped",
                    "Compression skipped. This reply continues with the context unchanged.");
                break;
            case CompressionProgressPhase.Failed:
                // 具体措辞紧接着由 onContextWarning 给出，这里只负责收掉进行中状态。
                IsContextMaintenanceRunning = false;
                assistantMsg.ContextMaintenanceStatus = string.Empty;
                break;
        }
    }

    /// <summary>
    /// 放弃这一次自动压缩。整轮请求不受影响，会带着原上下文照常发出——
    /// 用户唯一的逃生手段不该是「按停止把整轮作废」。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSkipCompression))]
    private void SkipCompression() => _compressionSkipCts?.Cancel();

    private bool CanSkipCompression() => IsContextMaintenanceRunning;

    /// <summary>上一次供应商实测的上下文用量（没有测量则为 0）。压缩前的「基准」只认它，本地不估算。</summary>
    private long LastMeasuredTokens()
        => _tokenService is { HasVisibleUsage: true } ? _tokenService.CurrentTokens : 0;

    /// <summary>
    /// 压缩刚提交：压缩后的用量要等下一次响应的 usage 才知道，所以精确角标不在这一刻出，
    /// 而是记下压缩前的实测值，等第一次 usage 到达时用它减去新的实测值（见 onUsageReported）。
    /// 压缩前没有实测值就没有角标。
    /// </summary>
    private void ArmCompressionSavingBadge(long measuredBefore, bool clearing = false)
    {
        _pendingSavingBadgeBaseline = measuredBefore > 0 ? measuredBefore : null;
        _pendingSavingBadgeIsClearing = clearing && _pendingSavingBadgeBaseline != null;
    }

    /// <summary>
    /// 压缩后第一次实测到达：把实测的「压缩后用量」写回栈顶检查点，让「省了多少」这个事实
    /// 随会话落盘、检查器里持久可见，而不是只有一闪而过的 4 秒角标。请求变了就通知持久化。
    /// </summary>
    private void RecordMeasuredPostCompressionTokens(long postCompressionTokens, long preCompressionTokens)
    {
        if (_compressionHistory.Count == 0) return;
        var checkpoint = _compressionHistory.Peek();
        // 栈顶一定就是刚提交的那次压缩：基线一致才写，避免把一次新测量归到错误的检查点上。
        if (checkpoint.PreCompressionTokens != preCompressionTokens) return;
        _compressionHistory.Pop();
        _compressionHistory.Push(checkpoint with { PostCompressionTokens = postCompressionTokens });
        // 不推 revision：回合结束的正常保存路径会带走这次写回。在这里 _revision++ 只会
        // 让工具循环里在途的压缩计划凭空判定为 stale，白白跳过一轮压缩。
    }

    /// <summary>压缩省下了多少——把「刚才那段等待」和「换来了什么」绑在同一个视觉事件上。</summary>
    private void ShowCompressionSavingBadge(long savedTokens, bool clearing = false)
    {
        if (savedTokens <= 0)
        {
            CompressionSavingBadge = string.Empty;
            return;
        }

        CompressionSavingBadge = string.Format(
            clearing
                ? GetString("Chat.Context.ClearedBadge", "Old tool results cleared −{0}")
                : GetString("Chat.Context.CompressedBadge", "Compressed −{0}"),
            FormatTokenCount(savedTokens));
        var generation = ++_compressionBadgeGeneration;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _compressionBadgeGeneration) CompressionSavingBadge = string.Empty;
            });
        });
    }

    private static string FormatTokenCount(long tokens) => tokens >= 1000
        ? (tokens / 1000d).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : tokens.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 重算压缩边界。边界永远只有一条：最后一条已归档消息之后。逐条「已归档」角标
    /// 回答不了「从哪儿开始模型看到的是摘要」，这条线才回答得了。
    /// </summary>
    private void RefreshCompressionBoundary()
    {
        // 必须挂在「看得见的」那条上：消息行整体绑定 IsBubbleVisible，挂到隐藏的
        // tool/工具调用载体消息上，这条线会连同整行一起被隐藏掉。
        ChatMessage? boundary = null;
        foreach (var message in Messages)
        {
            if (message.IsCompressed && message.IsBubbleVisible) boundary = message;
        }
        var changed = Messages.Any(message => message.IsCompressionBoundary != ReferenceEquals(message, boundary));
        if (changed) CompressionBoundaryChanging?.Invoke(this, EventArgs.Empty);
        foreach (var message in Messages)
        {
            message.IsCompressionBoundary = ReferenceEquals(message, boundary);
        }

        if (boundary == null)
        {
            CompressionBoundaryText = string.Empty;
            if (changed) CompressionBoundaryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var visibleArchived = Messages.Count(message => message.IsCompressed && message.IsBubbleVisible);
        var displayCount = visibleArchived > 0 ? visibleArchived : Messages.Count(message => message.IsCompressed);
        var archivedTools = Messages.Count(message => message.IsCompressed && string.Equals(message.Role, "tool", StringComparison.Ordinal));
        var hasTimestamp = _compressionHistory.Count > 0;
        var localTime = hasTimestamp ? _compressionHistory.Peek().CreatedAt.ToLocalTime() : default;

        if (archivedTools > 0)
        {
            CompressionBoundaryText = hasTimestamp
                ? string.Format(
                    GetString("Chat.Context.BoundaryWithToolsAt", "Context compressed · {0} messages ({1} tool calls) → summary · {2:t}"),
                    displayCount,
                    archivedTools,
                    localTime)
                : string.Format(
                    GetString("Chat.Context.BoundaryWithTools", "Context compressed · {0} messages ({1} tool calls) → summary"),
                    displayCount,
                    archivedTools);
        }
        else
        {
            CompressionBoundaryText = hasTimestamp
                ? string.Format(
                    GetString("Chat.Context.BoundaryAt", "Context compressed · {0} messages → summary · {1:t}"),
                    displayCount,
                    localTime)
                : string.Format(
                    GetString("Chat.Context.Boundary", "Context compressed · {0} messages → summary"),
                    displayCount);
        }
        if (changed) CompressionBoundaryChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<CompressionCommitResult> CommitAutomaticCompressionAsync(
        CompressionTransition transition,
        int epoch,
        string requestContentIdentityAtStart,
        CancellationToken cancellationToken)
    {
        if (_compressionCommitter == null)
            return CompressionCommitResult.Failed(
                CompressionCommitStatus.PersistenceUnavailable,
                _revision,
                "Conversation persistence is unavailable.");

        CompressionTransition? liveTransition = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsCurrentConversationEpoch(epoch)
                || transition.ConversationId != _conversationId
                || transition.BaseRevision > _revision
                || !string.Equals(requestContentIdentityAtStart, _requestContentIdentity, StringComparison.Ordinal)
                || !string.Equals(transition.SummaryBefore, _activeContextSummary, StringComparison.Ordinal))
                return;
            // 自动压缩耗时期间若同回合尾部追加了 Steer 插话或 Layer-1 清理导致 _revision 前进，
            // 只要本次计划选中的历史消息 ID 仍全部完整未压缩且摘要基线与请求身份未变，
            // 就基于当前最新 _revision 按消息 ID 精确提交，避免白白作废已生成的摘要；新追加的消息继续留在边界之后。
            var activeIds = Messages
                .Where(message => !message.IsCompressed)
                .Select(message => message.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (transition.MessageIds.Count == 0 || transition.MessageIds.Any(id => !activeIds.Contains(id))) return;
            liveTransition = transition with
            {
                BaseRevision = _revision,
                BaseContextFingerprint = ComputeCompressionContextFingerprint()
            };
        });
        if (liveTransition == null)
            return CompressionCommitResult.Failed(
                CompressionCommitStatus.Stale,
                _revision,
                "Automatic compression plan became stale before commit.");
        return await _compressionCommitter.CommitCompressionAsync(liveTransition, cancellationToken);
    }

    public bool PublishCompressionCommit(CompressionTransition transition, long committedRevision, string historyId)
    {
        if (transition.BaseRevision != _revision
            || committedRevision != transition.BaseRevision + 1
            || !string.Equals(transition.BaseContextFingerprint, ComputeCompressionContextFingerprint(), StringComparison.Ordinal))
            return false;
        var byId = Messages.ToDictionary(message => message.Id, StringComparer.Ordinal);
        var batch = new List<ChatMessage>(transition.MessageIds.Count);
        foreach (var id in transition.MessageIds)
        {
            if (!byId.TryGetValue(id, out var message) || message.IsCompressed) return false;
            batch.Add(message);
        }
        foreach (var message in batch) message.IsCompressed = true;
        SetActiveContextSummary(transition.SummaryAfter);
        _compressionHistory.Push(CreateCheckpoint(transition, committedRevision, batch));
        TrimCompressionHistory();
        _currentHistoryId = historyId;
        _revision = committedRevision;
        // 用户亲手压缩过：自动压缩的防抖门槛作废，下一次是否再压只看阈值。
        if (transition.Mode == CompressionTriggerMode.Manual) _autoCompactionFloorTokens = 0;
        // 压缩后的用量只有下一次响应的 usage 才知道；到那时若仍不低于阈值，由服务设防抖门槛。
        _postCompactionMeasurePending = true;
        // 全量压缩已经发生：清理那边欠下的「下次直接压」随之了结；并刷新工作区知识基线以在新前缀上启用最新知识。
        _postClearingMeasurePending = false;
        _compactionDueAfterClearing = false;
        _workspaceKnowledgeState = null;
        _userProfileState = null;
        _lastDeliveredMountDigest = null;
        _lastDeliveredRuntimeStateDigest = null;
        _lastDeliveredTaskPlanDigest = null;
        UpdateConversationContext();
        // 摘要的实测 output tokens 是待测期间唯一可信的数字：显示成「≥N」，而不是一个空横杠。
        MarkContextUsagePending(transition.SummaryTokens);
        UpdateBubbleButtonVisibility();
        RefreshCompressionBoundary();
        UndoCompressionCommand.NotifyCanExecuteChanged();
        return true;
    }

    public string CaptureCompressionContextFingerprint() => ComputeCompressionContextFingerprint();

    private string ComputeCompressionContextFingerprint()
    {
        var messages = Messages
            .Where(ConversationPersistenceHelper.ShouldPersistMessage)
            .Select(ConversationPersistenceHelper.CloneMessage)
            .ToList();
        var material = JsonSerializer.Serialize(new
        {
            ConversationId = _conversationId,
            Summary = _activeContextSummary,
            RequestContentIdentity = _requestContentIdentity,
            WorkspaceId = _currentContext.WorkspaceId,
            // 已清理集合与请求侧附录改变了请求内容，算进指纹，计划才会随它过期。
            ClearedToolResults = ToolResultClearing.ComputeDigest(_clearedToolResultIds),
            TurnWireAppendices = TurnWireAppendixBuilder.ComputeDigest(_turnWireAppendices),
            Messages = messages
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static CompressionCheckpointRecord CreateCheckpointRecord(CompressionTransition transition, long revision) => new()
    {
        CompressionId = transition.CandidateId,
        AppliedRevision = revision,
        MessageIds = transition.MessageIds.ToList(),
        SummaryBefore = transition.SummaryBefore,
        SummaryAfter = transition.SummaryAfter,
        SummaryAfterHash = HashSummary(transition.SummaryAfter),
        Mode = transition.Mode,
        CompressionModelFingerprint = transition.CompressionModelFingerprint,
        PromptVersion = transition.PromptVersion,
        PreCompressionTokens = transition.PreCompressionTokens,
        PostCompressionTokens = transition.PostCompressionTokens,
        SummaryTokens = transition.SummaryTokens,
        UsedLocalFallback = transition.UsedLocalFallback,
        CreatedAt = DateTime.UtcNow
    };

    private static CompressionCheckpoint CreateCheckpoint(
        CompressionTransition transition,
        long revision,
        IReadOnlyList<ChatMessage> batch) => new(
        transition.CandidateId,
        revision,
        transition.SummaryBefore,
        transition.SummaryAfter,
        batch,
        DateTime.UtcNow,
        transition.Mode,
        HashSummary(transition.SummaryAfter),
        transition.CompressionModelFingerprint,
        transition.PromptVersion,
        transition.PreCompressionTokens,
        transition.PostCompressionTokens,
        transition.SummaryTokens,
        transition.UsedLocalFallback);

    private static string HashSummary(string summary)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(summary))).ToLowerInvariant();

    private void TrimCompressionHistory()
    {
        if (_compressionHistory.Count <= 20) return;
        var newest = _compressionHistory.Take(20).Reverse().ToArray();
        _compressionHistory.Clear();
        foreach (var checkpoint in newest) _compressionHistory.Push(checkpoint);
    }

    [RelayCommand(CanExecute = nameof(CanUndoCompression))]
    private async Task UndoCompressionAsync() => await InternalUndoCompressionAsync();

    private bool CanUndoCompression() => !IsSending && !IsCompressing && _compressionHistory.Count > 0;

    /// <summary>
    /// 撤销当前会话最新的压缩检查点，恢复该批消息及压缩前的摘要。
    /// 会话生产路径通过持久化事务提交撤销。
    /// </summary>
    public async Task<bool> InternalUndoCompressionAsync(CancellationToken cancellationToken = default)
    {
        if (_compressionHistory.Count == 0 || IsSending || IsCompressing) return false;

        if (_compressionCommitter != null)
        {
            IsCompressing = true;
            try
            {
                var checkpoint = _compressionHistory.Peek();
                var transition = new CompressionUndoTransition(
                    checkpoint.CompressionId,
                    _conversationId,
                    _revision,
                    ComputeCompressionContextFingerprint(),
                    checkpoint.Batch.Select(message => message.Id).ToArray(),
                    _activeContextSummary,
                    checkpoint.PreviousSummary);
                var committed = await _compressionCommitter.CommitUndoCompressionAsync(transition, cancellationToken);
                if (committed.IsCommitted)
                {
                    _autoCompactionFloorTokens = 0;
                    _postCompactionMeasurePending = false;
                    _postClearingMeasurePending = false;
                    _compactionDueAfterClearing = false;
                    // 撤销了压缩：角标的被减数（压缩前实测值）不再是任何待计算量的一部分，
                    // 留着只会在下一次实测时算出一个虚假的「节省」。
                    _pendingSavingBadgeBaseline = null;
                    _pendingSavingBadgeIsClearing = false;
                    if (_tokenService != null) _tokenService.LowerBoundTokens = 0;
                }
                CompressionStatusMessage = committed.IsCommitted
                    ? string.Empty
                    : FormatCompressionFailure(
                        "ContextInspector.Preview.UndoFailed",
                        "Undo failed and the conversation is unchanged: {0}",
                        committed.Error);
                return committed.IsCommitted;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            finally
            {
                IsCompressing = false;
                // IsCompressing 仍为 true 时 PublishCompressionUndo 已调过 UpdateBubbleButtonVisibility，
                // 但那次早退在 IsCompressing 检查上，逐条 CanRewind 未回填；此处补刷一次。
                UpdateBubbleButtonVisibility();
            }
        }

        return ApplyLegacyUndoInMemory();
    }

    private bool ApplyLegacyUndoInMemory()
    {
        if (_compressionHistory.Count == 0 || IsSending || IsCompressing) return false;

        var checkpoint = _compressionHistory.Pop();
        foreach (var msg in checkpoint.Batch)
        {
            msg.IsCompressed = false; // 恢复可见，并重新进入发送上下文
        }
        SetActiveContextSummary(checkpoint.PreviousSummary);

        UpdateConversationContext();
        // 撤销改变了请求的消息，等待下一次 usage 重新测量。
        MarkContextUsagePending();
        UpdateBubbleButtonVisibility();
        RefreshCompressionBoundary();
        UndoCompressionCommand.NotifyCanExecuteChanged();
        MarkPersistenceStateChanged();

        _logger.Information("Previous context compression reverted; restored {Count} message(s)", checkpoint.Batch.Count);
        return true;
    }

    public (ConversationPersistenceSnapshot? Snapshot, string Error) PrepareCompressionUndoSnapshot(
        CompressionUndoTransition transition,
        string historyId,
        string title,
        DateTime updatedAt,
        bool isPinned,
        string? workspaceId)
    {
        if (_compressionHistory.Count == 0
            || transition.ConversationId != _conversationId
            || transition.BaseRevision != _revision
            || !string.Equals(transition.BaseContextFingerprint, ComputeCompressionContextFingerprint(), StringComparison.Ordinal))
            return (null, "Compression undo is stale.");
        var checkpoint = _compressionHistory.Peek();
        if (!string.Equals(checkpoint.CompressionId, transition.CompressionId, StringComparison.Ordinal)
            || !string.Equals(_activeContextSummary, transition.SummaryBeforeUndo, StringComparison.Ordinal)
            || !checkpoint.Batch.Select(message => message.Id).SequenceEqual(transition.MessageIds, StringComparer.Ordinal))
            return (null, "Only the latest complete compression checkpoint can be undone.");
        if (!string.IsNullOrWhiteSpace(checkpoint.SummaryAfterHash)
            && !string.Equals(checkpoint.SummaryAfterHash, HashSummary(_activeContextSummary ?? string.Empty), StringComparison.Ordinal))
            return (null, "The active summary no longer matches the checkpoint.");

        var snapshot = CapturePersistenceSnapshot(historyId, title, updatedAt, isPinned, workspaceId);
        var byId = snapshot.Messages.ToDictionary(message => message.Id, StringComparer.Ordinal);
        foreach (var id in transition.MessageIds)
        {
            if (!byId.TryGetValue(id, out var message) || !message.IsCompressed)
                return (null, "Compression undo message set is incomplete.");
            message.IsCompressed = false;
        }
        snapshot.Revision = transition.BaseRevision + 1;
        snapshot.ContextSummary = transition.SummaryAfterUndo;
        if (snapshot.CompressionHistory.Count == 0
            || !string.Equals(snapshot.CompressionHistory[^1].CompressionId, transition.CompressionId, StringComparison.Ordinal))
            return (null, "Persisted checkpoint stack does not match the undo request.");
        snapshot.CompressionHistory.RemoveAt(snapshot.CompressionHistory.Count - 1);
        return (snapshot, string.Empty);
    }

    public bool PublishCompressionUndo(CompressionUndoTransition transition, long committedRevision, string historyId)
    {
        if (_compressionHistory.Count == 0
            || transition.BaseRevision != _revision
            || committedRevision != transition.BaseRevision + 1
            || !string.Equals(transition.BaseContextFingerprint, ComputeCompressionContextFingerprint(), StringComparison.Ordinal))
            return false;
        var checkpoint = _compressionHistory.Peek();
        if (!string.Equals(checkpoint.CompressionId, transition.CompressionId, StringComparison.Ordinal)) return false;
        var byId = Messages.ToDictionary(message => message.Id, StringComparer.Ordinal);
        var batch = new List<ChatMessage>();
        foreach (var id in transition.MessageIds)
        {
            if (!byId.TryGetValue(id, out var message) || !message.IsCompressed) return false;
            batch.Add(message);
        }
        foreach (var message in batch) message.IsCompressed = false;
        _compressionHistory.Pop();
        SetActiveContextSummary(transition.SummaryAfterUndo);
        _currentHistoryId = historyId;
        _revision = committedRevision;
        UpdateConversationContext();
        MarkContextUsagePending();
        UpdateBubbleButtonVisibility();
        RefreshCompressionBoundary();
        UndoCompressionCommand.NotifyCanExecuteChanged();
        _logger.Information("Context compression atomically reverted; restored {Count} message(s)", batch.Count);
        return true;
    }

    /// <summary>
    /// Restores messages and request state from an archive or a durable compression snapshot.
    /// The conversation tree supplies the workspace, including on subsequent restores in the same session.
    /// </summary>
    public void RestorePersistedConversation(ConversationHistoryItem history) => RestorePersistedConversation(history, false);

    internal void RestorePersistedConversation(ConversationHistoryItem history, bool ownsMessages)
    {
        BeginConversationTransition();
        ResetConversationForRestore();
        _conversationId = string.IsNullOrWhiteSpace(history.ConversationId)
            ? Guid.NewGuid().ToString("N")
            : history.ConversationId;
        _currentContext.ConversationId = _conversationId;
        BackgroundJobs.SetConversationId(_conversationId);
        TaskPlan.SetConversationId(_conversationId);
        _currentHistoryId = history.Id;
        _revision = Math.Max(0, history.Revision);
        _forkedFromConversationId = history.ForkedFromConversationId;
        _forkedFromHistoryId = history.ForkedFromHistoryId;
        _forkedAtMessageId = history.ForkedAtMessageId;
        _createdByCronTaskId = history.CreatedByCronTaskId;
        _cronTaskRunId = history.CronTaskRunId;
        _scheduledFiredAt = history.ScheduledFiredAt;
        _glauxMetadata = history.GlauxMetadata?.Clone();
        OnPropertyChanged(nameof(GlauxMetadata));
        OnPropertyChanged(nameof(IsOperatedByGlaux));

        _compressionHistory.Clear();
        // 恢复已保存的用量锚点，由 UpdateConversationContext 裁剪长度，
        // ContextAnchorLedger 核对请求前缀。
        _contextAnchors = new List<ContextAnchorRecord>(history.Anchors ?? []);
        _clearedToolResultIds = new List<string>(history.ClearedToolResultIds ?? []);
        _turnWireAppendices = history.TurnWireAppendices == null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(history.TurnWireAppendices, StringComparer.Ordinal);
        _workspaceKnowledgeState = history.WorkspaceKnowledgeState;
        AssignSessionMode(history.EffectiveSessionMode);
        ReplaceMountedContexts(history.MountedContexts);
        _userProfileState = history.UserProfileState;
        _lastDeliveredMountDigest = history.LastDeliveredMountDigest;
        _lastDeliveredRuntimeStateDigest = history.LastDeliveredRuntimeStateDigest;
        _lastDeliveredTaskPlanDigest = null;
        // 防抖门槛与待测标记随会话落盘：重启后压缩刚提交的事实不变，该等的实测照样要等，
        // 否则第一次超阈值会在没有门槛的情况下立刻再压一轮。
        _autoCompactionFloorTokens = history.AutoCompactionFloorTokens;
        _postCompactionMeasurePending = history.PostCompactionMeasurePending;
        _postClearingMeasurePending = history.PostClearingMeasurePending;
        _compactionDueAfterClearing = history.CompactionDueAfterClearing;
        // 节省角标的被减数由最近一次压缩检查点携带，重启后第一次实测到达时仍能算出差值。
        _pendingSavingBadgeBaseline = history.PostCompactionMeasurePending
            ? history.CompressionHistory?.LastOrDefault()?.PreCompressionTokens
            : null;
        _pendingSavingBadgeIsClearing = false;
        SetActiveContextSummary(history.ContextSummary);
        SetOrphanedLegacySummary(history.OrphanedLegacySummary);
        UndoCompressionCommand.NotifyCanExecuteChanged();

        var restoredMessages = ownsMessages ? history.Messages ?? [] : ConversationPersistenceHelper.CloneMessages(history.Messages ?? []);
        var glauxDispatchedIds = history.GlauxMetadata?.DispatchedMessageIds is { Count: > 0 } dispatchedIds
            ? new HashSet<string>(dispatchedIds, StringComparer.Ordinal)
            : null;
        foreach (var message in restoredMessages)
        {
            ConversationPersistenceHelper.PrepareRestoredMessage(message);
            if (glauxDispatchedIds != null && glauxDispatchedIds.Contains(message.Id))
            {
                message.IsGlauxSender = true;
            }
        }
        _isBulkLoadingMessages = true;
        try
        {
            Messages.ReplaceAll(restoredMessages);
        }
        finally
        {
            _isBulkLoadingMessages = false;
        }
        RestoreCompressionHistory(history.CompressionHistory, restoredMessages);

        _ = ReconcileImageGenerationSessionAsync();
        _initialConversationSignature = CreateConversationSignature();
        // 用量显示随会话落盘：重启后打开会话直接显示上一次的 usage，不必等下一次请求。
        RestoreUsage(history.Usage);
        UpdateConversationContext();
        OnPropertyChanged(nameof(ContextTokensInfo));
        UpdateBubbleButtonVisibility();
    }

    private void RestoreCompressionHistory(
        IEnumerable<CompressionCheckpointRecord>? records,
        IReadOnlyCollection<ChatMessage> restoredMessages)
    {
        if (records == null)
        {
            // 没有落盘的检查点，消息上仍可能带着 IsCompressed：边界照样要重算，否则会留着上一段会话的线。
            RefreshCompressionBoundary();
            return;
        }
        var byId = restoredMessages.ToDictionary(message => message.Id, StringComparer.Ordinal);
        foreach (var record in records.OrderBy(record => record.AppliedRevision))
        {
            var batch = new List<ChatMessage>();
            var complete = true;
            foreach (var id in record.MessageIds)
            {
                if (!byId.TryGetValue(id, out var message))
                {
                    complete = false;
                    break;
                }
                batch.Add(message);
            }
            if (!complete || batch.Count == 0) continue;
            _compressionHistory.Push(new CompressionCheckpoint(
                record.CompressionId,
                record.AppliedRevision,
                record.SummaryBefore,
                record.SummaryAfter,
                batch,
                record.CreatedAt,
                record.Mode,
                record.SummaryAfterHash,
                record.CompressionModelFingerprint,
                record.PromptVersion,
                record.PreCompressionTokens,
                record.PostCompressionTokens,
                record.SummaryTokens,
                record.UsedLocalFallback));
        }
        RefreshCompressionBoundary();
        UndoCompressionCommand.NotifyCanExecuteChanged();
    }

    // The attached bubble owns the decoded history images. Import and pending attachments
    // already own their previews and are deliberately excluded from this lease.
    private readonly Dictionary<ChatMessage, VisiblePreviews> _visiblePreviews = new();

    internal IDisposable? LoadVisiblePreviews(ChatMessage message)
    {
        if (_disposed || _attachmentStoreService == null || message.Attachments.Count == 0) return null;
        if (_visiblePreviews.TryGetValue(message, out var existing)) return existing.Retain();
        var images = message.Attachments.Where(a => a.IsImage && a.PreviewImage == null).ToArray();
        if (images.Length == 0) return null;
        var previews = new VisiblePreviews(_attachmentStoreService, images, () => _visiblePreviews.Remove(message));
        _visiblePreviews.Add(message, previews);
        return previews;
    }

    private sealed class VisiblePreviews : IDisposable
    {
        private readonly ChatAttachment[] _images;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _load;
        private readonly Action _remove;
        private int _references = 1;
        public VisiblePreviews(IAttachmentStoreService store, ChatAttachment[] images, Action remove)
        {
            _images = images;
            _remove = remove;
            _load = LoadAsync(store);
        }

        internal IDisposable Retain() { _references++; return this; }

        private async Task LoadAsync(IAttachmentStoreService store)
        {
            try { await store.LoadPreviewsAsync(_images, _cancellation.Token); }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Could not load message previews"); }
        }

        public void Dispose()
        {
            if (_references > 0 && --_references == 0) Close();
        }

        internal void Close()
        {
            _references = 0;
            _remove();
            _cancellation.Cancel();
            ReleaseAttachmentPreviews(_images);
            if (_load.IsCompleted) _cancellation.Dispose();
            else _ = _load.ContinueWith(_ => _cancellation.Dispose(), TaskScheduler.Default);
        }
    }

    public void PersistDraft()
    {
        if (_archiveService == null) return;

        if (!HasConversationStateToPersist() || !IsConversationModified())
        {
            _archiveService.DeleteDraft();
            return;
        }

        var snapshot = new ConversationDraftSnapshot
        {
            SchemaVersion = ConversationPersistenceSnapshot.CurrentSchemaVersion,
            Revision = _revision,
            ConversationId = _conversationId,
            CurrentHistoryId = _currentHistoryId,
            InitialConversationSignature = _initialConversationSignature,
            ContextSummary = _activeContextSummary,
            OrphanedLegacySummary = _orphanedLegacySummary,
            CompressionHistory = CaptureCompressionHistory(),
            Anchors = CaptureAnchors(),
            ClearedToolResultIds = CaptureClearedToolResultIds(),
            TurnWireAppendices = TurnWireAppendixBuilder.CaptureForPersistence(_turnWireAppendices),
            WorkspaceKnowledgeState = _workspaceKnowledgeState,
            SessionMode = SessionMode,
            MountedContexts = MountedContexts.Count == 0 ? null : MountedContexts.Select(m => m with { }).ToList(),
            UserProfileState = _userProfileState,
            LastDeliveredMountDigest = _lastDeliveredMountDigest,
            LastDeliveredRuntimeStateDigest = _lastDeliveredRuntimeStateDigest,
            Usage = _tokenService?.CaptureRecord(),
            AutoCompactionFloorTokens = _autoCompactionFloorTokens,
            PostCompactionMeasurePending = _postCompactionMeasurePending,
            PostClearingMeasurePending = _postClearingMeasurePending,
            CompactionDueAfterClearing = _compactionDueAfterClearing,
            ForkedFromConversationId = _forkedFromConversationId,
            ForkedFromHistoryId = _forkedFromHistoryId,
            ForkedAtMessageId = _forkedAtMessageId,
            CreatedByCronTaskId = _createdByCronTaskId,
            CronTaskRunId = _cronTaskRunId,
            ScheduledFiredAt = _scheduledFiredAt,
            Messages = Messages
                .Where(ConversationPersistenceHelper.ShouldPersistMessage)
                .Select(ConversationPersistenceHelper.CloneMessage)
                .ToList(),
            UpdatedAt = DateTime.Now
        };

        if (snapshot.Messages.Count == 0 && string.IsNullOrWhiteSpace(snapshot.ContextSummary))
        {
            _archiveService.DeleteDraft();
            return;
        }

        _archiveService.SaveDraft(snapshot);
    }

    private void RestoreDraftIfNeeded()
    {
        if (_archiveService == null) return;

        var snapshot = _archiveService.LoadDraft();
        if (snapshot == null)
        {
            return;
        }

        if ((snapshot.Messages == null || snapshot.Messages.Count == 0) && string.IsNullOrWhiteSpace(snapshot.ContextSummary))
        {
            _archiveService.DeleteDraft();
            return;
        }

        _conversationId = string.IsNullOrWhiteSpace(snapshot.ConversationId)
            ? Guid.NewGuid().ToString("N")
            : snapshot.ConversationId;
        _currentContext.ConversationId = _conversationId;
        BackgroundJobs.SetConversationId(_conversationId);
        TaskPlan.SetConversationId(_conversationId);
        _currentHistoryId = snapshot.CurrentHistoryId;
        _revision = Math.Max(0, snapshot.Revision);
        // Older drafts stored the complete serialized projection as their signature.
        var signature = snapshot.InitialConversationSignature;
        _initialConversationSignature = signature?.StartsWith('{') == true
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))) : signature;
        _forkedFromConversationId = snapshot.ForkedFromConversationId;
        _forkedFromHistoryId = snapshot.ForkedFromHistoryId;
        _forkedAtMessageId = snapshot.ForkedAtMessageId;
        _createdByCronTaskId = snapshot.CreatedByCronTaskId;
        _cronTaskRunId = snapshot.CronTaskRunId;
        _scheduledFiredAt = snapshot.ScheduledFiredAt;

        _compressionHistory.Clear();
        _contextAnchors = new List<ContextAnchorRecord>(snapshot.Anchors ?? []);
        _clearedToolResultIds = new List<string>(snapshot.ClearedToolResultIds ?? []);
        _turnWireAppendices = snapshot.TurnWireAppendices == null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(snapshot.TurnWireAppendices, StringComparer.Ordinal);
        _workspaceKnowledgeState = snapshot.WorkspaceKnowledgeState;
        if (snapshot.SessionMode.HasValue)
        {
            AssignSessionMode(snapshot.SessionMode.Value);
        }
        ReplaceMountedContexts(snapshot.MountedContexts);
        _userProfileState = snapshot.UserProfileState;
        _lastDeliveredMountDigest = snapshot.LastDeliveredMountDigest;
        _lastDeliveredRuntimeStateDigest = snapshot.LastDeliveredRuntimeStateDigest;
        _lastDeliveredTaskPlanDigest = null;
        // 防抖门槛与待测标记随草稿落盘：重启后压缩刚提交的事实不变，该等的实测照样要等。
        _autoCompactionFloorTokens = snapshot.AutoCompactionFloorTokens;
        _postCompactionMeasurePending = snapshot.PostCompactionMeasurePending;
        _postClearingMeasurePending = snapshot.PostClearingMeasurePending;
        _compactionDueAfterClearing = snapshot.CompactionDueAfterClearing;
        // 节省角标的被减数由最近一次压缩检查点携带，重启后第一次实测到达时仍能算出差值。
        _pendingSavingBadgeBaseline = snapshot.PostCompactionMeasurePending
            ? snapshot.CompressionHistory?.LastOrDefault()?.PreCompressionTokens
            : null;
        _pendingSavingBadgeIsClearing = false;
        SetActiveContextSummary(snapshot.ContextSummary);
        SetOrphanedLegacySummary(snapshot.OrphanedLegacySummary);
        UndoCompressionCommand.NotifyCanExecuteChanged();

        if (snapshot.Messages != null)
        {
            _isBulkLoadingMessages = true;
            try
            {
                foreach (var msg in snapshot.Messages)
                {
                    ConversationPersistenceHelper.PrepareRestoredMessage(msg);
                }

                Messages.ReplaceAll(snapshot.Messages);
            }
            finally
            {
                _isBulkLoadingMessages = false;
            }

            RestoreCompressionHistory(snapshot.CompressionHistory, snapshot.Messages);
        }
        else
        {
            Messages.ReplaceAll([]);
        }

        _ = ReconcileImageGenerationSessionAsync();

        // 用量显示随草稿落盘：恢复后直接显示上一次的 usage，不必等下一次请求。
        RestoreUsage(snapshot.Usage);
        UpdateConversationContext();
        OnPropertyChanged(nameof(ContextTokensInfo));
        UpdateBubbleButtonVisibility();
        _logger.Information("Main conversation draft restored, message count: {Count}", Messages.Count);
    }

    private bool HasConversationStateToPersist()
    {
        return Messages.Any(ConversationPersistenceHelper.ShouldPersistMessage)
            || !string.IsNullOrWhiteSpace(_activeContextSummary);
    }

    private bool IsConversationModified()
    {
        if (!HasConversationStateToPersist())
        {
            return false;
        }

        if (string.IsNullOrEmpty(_currentHistoryId))
        {
            return true;
        }

        return !string.Equals(_initialConversationSignature, CreateConversationSignature(), StringComparison.Ordinal);
    }

    private string CreateConversationSignature()
    {
        var signatureModel = new
        {
            ContextSummary = _activeContextSummary ?? string.Empty,
            Messages = Messages
                .Where(ConversationPersistenceHelper.ShouldPersistMessage)
                .Select(msg => new
                {
                    msg.Role,
                    msg.Content,
                    msg.Timestamp,
                    msg.ToolCallId,
                    msg.ToolCallsJson,
                    msg.ReasoningContent,
                    msg.IsCompressed,
                    Attachments = msg.Attachments.Select(a => new
                    {
                        a.Id,
                        a.Kind,
                        a.FileName,
                        a.StoredPath,
                        a.MimeType,
                        a.SizeBytes,
                        a.Width,
                        a.Height
                    }),
                    Segments = msg.Segments.Select(segment => new
                    {
                        segment.Kind,
                        segment.Text,
                        segment.AttachmentId,
                        ToolCalls = segment.ToolCalls.Select(t => new
                        {
                            t.ToolCallId,
                            t.Name,
                            t.Summary,
                            t.Arguments,
                            t.Result,
                            t.Status
                        })
                    })
                })
        };

        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, signatureModel);
        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    private void ClearPendingAttachments(bool deleteStoredFiles)
    {
        var attachments = PendingAttachments.ToList();
        foreach (var attachment in attachments)
        {
            if (deleteStoredFiles)
            {
                _attachmentStoreService?.DeleteStoredAttachment(attachment);
            }
        }

        ReleaseAttachmentPreviews(attachments);
        PendingAttachments.Clear();
        AttachmentStatusMessage = string.Empty;
        OnPropertyChanged(nameof(CanToggleRawContext));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    private string GetString(string key, string defaultValue)
    {
        return _localizationService?.GetString(key, defaultValue) ?? defaultValue;
    }

    /// <summary>
    /// 给压缩链路的失败原因套一个本地化外框。原因本身是排障文本（规划器判定、验收结论、
    /// 供应商报错原文），刻意保持原样以便与日志逐字比对；但直接摆一句没有主语的英文异常，
    /// 用户根本无从判断这是失败、失败在哪一步、会话有没有被改动。
    /// </summary>
    private string FormatCompressionFailure(string key, string defaultFormat, string? reason)
        => string.Format(
            GetString(key, defaultFormat),
            string.IsNullOrWhiteSpace(reason) ? "—" : reason.Trim());

    private string ToAttachmentErrorMessage(Exception ex)
    {
        if (ex.Message.Contains("too large", StringComparison.OrdinalIgnoreCase))
        {
            return GetString("Chat.Attach.ErrorTooLarge", "One of the selected images is too large.");
        }

        if (ex.Message.Contains("Unsupported", StringComparison.OrdinalIgnoreCase))
        {
            return GetString("Chat.Attach.ErrorUnsupported", "Only PNG, JPG, WEBP, and GIF images are supported for now.");
        }

        return string.Format(GetString("Chat.Attach.ErrorGeneric", "Failed to add attachment: {0}"), ex.Message);
    }

    private string ToChatErrorMessage(Exception ex)
    {
        if (_currentContext.Messages.Any(m => m.Attachments.Any(a => a.Kind == AttachmentKind.Image))
            && IsLikelyImageInputFailure(ex))
        {
            return GetString(
                "Chat.Error.ImageUnsupported",
                "The current model or endpoint does not support image input. Please switch the main model to a vision-capable model and try again.");
        }

        return string.Format(GetString("Chat.Error.Generic", "Error: {0}"), ex.Message);
    }

    private static bool IsLikelyImageInputFailure(Exception ex)
    {
        if (ex is ClientResultException clientException
            && clientException.Status is 400 or 415 or 422)
        {
            return true;
        }

        return ex.Message.Contains("image", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("vision", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("modal", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void ToggleAudioPlayback(ChatAttachment? attachment)
    {
        if (attachment == null || !attachment.IsAudio)
        {
            return;
        }

        // Single toggle: if this clip is playing, stop it; otherwise start it.
        if (attachment.IsPlaying)
        {
            StopAudioPlayback();
            return;
        }

        // Only one clip plays at a time — tear down whatever is running first.
        StopAudioPlayback();

        // Fire-and-forget: the command must return immediately so that the
        // generated IAsyncRelayCommand keeps CanExecute == true while the
        // system process (afplay/aplay/powershell) is running — otherwise the
        // Stop button is greyed out for the entire playback duration.
        _ = PlaySystemAudioAttachmentAsync(attachment, null);
    }

    private void StopAudioPlayback()
    {
        if (_systemAudioCts != null)
        {
            _systemAudioCts.Cancel();
            _systemAudioCts.Dispose();
            _systemAudioCts = null;
        }

        _playingAttachmentId = null;
        UpdateAudioPlayingState(null, false);
    }

    /// <summary>
    /// 回缩/分支/切换会话时统一调用：取消并重建会话级语音令牌，以中止所有在飞的语音
    /// 生成，并停止当前播放。后台生成任务自身还会做 epoch + 消息归属复检，此处取消是
    /// 即时止损（尽快掐断网络请求/系统进程）。
    /// </summary>
    private void CancelPendingAudio()
    {
        var old = _audioSessionCts;
        _audioSessionCts = new CancellationTokenSource();
        try { old.Cancel(); } catch (ObjectDisposedException) { }
        old.Dispose();
        StopAudioPlayback();
    }

    private void UpdateAudioPlayingState(string? attachmentId, bool isPlaying)
    {
        foreach (var attachment in Messages.SelectMany(m => m.Attachments).Where(a => a.IsAudio))
        {
            attachment.IsPlaying = isPlaying && attachment.Id == attachmentId;
        }
    }

    /// <summary>
    /// 用户点击气泡底部「生成语音」按钮：为该条历史/漏生成的助手消息补生成语音并播放。
    /// forcePlay=true → 无视「自动播放」开关，用户既然主动点了就直接播。
    /// </summary>
    [RelayCommand]
    private Task GenerateMessageAudioAsync(ChatMessage? message)
    {
        if (message == null || !message.CanGenerateAudio)
        {
            return Task.CompletedTask;
        }
        var epoch = Volatile.Read(ref _conversationEpoch);
        return RunAudioGenerationAsync(message, epoch, forcePlay: true);
    }

    /// <summary>
    /// 后台生成助手语音（TTS），与发送态(IsSending)解耦：文本回复结束后异步进行，
    /// 期间用户可正常发送/回缩/分支。多条消息的语音可并发生成（不再单飞互斥，
    /// 因此发送新消息不会掐掉上一条正在生成的语音）。完成时若会话已切换(epoch 变)、
    /// 该消息已被回缩/分支移除，或本次生成被会话级取消，则丢弃音频（删除已落盘文件），
    /// 不挂载、不播放。
    /// </summary>
    /// <param name="forcePlay">true=用户手动点击，生成后直接播放；false=自动流程，仅在开启自动播放且该消息仍是最新回复时播放。</param>
    private async Task RunAudioGenerationAsync(ChatMessage assistantMsg, int epoch, bool forcePlay)
    {
        if (_chatService == null || _configService == null)
        {
            return;
        }

        AppConfig config;
        try
        {
            config = _configService.Load();
        }
        catch
        {
            return;
        }

        if (!config.ChatAudioEnabled)
        {
            return;
        }

        var text = assistantMsg.Content;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // 与会话级令牌联动：回缩/分支/切换会话会取消该令牌，从而中止所有在飞生成；
        // 但同一时刻的多条生成彼此独立、并发进行。
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_audioSessionCts.Token);

        assistantMsg.IsGeneratingAudio = true;
        try
        {
            var (attachment, errorMessage) = await _chatService.GenerateAssistantSpeechAsync(text, linkedCts.Token);

            // 生成期间发生了回缩/分支/会话切换：丢弃产物，绝不挂到已失效的消息/会话。
            if (linkedCts.IsCancellationRequested
                || !IsCurrentConversationEpoch(epoch)
                || !Messages.Contains(assistantMsg))
            {
                if (attachment != null)
                {
                    _attachmentStoreService?.DeleteStoredAttachment(attachment);
                }
                return;
            }

            if (attachment != null)
            {
                assistantMsg.Attachments.Add(attachment);
                assistantMsg.NotifyAttachmentsChanged();
                // 把音频并入持久化上下文（UpdateConversationContext 从 Messages 重建）。
                UpdateConversationContext();

                if (forcePlay)
                {
                    // 手动生成：无条件播放（用户明确点了「生成语音」）。
                    StopAudioPlayback();
                    _ = PlaySystemAudioAttachmentAsync(attachment, assistantMsg);
                }
                else if (ReferenceEquals(Messages.LastOrDefault(), assistantMsg))
                {
                    // 自动生成：仅当该消息仍是最新回复时才自动播放，避免旧回复的
                    // 语音在用户已发出新消息后回来抢占播放。
                    TryAutoPlayAssistantAudio(attachment, assistantMsg);
                }
            }
            else if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                assistantMsg.AudioErrorMessage = errorMessage;
            }
        }
        catch (OperationCanceledException)
        {
            // 回缩/分支/切换会话触发的取消，属预期，静默。
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Background generation of assistant voice failed");
        }
        finally
        {
            assistantMsg.IsGeneratingAudio = false;
        }
    }

    private void TryAutoPlayAssistantAudio(ChatAttachment attachment, ChatMessage message)
    {
        if (_configService == null)
        {
            return;
        }

        try
        {
            var config = _configService.Load();
            if (!config.ChatAudioEnabled || !config.ChatAudioAutoPlay)
            {
                return;
            }

            _ = PlaySystemAudioAttachmentAsync(attachment, message);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Auto-play of assistant audio failed");
            message.AudioErrorMessage = GetString("Chat.Audio.PlaybackFailed", "Failed to start audio playback.");
        }
    }

    private async Task PlaySystemAudioAttachmentAsync(ChatAttachment attachment, ChatMessage? message)
    {
        if (_systemAudioService?.IsSupported != true)
        {
            if (message != null)
            {
                message.AudioErrorMessage = GetString("Chat.Audio.PlaybackUnavailable", "Audio playback is unavailable on this device.");
            }
            return;
        }

        var cts = new CancellationTokenSource();
        var id = attachment.Id;
        _systemAudioCts = cts;
        _playingAttachmentId = id;
        UpdateAudioPlayingState(id, true);
        try
        {
            var result = await _systemAudioService.PlayFileAsync(attachment.StoredPath, cts.Token);
            if (!result.Success && !cts.IsCancellationRequested)
            {
                var owner = message ?? Messages.FirstOrDefault(m => m.Attachments.Contains(attachment));
                if (owner != null)
                {
                    owner.AudioErrorMessage = string.Format(
                        GetString("Chat.Audio.PlaybackFailedDetail", "Failed to play system audio: {0}"),
                        result.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // User pressed Stop or a new clip took over — expected, swallow.
        }
        finally
        {
            if (_systemAudioCts == cts)
            {
                _systemAudioCts.Dispose();
                _systemAudioCts = null;
            }

            // Only clear the playing state if *this* clip is still the active
            // one. If a new clip started while we were cancelled/completing,
            // its IsPlaying=true must not be clobbered.
            if (_playingAttachmentId == id)
            {
                _playingAttachmentId = null;
                UpdateAudioPlayingState(id, false);
            }
        }
    }

    private void DeleteMessageAttachments(ChatMessage message)
    {
        if (_attachmentStoreService == null)
        {
            return;
        }

        var attachments = message.Attachments.ToList();
        foreach (var attachment in attachments)
        {
            _attachmentStoreService.DeleteStoredAttachment(attachment);
        }

        ReleaseAttachmentPreviews(attachments);
    }

    private static void ReleaseAttachmentPreviews(IEnumerable<ChatAttachment> attachments)
    {
        var previews = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var attachment in attachments)
        {
            if (attachment.PreviewImage is { } preview)
            {
                previews.Add(preview);
                attachment.PreviewImage = null;
            }
        }

        foreach (var preview in previews.OfType<IDisposable>())
        {
            preview.Dispose();
        }
    }

    private static ChatAttachment CloneAttachmentForMessage(ChatAttachment attachment)
    {
        return ConversationPersistenceHelper.CloneAttachment(attachment);
    }

    private void EnsureSegmentLayout(ChatMessage message)
    {
        if (message.Segments.Count > 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            message.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = message.Content
            });
            // 本轮正文已经有段承载：工具轮封口时不要再补一份。
            _activeTextMaterialized = true;
        }

        message.NotifySegmentsChanged();
    }

    private void AppendAssistantMarkdownSegment(ChatMessage message, string contentDelta)
    {
        if (message.Segments.Count == 0)
        {
            return;
        }

        _activeTextMaterialized = true;

        // 工具轮刚封口：本段正文另起一个 Markdown 段，避免与上一轮文本拼接成一段
        if (_forceNewAssistantTextSegment)
        {
            _forceNewAssistantTextSegment = false;
            message.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = contentDelta
            });
            message.NotifySegmentsChanged();
            return;
        }

        var lastSegment = message.Segments[^1];
        if (lastSegment.IsMarkdown)
        {
            lastSegment.Text += contentDelta;
            return;
        }

        // 末尾是思考段/工具段（正文之后又插了别的）：正文另起一段接在后面，保持时间顺序。
        message.Segments.Add(new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Markdown,
            Text = contentDelta
        });
        message.NotifySegmentsChanged();
    }

    // 为本轮工具调用追加「执行中」卡片（每个工具一张）。
    private void AddToolCallEntries(ChatMessage message, string? toolCallsJson)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson))
        {
            return;
        }

        try
        {
            var toolCalls = System.Text.Json.Nodes.JsonNode.Parse(toolCallsJson)?.AsArray();
            if (toolCalls == null)
            {
                return;
            }

            ChatMessageSegment? group = null;
            string? firstToolName = null;

            foreach (var node in toolCalls)
            {
                if (node == null)
                {
                    continue;
                }

                var name = node["FunctionName"]?.ToString() ?? string.Empty;
                var id = node["Id"]?.ToString();
                var arguments = node["Arguments"]?.ToString();
                firstToolName ??= name;

                group ??= AppendToolCallGroup(message);
                var nowUtc = DateTimeOffset.UtcNow;
                var entry = new ToolCallEntry
                {
                    ToolCallId = id,
                    Name = name,
                    Summary = ToolCallDisplay.Summarize(name, arguments, _localizationService),
                    Arguments = ToolCallDisplay.PrettyArguments(arguments),
                    Status = ToolCallStatus.Running,
                    StartedAtUtc = nowUtc,
                    LastOutputAtUtc = nowUtc
                };

                if (_liveTaskStreams != null && !string.IsNullOrEmpty(id)
                    && _liveTaskStreams.GetRunByToolCallId(id) is { } existingRun)
                {
                    entry.AttachLiveMonitorHandler(existingRun.RunId, RequestOpenTerminalMonitor);
                    entry.StartedAtUtc = existingRun.StartedAtUtc;
                    entry.LastOutputAtUtc = existingRun.LastOutputAtUtc;
                    if (!existingRun.IsTerminal && !string.IsNullOrEmpty(existingRun.TailPreview))
                        entry.LiveTailText = existingRun.TailPreview;
                }

                group.ToolCalls.Add(entry);
                TrackRunningToolEntry(entry);
            }

            if (group != null)
            {
                message.NotifySegmentsChanged();
                Pet.BeginTool(firstToolName);
            }
        }
        catch
        {
            // 工具调用 JSON 异常时跳过卡片渲染，不影响主流程
        }
    }

    private void RefreshToolCallSummaries()
    {
        foreach (var entry in Messages
                     .SelectMany(message => message.Segments)
                     .Where(segment => segment.IsToolCallGroup)
                     .SelectMany(segment => segment.ToolCalls))
        {
            entry.Summary = ToolCallDisplay.Summarize(entry.Name, entry.Arguments, _localizationService);
        }
    }

    // 每一轮工具调用都新建一个组并追加到段尾：段的先后就是回合的先后，
    // 于是「这段正文之后调了这些工具、然后才有下一段正文」在界面上是直读的。
    private static ChatMessageSegment AppendToolCallGroup(ChatMessage message)
    {
        var group = new ChatMessageSegment { Kind = ChatMessageSegmentKind.ToolCallGroup };
        message.Segments.Add(group);
        return group;
    }

    // 新一轮推理开始：追加一个思考段。正文可能已经流在 Content 里而尚未建段
    // （首轮 AppendAssistantMarkdownSegment 会跳过建段），此时必须先固化成 Markdown 段——
    // 一旦有了任何 segment，UsesSegmentLayout 就为真、legacy 渲染器关闭，
    // 已经流出来的正文会当场从界面消失。
    private ChatMessageSegment AppendReasoningSegment(ChatMessage message, string text, bool expanded, bool appending = false)
    {
        EnsureSegmentLayout(message);

        var segment = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Reasoning,
            Text = text,
            IsAppending = appending,
            IsExpanded = expanded
        };

        message.Segments.Add(segment);
        message.NotifySegmentsChanged();
        return segment;
    }

    // 工具结果回填到对应项：按 ToolCallId 匹配，标记成功/失败并填入结果预览。
    private bool? CompleteToolCallEntry(ChatMessage message, string? toolCallId, string toolName, string? resultJson)
    {
        ToolCallEntry? entry = null;
        foreach (var seg in message.Segments)
        {
            if (!seg.IsToolCallGroup)
            {
                continue;
            }

            entry = seg.ToolCalls.FirstOrDefault(t =>
                !string.IsNullOrEmpty(t.ToolCallId) && t.ToolCallId == toolCallId);
            if (entry != null)
            {
                break;
            }
        }

        // 兜底：没有 Id 匹配时，取第一项仍在执行中的同名调用
        entry ??= message.Segments
            .Where(s => s.IsToolCallGroup)
            .SelectMany(s => s.ToolCalls)
            .FirstOrDefault(t => t.IsRunning && (string.IsNullOrEmpty(toolName) || t.Name == toolName));

        if (entry == null)
        {
            return null;
        }

        var (success, preview) = ToolCallDisplay.ParseResult(entry.Name, resultJson);
        entry.Status = success ? ToolCallStatus.Success : ToolCallStatus.Failed;
        entry.Result = preview;
        FinalizeToolEntryLiveState(entry);
        return success;
    }

    private void RequestOpenTerminalMonitor(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return;
        TerminalMonitorRequested?.Invoke(this, runId);
    }

    private void TrackRunningToolEntry(ToolCallEntry entry)
    {
        if (!_runningToolEntries.Contains(entry))
            _runningToolEntries.Add(entry);
        EnsureRunningToolElapsedTimer();
    }

    private void FinalizeToolEntryLiveState(ToolCallEntry entry)
    {
        _runningToolEntries.Remove(entry);
        entry.LiveTailText = string.Empty;
        entry.SilenceHintText = string.Empty;
        if (entry.StartedAtUtc is { } started)
        {
            var elapsed = DateTimeOffset.UtcNow - started;
            entry.ElapsedText = elapsed.TotalSeconds >= 2
                ? TerminalMonitorViewModel.FormatDuration(elapsed)
                : string.Empty;
        }
        if (string.IsNullOrWhiteSpace(entry.LiveRunId)
            && !string.IsNullOrEmpty(entry.ToolCallId)
            && _liveTaskStreams?.GetRunByToolCallId(entry.ToolCallId) is { } snap)
        {
            entry.AttachLiveMonitorHandler(snap.RunId, RequestOpenTerminalMonitor);
        }
        if (_runningToolEntries.Count == 0)
            _runningToolElapsedTimer?.Stop();
    }

    private void EnsureRunningToolElapsedTimer()
    {
        if (_disposed || _runningToolEntries.Count == 0) return;
        if (_runningToolElapsedTimer == null)
        {
            _runningToolElapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _runningToolElapsedTimer.Tick += OnRunningToolElapsedTick;
        }
        if (!_runningToolElapsedTimer.IsEnabled)
            _runningToolElapsedTimer.Start();
    }

    private void OnRunningToolElapsedTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _runningToolElapsedTimer?.Stop();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        for (var i = _runningToolEntries.Count - 1; i >= 0; i--)
        {
            var entry = _runningToolEntries[i];
            if (!entry.IsRunning)
            {
                _runningToolEntries.RemoveAt(i);
                continue;
            }

            if (entry.StartedAtUtc is { } started)
            {
                var elapsed = now - started;
                if (elapsed.TotalSeconds >= 2)
                    entry.ElapsedText = TerminalMonitorViewModel.FormatDuration(elapsed);
            }

            if (!string.IsNullOrWhiteSpace(entry.LiveRunId) && entry.LastOutputAtUtc is { } lastOut)
            {
                var silent = now - lastOut;
                entry.SilenceHintText = silent.TotalSeconds >= 30
                    ? string.Format(GetString("Tool.LiveSilenceHint", "No output for {0}"), TerminalMonitorViewModel.FormatDuration(silent))
                    : string.Empty;
            }
        }

        if (_runningToolEntries.Count == 0)
            _runningToolElapsedTimer?.Stop();
    }

    private void OnLiveTaskTailUpdated(object? sender, LiveTaskTailUpdate update)
    {
        if (_disposed) return;
        if (!string.Equals(update.ConversationId, _conversationId, StringComparison.Ordinal))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !string.Equals(update.ConversationId, _conversationId, StringComparison.Ordinal))
                return;

            ToolCallEntry? match = null;
            if (!string.IsNullOrEmpty(update.ToolCallId))
            {
                match = _runningToolEntries.FirstOrDefault(e =>
                    string.Equals(e.ToolCallId, update.ToolCallId, StringComparison.Ordinal));
                if (match == null)
                {
                    for (var i = Messages.Count - 1; i >= 0 && match == null; i--)
                    {
                        var msg = Messages[i];
                        if (!string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase)) continue;
                        match = msg.Segments
                            .Where(s => s.IsToolCallGroup)
                            .SelectMany(s => s.ToolCalls)
                            .FirstOrDefault(e => string.Equals(e.ToolCallId, update.ToolCallId, StringComparison.Ordinal));
                    }
                }
            }

            if (match != null)
            {
                if (!string.Equals(match.LiveRunId, update.RunId, StringComparison.Ordinal) || !match.CanPinToMonitor)
                    match.AttachLiveMonitorHandler(update.RunId, RequestOpenTerminalMonitor);
                match.LastOutputAtUtc = update.LastOutputAtUtc;
                if (match.IsRunning && update.State == LiveTaskRunState.Running)
                {
                    match.LiveTailText = update.TailPreview;
                    match.SilenceHintText = string.Empty;
                }
                else
                {
                    match.LiveTailText = string.Empty;
                    match.SilenceHintText = string.Empty;
                }
            }
        }, DispatcherPriority.Background);
    }

    // 结束思考流式态：必须先收起再关闭 IsAppending，避免先解除 MaxHeight 全展开、下一拍又被折叠的闪烁。
    private static void FinishReasoningStreaming(ChatMessageSegment segment)
    {
        if (!segment.UserToggled)
        {
            segment.IsExpanded = false;
        }

        segment.IsAppending = false;
    }

    // 本回合推理收尾：收起（除非用户手动展开过）并停灯泡。返回 null，让调用方顺手清空活动段。
    private static ChatMessageSegment? EndReasoningRound(ChatMessageSegment? segment)
    {
        if (segment == null)
        {
            return null;
        }

        FinishReasoningStreaming(segment);
        return null;
    }

    // 回复结束：收起仍展开着的思考段（尊重用户已手动展开的意愿），并停掉灯泡动画。
    // 工具行本来就默认收起，无需处理。
    private static void CollapseStreamingReasoning(ChatMessage message)
    {
        foreach (var seg in message.Segments)
        {
            if (!seg.IsReasoning)
            {
                continue;
            }

            FinishReasoningStreaming(seg);
        }
    }

    // 中间消息（tool_call / tool）插入到活动气泡之前，保证最终回复气泡始终在 Messages 末尾。
    private void InsertBeforeActiveBubble(ChatMessage active, ChatMessage msg)
    {
        int idx = Messages.IndexOf(active);
        if (idx < 0)
        {
            // 兜底：活动气泡已被清理（理论上不应发生于流式期间）。
            Messages.Add(msg);
        }
        else
        {
            Messages.Insert(idx, msg);
        }
    }

    // 工具轮封口：把本轮流式出的「阶段性正文」固化为可见 Markdown 段（避免随后续轮被覆盖），
    // 然后清空活动气泡的 Content/Reasoning。
    // 清空的原因仅是上下文去重——该正文已随隐藏的 tool_call 消息进入上下文（见 UpdateConversationContext），
    // 保留 Content 会让其重复计入；但可见的 Markdown 段必须保留，否则阶段性回复会从界面消失。
    private void CommitActiveBubbleRound(ChatMessage bubble)
    {
        if (!string.IsNullOrWhiteSpace(bubble.Content) && !_activeTextMaterialized)
        {
            // 首轮（流式时 Segments 还为空，AppendAssistantMarkdownSegment 会跳过建段）：补建一段承载前导正文。
            // 判据是「这段正文有没有进过 Markdown 段」而不是「最后一段是不是 Markdown」：
            // 正文之后又来一段思考时，最后一段是思考段，按位置判断会把正文再补一份。
            bubble.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = bubble.Content
            });
        }

        bubble.Content = string.Empty;
        _activeTextMaterialized = false;
        // 推理文本不清空：它是给模型回放的累计副本（CommitActiveBubbleRound 只固化正文段）。
        // 下一段正文另起一段：本轮工具段通常已天然隔开，但工具 JSON 解析失败时不会有工具段，
        // 这个标志是那种情况下的保底，避免两轮正文被拼成一段。
        _forceNewAssistantTextSegment = true;
        bubble.NotifySegmentsChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        App.ThemeChanged -= OnThemeChanged;
        Messages.CollectionChanged -= OnMessagesCollectionChanged;
        PendingAttachments.CollectionChanged -= OnPendingAttachmentsCollectionChanged;

        if (_localizationService != null)
            _localizationService.LanguageChanged -= OnLanguageChanged;
        if (_tokenService is INotifyPropertyChanged tokenNotify)
            tokenNotify.PropertyChanged -= OnTokenServicePropertyChanged;
        if (_configService != null)
            _configService.ConfigChanged -= OnConfigChanged;
        if (_executionTimelines != null)
            _executionTimelines.EnabledChanged -= OnExecutionTimelineEnabledChanged;
        if (_contextPolicyProvider != null)
            _contextPolicyProvider.EffectivePolicyChanged -= OnEffectivePolicyChanged;
        if (_liveTaskStreams != null)
            _liveTaskStreams.TailUpdated -= OnLiveTaskTailUpdated;
        if (_runningToolElapsedTimer != null)
        {
            _runningToolElapsedTimer.Stop();
            _runningToolElapsedTimer.Tick -= OnRunningToolElapsedTick;
            _runningToolElapsedTimer = null;
        }
        _runningToolEntries.Clear();
        if (Orchestrator != null)
        {
            Orchestrator.ActiveAgents.CollectionChanged -= OnActiveSubAgentsChanged;
            foreach (var agent in Orchestrator.ActiveAgents)
                agent.PropertyChanged -= OnSubAgentStatePropertyChanged;
        }

        _subAgentClearTimer?.Stop();
        _subAgentClearTimer = null;
        DisarmStopEscape();
        _stopEscapeTimer = null;
        PromptQueue.Clear();
        StopAllConversationBackgroundJobs(_conversationId);
        BackgroundJobs.Dispose();
        _taskPlanService?.ClearPlan(_conversationId);
        TaskPlan.Dispose();
        Pet.FilesDropped -= OnPetFilesDropped;
        Pet.HideRequested -= OnPetHideRequested;
        Pet.Dispose();
        ComposerCommands.ChipsChanged -= OnComposerChipsChanged;
        ComposerCommands.Dispose();

        _responseCts?.Cancel();
        _responseCts?.Dispose();
        _responseCts = null;

        _rawContextCts?.Cancel();
        _rawContextCts = null;

        _screenshotBackgroundPollCts?.Cancel();
        _screenshotBackgroundPollCts = null;

        try { _audioSessionCts.Cancel(); } catch (ObjectDisposedException) { }
        _audioSessionCts.Dispose();
        StopAudioPlayback();

        foreach (var preview in _visiblePreviews.Values.ToArray()) preview.Close();
        ReleaseAttachmentPreviews(
            Messages.SelectMany(message => message.Attachments)
                .Concat(PendingAttachments));
    }
}

/// <summary>上下文检查器「当前摘要」页展示的保留用户原话条目（隐藏内部协议长度前缀）。</summary>
public sealed record SummaryUserRequestItem(string Text, string TruncatedNote)
{
    public bool HasTruncatedNote => !string.IsNullOrEmpty(TruncatedNote);
}
