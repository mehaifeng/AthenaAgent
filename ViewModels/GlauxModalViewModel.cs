using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Models.Mcp;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

public enum GlauxDrawerTab
{
    None = 0,
    Schedule = 1,
    Memory = 2,
    Capabilities = 3,
    Audit = 4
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
    private string _content;

    [ObservableProperty]
    private string _toolStatusSummary;

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;
    public bool HasToolSummary => !string.IsNullOrWhiteSpace(ToolStatusSummary);
    public bool HasSourceTag => TriggerSource != GlauxTriggerSource.UserChat;

    public string SourceTagText => TriggerSource switch
    {
        GlauxTriggerSource.ProactiveExploration => "自主发现",
        GlauxTriggerSource.ScheduledTask => "定时任务",
        GlauxTriggerSource.Briefing => "简报",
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
    }

    public GlauxMessageItemViewModel(string id, string role, string content, GlauxTriggerSource source = GlauxTriggerSource.UserChat)
    {
        SeqId = long.MaxValue;
        Id = id;
        Role = role;
        Kind = role == "user" ? GlauxMessageKind.User : GlauxMessageKind.Assistant;
        TriggerSource = source;
        TimestampUtc = DateTimeOffset.UtcNow;
        _content = content;
        _toolStatusSummary = string.Empty;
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
                if (names.Count >= 3) break;
            }
            var suffix = count > names.Count ? $" 等 {count} 步" : string.Empty;
            return names.Count > 0 ? $"已执行：{string.Join("、", names)}{suffix}" : $"已执行 {count} 步操作";
        }
        catch
        {
            return string.Empty;
        }
    }
}

public sealed record GlauxAuditRowViewModel(
    string Id,
    string TimeText,
    string SourceText,
    string Summary,
    string? ToolName,
    bool Succeeded,
    string? RecycleBinId,
    bool CanRestore);

public sealed record GlauxRecycleRowViewModel(
    string Id,
    string KindText,
    string DisplayTitle,
    string Reason,
    string RemainingDaysText,
    bool IsRestored);

public sealed record GlauxNoteRowViewModel(
    string Id,
    string KindText,
    string Content,
    string? DueText,
    bool IsCompleted);

public sealed record GlauxRecallRowViewModel(
    long StartSeqId,
    long EndSeqId,
    string TimeText,
    string ModeText,
    string Snippet);

public sealed record GlauxCapabilityRowViewModel(
    string Title,
    string Detail);

public sealed record GlauxCronRowViewModel(
    string Id,
    string Name,
    string ScheduleText,
    bool IsEnabled);

/// <summary>
/// Glaux「A·静」主弹窗与左下角入口的视图模型。
/// 订阅底层存储与代理事件，管理初次确认、久别唤醒、永续懒加载分页与 4 个侧抽屉。
/// </summary>
public partial class GlauxModalViewModel : ObservableObject, IDisposable
{
    private const int InitialPageSize = 50;

    private readonly IConfigService _configService;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAuditLedger _auditLedger;
    private readonly IGlauxRecycleBin _recycleBin;
    private readonly IGlauxNoteStore _noteStore;
    private readonly IGlauxMemoryIndexService _memoryIndexService;
    private readonly IGlauxSessionOrchestrator _orchestrator;
    private readonly IGlauxAgentService _agentService;
    private readonly ICronTaskReader? _cronTaskReader;
    private readonly IWorkspaceService? _workspaceService;
    private readonly ISkillCatalogService? _skillCatalogService;
    private readonly IMcpToolHost? _mcpToolHost;
    private readonly IFunctionRegistry? _functionRegistry;
    private readonly IGlauxVoiceService? _voiceService;
    private readonly ILogger _logger;

    private bool _disposed;
    private long? _oldestLoadedSeqId;
    private bool _hasMoreHistory;
    private bool _initialHistoryLoaded;

    /// <summary>通知视图层播放对应猫头鹰动画（"land" / "wake" / "live"）。</summary>
    public event EventHandler<string>? AvatarSequenceRequested;

