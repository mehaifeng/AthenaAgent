using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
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
    public ObservableCollection<ChatMessageSegment> Segments { get; } = new();

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasSegments => Segments.Count > 0;
    public bool ShowLegacyBody => !HasSegments;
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

    public GlauxMessageItemViewModel(GlauxMessageRecord record)
    {
        SeqId = record.SeqId;
        Id = record.Id;
        Role = record.Role;
        Kind = record.Kind;
        TriggerSource = record.TriggerSource;
        TimestampUtc = record.TimestampUtc;
        _content = record.Content ?? string.Empty;
        _toolStatusSummary = FormatToolSummary(record.ToolCallsJson);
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
        Segments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSegments));
            OnPropertyChanged(nameof(ShowLegacyBody));
        };
    }

    internal void AppendTextDelta(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;

        StopActiveReasoningAppending();
        if (Segments.Count > 0 && Segments[^1].Kind == ChatMessageSegmentKind.Markdown)
        {
            Segments[^1].Text += delta;
        }
        else
        {
            Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = delta
            });
            if (!string.IsNullOrEmpty(Content) && !Content.EndsWith("\n", StringComparison.Ordinal))
            {
                Content += "\n\n";
            }
        }

        Content += delta;
    }

    internal void AppendReasoningDelta(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;

        if (Segments.Count > 0 && Segments[^1].Kind == ChatMessageSegmentKind.Reasoning)
        {
            var reasoning = Segments[^1];
            reasoning.Text += delta;
            reasoning.IsAppending = true;
            return;
        }

        Segments.Add(new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Reasoning,
            Text = delta,
            IsAppending = true,
            IsExpanded = false
        });
    }

    internal void AddToolCall(ToolCallEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        StopActiveReasoningAppending();

        if (Segments.Count > 0 && Segments[^1].Kind == ChatMessageSegmentKind.ToolCallGroup)
        {
            Segments[^1].ToolCalls.Add(entry);
            return;
        }

        var group = new ChatMessageSegment { Kind = ChatMessageSegmentKind.ToolCallGroup };
        group.ToolCalls.Add(entry);
        Segments.Add(group);
    }

    internal void FinalizeLiveSegments(bool wasCancelled)
    {
        StopActiveReasoningAppending();
        foreach (var seg in Segments)
        {
            if (seg.Kind != ChatMessageSegmentKind.ToolCallGroup) continue;
            foreach (var tool in seg.ToolCalls)
            {
                if (tool.IsRunning)
                {
                    tool.Status = wasCancelled ? ToolCallStatus.Failed : ToolCallStatus.Success;
                    tool.LiveTailText = string.Empty;
                    tool.SilenceHintText = string.Empty;
                }
            }
        }
    }

    private void StopActiveReasoningAppending()
    {
        for (var i = Segments.Count - 1; i >= 0; i--)
        {
            if (Segments[i].Kind == ChatMessageSegmentKind.Reasoning && Segments[i].IsAppending)
            {
                Segments[i].IsAppending = false;
            }
        }
    }

    internal static string FormatLiveToolSummary(IReadOnlyList<string> distinctToolNames, int totalToolCalls)
    {
        if (totalToolCalls <= 0) return string.Empty;
        if (distinctToolNames.Count == 0) return $"已执行 {totalToolCalls} 步操作";
        if (totalToolCalls == 1) return $"已执行：{distinctToolNames[0]}";
        if (distinctToolNames.Count == 1) return $"已执行：{distinctToolNames[0]}（共 {totalToolCalls} 步）";

        var preview = string.Join("、", distinctToolNames.Take(3));
        return totalToolCalls > distinctToolNames.Count || distinctToolNames.Count > 3
            ? $"已执行：{preview} 等 {totalToolCalls} 步"
            : $"已执行：{preview}（共 {totalToolCalls} 步）";
    }

    private static string FormatToolSummary(string? toolCallsJson)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            var count = doc.RootElement.GetArrayLength();
            if (count == 0) return string.Empty;
            var names = new List<string>(Math.Min(count, 4));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("ToolName", out var prop) && prop.GetString() is { Length: > 0 } name)
                {
                    if (!names.Contains(name, StringComparer.Ordinal))
                        names.Add(name);
                }
                if (names.Count >= 4) break;
            }
            return FormatLiveToolSummary(names, count);
        }
        catch
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Glaux 纯净单栏模态弹窗与左下角入口视图模型：
/// - 专注永续对话流、初次确认、久别唤醒、标题栏小鸮登场交接、长间隔时间线分隔、处理中 loading 与未读消息提醒；
/// - 彻底移除所有侧边栏抽屉与配置开关，一切自主探索、作息与备份删除交由 LLM 与 harness 自主决断。
/// </summary>
public partial class GlauxModalViewModel : ObservableObject, IDisposable
{
    private const int InitialPageSize = 50;
    private const int ActivityDebounceMs = 200;
    private static readonly TimeSpan ElapsedDisplayThreshold = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SilenceHintThreshold = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TimelineDividerGap = TimeSpan.FromMinutes(30);

