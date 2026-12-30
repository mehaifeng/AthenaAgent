using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

/// <summary>Glaux 对话滚底请求参数：区分强行吸底（打开/切换/发送）与跟随吸底（流式增量/主动推送）。</summary>
public sealed class GlauxScrollRequestEventArgs(bool forcePin) : EventArgs
{
    public bool ForcePin { get; } = forcePin;
}

public sealed partial class GlauxMessageItemViewModel : ObservableObject
{
    public long SeqId { get; }
    public string Id { get; }
    public string Role { get; }
    public GlauxMessageKind Kind { get; }
    public GlauxTriggerSource TriggerSource { get; }
    public DateTimeOffset TimestampUtc { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContent))]
    private string _content;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolSummary))]
    private string _toolStatusSummary;

    [ObservableProperty]
    private bool _showTimeDivider;

    [ObservableProperty]
    private string _timeDividerText = string.Empty;

    [ObservableProperty]
    private bool _isProcessing;

    [ObservableProperty]
    private string _activeActivityText = string.Empty;

    [ObservableProperty]
    private bool _isStopped;

    public ObservableCollection<ChatAttachment> Attachments { get; } = new();

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasToolSummary => !string.IsNullOrWhiteSpace(ToolStatusSummary);
    public bool HasSourceTag => TriggerSource != GlauxTriggerSource.UserChat;

    public string SourceTagText => TriggerSource switch
    {
        GlauxTriggerSource.ProactiveExploration => "自主发现",
        GlauxTriggerSource.ScheduledTask => "定时任务",
        GlauxTriggerSource.SystemEvent => "系统变化",
        _ => string.Empty
    };

    public string TimestampText => TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    public GlauxMessageItemViewModel(GlauxMessageRecord record, ILocalizationService? localizationService = null)
    {
        SeqId = record.SeqId;
        Id = record.Id;
        Role = record.Role;
        Kind = record.Kind;
        TriggerSource = record.TriggerSource;
        TimestampUtc = record.TimestampUtc;
        _content = record.Content ?? string.Empty;
        _toolStatusSummary = GlauxActivityFormatter.FormatPersistedToolSummary(record.ToolCallsJson, localizationService);
        foreach (var attachment in GlauxMessageMetadata.ParseAttachments(record.MetadataJson))
        {
            Attachments.Add(attachment);
        }
    }

    public GlauxMessageItemViewModel(
        string id,
        string role,
        string content,
        GlauxTriggerSource source = GlauxTriggerSource.UserChat,
        DateTimeOffset? timestampUtc = null,
        IEnumerable<ChatAttachment>? attachments = null)
    {
        SeqId = long.MaxValue;
        Id = id;
        Role = role;
        Kind = role == "user" ? GlauxMessageKind.User : GlauxMessageKind.Assistant;
        TriggerSource = source;
        TimestampUtc = timestampUtc ?? DateTimeOffset.UtcNow;
        _content = content;
        _toolStatusSummary = string.Empty;
        if (attachments != null)
        {
            foreach (var attachment in attachments)
            {
                Attachments.Add(attachment);
            }
        }
    }
}

/// <summary>
/// Glaux 纯净单栏模态弹窗与左下角入口视图模型：
/// - 专注永续对话流、初次确认、久别唤醒、标题栏小鸮登场交接、长间隔时间线分隔、单行实时人话状态与未读消息提醒；
/// - 彻底移除所有侧边栏抽屉、配置开关与重型工具卡片容器，保持个人助理简洁通透的阅读体验。
/// </summary>
public partial class GlauxModalViewModel : ObservableObject, IDisposable
{
    private const int InitialPageSize = 50;
    private const int ActivityDebounceMs = 200;
    internal static readonly TimeSpan TimelineDividerGap = TimeSpan.FromMinutes(30);

    private readonly IConfigService _configService;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAgentService _agentService;
    private readonly IGlauxVoiceService? _voiceService;
    private readonly IAttachmentStoreService? _attachmentStoreService;
    private readonly IUserInteractionService? _userInteractionService;
    private readonly IGlauxSessionOrchestrator? _orchestrator;
    private readonly ILocalizationService? _localizationService;
    private readonly ILogger _logger;

    private readonly List<ActiveToolSlot> _activeToolSlots = new();
    private DispatcherTimer? _activityElapsedTimer;
    private GlauxMessageItemViewModel? _activeTurnAssistant;
    private string _stageBaseLabel = string.Empty;
    private DateTimeOffset _stageStartedAtUtc;
    private CancellationTokenSource? _activityDebounceCts;
    private long _lastActivityAppliedTickMs;

    private bool _disposed;
    private long? _oldestLoadedSeqId;
    private bool _hasMoreHistory;
    private bool _initialHistoryLoaded;
    private bool _hasPlayedSessionLaunchEntrance;