    /// <summary>通知视图层滚动到底部。</summary>
    public event EventHandler? ScrollToBottomRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConfirmationFlow))]
    [NotifyPropertyChangedFor(nameof(ShowChatFlow))]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConfirmationFlow))]
    [NotifyPropertyChangedFor(nameof(ShowChatFlow))]
    [NotifyPropertyChangedFor(nameof(ShowHeroEmptyStage))]
    [NotifyPropertyChangedFor(nameof(ShowMessageList))]
    private bool _isFullAutonomyConfirmed;

    [ObservableProperty]
    private bool _isConfirmationCardVisible;

    [ObservableProperty]
    private bool _isWakeUpAnimating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCornerBusy))]
    private bool _isSending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCornerBusy))]
    private bool _isBackgroundBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadProactive))]
    private int _unreadProactiveCount;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private string _statusNotice = string.Empty;

    [ObservableProperty]
    private string _liveToolActivity = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDrawerOpen))]
    [NotifyPropertyChangedFor(nameof(IsScheduleDrawer))]
    [NotifyPropertyChangedFor(nameof(IsMemoryDrawer))]
    [NotifyPropertyChangedFor(nameof(IsCapabilitiesDrawer))]
    [NotifyPropertyChangedFor(nameof(IsAuditDrawer))]
    private GlauxDrawerTab _activeDrawer = GlauxDrawerTab.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAuditList))]
    [NotifyPropertyChangedFor(nameof(ShowRecycleList))]
    private bool _showingRecycleTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseButtonText))]
    [NotifyPropertyChangedFor(nameof(AutonomyBoltTooltip))]
    private bool _autonomousPaused;

    [ObservableProperty]
    private bool _proactiveEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxDailyAutonomousRunsDecimal))]
    private int _maxDailyAutonomousRuns = GlauxConfig.DefaultMaxDailyAutonomousRuns;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxDailyAutonomousTokensDecimal))]
    private long _maxDailyAutonomousTokens = GlauxConfig.DefaultMaxDailyAutonomousTokens;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecycleBinRetentionDaysDecimal))]
    [NotifyPropertyChangedFor(nameof(ConfirmationRetentionText))]
    private int _recycleBinRetentionDays = GlauxConfig.DefaultRecycleBinRetentionDays;

    [ObservableProperty]
    private bool _quietHoursEnabled = true;

    [ObservableProperty]
    private bool _morningBriefingEnabled = true;

    [ObservableProperty]
    private bool _eveningBriefingEnabled = true;

    [ObservableProperty]
    private bool _voiceOutputEnabled;

    [ObservableProperty]
    private bool _isRecordingVoice;

    [ObservableProperty]
    private string _dailyBudgetSummaryText = string.Empty;

    [ObservableProperty]
    private string _recallSearchQuery = string.Empty;

    [ObservableProperty]
    private string _rollingSummaryPreview = string.Empty;

    [ObservableProperty]
    private int _chapterCount;

    [ObservableProperty]
    private bool _canLoadOlderHistory;

    [ObservableProperty]
    private bool _isGlauxEntryEnabled = true;

    public ObservableCollection<GlauxMessageItemViewModel> Messages { get; } = new();
    public ObservableCollection<GlauxAuditRowViewModel> AuditEntries { get; } = new();
    public ObservableCollection<GlauxRecycleRowViewModel> RecycleItems { get; } = new();
    public ObservableCollection<GlauxNoteRowViewModel> Notes { get; } = new();
    public ObservableCollection<GlauxRecallRowViewModel> RecallHits { get; } = new();
    public ObservableCollection<GlauxCapabilityRowViewModel> Capabilities { get; } = new();
    public ObservableCollection<GlauxCronRowViewModel> CronTasks { get; } = new();

    public bool ShowConfirmationFlow => IsOpen && !IsFullAutonomyConfirmed;
    public bool ShowChatFlow => IsOpen && IsFullAutonomyConfirmed;
    public bool ShowHeroEmptyStage => ShowChatFlow && (Messages.Count == 0 || IsWakeUpAnimating);
    public bool ShowMessageList => ShowChatFlow && Messages.Count > 0 && !IsWakeUpAnimating;

    public bool IsDrawerOpen => ActiveDrawer != GlauxDrawerTab.None;
    public bool IsScheduleDrawer => ActiveDrawer == GlauxDrawerTab.Schedule;
    public bool IsMemoryDrawer => ActiveDrawer == GlauxDrawerTab.Memory;
    public bool IsCapabilitiesDrawer => ActiveDrawer == GlauxDrawerTab.Capabilities;
    public bool IsAuditDrawer => ActiveDrawer == GlauxDrawerTab.Audit;
    public bool ShowAuditList => !ShowingRecycleTab;
    public bool ShowRecycleList => ShowingRecycleTab;

    public bool ShowCornerBusy => IsSending || IsBackgroundBusy;
    public bool HasUnreadProactive => UnreadProactiveCount > 0;

    public string PauseButtonText => AutonomousPaused ? "恢复" : "暂停";

    public decimal? MaxDailyAutonomousRunsDecimal
    {
        get => MaxDailyAutonomousRuns;
        set
        {
            if (value.HasValue)
                MaxDailyAutonomousRuns = Math.Clamp((int)value.Value, 0, GlauxConfig.MaxAllowedDailyAutonomousRuns);
        }
    }

    public decimal? MaxDailyAutonomousTokensDecimal
    {
        get => MaxDailyAutonomousTokens;
        set
        {
            if (value.HasValue)
                MaxDailyAutonomousTokens = Math.Clamp((long)value.Value, 0, GlauxConfig.MaxAllowedDailyAutonomousTokens);
        }
    }

    public decimal? RecycleBinRetentionDaysDecimal
    {
        get => RecycleBinRetentionDays;
        set
        {
            if (value.HasValue)
                RecycleBinRetentionDays = Math.Clamp((int)value.Value, GlauxConfig.MinRecycleBinRetentionDays, GlauxConfig.MaxRecycleBinRetentionDays);
        }
    }

    public string ConfirmationRetentionText =>
        $"每一步都有记录，删除的会话和项目 {RecycleBinRetentionDays} 天内可以恢复；删除硬盘上的单个普通文件会直接删除并记入账本。";

    public string AutonomyBoltTooltip =>
        AutonomousPaused
            ? "完全运行模式（后台自主探索已暂停）"
            : "完全运行模式";

    public GlauxModalViewModel(
        IConfigService configService,
        IGlauxThreadStore threadStore,
        IGlauxAuditLedger auditLedger,
        IGlauxRecycleBin recycleBin,
        IGlauxNoteStore noteStore,
        IGlauxMemoryIndexService memoryIndexService,
        IGlauxSessionOrchestrator orchestrator,
        IGlauxAgentService agentService,
        ILogger logger,
        ICronTaskReader? cronTaskReader = null,
        IWorkspaceService? workspaceService = null,
        ISkillCatalogService? skillCatalogService = null,
        IMcpToolHost? mcpToolHost = null,
        IFunctionRegistry? functionRegistry = null,
        IGlauxVoiceService? voiceService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _auditLedger = auditLedger ?? throw new ArgumentNullException(nameof(auditLedger));
        _recycleBin = recycleBin ?? throw new ArgumentNullException(nameof(recycleBin));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _memoryIndexService = memoryIndexService ?? throw new ArgumentNullException(nameof(memoryIndexService));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _agentService = agentService ?? throw new ArgumentNullException(nameof(agentService));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxModalViewModel>();
        _cronTaskReader = cronTaskReader;
        _workspaceService = workspaceService;
        _skillCatalogService = skillCatalogService;
        _mcpToolHost = mcpToolHost;
        _functionRegistry = functionRegistry;
        _voiceService = voiceService;

        SyncFromConfig();

        _agentService.BusyChanged += OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived += OnProactiveMessageArrived;
        _auditLedger.AuditChanged += OnLedgerOrBinChanged;
        _recycleBin.RecycleBinChanged += OnLedgerOrBinChanged;
        _noteStore.NotesChanged += OnNotesChanged;
    }

    public void SyncFromConfig()
    {
        var g = _configService.Load().Glaux;
        IsGlauxEntryEnabled = g.Enabled;
        IsFullAutonomyConfirmed = g.FullAutonomyConfirmed;
        AutonomousPaused = g.AutonomousPaused;
        ProactiveEnabled = g.ProactiveEnabled;
        MaxDailyAutonomousRuns = g.MaxDailyAutonomousRuns;
        MaxDailyAutonomousTokens = g.MaxDailyAutonomousTokens;
        RecycleBinRetentionDays = g.RecycleBinRetentionDays;
        QuietHoursEnabled = g.QuietHoursEnabled;
        MorningBriefingEnabled = g.MorningBriefingEnabled;
        EveningBriefingEnabled = g.EveningBriefingEnabled;
        VoiceOutputEnabled = g.VoiceOutputEnabled;
        OnPropertyChanged(nameof(ConfirmationRetentionText));
        OnPropertyChanged(nameof(AutonomyBoltTooltip));
    }

    [RelayCommand]
    public async Task OpenAsync()
    {
        SyncFromConfig();
        UnreadProactiveCount = 0;
        StatusNotice = string.Empty;

        if (!IsFullAutonomyConfirmed)
        {
            IsConfirmationCardVisible = false;
            IsWakeUpAnimating = false;
            ActiveDrawer = GlauxDrawerTab.None;
            IsOpen = true;
            AvatarSequenceRequested?.Invoke(this, "land");
            return;
        }

        if (!_initialHistoryLoaded)
        {
            await LoadLatestHistoryAsync();
        }

        var g = _configService.Load().Glaux;
        var gapMinutes = Math.Max(1, g.WakeUpGapMinutes);
        var shouldWake = g.LastClosedAtUtc.HasValue
                         && (DateTimeOffset.UtcNow - g.LastClosedAtUtc.Value).TotalMinutes >= gapMinutes;

        IsWakeUpAnimating = shouldWake;
        IsOpen = true;
        OnPropertyChanged(nameof(ShowHeroEmptyStage));
        OnPropertyChanged(nameof(ShowMessageList));

        AvatarSequenceRequested?.Invoke(this, shouldWake ? "wake" : "live");
        if (!shouldWake && Messages.Count > 0)
        {
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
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
        ActiveDrawer = GlauxDrawerTab.None;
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
        if (string.Equals(sequenceKey, "land", StringComparison.Ordinal) && !IsFullAutonomyConfirmed)
        {
            IsConfirmationCardVisible = true;
        }
        else if (string.Equals(sequenceKey, "wake", StringComparison.Ordinal) && IsWakeUpAnimating)
        {
            IsWakeUpAnimating = false;
            OnPropertyChanged(nameof(ShowHeroEmptyStage));
            OnPropertyChanged(nameof(ShowMessageList));
            if (Messages.Count > 0)
            {
                ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    [RelayCommand]
    public async Task ConfirmFullAutonomyAsync()
    {
        var config = _configService.Load();
        config.Glaux.FullAutonomyConfirmed = true;
        config.Glaux.FullAutonomyConfirmedAtUtc = DateTimeOffset.UtcNow;
        await _configService.SaveAsync(config);

        IsFullAutonomyConfirmed = true;
        IsConfirmationCardVisible = false;
        IsWakeUpAnimating = false;

        if (!_initialHistoryLoaded)
        {
            await LoadLatestHistoryAsync();
        }

        OnPropertyChanged(nameof(ShowConfirmationFlow));
        OnPropertyChanged(nameof(ShowChatFlow));
        OnPropertyChanged(nameof(ShowHeroEmptyStage));
        OnPropertyChanged(nameof(ShowMessageList));
        AvatarSequenceRequested?.Invoke(this, "live");
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        var text = InputText?.Trim();
        if (string.IsNullOrWhiteSpace(text) || IsSending || !IsFullAutonomyConfirmed)
            return;

        InputText = string.Empty;
        StatusNotice = string.Empty;
        LiveToolActivity = string.Empty;
        IsWakeUpAnimating = false;
        IsSending = true;

        var userVm = new GlauxMessageItemViewModel(Guid.NewGuid().ToString("N"), "user", text);
        var assistantVm = new GlauxMessageItemViewModel(Guid.NewGuid().ToString("N"), "assistant", string.Empty);
        Messages.Add(userVm);
        Messages.Add(assistantVm);
        OnPropertyChanged(nameof(ShowHeroEmptyStage));
        OnPropertyChanged(nameof(ShowMessageList));
        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);

        var executedTools = new List<string>();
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
                            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                            break;
                        case GlauxStreamEventKind.ToolStarting when !string.IsNullOrWhiteSpace(ev.ToolName):
                            LiveToolActivity = $"正在执行 {ev.ToolName}…";
                            break;
                        case GlauxStreamEventKind.ToolCompleted when !string.IsNullOrWhiteSpace(ev.ToolName):
                            if (!executedTools.Contains(ev.ToolName, StringComparer.Ordinal))
                                executedTools.Add(ev.ToolName);
                            assistantVm.ToolStatusSummary = $"已执行：{string.Join("、", executedTools.Take(3))}"
                                + (executedTools.Count > 3 ? $" 等 {executedTools.Count} 步" : string.Empty);
                            LiveToolActivity = string.Empty;
                            break;
                        case GlauxStreamEventKind.Compacting:
                            LiveToolActivity = "正在整理更早的对话记忆…";
                            break;
                        case GlauxStreamEventKind.StatusMessage when !string.IsNullOrWhiteSpace(ev.Text):
                            StatusNotice = ev.Text;
                            break;
                    }
                });
            });

            if (result.WasCancelled)
            {
                if (string.IsNullOrWhiteSpace(assistantVm.Content))
                {
                    Messages.Remove(assistantVm);
                }
                StatusNotice = "已停止";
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

            if (result.Succeeded && VoiceOutputEnabled && _voiceService != null && !string.IsNullOrWhiteSpace(assistantVm.Content))
            {
                var replyForSpeech = assistantVm.Content;
                _ = Task.Run(async () =>
                {
                    try { await _voiceService.SpeakReplyAsync(replyForSpeech); }
                    catch (Exception ex) { _logger.Debug(ex, "Glaux reply TTS failed"); }
                });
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
            IsSending = false;
            LiveToolActivity = string.Empty;
            OnPropertyChanged(nameof(ShowHeroEmptyStage));
            OnPropertyChanged(nameof(ShowMessageList));
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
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
            StatusNotice = "语音服务当前不可用。";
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
            LiveToolActivity = "正在录音，再次点击麦克风结束…";
            return;
        }

        IsRecordingVoice = false;
        LiveToolActivity = "正在转写语音…";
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
            else if (!string.IsNullOrWhiteSpace(error))
            {
                StatusNotice = error;
            }
        }
        finally
        {
            LiveToolActivity = string.Empty;
        }
    }

    [RelayCommand]
    public async Task ToggleDrawerAsync(string tabName)
    {
        if (!Enum.TryParse<GlauxDrawerTab>(tabName, ignoreCase: true, out var target))
            return;

        ActiveDrawer = ActiveDrawer == target ? GlauxDrawerTab.None : target;
        if (ActiveDrawer != GlauxDrawerTab.None)
        {
            await RefreshActiveDrawerAsync();
        }
    }

    [RelayCommand]
    public void CloseDrawer() => ActiveDrawer = GlauxDrawerTab.None;

    [RelayCommand]
    public void SelectAuditSubTab(string which)
    {
        ShowingRecycleTab = string.Equals(which, "recycle", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    public async Task ToggleAutonomousPausedAsync()
    {
        AutonomousPaused = !AutonomousPaused;
        await SaveGlauxSettingsAsync();
    }

    [RelayCommand]
    public async Task SaveGlauxSettingsAsync()
    {
        var config = _configService.Load();
        config.Glaux.AutonomousPaused = AutonomousPaused;
        config.Glaux.ProactiveEnabled = ProactiveEnabled;
        config.Glaux.MaxDailyAutonomousRuns = Math.Clamp(MaxDailyAutonomousRuns, 0, GlauxConfig.MaxAllowedDailyAutonomousRuns);
        config.Glaux.MaxDailyAutonomousTokens = Math.Clamp(MaxDailyAutonomousTokens, 0, GlauxConfig.MaxAllowedDailyAutonomousTokens);
        config.Glaux.RecycleBinRetentionDays = Math.Clamp(RecycleBinRetentionDays, GlauxConfig.MinRecycleBinRetentionDays, GlauxConfig.MaxRecycleBinRetentionDays);
        config.Glaux.QuietHoursEnabled = QuietHoursEnabled;
        config.Glaux.MorningBriefingEnabled = MorningBriefingEnabled;
        config.Glaux.EveningBriefingEnabled = EveningBriefingEnabled;
        config.Glaux.VoiceOutputEnabled = VoiceOutputEnabled;
        await _configService.SaveAsync(config);

        OnPropertyChanged(nameof(ConfirmationRetentionText));
        OnPropertyChanged(nameof(AutonomyBoltTooltip));
        await RefreshBudgetSummaryAsync();
    }

    [RelayCommand]
    public async Task RestoreRecycleItemAsync(string? recycleBinId)
    {
        if (string.IsNullOrWhiteSpace(recycleBinId)) return;
        var outcome = await _orchestrator.RestoreFromRecycleBinAsync(recycleBinId);
        StatusNotice = outcome.Message;
        await RefreshAuditAndRecycleAsync();
    }

    [RelayCommand]
    public async Task CompleteNoteAsync(string? noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return;
        await _noteStore.MarkCompletedAsync(noteId);
        await RefreshMemoryDrawerAsync();
    }

    [RelayCommand]
    public async Task DeleteNoteAsync(string? noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return;
        var deleted = await _noteStore.DeleteAsync(noteId);
        if (deleted != null)
        {
            await _recycleBin.AddAsync(
                GlauxRecycleKind.Note,
                deleted.Id,
                deleted.Content.Length > 40 ? deleted.Content[..40] + "…" : deleted.Content,
                deleted.WorkspaceId,
                GlauxTriggerSource.UserChat,
                "从 Glaux 备忘列表删除",
                JsonSerializer.Serialize(deleted));
        }
        await RefreshMemoryDrawerAsync();
    }

    [RelayCommand]
    public async Task SearchRecallAsync()
    {
        RecallHits.Clear();
        var q = RecallSearchQuery?.Trim();
        if (string.IsNullOrWhiteSpace(q)) return;

        var hits = await _memoryIndexService.RecallAsync(q, limit: 10);
        foreach (var h in hits)
        {
            RecallHits.Add(new GlauxRecallRowViewModel(
                h.StartSeqId,
                h.EndSeqId,
                h.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                h.RetrievalMode,
                h.Snippet));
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

        for (var i = older.Count - 1; i >= 0; i--)
        {
            Messages.Insert(0, new GlauxMessageItemViewModel(older[i]));
        }
    }

    public async Task LoadLatestHistoryAsync()
    {
        var recent = await _threadStore.GetRecentMessagesAsync(InitialPageSize);
        Messages.Clear();
        foreach (var m in recent)
        {
            Messages.Add(new GlauxMessageItemViewModel(m));
        }

        _oldestLoadedSeqId = recent.Count > 0 ? recent[0].SeqId : null;
        _hasMoreHistory = recent.Count >= InitialPageSize;
        CanLoadOlderHistory = _hasMoreHistory;
        _initialHistoryLoaded = true;
        OnPropertyChanged(nameof(ShowHeroEmptyStage));
        OnPropertyChanged(nameof(ShowMessageList));
    }

    public async Task RefreshActiveDrawerAsync()
    {
        switch (ActiveDrawer)
        {
            case GlauxDrawerTab.Schedule:
                await RefreshScheduleDrawerAsync();
                break;
            case GlauxDrawerTab.Memory:
                await RefreshMemoryDrawerAsync();
                break;
            case GlauxDrawerTab.Capabilities:
                await RefreshCapabilitiesDrawerAsync();
                break;
            case GlauxDrawerTab.Audit:
                await RefreshAuditAndRecycleAsync();
                break;
        }
    }

    private async Task RefreshScheduleDrawerAsync()
    {
        SyncFromConfig();
        await RefreshBudgetSummaryAsync();

        CronTasks.Clear();
        if (_cronTaskReader != null)
        {
            var tasks = _cronTaskReader.GetTasks();
            foreach (var t in tasks.Take(20))
            {
                CronTasks.Add(new GlauxCronRowViewModel(
                    t.Id,
                    t.Name,
                    t.CronExpression,
                    t.IsEnabled));
            }
        }
    }

    private async Task RefreshBudgetSummaryAsync()
    {
        var usage = await _auditLedger.GetDailyBudgetUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        var runCap = MaxDailyAutonomousRuns == 0 ? "不限" : MaxDailyAutonomousRuns.ToString(CultureInfo.InvariantCulture);
        var tokCap = MaxDailyAutonomousTokens == 0
            ? "不限"
            : MaxDailyAutonomousTokens >= 1_000_000
                ? $"{MaxDailyAutonomousTokens / 1_000_000.0:0.#}M"
                : MaxDailyAutonomousTokens.ToString("N0", CultureInfo.InvariantCulture);
        DailyBudgetSummaryText = $"今日静默探索：{usage.AutonomousRuns} / {runCap} 次 · {usage.AutonomousTokens:N0} / {tokCap} tokens";
    }

    private async Task RefreshMemoryDrawerAsync()
    {
        var notes = await _noteStore.ListAsync(includeCompleted: false);
        Notes.Clear();
        foreach (var n in notes)
        {
            var kindText = n.Kind switch
            {
                GlauxNoteKind.Reminder => "提醒",
                GlauxNoteKind.PendingTask => "待办",
                GlauxNoteKind.ContextMapping => "语境",
                _ => "记忆"
            };
            var dueText = n.DueAtUtc.HasValue
                ? n.DueAtUtc.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : null;
            Notes.Add(new GlauxNoteRowViewModel(n.Id, kindText, n.Content, dueText, n.CompletedAtUtc.HasValue));
        }

        var chapters = await _threadStore.GetChaptersAsync(limit: 50);
        ChapterCount = chapters.Count;
        RollingSummaryPreview = (await _threadStore.GetRollingSummaryAsync())?.Trim() ?? string.Empty;
    }

    private async Task RefreshCapabilitiesDrawerAsync()
    {
        Capabilities.Clear();

        IReadOnlyList<WorkspaceProfile> wsList = _workspaceService != null
            ? await _workspaceService.LoadAllAsync()
            : Array.Empty<WorkspaceProfile>();
        Capabilities.Add(new GlauxCapabilityRowViewModel(
            $"工作区（{wsList.Count}）",
            wsList.Count == 0
                ? "当前尚未绑定工作区"
                : string.Join("、", wsList.Take(6).Select(w => w.Name)) + (wsList.Count > 6 ? " 等" : string.Empty)));

        IReadOnlyList<SkillDescriptor> skills = _skillCatalogService?.GetSnapshot().Skills ?? Array.Empty<SkillDescriptor>();
        Capabilities.Add(new GlauxCapabilityRowViewModel(
            $"已安装 Skill（{skills.Count}）",
            skills.Count == 0
                ? "暂无 Skill"
                : string.Join("、", skills.Take(6).Select(s => s.Name)) + (skills.Count > 6 ? " 等" : string.Empty)));

        IReadOnlyList<McpToolDescriptor> mcpTools = _mcpToolHost?.ListTools() ?? Array.Empty<McpToolDescriptor>();
        var servers = mcpTools.Select(t => t.Server).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Capabilities.Add(new GlauxCapabilityRowViewModel(
            $"已连接 MCP（{servers.Count} 个服务 · {mcpTools.Count} 个工具）",
            servers.Count == 0 ? "暂无已连接的 MCP 服务" : string.Join("、", servers)));

        var builtInCount = _functionRegistry?.GetAllAvailableToolDefinitions(allowInteractiveTools: false).Count() ?? 0;
        Capabilities.Add(new GlauxCapabilityRowViewModel(
            $"可用工具（{builtInCount}）",
            "自动继承 Ergasterion 与 Peripatos 全部工具，以及跨模式调度与历史回忆工具"));
    }

    private async Task RefreshAuditAndRecycleAsync()
    {
        var entries = await _auditLedger.QueryAsync(limit: 60);
        AuditEntries.Clear();
        foreach (var e in entries)
        {
            var src = e.TriggerSource switch
            {
                GlauxTriggerSource.UserChat => "对话",
                GlauxTriggerSource.ProactiveExploration => "静默探索",
                GlauxTriggerSource.ScheduledTask => "定时任务",
                GlauxTriggerSource.Briefing => "简报",
                GlauxTriggerSource.SystemEvent => "系统事件",
                _ => "操作"
            };
            AuditEntries.Add(new GlauxAuditRowViewModel(
                e.Id,
                e.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                src,
                e.Summary,
                e.ToolName,
                e.Succeeded,
                e.RecycleBinId,
                CanRestore: !string.IsNullOrWhiteSpace(e.RecycleBinId) && !e.IsUndone));
        }

        var items = await _recycleBin.ListAsync(includeRestored: false);
        RecycleItems.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            var kindText = item.Kind switch
            {
                GlauxRecycleKind.Conversation => "会话",
                GlauxRecycleKind.Workspace => "项目",
                GlauxRecycleKind.Note => "备忘",
                GlauxRecycleKind.CronTask => "定时任务",
                _ => "项目"
            };
            var daysLeft = Math.Max(0, (int)Math.Ceiling((item.ExpiresAtUtc - now).TotalDays));
            RecycleItems.Add(new GlauxRecycleRowViewModel(
                item.Id,
                kindText,
                item.DisplayTitle,
                item.Reason,
                $"剩余 {daysLeft} 天",
                item.RestoredAtUtc.HasValue));
        }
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
                OnPropertyChanged(nameof(ShowHeroEmptyStage));
                OnPropertyChanged(nameof(ShowMessageList));
                if (IsOpen)
                {
                    ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            if (!IsOpen)
            {
                UnreadProactiveCount++;
            }
        });
    }

    private void OnLedgerOrBinChanged(object? sender, EventArgs e)
    {
        if (IsOpen && ActiveDrawer == GlauxDrawerTab.Audit)
        {
            PostToUi(() => _ = RefreshAuditAndRecycleAsync());
        }
        else if (IsOpen && ActiveDrawer == GlauxDrawerTab.Schedule)
        {
            PostToUi(() => _ = RefreshBudgetSummaryAsync());
        }
    }

    private void OnNotesChanged(object? sender, EventArgs e)
    {
        if (IsOpen && ActiveDrawer == GlauxDrawerTab.Memory)
        {
            PostToUi(() => _ = RefreshMemoryDrawerAsync());
        }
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _agentService.BusyChanged -= OnAgentBusyChanged;
        _agentService.ProactiveMessageArrived -= OnProactiveMessageArrived;
        _auditLedger.AuditChanged -= OnLedgerOrBinChanged;
        _recycleBin.RecycleBinChanged -= OnLedgerOrBinChanged;
        _noteStore.NotesChanged -= OnNotesChanged;
    }
}