    private readonly IConfigService _configService;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAgentService _agentService;
    private readonly IGlauxVoiceService? _voiceService;
    private readonly IAttachmentStoreService? _attachmentStoreService;
    private readonly IUserInteractionService? _userInteractionService;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private readonly IGlauxSessionOrchestrator? _orchestrator;
    private readonly ILocalizationService? _localizationService;
    private readonly ILogger _logger;

    private readonly List<ToolCallEntry> _activeTurnTools = new();
    private DispatcherTimer? _liveToolElapsedTimer;
    private GlauxMessageItemViewModel? _activeTurnAssistant;
    private CancellationTokenSource? _activityDebounceCts;
    private long _lastActivityAppliedTickMs;

    private bool _disposed;
    private long? _oldestLoadedSeqId;
    private bool _hasMoreHistory;
    private bool _initialHistoryLoaded;
    private bool _hasPlayedSessionLaunchEntrance;

    /// <summary>停靠在 Glaux 输入框上方的多步计划进度条（无计划时自动折叠占零空间）。</summary>
    public TaskPlanBarViewModel TaskPlan { get; }

    /// <summary>停靠在 Glaux 输入框上方的后台任务进度条（无后台任务时自动折叠占零空间）。</summary>
    public BackgroundJobBarViewModel BackgroundJobs { get; }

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
        ITaskPlanService? taskPlanService = null,
        IBackgroundJobService? backgroundJobService = null,
        ILiveTaskStreamService? liveTaskStreams = null,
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
        _liveTaskStreams = liveTaskStreams;
        _orchestrator = orchestrator;
        _localizationService = localizationService;

        TaskPlan = new TaskPlanBarViewModel(taskPlanService, Localize);
        TaskPlan.SetConversationId(GlauxAgentService.MainShellScope);

        BackgroundJobs = new BackgroundJobBarViewModel(
            backgroundJobService,
            Localize,
            liveTaskStreams,
            openTerminalMonitor: null);
        BackgroundJobs.SetConversationId(GlauxAgentService.MainShellScope);

        PendingAttachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasPendingAttachments));

        SyncFromConfig();

        _agentService.BusyChanged += OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived += OnProactiveMessageArrived;
        if (_liveTaskStreams != null)
            _liveTaskStreams.TailUpdated += OnLiveTaskTailUpdated;
        if (_orchestrator != null)
            _orchestrator.DispatchProgressChanged += OnDispatchProgressChanged;
    }

    private string Localize(string key, string fallback)
        => _localizationService?.GetString(key, fallback) ?? fallback;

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

        var distinctTools = new List<string>();
        var totalToolCalls = 0;
        _activeTurnTools.Clear();
        _activeTurnAssistant = assistantVm;
        _lastActivityAppliedTickMs = 0;
        var wasCancelled = false;
        try
        {
            var result = await _agentService.SendUserMessageAsync(text, ev =>
            {
                PostToUi(() =>
                {
                    switch (ev.Kind)
                    {
                        case GlauxStreamEventKind.TextDelta when !string.IsNullOrEmpty(ev.Text):
                            assistantVm.AppendTextDelta(ev.Text);
                            if (string.Equals(assistantVm.ActiveActivityText, "正在思考…", StringComparison.Ordinal))
                            {
                                SetDebouncedActivityText(assistantVm, string.Empty, immediate: true);
                            }
                            RequestScrollToBottom(forcePin: false);
                            break;
                        case GlauxStreamEventKind.ReasoningDelta when !string.IsNullOrEmpty(ev.Text):
                            assistantVm.AppendReasoningDelta(ev.Text);
                            if (string.IsNullOrEmpty(assistantVm.Content) && _activeTurnTools.Count == 0)
                            {
                                SetDebouncedActivityText(assistantVm, "正在思考…", immediate: false);
                            }
                            break;
                        case GlauxStreamEventKind.ReasoningDelta:
                            if (string.IsNullOrEmpty(assistantVm.Content))
                            {
                                SetDebouncedActivityText(assistantVm, "正在思考…", immediate: false);
                            }
                            break;
                        case GlauxStreamEventKind.ToolStarting when !string.IsNullOrWhiteSpace(ev.ToolName):
                        {
                            var toolEntry = new ToolCallEntry
                            {
                                ToolCallId = ev.ToolCallId,
                                Name = ev.ToolName,
                                Summary = ToolCallDisplay.Summarize(ev.ToolName, ev.ToolArguments, _localizationService),
                                Arguments = ToolCallDisplay.PrettyArguments(ev.ToolArguments),
                                Status = ToolCallStatus.Running,
                                StartedAtUtc = DateTimeOffset.UtcNow
                            };
                            assistantVm.AddToolCall(toolEntry);
                            _activeTurnTools.Add(toolEntry);
                            EnsureLiveToolElapsedTimerRunning();

                            var activityLabel = BuildToolStartingActivityText(ev.ToolName, ev.ToolArguments);
                            var isFirstOrIdle = totalToolCalls == 0
                                || string.IsNullOrEmpty(assistantVm.ActiveActivityText)
                                || string.Equals(assistantVm.ActiveActivityText, "正在思考…", StringComparison.Ordinal);
                            SetDebouncedActivityText(assistantVm, activityLabel, immediate: isFirstOrIdle);
                            RequestScrollToBottom(forcePin: false);
                            break;
                        }
                        case GlauxStreamEventKind.ToolCompleted when !string.IsNullOrWhiteSpace(ev.ToolName):
                        {
                            totalToolCalls++;
                            if (!distinctTools.Contains(ev.ToolName, StringComparer.Ordinal))
                                distinctTools.Add(ev.ToolName);
                            assistantVm.ToolStatusSummary = GlauxMessageItemViewModel.FormatLiveToolSummary(distinctTools, totalToolCalls);

                            var entry = FindRunningToolEntry(ev.ToolCallId, ev.ToolName);
                            if (entry != null)
                            {
                                entry.Status = ev.ToolSucceeded == false ? ToolCallStatus.Failed : ToolCallStatus.Success;
                                entry.Result = !string.IsNullOrWhiteSpace(ev.ToolResultPreview)
                                    ? ev.ToolResultPreview
                                    : (ev.Text ?? string.Empty);
                                entry.LiveTailText = string.Empty;
                                entry.SilenceHintText = string.Empty;
                                if (entry.StartedAtUtc.HasValue)
                                {
                                    var duration = DateTimeOffset.UtcNow - entry.StartedAtUtc.Value;
                                    if (duration >= ElapsedDisplayThreshold)
                                    {
                                        entry.ElapsedText = FormatElapsed(duration);
                                    }
                                }
                            }

                            StopLiveToolElapsedTimerIfIdle();
                            if (!_activeTurnTools.Any(t => t.IsRunning))
                            {
                                SetDebouncedActivityText(assistantVm, "正在整理结果…", immediate: false);
                            }
                            RequestScrollToBottom(forcePin: false);
                            break;
                        }
                        case GlauxStreamEventKind.Compacting:
                            SetDebouncedActivityText(assistantVm, "正在整理更早的对话记忆…", immediate: true);
                            break;
                        case GlauxStreamEventKind.StatusMessage when !string.IsNullOrWhiteSpace(ev.Text):
                            StatusNotice = ev.Text;
                            break;
                    }
                });
            }, attachments: attachmentsToSend.Count > 0 ? attachmentsToSend : null);

            wasCancelled = result.WasCancelled;
            if (result.WasCancelled)
            {
                // 保留该条回复项：已有输出时「已停止」显示在回复左下方；尚无输出时直接处于原本要打印消息的位置
                assistantVm.IsStopped = true;
            }
            else if (!result.Succeeded)
            {
                if (string.IsNullOrWhiteSpace(assistantVm.Content))
                {
                    assistantVm.AppendTextDelta(string.IsNullOrWhiteSpace(result.Error)
                        ? "这次未能拿到回复，请检查模型配置或稍后再试。"
                        : result.Error);
                }
                else if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    StatusNotice = result.Error;
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.ReplyText) && string.IsNullOrWhiteSpace(assistantVm.Content))
            {
                assistantVm.AppendTextDelta(result.ReplyText);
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
                assistantVm.AppendTextDelta(ex.Message);
            }
        }
        finally
        {
            CancelPendingActivityDebounce();
            StopLiveToolElapsedTimer();
            assistantVm.FinalizeLiveSegments(wasCancelled);
            _activeTurnTools.Clear();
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
            var vm = new GlauxMessageItemViewModel(older[i]);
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
            var vm = new GlauxMessageItemViewModel(m);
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
                Messages.Add(new GlauxMessageItemViewModel(message));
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

    private string BuildToolStartingActivityText(string toolName, string? toolArguments)
    {
        if (string.Equals(toolName, "execute_terminal_command", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(toolArguments))
        {
            try
            {
                using var doc = JsonDocument.Parse(toolArguments);
                if (doc.RootElement.TryGetProperty("command", out var cmdProp)
                    && cmdProp.GetString() is { Length: > 0 } cmd)
                {
                    var title = TerminalCommandTitleParser.ExtractTitle(cmd);
                    if (!string.IsNullOrWhiteSpace(title))
                        return $"正在运行 {title}…";
                }
            }
            catch
            {
                // 参数不完整时回退到工具名
            }
        }

        return $"正在执行 {toolName}…";
    }

    private ToolCallEntry? FindRunningToolEntry(string? toolCallId, string? toolName)
    {
        if (!string.IsNullOrWhiteSpace(toolCallId))
        {
            for (var i = _activeTurnTools.Count - 1; i >= 0; i--)
            {
                var item = _activeTurnTools[i];
                if (item.IsRunning && string.Equals(item.ToolCallId, toolCallId, StringComparison.Ordinal))
                    return item;
            }
        }

        if (!string.IsNullOrWhiteSpace(toolName))
        {
            for (var i = _activeTurnTools.Count - 1; i >= 0; i--)
            {
                var item = _activeTurnTools[i];
                if (item.IsRunning && string.Equals(item.Name, toolName, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
        }

        return null;
    }

    private void OnLiveTaskTailUpdated(object? sender, LiveTaskTailUpdate update)
    {
        if (_disposed || !string.Equals(update.ConversationId, GlauxAgentService.MainShellScope, StringComparison.Ordinal))
            return;

        PostToUi(() =>
        {
            if (_disposed || _activeTurnTools.Count == 0) return;

            ToolCallEntry? entry = null;
            if (!string.IsNullOrWhiteSpace(update.ToolCallId))
            {
                entry = _activeTurnTools.LastOrDefault(t =>
                    string.Equals(t.ToolCallId, update.ToolCallId, StringComparison.Ordinal));
            }
            entry ??= _activeTurnTools.LastOrDefault(t =>
                string.Equals(t.LiveRunId, update.RunId, StringComparison.Ordinal));
            entry ??= _activeTurnTools.LastOrDefault(t =>
                t.IsRunning
                && string.Equals(t.Name, "execute_terminal_command", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(t.LiveRunId));

            if (entry == null) return;

            // Glaux 无右侧工作栏，只挂载纯实时尾行与心跳，绝不挂载右侧监视器入口
            entry.LiveRunId = update.RunId;
            entry.StartedAtUtc ??= update.StartedAtUtc;
            entry.LastOutputAtUtc = update.LastOutputAtUtc;

            if (update.State == LiveTaskRunState.Running && entry.IsRunning)
            {
                entry.LiveTailText = update.TailPreview;
                entry.SilenceHintText = string.Empty;
                EnsureLiveToolElapsedTimerRunning();
                RequestScrollToBottom(forcePin: false);
            }
            else if (!entry.IsRunning)
            {
                entry.LiveTailText = string.Empty;
                entry.SilenceHintText = string.Empty;
            }
        });
    }

    private void OnDispatchProgressChanged(object? sender, GlauxDispatchedSessionProgress progress)
    {
        if (_disposed) return;

        PostToUi(() =>
        {
            if (_disposed || _activeTurnTools.Count == 0) return;

            var entry = FindRunningToolEntry(progress.ToolCallId, "glaux_dispatch_sessions")
                ?? FindRunningToolEntry(progress.ToolCallId, "glaux_continue_session");
            if (entry == null) return;

            entry.LiveTailText = progress.StatusLine;
            entry.LastOutputAtUtc = DateTimeOffset.UtcNow;
            entry.SilenceHintText = string.Empty;
            if (_activeTurnAssistant is { IsProcessing: true } assistant)
            {
                SetDebouncedActivityText(assistant, progress.StatusLine, immediate: false);
            }
            RequestScrollToBottom(forcePin: false);
        });
    }

    private void EnsureLiveToolElapsedTimerRunning()
    {
        if (_disposed) return;
        if (_liveToolElapsedTimer == null)
        {
            _liveToolElapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _liveToolElapsedTimer.Tick += OnLiveToolElapsedTick;
        }

        if (!_liveToolElapsedTimer.IsEnabled)
        {
            _liveToolElapsedTimer.Start();
        }
    }

    private void StopLiveToolElapsedTimerIfIdle()
    {
        if (!_activeTurnTools.Any(t => t.IsRunning))
        {
            StopLiveToolElapsedTimer();
        }
    }

    private void StopLiveToolElapsedTimer()
    {
        if (_liveToolElapsedTimer?.IsEnabled == true)
        {
            _liveToolElapsedTimer.Stop();
        }
    }

    private void OnLiveToolElapsedTick(object? sender, EventArgs e)
    {
        if (_disposed || _activeTurnTools.Count == 0)
        {
            StopLiveToolElapsedTimer();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var hasRunning = false;
        var silenceTemplate = Localize("Tool.LiveSilenceHint", "No output for {0}");

        foreach (var entry in _activeTurnTools)
        {
            if (!entry.IsRunning) continue;
            hasRunning = true;

            if (entry.StartedAtUtc.HasValue)
            {
                var elapsed = now - entry.StartedAtUtc.Value;
                if (elapsed >= ElapsedDisplayThreshold)
                {
                    entry.ElapsedText = FormatElapsed(elapsed);
                }
            }

            if (string.Equals(entry.Name, "execute_terminal_command", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(entry.LiveRunId))
            {
                var lastActivity = entry.LastOutputAtUtc ?? entry.StartedAtUtc;
                if (lastActivity.HasValue)
                {
                    var silent = now - lastActivity.Value;
                    if (silent >= SilenceHintThreshold)
                    {
                        entry.SilenceHintText = string.Format(
                            CultureInfo.InvariantCulture,
                            silenceTemplate,
                            TerminalMonitorViewModel.FormatDuration(silent));
                    }
                }
            }
        }

        if (!hasRunning)
        {
            StopLiveToolElapsedTimer();
        }
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalSeconds < 60)
            return $"{(int)elapsed.TotalSeconds}s";
        if (elapsed.TotalHours < 1)
            return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
        return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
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
        _ = FlushDebouncedActivityAsync(target, nextText, delayMs, cts.Token);
    }

    private async Task FlushDebouncedActivityAsync(
        GlauxMessageItemViewModel target,
        string nextText,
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
                target.ActiveActivityText = nextText;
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
        StopLiveToolElapsedTimer();
        if (_liveToolElapsedTimer != null)
        {
            _liveToolElapsedTimer.Tick -= OnLiveToolElapsedTick;
            _liveToolElapsedTimer = null;
        }
        _agentService.BusyChanged -= OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived -= OnProactiveMessageArrived;
        if (_liveTaskStreams != null)
            _liveTaskStreams.TailUpdated -= OnLiveTaskTailUpdated;
        if (_orchestrator != null)
            _orchestrator.DispatchProgressChanged -= OnDispatchProgressChanged;
        TaskPlan.Dispose();
        BackgroundJobs.Dispose();
    }
}