    private sealed class ActiveToolSlot(string? toolCallId, string toolName, string baseLabel, DateTimeOffset startedAtUtc)
    {
        public string? ToolCallId { get; } = toolCallId;
        public string ToolName { get; } = toolName;
        public string BaseLabel { get; set; } = baseLabel;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
    }

    /// <summary>通知视图层播放对应猫头鹰动画（"land" / "hero-land" / "wake" / "header-entrance" / "live"）。</summary>
    public event EventHandler<string>? AvatarSequenceRequested;

    /// <summary>通知视图层滚动到底部。</summary>
    public event EventHandler? ScrollToBottomRequested;

    /// <summary>通知视图层即将在列表头部插入更早历史记录，避免自动吸底把视口拉回底部。</summary>
    internal event EventHandler? OlderHistoryPrepending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConfirmationFlow))]
    [NotifyPropertyChangedFor(nameof(ShowChatFlow))]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderOwl))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConfirmationFlow))]
    [NotifyPropertyChangedFor(nameof(ShowChatFlow))]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderOwl))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    private bool _isFullAutonomyConfirmed;

    [ObservableProperty]
    private bool _isConfirmationCardVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderOwl))]
    private bool _isLaunchLandingAnimating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderOwl))]
    private bool _isWakeUpAnimating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCornerBusy))]
    [NotifyPropertyChangedFor(nameof(CanAcceptAttachments))]
    private bool _isSending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCornerBusy))]
    private bool _isBackgroundBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadMessages))]
    private int _unreadMessageCount;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusNotice))]
    private string _statusNotice = string.Empty;

    [ObservableProperty]
    private bool _isRecordingVoice;

    [ObservableProperty]
    private bool _canLoadOlderHistory;

    [ObservableProperty]
    private bool _isGlauxEntryEnabled = true;

    public ObservableCollection<GlauxMessageItemViewModel> Messages { get; } = new();
    public ObservableCollection<ChatAttachment> PendingAttachments { get; } = new();

    public bool ShowConfirmationFlow => IsOpen && !IsFullAutonomyConfirmed;
    public bool ShowChatFlow => IsOpen && IsFullAutonomyConfirmed;
    public bool ShowHeroEmptyStage => ShowChatFlow && (Messages.Count == 0 || IsLaunchLandingAnimating || IsWakeUpAnimating);
    public bool ShowMessageList => ShowChatFlow && Messages.Count > 0 && !IsLaunchLandingAnimating && !IsWakeUpAnimating;

    /// <summary>首次进入/无消息/启动落地/久别唤醒大舞台时标题栏无小鸮；进入对话流后标题栏小鸮登场。</summary>
    public bool ShowHeaderOwl => ShowMessageList;

    public bool ShowCornerBusy => IsSending || IsBackgroundBusy;
    public bool HasUnreadMessages => UnreadMessageCount > 0;
    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(StatusNotice);
    public bool HasPendingAttachments => PendingAttachments.Count > 0;
    public bool CanAcceptAttachments => !IsSending && IsFullAutonomyConfirmed;

    public GlauxModalViewModel(
        IConfigService configService,
        IGlauxThreadStore threadStore,
        IGlauxAgentService agentService,
        ILogger logger,
        IGlauxVoiceService? voiceService = null,
        IAttachmentStoreService? attachmentStoreService = null,
        IUserInteractionService? userInteractionService = null,
        IGlauxSessionOrchestrator? orchestrator = null,
        ILocalizationService? localizationService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _agentService = agentService ?? throw new ArgumentNullException(nameof(agentService));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxModalViewModel>();
        _voiceService = voiceService;
        _attachmentStoreService = attachmentStoreService;
        _userInteractionService = userInteractionService;
        _orchestrator = orchestrator;
        _localizationService = localizationService;

        PendingAttachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasPendingAttachments));

        SyncFromConfig();

        _agentService.BusyChanged += OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived += OnProactiveMessageArrived;
        if (_orchestrator != null)
            _orchestrator.DispatchProgressChanged += OnDispatchProgressChanged;
    }

    public void SyncFromConfig()
    {
        var g = _configService.Load().Glaux;
        IsGlauxEntryEnabled = g.Enabled;
        IsFullAutonomyConfirmed = g.FullAutonomyConfirmed;
    }

    [RelayCommand]
    public async Task OpenAsync()
    {
        SyncFromConfig();
        UnreadMessageCount = 0;
        StatusNotice = string.Empty;

        if (!IsFullAutonomyConfirmed)
        {
            IsConfirmationCardVisible = false;
            IsLaunchLandingAnimating = false;
            IsWakeUpAnimating = false;
            IsOpen = true;
            NotifyStageVisibilityChanged();
            AvatarSequenceRequested?.Invoke(this, "land");
            return;
        }

        if (!_initialHistoryLoaded)
        {
            await LoadLatestHistoryAsync();
        }

        var wasOpen = IsOpen;
        var shouldLaunchLand = !_hasPlayedSessionLaunchEntrance;
        _hasPlayedSessionLaunchEntrance = true;

        if (shouldLaunchLand)
        {
            IsLaunchLandingAnimating = true;
            IsWakeUpAnimating = false;
            IsOpen = true;
            NotifyStageVisibilityChanged();
            AvatarSequenceRequested?.Invoke(this, "hero-land");
            return;
        }

        var g = _configService.Load().Glaux;
        var gapMinutes = Math.Max(1, g.WakeUpGapMinutes);
        var shouldWake = !wasOpen
                         && g.LastClosedAtUtc.HasValue
                         && (DateTimeOffset.UtcNow - g.LastClosedAtUtc.Value).TotalMinutes >= gapMinutes;

        IsLaunchLandingAnimating = false;
        IsWakeUpAnimating = shouldWake;
        IsOpen = true;
        NotifyStageVisibilityChanged();

        AvatarSequenceRequested?.Invoke(this, shouldWake ? "wake" : "live");
        if (!shouldWake && Messages.Count > 0)
        {
            RequestScrollToBottom(forcePin: true);
        }
    }

    /// <summary>携带一条外部上下文指令直接打开 Glaux（例如侧栏会话右键「交给 Glaux 跟进」）。</summary>
    public async Task OpenWithPrefillAsync(string prefillPrompt)
    {
        await OpenAsync();
        if (!string.IsNullOrWhiteSpace(prefillPrompt))
        {
            InputText = prefillPrompt.Trim();
        }
    }

    [RelayCommand]
    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        IsLaunchLandingAnimating = false;
        IsWakeUpAnimating = false;

        if (IsFullAutonomyConfirmed)
        {
            try
            {
                var config = _configService.Load();
                config.Glaux.LastClosedAtUtc = DateTimeOffset.UtcNow;
                _ = PersistLastClosedAsync(config);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to persist Glaux LastClosedAtUtc");
            }
        }
    }

    private async Task PersistLastClosedAsync(AppConfig config)
    {
        try
        {
            await _configService.SaveAsync(config).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to save Glaux LastClosedAtUtc");
        }
    }

    /// <summary>由视图层在「飞入落地」或「醒来」动画播放完成时回调。</summary>
    public void OnAvatarSequenceCompleted(string sequenceKey)
    {
        if (string.Equals(sequenceKey, "land", StringComparison.Ordinal))
        {
            if (!IsFullAutonomyConfirmed)
            {
                IsConfirmationCardVisible = true;
                return;
            }

            if (IsLaunchLandingAnimating)
            {
                CompleteHeroStageTransition();
            }
            return;
        }

        if (string.Equals(sequenceKey, "wake", StringComparison.Ordinal) && IsWakeUpAnimating)
        {
            CompleteHeroStageTransition();
        }
    }

    private void CompleteHeroStageTransition()
    {
        var willShowHeaderOwl = IsOpen && IsFullAutonomyConfirmed && Messages.Count > 0;
        var shouldAnimateHeader = willShowHeaderOwl && !ShowHeaderOwl;
        if (shouldAnimateHeader)
        {
            // 必须在 ShowHeaderOwl 变为 true 之前同步起播，避免视图层 PropertyChanged 抢先 Snap 到终点
            AvatarSequenceRequested?.Invoke(this, "header-entrance");
        }

        IsLaunchLandingAnimating = false;
        IsWakeUpAnimating = false;
        NotifyStageVisibilityChanged();

        if (Messages.Count > 0)
        {
            RequestScrollToBottom(forcePin: true);
        }
    }

    [RelayCommand]
    public async Task ConfirmFullAutonomyAsync()
    {
        var config = _configService.Load();
        config.Glaux.FullAutonomyConfirmed = true;
        config.Glaux.FullAutonomyConfirmedAtUtc = DateTimeOffset.UtcNow;
        await _configService.SaveAsync(config);

        _hasPlayedSessionLaunchEntrance = true;

        if (!_initialHistoryLoaded)
        {
            await LoadLatestHistoryAsync();
        }

        var shouldAnimateHeader = IsOpen && Messages.Count > 0 && !ShowHeaderOwl;
        if (shouldAnimateHeader)
        {
            AvatarSequenceRequested?.Invoke(this, "header-entrance");
        }

        IsFullAutonomyConfirmed = true;
        IsConfirmationCardVisible = false;
        IsLaunchLandingAnimating = false;
        IsWakeUpAnimating = false;

        NotifyStageVisibilityChanged();
        if (Messages.Count > 0)
        {
            RequestScrollToBottom(forcePin: true);
        }
        else
        {
            AvatarSequenceRequested?.Invoke(this, "live");
        }
    }

    [RelayCommand]
    public void ClearStatusNotice() => StatusNotice = string.Empty;

    public async Task AddStorageFilesAsync(IEnumerable<IStorageFile> files)
    {
        if (!CanAcceptAttachments) return;
        if (_attachmentStoreService == null)
        {
            StatusNotice = "附件服务当前不可用。";
            return;
        }

        try
        {
            var imported = await _attachmentStoreService.ImportFilesAsync(files);
            foreach (var attachment in imported)
            {
                PendingAttachments.Add(attachment);
            }
            StatusNotice = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Glaux failed to add attachment");
            StatusNotice = $"附件添加失败：{ex.Message}";
        }
    }

    public async Task AddClipboardBitmapAsync(Bitmap bitmap)
    {
        if (!CanAcceptAttachments) return;
        if (_attachmentStoreService == null)
        {
            StatusNotice = "附件服务当前不可用。";
            return;
        }

        try
        {
            var attachment = await _attachmentStoreService.ImportBitmapAsync(
                bitmap,
                $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            PendingAttachments.Add(attachment);
            StatusNotice = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Glaux failed to paste image");
            StatusNotice = $"粘贴图片失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public void RemovePendingAttachment(ChatAttachment? attachment)
    {
        if (attachment == null) return;
        if (PendingAttachments.Remove(attachment))
        {
            _attachmentStoreService?.DeleteStoredAttachment(attachment);
            if (attachment.PreviewImage is IDisposable disposable)
            {
                attachment.PreviewImage = null;
                disposable.Dispose();
            }
            StatusNotice = string.Empty;
        }
    }

    [RelayCommand]
    public async Task OpenImageAttachmentAsync(ChatAttachment? attachment)
    {
        if (attachment is not { IsImage: true } || string.IsNullOrWhiteSpace(attachment.StoredPath))
            return;

        if (_userInteractionService != null)
        {
            await _userInteractionService.ShowImagePreviewAsync(attachment);
        }
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        var text = InputText?.Trim() ?? string.Empty;
        if ((string.IsNullOrWhiteSpace(text) && PendingAttachments.Count == 0) || IsSending || !IsFullAutonomyConfirmed)
            return;

        var shouldAnimateHeader = !ShowHeaderOwl;
        var attachmentsToSend = PendingAttachments.ToList();
        PendingAttachments.Clear();
        InputText = string.Empty;
        StatusNotice = string.Empty;
        IsSending = true;

        var nowUtc = DateTimeOffset.UtcNow;
        var userVm = new GlauxMessageItemViewModel(
            Guid.NewGuid().ToString("N"),
            "user",
            text,
            GlauxTriggerSource.UserChat,
            nowUtc,
            attachmentsToSend);
        var assistantVm = new GlauxMessageItemViewModel(Guid.NewGuid().ToString("N"), "assistant", string.Empty, GlauxTriggerSource.UserChat, nowUtc)
        {
            IsProcessing = true,
            ActiveActivityText = "正在思考…"
        };
        Messages.Add(userVm);
        Messages.Add(assistantVm);
        RefreshTimelineDividers();

        // 标题栏小鸮尚未登场时：先启动标题右移 500ms + 左侧探头走入的过渡动画，再切换大舞台可见性，避免首帧闪跳
        if (shouldAnimateHeader)
        {
            AvatarSequenceRequested?.Invoke(this, "header-entrance");
        }
        IsLaunchLandingAnimating = false;
        IsWakeUpAnimating = false;
        NotifyStageVisibilityChanged();
        RequestScrollToBottom(forcePin: true);

        var distinctCategories = new List<string>();
        var totalToolCalls = 0;
        var isEnglish = GlauxActivityFormatter.IsEnglishLocale(_localizationService);
        var thinkingLabel = isEnglish ? "Thinking…" : "正在思考…";
        var summarizingLabel = isEnglish ? "Summarizing results…" : "正在整理结果…";
        var compactingLabel = isEnglish ? "Organizing earlier conversation memory…" : "正在整理更早的对话记忆…";

        _activeToolSlots.Clear();
        _activeTurnAssistant = assistantVm;
        _stageBaseLabel = thinkingLabel;
        _stageStartedAtUtc = nowUtc;
        _lastActivityAppliedTickMs = 0;
        assistantVm.ActiveActivityText = thinkingLabel;
        EnsureActivityElapsedTimerRunning();

        try
        {
            var result = await _agentService.SendUserMessageAsync(text, ev =>
            {
                PostToUi(() =>
                {
                    switch (ev.Kind)
                    {
                        case GlauxStreamEventKind.TextDelta when !string.IsNullOrEmpty(ev.Text):
                            assistantVm.Content += ev.Text;
                            if (_activeToolSlots.Count == 0
                                && string.Equals(_stageBaseLabel, thinkingLabel, StringComparison.Ordinal))
                            {
                                _stageBaseLabel = string.Empty;
                                SetDebouncedActivityText(assistantVm, string.Empty, immediate: true);
                            }
                            RequestScrollToBottom(forcePin: false);
                            break;
                        case GlauxStreamEventKind.ReasoningDelta:
                            if (_activeToolSlots.Count == 0 && string.IsNullOrEmpty(assistantVm.Content))
                            {
                                if (!string.Equals(_stageBaseLabel, thinkingLabel, StringComparison.Ordinal))
                                {
                                    _stageBaseLabel = thinkingLabel;
                                    _stageStartedAtUtc = DateTimeOffset.UtcNow;
                                }
                                RefreshActiveActivityDisplay(assistantVm, immediate: false);
                            }
                            break;
                        case GlauxStreamEventKind.ToolStarting when !string.IsNullOrWhiteSpace(ev.ToolName):
                        {
                            var actionLabel = GlauxActivityFormatter.FormatRunningAction(
                                ev.ToolName,
                                ev.ToolArguments,
                                isEnglish);
                            var wasIdle = _activeToolSlots.Count == 0;
                            _activeToolSlots.Add(new ActiveToolSlot(
                                ev.ToolCallId,
                                ev.ToolName,
                                actionLabel,
                                DateTimeOffset.UtcNow));
                            RefreshActiveActivityDisplay(assistantVm, immediate: wasIdle);
                            RequestScrollToBottom(forcePin: false);
                            break;
                        }
                        case GlauxStreamEventKind.ToolCompleted when !string.IsNullOrWhiteSpace(ev.ToolName):
                        {
                            totalToolCalls++;
                            var category = GlauxActivityFormatter.FormatActionCategoryName(
                                ev.ToolName,
                                ev.ToolArguments,
                                isEnglish);
                            if (!distinctCategories.Contains(category, StringComparer.Ordinal))
                                distinctCategories.Add(category);

                            var singleDetail = totalToolCalls == 1
                                ? GlauxActivityFormatter.FormatSingleStepSummary(ev.ToolName, ev.ToolArguments, isEnglish)
                                : null;
                            assistantVm.ToolStatusSummary = GlauxActivityFormatter.FormatCompletedSummary(
                                distinctCategories,
                                totalToolCalls,
                                singleDetail,
                                isEnglish);

                            RemoveCompletedToolSlot(ev.ToolCallId, ev.ToolName);
                            if (_activeToolSlots.Count == 0)
                            {
                                _stageBaseLabel = summarizingLabel;
                                _stageStartedAtUtc = DateTimeOffset.UtcNow;
                            }
                            RefreshActiveActivityDisplay(assistantVm, immediate: false);
                            RequestScrollToBottom(forcePin: false);
                            break;
                        }
                        case GlauxStreamEventKind.Compacting:
                            _stageBaseLabel = compactingLabel;
                            _stageStartedAtUtc = DateTimeOffset.UtcNow;
                            RefreshActiveActivityDisplay(assistantVm, immediate: true);
                            break;
                        case GlauxStreamEventKind.StatusMessage when !string.IsNullOrWhiteSpace(ev.Text):
                            StatusNotice = ev.Text;
                            break;
                    }
                });
            }, attachments: attachmentsToSend.Count > 0 ? attachmentsToSend : null);

            if (result.WasCancelled)
            {
                // 保留该条回复项：已有输出时「已停止」显示在回复左下方；尚无输出时直接处于原本要打印消息的位置
                assistantVm.IsStopped = true;
            }
            else if (!result.Succeeded)
            {
                if (string.IsNullOrWhiteSpace(assistantVm.Content))
                {
                    assistantVm.Content = string.IsNullOrWhiteSpace(result.Error)
                        ? "这次未能拿到回复，请检查模型配置或稍后再试。"
                        : result.Error;
                }
                else if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    StatusNotice = result.Error;
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.ReplyText) && string.IsNullOrWhiteSpace(assistantVm.Content))
            {
                assistantVm.Content = result.ReplyText;
            }

            // 若用户在等待回复期间切走关掉了 Glaux 窗口，回复落地时点亮未读提醒
            if (!IsOpen && !result.WasCancelled && !string.IsNullOrWhiteSpace(assistantVm.Content))
            {
                UnreadMessageCount++;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "GlauxModalViewModel SendAsync failed");
            StatusNotice = ex.Message;
            if (string.IsNullOrWhiteSpace(assistantVm.Content))
            {
                assistantVm.Content = ex.Message;
            }
        }
        finally
        {
            CancelPendingActivityDebounce();
            StopActivityElapsedTimer();
            _activeToolSlots.Clear();
            _stageBaseLabel = string.Empty;
            _activeTurnAssistant = null;
            assistantVm.IsProcessing = false;
            assistantVm.ActiveActivityText = string.Empty;
            IsSending = false;
            RefreshTimelineDividers();
            NotifyStageVisibilityChanged();
            RequestScrollToBottom(forcePin: false);
        }
    }

    [RelayCommand]
    public void StopSending()
    {
        if (IsSending)
        {
            _agentService.CancelCurrentUserTurn();
        }
    }

    [RelayCommand]
    public async Task ToggleVoiceInputAsync()
    {
        if (_voiceService == null)
        {
            StatusNotice = "语音输入当前不可用。";
            return;
        }

        if (!IsRecordingVoice)
        {
            StatusNotice = string.Empty;
            var (started, error) = await _voiceService.StartRecordingAsync();
            if (!started)
            {
                StatusNotice = error ?? "无法启动录音。";
                return;
            }
            IsRecordingVoice = true;
            StatusNotice = "正在录音，再次点击麦克风结束…";
            return;
        }

        IsRecordingVoice = false;
        StatusNotice = "正在转写语音…";
        try
        {
            var (succeeded, transcript, error) = await _voiceService.StopAndTranscribeAsync();
            if (succeeded && !string.IsNullOrWhiteSpace(transcript))
            {
                InputText = string.IsNullOrWhiteSpace(InputText)
                    ? transcript
                    : $"{InputText.TrimEnd()} {transcript}";
                StatusNotice = string.Empty;
            }
            else
            {
                StatusNotice = error ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            StatusNotice = ex.Message;
        }
    }

    [RelayCommand]
    public async Task LoadOlderHistoryAsync()
    {
        if (!_hasMoreHistory || !_oldestLoadedSeqId.HasValue) return;
        var older = await _threadStore.GetRecentMessagesAsync(InitialPageSize, _oldestLoadedSeqId.Value);
        if (older.Count == 0)
        {
            _hasMoreHistory = false;
            CanLoadOlderHistory = false;
            return;
        }

        _oldestLoadedSeqId = older[0].SeqId;
        _hasMoreHistory = older.Count >= InitialPageSize;
        CanLoadOlderHistory = _hasMoreHistory;

        OlderHistoryPrepending?.Invoke(this, EventArgs.Empty);

        var inserted = new List<GlauxMessageItemViewModel>(older.Count);
        for (var i = older.Count - 1; i >= 0; i--)
        {
            var vm = new GlauxMessageItemViewModel(older[i], _localizationService);
            Messages.Insert(0, vm);
            inserted.Add(vm);
        }
        RefreshTimelineDividers();
        _ = LoadAttachmentPreviewsAsync(inserted);
    }

    public async Task LoadLatestHistoryAsync()
    {
        var recent = await _threadStore.GetRecentMessagesAsync(InitialPageSize);
        Messages.Clear();
        var loaded = new List<GlauxMessageItemViewModel>(recent.Count);
        foreach (var m in recent)
        {
            var vm = new GlauxMessageItemViewModel(m, _localizationService);
            Messages.Add(vm);
            loaded.Add(vm);
        }

        _oldestLoadedSeqId = recent.Count > 0 ? recent[0].SeqId : null;
        _hasMoreHistory = recent.Count >= InitialPageSize;
        CanLoadOlderHistory = _hasMoreHistory;
        _initialHistoryLoaded = true;
        RefreshTimelineDividers();
        NotifyStageVisibilityChanged();
        _ = LoadAttachmentPreviewsAsync(loaded);
    }

    private async Task LoadAttachmentPreviewsAsync(IEnumerable<GlauxMessageItemViewModel> items)
    {
        if (_attachmentStoreService == null) return;
        var images = items
            .SelectMany(i => i.Attachments)
            .Where(a => a.IsImage && a.PreviewImage == null)
            .ToList();
        if (images.Count == 0) return;
        try
        {
            await _attachmentStoreService.LoadPreviewsAsync(images);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to load Glaux historical attachment previews");
        }
    }

    /// <summary>
    /// 仅用于 UI 展示的时间线分隔计算：当相邻两条消息间隔 ≥ 30 分钟或跨本地自然日时，
    /// 在后一条消息上方显示清爽时间分隔线，不向存储或模型上下文插入任何人工记录。
    /// </summary>
    internal void RefreshTimelineDividers(DateTimeOffset? referenceNow = null)
    {
        var nowLocal = (referenceNow ?? DateTimeOffset.Now).ToLocalTime();
        DateTimeOffset? prevLocal = null;

        for (var i = 0; i < Messages.Count; i++)
        {
            var item = Messages[i];
            var curLocal = item.TimestampUtc.ToLocalTime();
            var show = prevLocal.HasValue && ShouldShowTimelineDivider(prevLocal.Value, curLocal);
            item.ShowTimeDivider = show;
            item.TimeDividerText = show ? FormatTimelineLabel(curLocal, nowLocal) : string.Empty;
            prevLocal = curLocal;
        }
    }

    internal static bool ShouldShowTimelineDivider(DateTimeOffset previousLocal, DateTimeOffset currentLocal)
    {
        if (currentLocal.Date != previousLocal.Date) return true;
        return (currentLocal - previousLocal) >= TimelineDividerGap;
    }

    internal static string FormatTimelineLabel(DateTimeOffset messageLocal, DateTimeOffset nowLocal)
    {
        var time = messageLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
        var dayDiff = (nowLocal.Date - messageLocal.Date).Days;
        if (dayDiff == 0) return $"今天 {time}";
        if (dayDiff == 1) return $"昨天 {time}";
        if (messageLocal.Year == nowLocal.Year)
            return $"{messageLocal.Month}月{messageLocal.Day}日 {time}";
        return $"{messageLocal.Year}年{messageLocal.Month}月{messageLocal.Day}日 {time}";
    }

    private void RequestScrollToBottom(bool forcePin)
        => ScrollToBottomRequested?.Invoke(this, new GlauxScrollRequestEventArgs(forcePin));

    private void NotifyStageVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowConfirmationFlow));
        OnPropertyChanged(nameof(ShowChatFlow));
        OnPropertyChanged(nameof(ShowHeroEmptyStage));
        OnPropertyChanged(nameof(ShowMessageList));
        OnPropertyChanged(nameof(ShowHeaderOwl));
    }

    private void OnAgentBusyChanged(object? sender, bool busy)
        => PostToUi(() => IsBackgroundBusy = busy);

    private void OnProactiveMessageArrived(object? sender, GlauxMessageRecord message)
    {
        PostToUi(() =>
        {
            if (_initialHistoryLoaded)
            {
                Messages.Add(new GlauxMessageItemViewModel(message, _localizationService));
                RefreshTimelineDividers();
                NotifyStageVisibilityChanged();
                if (IsOpen && ShowMessageList)
                {
                    RequestScrollToBottom(forcePin: false);
                }
            }
            if (!IsOpen)
            {
                UnreadMessageCount++;
            }
        });
    }

    private static void PostToUi(Action action)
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

    private void RemoveCompletedToolSlot(string? toolCallId, string toolName)
    {
        if (!string.IsNullOrWhiteSpace(toolCallId))
        {
            for (var i = _activeToolSlots.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_activeToolSlots[i].ToolCallId, toolCallId, StringComparison.Ordinal))
                {
                    _activeToolSlots.RemoveAt(i);
                    return;
                }
            }
        }

        for (var i = _activeToolSlots.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_activeToolSlots[i].ToolName, toolName, StringComparison.OrdinalIgnoreCase))
            {
                _activeToolSlots.RemoveAt(i);
                return;
            }
        }
    }

    private ActiveToolSlot? FindActiveToolSlot(string? toolCallId, string toolName)
    {
        if (!string.IsNullOrWhiteSpace(toolCallId))
        {
            for (var i = _activeToolSlots.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_activeToolSlots[i].ToolCallId, toolCallId, StringComparison.Ordinal))
                    return _activeToolSlots[i];
            }
        }

        for (var i = _activeToolSlots.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_activeToolSlots[i].ToolName, toolName, StringComparison.OrdinalIgnoreCase))
                return _activeToolSlots[i];
        }

        return null;
    }

    private void OnDispatchProgressChanged(object? sender, GlauxDispatchedSessionProgress progress)
    {
        if (_disposed) return;

        PostToUi(() =>
        {
            if (_disposed || _activeTurnAssistant is not { IsProcessing: true } assistant) return;

            var isEnglish = GlauxActivityFormatter.IsEnglishLocale(_localizationService);
            var label = GlauxActivityFormatter.FormatDispatchStatus(
                progress.Title,
                progress.TargetMode,
                progress.IsCompleted,
                progress.Succeeded,
                isEnglish);

            var slot = FindActiveToolSlot(progress.ToolCallId, "glaux_dispatch_sessions")
                ?? FindActiveToolSlot(progress.ToolCallId, "glaux_continue_session");
            if (slot != null)
            {
                slot.BaseLabel = label;
            }
            else
            {
                _stageBaseLabel = label;
                _stageStartedAtUtc = DateTimeOffset.UtcNow;
            }

            RefreshActiveActivityDisplay(assistant, immediate: true);
        });
    }

    private string RenderActiveActivityText(DateTimeOffset nowUtc)
    {
        var isEnglish = GlauxActivityFormatter.IsEnglishLocale(_localizationService);
        if (_activeToolSlots.Count > 0)
        {
            var current = _activeToolSlots[^1];
            return GlauxActivityFormatter.FormatWithElapsed(
                current.BaseLabel,
                nowUtc - current.StartedAtUtc,
                _activeToolSlots.Count,
                isEnglish);
        }

        if (!string.IsNullOrEmpty(_stageBaseLabel))
        {
            return GlauxActivityFormatter.FormatWithElapsed(
                _stageBaseLabel,
                nowUtc - _stageStartedAtUtc,
                parallelCount: 1,
                isEnglish);
        }

        return string.Empty;
    }

    private void RefreshActiveActivityDisplay(GlauxMessageItemViewModel target, bool immediate)
    {
        var rendered = RenderActiveActivityText(DateTimeOffset.UtcNow);
        SetDebouncedActivityText(target, rendered, immediate);
    }

    /// <summary>供无头测试以确定性时间戳验证实时计时刷新（不依赖真实 sleep）。</summary>
    internal void RefreshActiveActivityClockForTest(DateTimeOffset nowUtc)
    {
        if (_disposed || _activeTurnAssistant is not { IsProcessing: true } assistant) return;
        CancelPendingActivityDebounce();
        assistant.ActiveActivityText = RenderActiveActivityText(nowUtc);
    }

    private void EnsureActivityElapsedTimerRunning()
    {
        if (_disposed) return;
        if (_activityElapsedTimer == null)
        {
            _activityElapsedTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _activityElapsedTimer.Tick += OnActivityElapsedTick;
        }

        if (!_activityElapsedTimer.IsEnabled)
        {
            _activityElapsedTimer.Start();
        }
    }

    private void StopActivityElapsedTimer()
    {
        if (_activityElapsedTimer?.IsEnabled == true)
        {
            _activityElapsedTimer.Stop();
        }
    }

    private void OnActivityElapsedTick(object? sender, EventArgs e)
    {
        if (_disposed || _activeTurnAssistant is not { IsProcessing: true } assistant)
        {
            StopActivityElapsedTimer();
            return;
        }

        var rendered = RenderActiveActivityText(DateTimeOffset.UtcNow);
        if (!string.IsNullOrEmpty(rendered))
        {
            assistant.ActiveActivityText = rendered;
        }
    }

    private void SetDebouncedActivityText(GlauxMessageItemViewModel target, string nextText, bool immediate)
    {
        if (_disposed) return;

        var nowTick = Environment.TickCount64;
        var elapsedSinceLast = nowTick - _lastActivityAppliedTickMs;

        if (immediate || string.IsNullOrEmpty(nextText) || elapsedSinceLast >= ActivityDebounceMs)
        {
            CancelPendingActivityDebounce();
            target.ActiveActivityText = nextText;
            _lastActivityAppliedTickMs = nowTick;
            return;
        }

        CancelPendingActivityDebounce();
        var delayMs = Math.Max(20, (int)(ActivityDebounceMs - elapsedSinceLast));
        var cts = new CancellationTokenSource();
        _activityDebounceCts = cts;
        _ = FlushDebouncedActivityAsync(target, delayMs, cts.Token);
    }

    private async Task FlushDebouncedActivityAsync(
        GlauxMessageItemViewModel target,
        int delayMs,
        CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed) return;

            PostToUi(() =>
            {
                if (ct.IsCancellationRequested || _disposed || !target.IsProcessing) return;
                target.ActiveActivityText = RenderActiveActivityText(DateTimeOffset.UtcNow);
                _lastActivityAppliedTickMs = Environment.TickCount64;
            });
        }
        catch (OperationCanceledException)
        {
            // Newer activity replaced pending update
        }
    }

    private void CancelPendingActivityDebounce()
    {
        var cts = Interlocked.Exchange(ref _activityDebounceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingActivityDebounce();
        StopActivityElapsedTimer();
        if (_activityElapsedTimer != null)
        {
            _activityElapsedTimer.Tick -= OnActivityElapsedTick;
            _activityElapsedTimer = null;
        }
        _agentService.BusyChanged -= OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived -= OnProactiveMessageArrived;
        if (_orchestrator != null)
            _orchestrator.DispatchProgressChanged -= OnDispatchProgressChanged;
    }
}
