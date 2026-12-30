using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Cron;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels.GameMode;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable, ICronSessionHost, IGlauxSessionHost, IConversationNavigationTarget
{
    private readonly ILogger _logger = Log.ForContext<MainWindowViewModel>();
    private readonly IChatService? _chatService;
    private readonly IConfigService? _configService;
    private readonly ILocalizationService? _localizationService;
    private readonly ISystemNotificationService? _notifications;
    private readonly IAppForegroundProbe? _foregroundProbe;
    private readonly ChatSessionFactory? _chatSessionFactory;
    private readonly IConversationArchiveService? _conversationArchiveService;
    private readonly IConversationArchiveStore? _conversationStore;
    private readonly IWorkspaceService? _workspaceService;
    private readonly IContextPolicyProvider? _contextPolicyProvider;
    private readonly IUserInteractionService? _userInteractionService;
    private readonly AppConfigurationSession? _configurationSession;
    private readonly IPlatformPathService? _platformPathService;
    private readonly ICronSessionLauncher? _cronSessionLauncher;
    private readonly IConversationNavigator? _conversationNavigator;
    private readonly IGlauxSessionOrchestrator? _glauxOrchestrator;
    private readonly IGlauxProactiveEngine? _glauxProactiveEngine;
    private readonly IGlauxSystemObserver? _glauxObserver;
    private readonly GlauxModalViewModel? _glaux;
    private readonly CronExecutionWorker? _cronExecutionWorker;
    private readonly ApprovalQueueViewModel? _approvalQueue;
    private readonly ClarificationQueueViewModel? _clarificationQueue;
    private readonly ILogService? _logService;
    private readonly Func<SkillsConnectorsViewModel>? _skillsConnectorsFactory;
    private readonly Func<AppSettingsViewModel>? _appSettingsFactory;
    private readonly Func<ProviderModelsViewModel>? _providerModelsFactory;
    private readonly IConversationTitleGenerator? _titleGenerator;
    private readonly IAutoUpdateCheckService? _autoUpdateCheckService;
    private readonly IUpdateService? _updateService;
    private readonly Func<UpdateCheckResult, Task>? _openUpdateDialogAsync;
    private bool _disposed;
    private int _logRefreshPosted;
    private int _logQueryGeneration;

    public WorkspaceWorkbenchViewModel? Workbench { get; }
    public EmbeddedBrowserViewModel? Browser { get; }
    public RightPaneViewModel RightPane { get; }
    public ModePortalViewModel ModePortal { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeripatosMode))]
    [NotifyPropertyChangedFor(nameof(IsErgasterionMode))]
    [NotifyPropertyChangedFor(nameof(IsPolisMode))]
    [NotifyPropertyChangedFor(nameof(IsGameModeActive))]
    [NotifyPropertyChangedFor(nameof(ShowTopRightChatControls))]
    [NotifyPropertyChangedFor(nameof(ShowUpdatePromptCard))]
    private AppMode _activeAppMode = AppMode.Ergasterion;

    public bool IsGameModeEnabled => (Config ?? _configService?.Load())?.GameModeEnabled == true;
    public bool IsPeripatosMode => ActiveAppMode == AppMode.Peripatos;
    public bool IsErgasterionMode => ActiveAppMode == AppMode.Ergasterion;
    public bool IsPolisMode => IsGameModeEnabled && ActiveAppMode == AppMode.Polis;

    public string OpenModePortalTooltip => IsGameModeEnabled
        ? L("AppMode.OpenPortal.TooltipWithPolis", "Open the mode portal to switch between Peripatos, Ergasterion, and Polis")
        : L("AppMode.OpenPortal.Tooltip", "Open the mode portal to switch between Peripatos and Ergasterion");

    /// <summary>启动模式选择门廊是否可见（默认关闭，仅在桌面启动门禁命中时开启，避免干扰无头测试）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTopRightChatControls))]
    [NotifyPropertyChangedFor(nameof(ShowGlauxCornerEntry))]
    [NotifyPropertyChangedFor(nameof(ShowUpdatePromptCard))]
    [NotifyPropertyChangedFor(nameof(IsBrowserPreviewActive))]
    [NotifyPropertyChangedFor(nameof(IsNativeOfficePreviewSuppressed))]
    private bool _isModePortalVisible;

    partial void OnIsModePortalVisibleChanged(bool value)
    {
        SyncPolisHostSuppression();
    }

    public GlauxModalViewModel? Glaux => _glaux;
    public bool IsGlauxOpen => _glaux?.IsOpen == true;
    public bool IsAnyModalOverlayOpen => !IsConversationPageActive || IsGlauxOpen;
    public bool ShowGlauxCornerEntry =>
        _glaux?.IsGlauxEntryEnabled == true
        && IsConversationPageActive
        && !IsModePortalVisible
        && !IsGlauxOpen;

    public bool ShowTopRightChatControls => IsConversationPageActive && !IsModePortalVisible && !IsPolisMode && !IsGlauxOpen;

    private ConversationSessionItemViewModel? _lastSelectedPeripatosConversation;
    private ConversationSessionItemViewModel? _lastSelectedErgasterionConversation;
    private bool _workbenchHasActiveWorkspace;
    private readonly ISessionUiStateStore? _sessionUiStateStore;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private string? _activeUiStateConversationId;
    private bool _isApplyingSessionUiState;
    private SessionLayoutState? _ergasterionDefaultLayout;
    private SessionLayoutState? _peripatosDefaultLayout;

    /// <summary>会话级布局存档（宽/窄/折叠/展开）切换后通知主窗口重算列宽。</summary>
    public event EventHandler? ShellLayoutRestoreRequested;

    [ObservableProperty]
    private bool _isRightPanelExpanded;

    public bool IsLeftPanelCollapsed => IsPeripatosMode
        ? Config?.MainLayout.PeripatosLeftPanelCollapsed == true
        : Config?.MainLayout.LeftPanelCollapsed == true;
    public bool ShowLeftPanel => !IsLeftPanelCollapsed;
    public bool ShowLeftSideSplitter => !IsLeftPanelCollapsed;

    /// <summary>语义右栏（统一标签工作台）是否整体收起。</summary>
    public bool IsRightPanelCollapsed => IsPeripatosMode
        ? Config?.MainLayout.PeripatosRightPanelCollapsed ?? true
        : Config?.MainLayout.RightPanelCollapsed == true;

    public double GetActiveLeftWidth()
    {
        var layout = Config?.MainLayout;
        if (layout == null) return 292;
        return IsPeripatosMode ? layout.PeripatosLeftWidth : layout.LeftWidth;
    }

    public double GetActiveRightWidth()
    {
        var layout = Config?.MainLayout;
        if (layout == null) return 470;
        return IsPeripatosMode ? layout.PeripatosRightWidth : layout.RightWidth;
    }

    public void SetActiveLeftWidth(double width)
    {
        var layout = Config?.MainLayout;
        if (layout == null) return;
        if (IsPeripatosMode)
        {
            layout.PeripatosLeftWidth = width;
            if (_peripatosDefaultLayout != null) _peripatosDefaultLayout.LeftWidth = width;
        }
        else
        {
            layout.LeftWidth = width;
            if (_ergasterionDefaultLayout != null) _ergasterionDefaultLayout.LeftWidth = width;
        }
        PersistActiveConversationUiState();
    }

    public void SetActiveRightWidth(double width)
    {
        var layout = Config?.MainLayout;
        if (layout == null) return;
        if (IsPeripatosMode)
        {
            layout.PeripatosRightWidth = width;
            if (_peripatosDefaultLayout != null) _peripatosDefaultLayout.RightWidth = width;
        }
        else
        {
            layout.RightWidth = width;
            if (_ergasterionDefaultLayout != null) _ergasterionDefaultLayout.RightWidth = width;
        }
        PersistActiveConversationUiState();
    }
    public bool ShowRightPanelGrid => !IsRightPanelCollapsed;
    public bool ShowRightExpandButton => !IsRightPanelCollapsed;
    public bool ShowRightSideSplitter => !IsRightPanelCollapsed && !IsRightPanelExpanded;
    public bool IsConversationPanelVisible => !IsRightPanelExpanded;
    public int RightPanelGridColumn => IsRightPanelExpanded ? 2 : 4;
    public bool ShowCollapsedLeftBrandInCenter => IsLeftPanelCollapsed && IsConversationPanelVisible;
    public bool ShowCollapsedLeftBrandInRight => IsLeftPanelCollapsed && !IsConversationPanelVisible;
    public bool ShowExpandedApprovalPill => IsRightPanelExpanded && _approvalQueue?.HasPending == true;
    public bool ShowExpandedClarificationPill => IsRightPanelExpanded && _clarificationQueue?.HasPending == true;

    public bool IsBrowserPreviewActive =>
        !IsRightPanelCollapsed
        && IsConversationPageActive
        && !IsModePortalVisible
        && !IsGlauxOpen
        && RightPane.ShowBrowserContent;
    public bool IsNativeOfficePreviewSuppressed =>
        !IsConversationPageActive
        || IsModePortalVisible
        || IsGlauxOpen
        || IsRightPanelCollapsed
        || (Workbench?.SelectedEditorTab?.Mode == WorkspaceEditorMode.Office && !RightPane.ShowEditorContent);

    /// <summary>当右栏以非全宽分屏展示原生 CEF 或 Office WebView 时，右下角会被原生视图遮挡，用于把更新提示卡片避让到纯 XAML 区域。</summary>
    public bool IsRightPaneNativeOccludingBottomRight =>
        !IsRightPanelCollapsed
        && !IsRightPanelExpanded
        && IsConversationPageActive
        && !IsModePortalVisible
        && !IsGlauxOpen
        && (RightPane.ShowBrowserContent || RightPane.IsOfficePreviewActive);

    public bool HasUnreadUpdateBadge => _autoUpdateCheckService?.HasUnreadUpdateBadge == true;

    public bool IsUpdatePromptVisible => _autoUpdateCheckService?.IsPromptVisible == true;

    public bool ShowUpdatePromptCard =>
        IsUpdatePromptVisible
        && IsConversationPageActive
        && !IsModePortalVisible
        && !IsPolisMode
        && !IsGlauxOpen;

    public string UpdatePromptTitle => L("Update.Prompt.Title", "New version available");

    public string UpdatePromptVersionText
    {
        get
        {
            var latest = _autoUpdateCheckService?.AvailableUpdate?.LatestVersion;
            if (string.IsNullOrWhiteSpace(latest)) return string.Empty;
            var trimmed = latest.Trim();
            return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? $"v{trimmed[1..]}" : $"v{trimmed}";
        }
    }

    public string UpdatePromptDetailText
    {
        get
        {
            var available = _autoUpdateCheckService?.AvailableUpdate;
            if (available == null) return string.Empty;
            var sizeSummary = UpdateDisplayFormatter.FormatDownloadSizeSummary(available, _localizationService);
            return string.IsNullOrWhiteSpace(sizeSummary)
                ? L("Update.Prompt.DetailFallback", "Click to view release notes and install.")
                : sizeSummary;
        }
    }

    public string SettingsButtonToolTip
    {
        get
        {
            var baseTip = L("Settings.Window.Title", "App Settings");
            var latest = _autoUpdateCheckService?.AvailableUpdate?.LatestVersion;
            if (!HasUnreadUpdateBadge || string.IsNullOrWhiteSpace(latest))
                return baseTip;
            return string.Format(
                CultureInfo.CurrentCulture,
                L("Update.Settings.BadgeTooltip", "{0} (New version {1} available)"),
                baseTip,
                latest);
        }
    }
    public bool IsPetSuppressedByExpandedRight => IsRightPanelExpanded && (RightPane.ShowBrowserContent || RightPane.IsOfficePreviewActive);

    public string LeftPanelToggleTip => IsLeftPanelCollapsed
        ? L("MainWindow.Tip.ExpandLeftPanel", "Expand sidebar")
        : L("MainWindow.Tip.CollapseLeftPanel", "Collapse sidebar");

    public string RightPanelToggleTip => IsRightPanelCollapsed
        ? L("MainWindow.Tip.ExpandRightPanel", "Expand right workspace")
        : L("MainWindow.Tip.CollapseRightPanel", "Collapse right workspace");

    public string RightPanelExpandIconKey => IsRightPanelExpanded
        ? "AthenaIconBrowserExitFullView"
        : "AthenaIconBrowserEnterFullView";

    public string RightPanelExpandTip => IsRightPanelExpanded
        ? L("MainWindow.Tip.RestoreRightPanel", "Restore split view")
        : L("MainWindow.Tip.MaximizeRightPanel", "Expand right workspace");

    /// <summary>主窗口中间标题栏展示的当前会话名（跟随选中会话标题实时刷新）。</summary>
    public string ActiveConversationTitle =>
        !string.IsNullOrWhiteSpace(SelectedConversation?.Title)
            ? SelectedConversation.Title
            : L("Chat.Header", "Current conversation");

    [ObservableProperty]
    private bool _isHeaderRenamingConversation;

    [ObservableProperty]
    private string _headerRenameText = string.Empty;

    partial void OnIsRightPanelExpandedChanged(bool value)
    {
        if (value && IsRightPanelCollapsed)
        {
            IsRightPanelExpanded = false;
            return;
        }
        RaiseShellLayoutPropertiesChanged();
        if (!_isApplyingSessionUiState)
            PersistActiveConversationUiState();
    }

    /// <summary>独立城邦游戏模式 ViewModel。</summary>
    public GameModeViewModel? GameMode { get; }

    public bool IsGameModeActive => IsPolisMode;

    private void OnPolisModelReadinessChanged(object? sender, bool ready)
    {
        ModePortal.IsPolisModelReady = ready;
    }

    private void SyncPolisHostSuppression()
    {
        GameMode?.SetHostOverlaySuppressed(IsModePortalVisible || !IsConversationPageActive || IsGlauxOpen);
    }

    public AppConfig? Config => _configurationSession?.Current;

    private string L(string key, string fallback) => _localizationService?.GetString(key, fallback) ?? fallback;

    /// <summary>用户配置的"面板透明度"分率（0 = 完全不透明，0.8 = 80% 透明）。</summary>
    public double PanelTransparency => Config?.MainLayout.PanelTransparency ?? 0.0;

    /// <summary>XAML 直接消费的 Border.Opacity 值：透明度 0 对应不透明（Opacity=1），透明度 0.8 对应 20% 不透明（Opacity=0.2）。</summary>
    public double ShellPanelOpacity => 1.0 - PanelTransparency;

    /// <summary>
    /// 面板是否使用毛玻璃材质。这里只暴露用户意图，材质本身（tint 上限、描边、投影、模糊底图）
    /// 由 MainWindow.ApplyShellPanelMaterial 渲染——ViewModel 不持有任何画笔或效果。
    /// </summary>
    public bool PanelGlassEnabled => Config?.MainLayout.PanelGlassEnabled == true;

    private MainLayoutSettings? _trackedMainLayout;

    private void TrackMainLayout(MainLayoutSettings? layout)
    {
        if (ReferenceEquals(_trackedMainLayout, layout)) return;
        if (_trackedMainLayout != null)
            _trackedMainLayout.PropertyChanged -= OnMainLayoutPropertyChanged;
        _trackedMainLayout = layout;
        if (_trackedMainLayout != null)
            _trackedMainLayout.PropertyChanged += OnMainLayoutPropertyChanged;
    }

    private void OnMainLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 任意子属性变化都重抛顶层派生属性，避免遗漏其他将来新增的 MainLayout 字段。
        if (e.PropertyName == nameof(MainLayoutSettings.PanelTransparency))
        {
            OnPropertyChanged(nameof(PanelTransparency));
            OnPropertyChanged(nameof(ShellPanelOpacity));
        }
        else if (e.PropertyName == nameof(MainLayoutSettings.PanelGlassEnabled))
        {
            OnPropertyChanged(nameof(PanelGlassEnabled));
        }
        else if (e.PropertyName is nameof(MainLayoutSettings.LeftPanelCollapsed)
                 or nameof(MainLayoutSettings.PeripatosLeftPanelCollapsed))
        {
            if (!_isApplyingSessionUiState)
            {
                SyncModeDefaultLayoutFromConfig(e.PropertyName);
                PersistActiveConversationUiState();
            }
            RaiseShellLayoutPropertiesChanged();
        }
        else if (e.PropertyName is nameof(MainLayoutSettings.RightPanelCollapsed)
                 or nameof(MainLayoutSettings.PeripatosRightPanelCollapsed))
        {
            if (IsRightPanelCollapsed && IsRightPanelExpanded)
                IsRightPanelExpanded = false;
            if (!_isApplyingSessionUiState)
            {
                SyncModeDefaultLayoutFromConfig(e.PropertyName);
                PersistActiveConversationUiState();
            }
            RaiseShellLayoutPropertiesChanged();
        }
    }

    public BulkObservableCollection<LogEntryViewModel> CompactLogEntries { get; } = new();

    private ViewModelBase? _activePage;
    public ViewModelBase? ActivePage => _activePage;
    public bool IsConversationPageActive => ActivePage == null;
    public ApprovalQueueViewModel? ApprovalQueue => _approvalQueue;
    public ClarificationQueueViewModel? ClarificationQueue => _clarificationQueue;
    public ToolApprovalModePickerViewModel? ApprovalModePicker { get; }

    public string ActivePageTitle => ActivePage switch
    {
        AppSettingsViewModel => L("Settings.Window.Title", "App Settings"),
        ProviderModelsViewModel => L("ProviderModels.Title", "Providers and models"),
        SkillsConnectorsViewModel => L("Connectors.Window.Title", "Skills and extensions"),
        WorkspaceContextSettingsViewModel => L("WorkspaceContext.Title", "Workspace context settings"),
        TasksViewModel _ => L("Window.Tasks.Title", "Scheduled tasks"),
        KnowledgeBaseViewModel _ => L("Window.KnowledgeBase.Title", "Knowledge base"),
        _ => string.Empty
    };

    public string ActivePageIconKey => ActivePage switch
    {
        AppSettingsViewModel => "AthenaIconSettings",
        ProviderModelsViewModel => "AthenaIconModelProvider",
        SkillsConnectorsViewModel => "AthenaIconSkillsConnectors",
        WorkspaceContextSettingsViewModel => "AthenaIconWorkspace",
        TasksViewModel _ => "AthenaIconScheduledMessages",
        KnowledgeBaseViewModel _ => "AthenaIconKnowledgeBase",
        _ => "AthenaIconSettings"
    };

    [ObservableProperty]
    private int _globalErrorCount;

    public ObservableCollection<WorkspaceConversationGroupViewModel> ConversationGroups { get; } = new();

    /// <summary>漫游模式（Peripatos）独立扁平时间轴会话列表（与工坊模式严格隔离）。</summary>
    public ObservableCollection<ConversationSessionItemViewModel> PeripatosConversations { get; } = new();

    public ObservableCollection<ConversationSessionItemViewModel> PinnedConversations { get; } = new();

    private IEnumerable<ConversationSessionItemViewModel> AllConversations
        => PeripatosConversations.Concat(ConversationGroups.SelectMany(group => group.Conversations));

    private IEnumerable<ConversationSessionItemViewModel> ActiveModeConversations
        => IsPeripatosMode
            ? PeripatosConversations
            : ConversationGroups.SelectMany(group => group.Conversations);

    private bool ContainsConversation(ConversationSessionItemViewModel session)
        => PeripatosConversations.Contains(session)
           || ConversationGroups.Any(group => group.Conversations.Contains(session));

    public bool HasPinnedConversations => PinnedConversations.Count > 0;

    [ObservableProperty]
    private ConversationSessionItemViewModel? _selectedConversation;

    [ObservableProperty]
    private string _conversationSearchText = string.Empty;

    private CancellationTokenSource? _historySearch;

    partial void OnConversationSearchTextChanged(string value)
    {
        _historySearch?.Cancel();
        var query = value.Trim();
        ApplySearch(query, null);
        if (query.Length == 0) return;
        var cancellation = new CancellationTokenSource();
        _historySearch = cancellation;
        AsyncEventGuard.Run(async () =>
        {
            try
            {
                await Task.Delay(100, cancellation.Token);
                // Snapshot immutable strings on the UI thread. Parse formatted text off screen,
                // leaving closed conversations in SQLite and live message collections on the UI.
                var pending = AllConversations.Where(s => !s.IsSearchMatch).ToArray();
                var closed = pending.Where(s => s.SearchableMessages == null).Select(s => s.HistoryId).ToHashSet();
                var loaded = pending.Where(s => s.SearchableMessages != null).Select(s => (s.HistoryId,
                    Sources: SearchSources(s.SearchableMessages!).Where(Markup.ChatMarkdownDocuments.MayContainFormatting).ToArray())).ToArray();
                var matches = await Task.Run(() =>
                {
                    var pattern = new LiveMarkdown.Avalonia.TextSearchPattern(query);
                    bool Matches(string text) => Markup.ChatMarkdownDocuments.Matches(text, pattern, cancellation.Token);
                    var found = closed.Count > 0 && _conversationStore is IConversationDirectory directory
                        ? directory.FindByContent(closed, Matches, cancellation.Token)
                        : new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (id, sources) in loaded)
                        if (sources.Any(Matches)) found.Add(id);
                    return found;
                }, cancellation.Token);
                if (!cancellation.IsCancellationRequested) ApplySearch(query, matches);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(_historySearch, cancellation)) _historySearch = null;
                cancellation.Dispose();
            }
        }, "SearchConversationHistory");
    }

    private static IEnumerable<string> SearchSources(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (!string.IsNullOrEmpty(message.Content)) yield return message.Content;
            foreach (var segment in message.Segments)
                if (segment.IsMarkdown && !string.IsNullOrEmpty(segment.Text) && segment.Text != message.Content)
                    yield return segment.Text;
        }
    }

    private void ApplySearch(string query, HashSet<string>? contentMatches)
    {
        foreach (var session in PeripatosConversations)
        {
            session.IsSearchMatch = string.IsNullOrEmpty(query)
                                    || session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                                    || contentMatches?.Contains(session.HistoryId) == true
                                    || (session.SearchableMessages is { } messages && SearchSources(messages)
                                        .Any(text => text.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var group in ConversationGroups)
        {
            using var _ = group.DeferVisibleSync();
            var groupMatches = string.IsNullOrEmpty(query)
                               || group.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                               || group.DirectoryPath.Contains(query, StringComparison.OrdinalIgnoreCase);
            foreach (var session in group.Conversations)
            {
                session.IsSearchMatch = groupMatches
                                        || session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                                        || contentMatches?.Contains(session.HistoryId) == true
                                        || (session.SearchableMessages is { } messages && SearchSources(messages)
                                            .Any(text => text.Contains(query, StringComparison.OrdinalIgnoreCase)));
            }
            group.IsSearchMatch = groupMatches || group.Conversations.Any(session => session.IsSearchMatch);
            if (!string.IsNullOrEmpty(query) && group.IsSearchMatch) group.IsExpanded = true;
        }
    }

    [ObservableProperty]
    private bool _isConversationTreeLoading = true;

    public WorkspaceConversationGroupViewModel? GlobalConversationGroup => ConversationGroups.FirstOrDefault(group => group.Workspace == null);

    /// <summary>
    /// 会话切换的第一拍，**刻意只做选中本身**。
    ///
    /// 选中态有两条 UI 线程驱动的动效要跑（row-accent 的 0.38s 生长、会话行背景的 0.18s 淡入），
    /// 这一段时间里 UI 线程必须是空的。改动前这里还顺手做了：空会话摘除（改 ObservableCollection
    /// → 整棵会话树重排）、MainConversationViewModel 换绑（桌宠视图重建）、旧 VM Dispose、
    /// SetWorkspaceAsync（销毁编辑器标签页、丢弃文件监视器、清空文件与 Git 两个集合）、
    /// 终端作用域切换、静默标题的 UI 线程取样。每一件都落在动效的头几帧上，
    /// 于是动效不是"没播"，而是播得一顿一顿。它们全部挪进了 <see cref="OnConversationSurfaceSwapDue"/>。
    ///
    /// 判断一件事该不该留在这一拍，标准只有一个：它是不是"这一行被选中了"本身。
    /// </summary>
    private ConversationSessionItemViewModel? _observedSelectedConversation;

    partial void OnSelectedConversationChanged(ConversationSessionItemViewModel? oldValue, ConversationSessionItemViewModel? newValue)
    {
        if (IsHeaderRenamingConversation)
            CancelHeaderRename();
        if (_observedSelectedConversation != null)
            _observedSelectedConversation.PropertyChanged -= OnSelectedConversationPropertyChanged;
        _observedSelectedConversation = newValue;
        if (_observedSelectedConversation != null)
            _observedSelectedConversation.PropertyChanged += OnSelectedConversationPropertyChanged;
        OnPropertyChanged(nameof(ActiveConversationTitle));

        if (oldValue != null) oldValue.IsSelected = false;
        if (newValue == null) return;
        newValue.IsSelected = true;
        if (newValue.SessionMode == AppMode.Peripatos)
            _lastSelectedPeripatosConversation = newValue;
        else
            _lastSelectedErgasterionConversation = newValue;
        // 连切时会攒下多个待退场会话（A→B→C 要各自结算 A 和 B），所以是队列而不是单个字段。
        if (oldValue != null && !ReferenceEquals(oldValue, newValue)) _pendingRetirement.Add(oldValue);
        if (newValue.ConsumeSkipInitialSwitchVeil())
        {
            // 新建空白会话已在内存中就绪且无消息气泡树，无需弹出切换加载幕布，直接切入并启动一次性 Logo 入场动效。
            CommitImmediateEmptyConversationSwap(newValue);
            return;
        }
        if (oldValue == null && IsConversationTreeLoading && !IsGameModeActive &&
            (newValue.LoadedChat == null || ReferenceEquals(newValue.LoadedChat, DisplayedConversation)))
        {
            // No outgoing row or content on first launch. Prepare the initial conversation
            // while the shell is being laid out; the selection animation delay is for switches.
            _conversationSurfaceGeneration++;
            IsConversationSwitching = true;
            AsyncEventGuard.Run(SwapSelectedAsync, nameof(SwapSelectedAsync));
        }
        else BeginConversationSurfaceSwap(newValue);
    }

    /// <summary>切走但还没结算的会话：空会话摘除与静默标题生成都推迟到换绑那一拍统一处理。</summary>
    private readonly List<ConversationSessionItemViewModel> _pendingRetirement = new();

    /// <summary>
    /// 结算所有切走的会话：空会话（无消息、无草稿）从树上摘掉并删档，其余的排一次静默标题生成。
    /// 放在换绑那一拍而不是选中那一拍，是因为它改的是会话树的 ObservableCollection——
    /// 在选中动效跑的那 0.38s 里动列表，动效就是一顿。
    /// </summary>
    private void RetirePendingConversations(ConversationSessionItemViewModel? current)
    {
        if (_pendingRetirement.Count == 0) return;
        var retiring = _pendingRetirement.ToList();
        _pendingRetirement.Clear();
        foreach (var session in retiring)
        {
            if (ReferenceEquals(session, current) || session.LoadedChat == null) continue;
            if (session.Chat.Messages.Count == 0 && string.IsNullOrWhiteSpace(session.Chat.InputText))
            {
                if (session.SessionMode == AppMode.Peripatos)
                {
                    PeripatosConversations.Remove(session);
                    if (ReferenceEquals(_lastSelectedPeripatosConversation, session))
                        _lastSelectedPeripatosConversation = null;
                }
                else
                {
                    var group = ConversationGroups.FirstOrDefault(candidate => candidate.Conversations.Contains(session));
                    group?.Conversations.Remove(session);
                    if (ReferenceEquals(_lastSelectedErgasterionConversation, session))
                        _lastSelectedErgasterionConversation = null;
                }
                PinnedConversations.Remove(session);
                OnPropertyChanged(nameof(HasPinnedConversations));
                var retiringConvId = session.ConversationId;
                session.Dispose();
                if (_conversationStore != null) _ = _conversationStore.DeleteAsync(session.HistoryId);
                CleanupDeletedConversationResources(retiringConvId);
                continue;
            }
            // 静默生成/更新标题（无 UI 提示，仅日志）。已摘除的空会话不在树中，不会触发。
            if (ContainsConversation(session))
                _ = GenerateSilentTitleAsync(session);
        }
    }

    /// <summary>
    /// 把工作区 / 工作台 / 终端切到当前会话的作用域。这是切换里除气泡树之外最贵的一档
    /// （SetWorkspaceAsync 要销毁编辑器标签页、丢弃文件监视器、清空文件与 Git 集合），
    /// 所以和换绑同一拍执行——那一拍屏幕上已经是幕布，卡在哪里都看不见。
    /// </summary>
    private void OnSelectedConversationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationSessionItemViewModel.Title))
            OnPropertyChanged(nameof(ActiveConversationTitle));
    }

    private static string ConversationTerminalScopeKey(string conversationId) => $"conv:{conversationId}";

    private void ActivateConversationScope(ConversationSessionItemViewModel session)
    {
        var terminalScope = ConversationTerminalScopeKey(session.ConversationId);
        if (session.SessionMode == AppMode.Peripatos)
        {
            // 漫游模式零工作区监视开销：不挂 WorkspaceWorkbench，若此前挂着工坊工作区则显式释放以停止 Watcher 与 Git 轮询。
            _workspaceService?.SetActiveWorkspace(null);
            if (Workbench != null && _workbenchHasActiveWorkspace)
            {
                _workbenchHasActiveWorkspace = false;
                _ = Workbench.SetWorkspaceAsync(null, preserveEditorTabs: true);
            }
            var latestMountedDir = session.LoadedChat?.GetMountedDirectoryPaths().LastOrDefault();
            TerminalPanelViewModel.ActivateScope(terminalScope, latestMountedDir);
            return;
        }

        _workspaceService?.SetActiveWorkspace(session.Workspace);
        if (Workbench != null)
        {
            // 工坊模式立即绑定工作区：保证中间输入框 Git 分支标志、启动器「工作区文件树 / 差异审查」状态立即可见，
            // 并由会话级存档（RightPane.SwitchConversationSessionAsync）接管编辑器标签生命周期。
            _workbenchHasActiveWorkspace = session.Workspace != null;
            _ = Workbench.SetWorkspaceAsync(session.Workspace, preserveEditorTabs: true);
        }
        TerminalPanelViewModel.ActivateScope(terminalScope, session.Workspace?.DirectoryPath);
    }

    private SessionLayoutState CaptureCurrentLayoutState() => new()
    {
        LeftPanelCollapsed = IsLeftPanelCollapsed,
        RightPanelCollapsed = IsRightPanelCollapsed,
        LeftWidth = GetActiveLeftWidth(),
        RightWidth = GetActiveRightWidth(),
        IsRightPanelExpanded = IsRightPanelExpanded
    };

    private void CaptureInitialModeDefaultLayouts(MainLayoutSettings? layout)
    {
        if (layout == null) return;
        _ergasterionDefaultLayout = new SessionLayoutState
        {
            LeftPanelCollapsed = layout.LeftPanelCollapsed,
            RightPanelCollapsed = layout.RightPanelCollapsed,
            LeftWidth = layout.LeftWidth,
            RightWidth = layout.RightWidth,
            IsRightPanelExpanded = false
        };
        _peripatosDefaultLayout = new SessionLayoutState
        {
            LeftPanelCollapsed = layout.PeripatosLeftPanelCollapsed,
            RightPanelCollapsed = layout.PeripatosRightPanelCollapsed,
            LeftWidth = layout.PeripatosLeftWidth,
            RightWidth = layout.PeripatosRightWidth,
            IsRightPanelExpanded = false
        };
    }

    private void SyncModeDefaultLayoutFromConfig(string? propertyName)
    {
        var layout = Config?.MainLayout;
        if (layout == null) return;
        switch (propertyName)
        {
            case nameof(MainLayoutSettings.LeftPanelCollapsed):
                if (_ergasterionDefaultLayout != null) _ergasterionDefaultLayout.LeftPanelCollapsed = layout.LeftPanelCollapsed;
                break;
            case nameof(MainLayoutSettings.RightPanelCollapsed):
                if (_ergasterionDefaultLayout != null) _ergasterionDefaultLayout.RightPanelCollapsed = layout.RightPanelCollapsed;
                break;
            case nameof(MainLayoutSettings.PeripatosLeftPanelCollapsed):
                if (_peripatosDefaultLayout != null) _peripatosDefaultLayout.LeftPanelCollapsed = layout.PeripatosLeftPanelCollapsed;
                break;
            case nameof(MainLayoutSettings.PeripatosRightPanelCollapsed):
                if (_peripatosDefaultLayout != null) _peripatosDefaultLayout.RightPanelCollapsed = layout.PeripatosRightPanelCollapsed;
                break;
        }
    }

    private void ApplyConversationLayout(AppMode sessionMode, SessionLayoutState? savedLayout)
    {
        var layout = Config?.MainLayout;
        var target = savedLayout ?? (sessionMode == AppMode.Peripatos ? _peripatosDefaultLayout : _ergasterionDefaultLayout);
        if (layout == null || target == null) return;

        _isApplyingSessionUiState = true;
        try
        {
            if (sessionMode == AppMode.Peripatos)
            {
                layout.PeripatosLeftPanelCollapsed = target.LeftPanelCollapsed;
                layout.PeripatosRightPanelCollapsed = target.RightPanelCollapsed;
                if (target.LeftWidth > 0) layout.PeripatosLeftWidth = target.LeftWidth;
                if (target.RightWidth > 0) layout.PeripatosRightWidth = target.RightWidth;
            }
            else
            {
                layout.LeftPanelCollapsed = target.LeftPanelCollapsed;
                layout.RightPanelCollapsed = target.RightPanelCollapsed;
                if (target.LeftWidth > 0) layout.LeftWidth = target.LeftWidth;
                if (target.RightWidth > 0) layout.RightWidth = target.RightWidth;
            }
            IsRightPanelExpanded = !target.RightPanelCollapsed && target.IsRightPanelExpanded;
        }
        finally
        {
            _isApplyingSessionUiState = false;
        }

        RaiseShellLayoutPropertiesChanged();
        ShellLayoutRestoreRequested?.Invoke(this, EventArgs.Empty);
    }

    public void PersistActiveConversationUiState(bool synchronous = false)
    {
        if (_disposed || _isApplyingSessionUiState || _sessionUiStateStore == null) return;
        var convId = _activeUiStateConversationId;
        if (string.IsNullOrWhiteSpace(convId)) return;

        var snapshot = RightPane.CaptureSessionState(convId);
        snapshot.Layout = CaptureCurrentLayoutState();
        if (synchronous)
            _sessionUiStateStore.Save(snapshot);
        else
            _ = _sessionUiStateStore.SaveAsync(snapshot);
    }

    private async Task SwitchConversationUiArchiveAsync(ConversationSessionItemViewModel target)
    {
        var previousId = _activeUiStateConversationId;
        var nextId = target.ConversationId;
        if (!string.IsNullOrWhiteSpace(previousId)
            && !string.Equals(previousId, nextId, StringComparison.Ordinal))
        {
            PersistActiveConversationUiState();
        }

        var saved = _sessionUiStateStore?.Load(nextId);
        _activeUiStateConversationId = nextId;
        ApplyConversationLayout(target.SessionMode, saved?.Layout);
        ActivateConversationScope(target);

        var hasWorkspace = target.SessionMode == AppMode.Ergasterion && target.Workspace != null;
        await RightPane.SwitchConversationSessionAsync(previousId, target.Chat, saved, hasWorkspace);
    }

    private void CleanupDeletedConversationResources(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        if (string.Equals(_activeUiStateConversationId, conversationId, StringComparison.Ordinal))
            _activeUiStateConversationId = null;
        _sessionUiStateStore?.Delete(conversationId);
        RightPane.DiscardConversationState(conversationId);
        _ = TerminalPanelViewModel.CloseScopeAsync(ConversationTerminalScopeKey(conversationId));
        if (Browser != null)
            _ = Browser.CloseConversationTabsAsync(conversationId);
    }


    /// <summary>打开归档与定位可视气泡期间，消息区显示合成器驱动的切换幕布。</summary>
    [ObservableProperty]
    private bool _isConversationSwitching;

    /// <summary>已经完成加载并提交给中间面板的会话。</summary>
    [ObservableProperty]
    private MainConversationViewModel _displayedConversation;
    private MainConversationViewModel? _initialChat;

    /// <summary>选中的归档读取完成时，用代次检查它是否仍是用户选中的会话。</summary>
    private int _conversationSurfaceGeneration;
    /// <summary>本次应用运行周期内是否已触发过空对话 Logo 的 5 秒入场动效（重启后仅首次新建对话触发一次）。</summary>
    private bool _hasTriggeredEmptyLogoEntrance;

    /// <summary>会话行选中动效跑完之前不换绑，见 <see cref="ShellMaterial.RowSelectionSettle"/>。</summary>
    private CancellationTokenSource? _surfaceSwapCts;
    private DispatcherTimer? _relativeTimeRefreshTimer;

    private void CancelPendingSurfaceSwapDelay()
    {
        var cts = Interlocked.Exchange(ref _surfaceSwapCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    /// <summary>新建空白会话直接换绑（不显示加载幕布、不等待行选中延迟）；仅本次应用运行后的首次新建对话触发一次 5 秒 Logo 入场动效，其余均直接显示静态图。</summary>
    private void CommitImmediateEmptyConversationSwap(ConversationSessionItemViewModel target)
    {
        _conversationSurfaceGeneration++;
        CancelPendingSurfaceSwapDelay();
        IsConversationSwitching = false;
        RetirePendingConversations(target);
        if (_disposed) return;

        var previousConversation = MainConversationViewModel;
        var chat = target.Chat;
        MainConversationViewModel = chat;
        DisplayedConversation = chat;
        _approvalQueue?.ShowConversation(target.ConversationId);
        _clarificationQueue?.ShowConversation(target.ConversationId);
        if (!ReferenceEquals(previousConversation, chat)
            && AllConversations.All(session => !ReferenceEquals(session.LoadedChat, previousConversation)))
        {
            previousConversation.Dispose();
        }
        AsyncEventGuard.Run(() => SwitchConversationUiArchiveAsync(target), nameof(SwitchConversationUiArchiveAsync));
        if (!_hasTriggeredEmptyLogoEntrance && chat.Messages.Count == 0)
        {
            _hasTriggeredEmptyLogoEntrance = true;
            chat.RequestEmptyLogoEntrance();
        }
    }

    /// <summary>先更新会话行并让选中动画完成。连续选择会重置计时器。</summary>
    private void BeginConversationSurfaceSwap(ConversationSessionItemViewModel target)
    {
        if (ReferenceEquals(DisplayedConversation, target.LoadedChat) && !IsConversationSwitching) return;
        var generation = ++_conversationSurfaceGeneration;
        IsConversationSwitching = true;
        CancelPendingSurfaceSwapDelay();
        var cts = new CancellationTokenSource();
        _surfaceSwapCts = cts;
        _ = ScheduleConversationSurfaceSwapAsync(generation, cts);
    }

    private async Task ScheduleConversationSurfaceSwapAsync(int generation, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(ShellMaterial.RowSelectionSettle, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || cts.IsCancellationRequested) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || generation != _conversationSurfaceGeneration) return;
            OnConversationSurfaceSwapDue();
        }, DispatcherPriority.Background);
    }

    /// <summary>载入选中的归档与工作区，再将消息视口定位到末尾。</summary>
    private void OnConversationSurfaceSwapDue()
    {
        CancelPendingSurfaceSwapDelay();
        AsyncEventGuard.Run(SwapSelectedAsync, nameof(SwapSelectedAsync));
    }

    private async Task SwapSelectedAsync()
    {
        var generation = _conversationSurfaceGeneration;
        var target = SelectedConversation;
        RetirePendingConversations(target);
        if (target != null)
        {
            try { await target.PrepareAsync(); }
            catch (Exception ex)
            {
                _logger.Error(ex, "Could not open conversation {HistoryId}", target.HistoryId);
                if (generation == _conversationSurfaceGeneration && !_disposed)
                {
                    target.SetArchiveFailed(L("History.FailedStatus", "Failed to load conversation"));
                    var previous = AllConversations
                        .FirstOrDefault(session => ReferenceEquals(session.LoadedChat, DisplayedConversation));
                    SelectedConversation = previous;
                    EndConversationSurfaceSwap(generation);
                }
                return;
            }
            if (_disposed || generation != _conversationSurfaceGeneration || !ReferenceEquals(SelectedConversation, target)) return;
            var previousConversation = MainConversationViewModel;
            MainConversationViewModel = target.Chat;
            DisplayedConversation = target.Chat;
            _approvalQueue?.ShowConversation(target.ConversationId);
            _clarificationQueue?.ShowConversation(target.ConversationId);
            if (!ReferenceEquals(previousConversation, target.Chat)
                && AllConversations.All(session => !ReferenceEquals(session.LoadedChat, previousConversation)))
            {
                previousConversation.Dispose();
            }
            await SwitchConversationUiArchiveAsync(target);
        }
        // ContextIdle(3) 比 ScrollToBottom 用的 Loaded/Background 还低，
        // 保证落幕排在「布局 → 滚到底」之后，幕布不会比内容先掀开。
        Dispatcher.UIThread.Post(
            () => EndConversationSurfaceSwap(generation),
            DispatcherPriority.ContextIdle);
    }

    /// <summary>
    /// 第三拍：落幕。幕布卡住不消失是典型的静默失败，所以第二拍的每一条路径都通向这里。
    /// </summary>
    private void EndConversationSurfaceSwap(int generation)
    {
        if (generation != _conversationSurfaceGeneration) return;
        IsConversationSwitching = false;
    }

    /// <summary>
    /// 静默后台生成会话标题：不显示任何生成中/失败提示，仅记录日志；
    /// 标题生成后立即更新到树中对应会话，并触发一次持久化（revision 提升后写入，保证落库）。
    /// </summary>
    private async Task GenerateSilentTitleAsync(ConversationSessionItemViewModel session)
    {
        if (_titleGenerator == null || !session.ShouldGenerateTitleSilently) return;
        try
        {
            // 消息与版本必须同一次读取：若先取消息再取版本，中间内容变了就发现不了。
            var (messages, epoch) = Dispatcher.UIThread.CheckAccess()
                ? CaptureTitleContext(session)
                : await Dispatcher.UIThread.InvokeAsync(() => CaptureTitleContext(session));
            if (messages.Count == 0) return;

            var title = await _titleGenerator.GenerateAsync(messages, useAi: true);
            if (string.IsNullOrWhiteSpace(title)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 生成期间会话可能已被删除：已不在树中则放弃写入（含持久化复活）。
                if (!ContainsConversation(session)) return;
                // 生成期间用户改了名或消息已变：这批结果代表的是旧状态，作废。
                // 入口只查一次拦不住在飞行中的覆盖。
                if (!session.ShouldGenerateTitleSilently || session.TitleGenerationEpoch != epoch) return;
                // 无论标题是否变化，本次生成的结果都代表当前内容，必须先标记——
                // 否则生成结果与当前标题相同时（模型回退到首条消息等）每次切换都会重复生成。
                session.MarkSilentTitleGenerated();
                if (string.Equals(title, session.Title, StringComparison.Ordinal)) return;
                session.Title = title;
                // 提升 revision 并触发直接持久化，让 AI 标题落库（旧 revision 会被存储层拒绝），
                // 且不刷新会话更新时间（仅对话内容发生变化时才更新）。
                session.Chat.MarkPersistenceMetadataChanged();
            });
            _logger.Information("Silent background title generated for conversation {ConversationId}: {Title}",
                session.ConversationId, title);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Silent background title generation failed for conversation {ConversationId}",
                session.ConversationId);
        }
    }

    private static List<ChatMessage> CaptureTitleMessages(ConversationSessionItemViewModel session)
        => session.Chat.Messages
            .Where(ConversationPersistenceHelper.ShouldPersistMessage)
            .Select(ConversationPersistenceHelper.CloneMessage)
            .ToList();

    private static (List<ChatMessage> Messages, int Epoch) CaptureTitleContext(ConversationSessionItemViewModel session)
        => (CaptureTitleMessages(session), session.TitleGenerationEpoch);

    private void OnAllTerminalsClosed(object? sender, EventArgs e)
    {
        var terminalTab = RightPane.Tabs.FirstOrDefault(t => t.Id == RightPaneViewModel.TerminalTabId);
        if (terminalTab != null)
            _ = RightPane.CloseTabAsync(terminalTab);
    }

    #region Feature ViewModels

    [ObservableProperty]
    private MainConversationViewModel _mainConversationViewModel;

    [ObservableProperty]
    private TasksViewModel _tasksViewModel;

    [ObservableProperty]
    private KnowledgeBaseViewModel _knowledgeBaseViewModel;

    [ObservableProperty]
    private LogsViewModel _logsViewModel;

    public TerminalPanelViewModel TerminalPanelViewModel { get; }

    #endregion

    #region Sub-Agents

    /// <summary>子代理编排器（下传给 MainConversationViewModel，供 Sub-Agents 弹出小镇绑定）。</summary>
    public ISubAgentOrchestrator? Orchestrator { get; private set; }

    #endregion

    /// <summary>
    /// 默认构造函数（用于设计时）
    /// </summary>
    public MainWindowViewModel()
    {
        ModePortal = new ModePortalViewModel();
        _mainConversationViewModel = new MainConversationViewModel();
        _displayedConversation = _mainConversationViewModel;
        _tasksViewModel = new TasksViewModel();
        _knowledgeBaseViewModel = new KnowledgeBaseViewModel();
        _logsViewModel = new LogsViewModel();
        TerminalPanelViewModel = new TerminalPanelViewModel();
        RightPane = CreateRightPaneViewModel();
    }

    /// <summary>
    /// 依赖注入构造函数
    /// </summary>
    public MainWindowViewModel(
        IChatService? chatService,
        IConfigService? configService,
        IPromptService? promptService,
        ILogService? logService,
        IKnowledgeBaseService? knowledgeBaseService,
        ILocalizationService? localizationService,
        IFileSystemService? fileSystemService,
        IPlatformPathService? platformPathService,
        IFunctionRegistry? functionRegistry,
        ITokenService? tokenService,
        IAttachmentStoreService? attachmentStoreService,
        ISystemAudioService? systemAudioService,
        IConversationArchiveService? archiveService,
        IImageGenerationSessionService? imageGenerationSessionService,
        IScreenCaptureService? screenCaptureService = null,
        ISubAgentOrchestrator? subAgentOrchestrator = null,
        IKnowledgeBaseMaintenanceService? knowledgeMaintenanceService = null,
        IWorkspaceService? workspaceService = null,
        IConversationSessionAccessor? conversationSessionAccessor = null,
        IUserInteractionService? userInteractionService = null,
        ConversationExecutionCoordinator? executionCoordinator = null,
        ChatSessionFactory? chatSessionFactory = null,
        IConversationArchiveStore? conversationStore = null,
        WorkspaceWorkbenchViewModel? workbench = null,
        ApprovalQueueViewModel? approvalQueue = null,
        AppConfigurationSession? configurationSession = null,
        Func<SkillsConnectorsViewModel>? skillsConnectorsFactory = null,
        Func<AppSettingsViewModel>? appSettingsFactory = null,
        TerminalPanelViewModel? terminalPanelViewModel = null,
        IContextPolicyProvider? contextPolicyProvider = null,
        IConversationTitleGenerator? titleGenerator = null,
        ICronTaskService? cronTaskService = null,
        ICronScheduleService? cronScheduleService = null,
        CronExecutionWorker? cronExecutionWorker = null,
        ICronSessionLauncher? cronSessionLauncher = null,
        IConversationNavigator? conversationNavigator = null,
        ISystemNotificationService? notifications = null,
        IAppForegroundProbe? foregroundProbe = null,
        GameModeViewModel? gameMode = null,
        Func<ProviderModelsViewModel>? providerModelsFactory = null,
        ToolApprovalModePickerViewModel? approvalModePicker = null,
        EmbeddedBrowserViewModel? browser = null,
        ClarificationQueueViewModel? clarificationQueue = null,
        IAutoUpdateCheckService? autoUpdateCheckService = null,
        IUpdateService? updateService = null,
        Func<UpdateCheckResult, Task>? openUpdateDialogAsync = null,
        GlauxModalViewModel? glaux = null,
        IGlauxSessionOrchestrator? glauxOrchestrator = null,
        IGlauxProactiveEngine? glauxProactiveEngine = null,
        IGlauxSystemObserver? glauxObserver = null,
        ISessionUiStateStore? sessionUiStateStore = null,
        ILiveTaskStreamService? liveTaskStreams = null)
    {
        _sessionUiStateStore = sessionUiStateStore ?? (platformPathService != null ? new SessionUiStateStore(platformPathService, _logger) : null);
        _liveTaskStreams = liveTaskStreams;
        _glaux = glaux;
        _glauxOrchestrator = glauxOrchestrator;
        _glauxProactiveEngine = glauxProactiveEngine;
        _glauxObserver = glauxObserver;
        if (_glaux != null)
            _glaux.PropertyChanged += OnGlauxPropertyChanged;
        _autoUpdateCheckService = autoUpdateCheckService;
        _updateService = updateService;
        _openUpdateDialogAsync = openUpdateDialogAsync;
        if (_autoUpdateCheckService != null)
            _autoUpdateCheckService.StateChanged += OnAutoUpdateStateChanged;
        GameMode = gameMode;
        if (GameMode != null)
        {
            GameMode.ModelReadinessChanged += OnPolisModelReadinessChanged;
            GameMode.AttachHostCallbacks(
                openModePortal: () => OpenModePortalFromShell(new Avalonia.Point(0.08, 0.04)),
                openAppProviders: () => OpenProviderModelsCommand.Execute(null));
        }
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        _titleGenerator = titleGenerator;
        _chatService = chatService;
        _configService = configService;
        _localizationService = localizationService;
        if (_localizationService != null)
            _localizationService.LanguageChanged += OnLanguageChanged;
        _chatSessionFactory = chatSessionFactory;
        _conversationArchiveService = archiveService;
        _conversationStore = conversationStore;
        _workspaceService = workspaceService;
        _contextPolicyProvider = contextPolicyProvider;
        _userInteractionService = userInteractionService;
        _platformPathService = platformPathService;
        _cronExecutionWorker = cronExecutionWorker;
        _cronSessionLauncher = cronSessionLauncher;
        _conversationNavigator = conversationNavigator;
        Workbench = workbench;
        Browser = browser;
        _configurationSession = configurationSession;
        _approvalQueue = approvalQueue;
        _clarificationQueue = clarificationQueue;
        ApprovalModePicker = approvalModePicker;
        ModePortal = new ModePortalViewModel();
        var initialConfig = configurationSession?.Current ?? configService?.Load();
        var gameModeEnabled = initialConfig?.GameModeEnabled == true;
        ModePortal.IsGameModeEnabled = gameModeEnabled;
        ModePortal.IsPolisModelReady = GameMode?.IsModelReady == true;
        ModePortal.ModeEntering += OnModePortalEntering;
        ModePortal.ModeEntered += OnModePortalEntered;
        ModePortal.DismissRequested += OnModePortalDismissed;
        var initialMode = initialConfig?.ActiveAppMode ?? AppMode.Ergasterion;
        if (!gameModeEnabled && initialMode == AppMode.Polis)
            initialMode = AppMode.Ergasterion;
        _activeAppMode = initialMode;
        GameMode?.SetActive(gameModeEnabled && _activeAppMode == AppMode.Polis);
        _logService = logService;
        _skillsConnectorsFactory = skillsConnectorsFactory;
        _appSettingsFactory = appSettingsFactory;
        _providerModelsFactory = providerModelsFactory;
        if (_configurationSession != null)
            _configurationSession.CurrentChanged += OnCurrentConfigChanged;
        // 跟踪初始配置里的 MainLayout，让面板透明度滑块第一次拖动就能即时反映到主窗口。
        TrackMainLayout(_configurationSession?.Current?.MainLayout);
        CaptureInitialModeDefaultLayouts(_configurationSession?.Current?.MainLayout ?? initialConfig?.MainLayout);
        if (_approvalQueue != null) _approvalQueue.Pending.CollectionChanged += OnApprovalQueueChanged;
        if (_clarificationQueue != null) _clarificationQueue.Pending.CollectionChanged += OnClarificationQueueChanged;
        Orchestrator = subAgentOrchestrator;

        // Initialize the live feature view models.
        // Production fallback/initial sessions must receive the same transactional compression
        // pipeline as sessions loaded into the tree. The factory is the composition root for that
        // per-session state; design-time and isolated tests may still use the lightweight fallback.
        _mainConversationViewModel = chatSessionFactory?.Create()
            ?? new MainConversationViewModel(chatService, configService, promptService, functionRegistry, tokenService, localizationService, attachmentStoreService, systemAudioService, archiveService, imageGenerationSessionService, screenCaptureService, subAgentOrchestrator, workspaceService, conversationSessionAccessor, userInteractionService, executionCoordinator, contextPolicyProvider, browser: Browser, liveTaskStreams: _liveTaskStreams);
        _initialChat = _mainConversationViewModel;
        // 中间面板的初始内容与 MainConversationViewModel 同源；此后由 BeginConversationSurfaceSwap 晚一帧跟进。
        _displayedConversation = _mainConversationViewModel;
        _approvalQueue?.ShowConversation(_displayedConversation.ConversationId);
        _clarificationQueue?.ShowConversation(_displayedConversation.ConversationId);
        _tasksViewModel = new TasksViewModel(
            cronTaskService,
            cronScheduleService ?? new Services.Cron.CronScheduleService(localizationService),
            cronExecutionWorker,
            conversationNavigator,
            localizationService);
        _knowledgeBaseViewModel = new KnowledgeBaseViewModel(
            fileSystemService,
            platformPathService,
            knowledgeBaseService,
            localizationService,
            userInteractionService,
            knowledgeMaintenanceService,
            configurationSession);
        _logsViewModel = new LogsViewModel(logService, localizationService, userInteractionService);
        TerminalPanelViewModel = terminalPanelViewModel ?? new TerminalPanelViewModel();
        TerminalPanelViewModel.ActivateScope(null, null);
        TerminalPanelViewModel.AllTerminalsClosed += OnAllTerminalsClosed;
        RightPane = CreateRightPaneViewModel();
        RightPane.SurfaceVisibilityChanged += OnRightPaneSurfaceVisibilityChanged;
        RightPane.StateChanged += OnRightPaneStateChanged;

        if (archiveService != null)
        {
            archiveService.ArchiveStaged += OnArchiveStaged;
            archiveService.ArchiveCompleted += OnArchiveCompleted;
            archiveService.ArchiveFailed += OnArchiveFailed;
        }

        // cron 侧的挂载：worker → launcher → 本窗口。依赖方向单向，不成环。
        _cronSessionLauncher?.AttachHost(this);
        _conversationNavigator?.AttachTarget(this);
        _glauxOrchestrator?.AttachHost(this);

        _logger.Information("MainWindowViewModel initialized");

        _ = InitializeConversationTreeAsync();
        _ = RefreshCompactLogsAsync();
        if (_logService != null)
            _logService.LogsChanged += OnLogsChanged;
        _relativeTimeRefreshTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(30),
            DispatcherPriority.Background,
            (_, _) => RefreshConversationRelativeTimes());
        _relativeTimeRefreshTimer.Start();
    }

    internal void RefreshConversationRelativeTimes(DateTime? now = null)
    {
        var reference = now ?? DateTime.Now;
        foreach (var session in AllConversations)
            session.RefreshRelativeTime(reference);
    }

    private void OnApprovalQueueChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshApprovalStates();

    private void OnClarificationQueueChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshApprovalStates();

    private RightPaneViewModel CreateRightPaneViewModel() => new(
        Workbench,
        Browser,
        TerminalPanelViewModel,
        () => Config,
        SaveConfigurationNowAsync,
        () => DisplayedConversation,
        () => _platformPathService?.GetKnowledgeBaseDirectory(),
        () => GlobalErrorCount,
        _localizationService,
        reason => AsyncEventGuard.Run(() => ExpandRightPanelAsync(reason), nameof(ExpandRightPanelAsync)),
        _chatService,
        _configService,
        _logger,
        _liveTaskStreams);

    private void OnRightPaneSurfaceVisibilityChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsBrowserPreviewActive));
        OnPropertyChanged(nameof(IsNativeOfficePreviewSuppressed));
        OnPropertyChanged(nameof(IsRightPaneNativeOccludingBottomRight));
        SyncPolisHostSuppression();
        OnPropertyChanged(nameof(IsPetSuppressedByExpandedRight));
    }

    private void OnRightPaneStateChanged(object? sender, EventArgs e)
    {
        PersistActiveConversationUiState();
    }

    /// <summary>
    /// 桌面启动时按配置检查是否应展示一次模式选择门廊（ModePortalCompleted == false 或环境变量覆盖）。
    /// 无头测试不会在构造时自动弹出，可显式调用此方法验证首启与再次启动门禁。
    /// 门廊主题严格按「已有配置跟随主应用主题；尚无配置跟随系统主题」自动选择，不提供独立切换按钮。
    /// </summary>
    public bool TryActivateStartupModePortal(bool? forceOverride = null, bool? systemPrefersLightOverride = null)
    {
        var cfg = Config ?? _configService?.Load();
        if (!ModePortalGate.ShouldShowPortal(cfg, forceOverride))
        {
            return false;
        }

        var gameModeEnabled = cfg?.GameModeEnabled == true;
        ModePortal.IsGameModeEnabled = gameModeEnabled;
        if (gameModeEnabled && GameMode != null)
        {
            GameMode.RefreshProvidersAndSettings();
            ModePortal.IsPolisModelReady = GameMode.IsModelReady;
        }
        SyncModePortalTheme(systemPrefersLightOverride);
        ModePortal.ResetForPresentation(canDismiss: false, playReverseEntrance: false);
        IsModePortalVisible = true;
        return true;
    }

    /// <summary>由主窗口左侧会话区顶部的常驻「切换模式」按钮触发，以与退出镜像对称的主题色薄雾反向唤出模式选择门廊。</summary>
    [RelayCommand]
    private void OpenModePortal() => OpenModePortalFromShell(entranceOriginNormalized: null);

    public void OpenModePortalFromShell(Avalonia.Point? entranceOriginNormalized = null)
    {
        if (IsModePortalVisible) return;
        var gameModeEnabled = IsGameModeEnabled;
        ModePortal.IsGameModeEnabled = gameModeEnabled;
        if (gameModeEnabled && GameMode != null)
        {
            GameMode.RefreshProvidersAndSettings();
            ModePortal.IsPolisModelReady = GameMode.IsModelReady;
        }
        SyncModePortalTheme();
        ModePortal.ResetForPresentation(
            canDismiss: true,
            playReverseEntrance: true,
            entranceOriginNormalized: entranceOriginNormalized ?? new Avalonia.Point(0.11, 0.08));
        IsModePortalVisible = true;
    }

    public void SyncModePortalTheme(
        bool? systemPrefersLightOverride = null,
        bool? liveShellIsLight = null,
        Avalonia.Media.Color? canvasColorOverride = null,
        Avalonia.Media.Color? surfaceColorOverride = null,
        Avalonia.Media.Color? accentColorOverride = null)
    {
        var cfg = Config ?? _configService?.Load();
        var hasPersistedConfig = !string.IsNullOrWhiteSpace(_configService?.ConfigFilePath)
                                 && File.Exists(_configService.ConfigFilePath);
        var systemPrefersLight = systemPrefersLightOverride ?? DetectSystemPrefersLight();
        var (isLight, canvas, surface, accent) = ModePortalGate.ResolvePortalTheme(
            cfg, hasPersistedConfig, systemPrefersLight, fallbackColorScheme: App.CurrentColorScheme);
        var useLiveColors = liveShellIsLight == null || liveShellIsLight == isLight;
        ModePortal.SyncTheme(
            isLight,
            useLiveColors && canvasColorOverride is { } liveCanvas ? liveCanvas : canvas,
            useLiveColors && surfaceColorOverride is { } liveSurface ? liveSurface : surface,
            useLiveColors && accentColorOverride is { } liveAccent ? liveAccent : accent);
    }

    private static bool DetectSystemPrefersLight()
    {
        try
        {
            var colorValues = Avalonia.Application.Current?.PlatformSettings?.GetColorValues();
            if (colorValues != null)
            {
                return colorValues.ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Light;
            }
        }
        catch
        {
            // Headless or platform without color-value listener falls back to actual theme variant.
        }

        return Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
    }

    private void OnModePortalEntering(object? sender, AppMode mode)
    {
        // 在门廊彩墨苏醒与渐隐揭幕期间提前切好底层模式并标记已选择，揭幕完成时直接显露目标模式的真实界面。
        AsyncEventGuard.Run(() => SwitchAppModeCoreAsync(mode, persistConfig: true), nameof(OnModePortalEntering));
    }

    private void OnModePortalEntered(object? sender, AppMode mode)
    {
        IsModePortalVisible = false;
    }

    private void OnModePortalDismissed(object? sender, EventArgs e)
    {
        IsModePortalVisible = false;
    }

    /// <summary>在主界面内直接切换到漫游模式（Peripatos），不播放门廊过渡动画。</summary>
    [RelayCommand]
    private Task SwitchToPeripatosAsync() => SwitchAppModeCoreAsync(AppMode.Peripatos, persistConfig: true);

    /// <summary>在主界面内直接切换到工坊模式（Ergasterion），不播放门廊过渡动画。</summary>
    [RelayCommand]
    private Task SwitchToErgasterionAsync() => SwitchAppModeCoreAsync(AppMode.Ergasterion, persistConfig: true);

    /// <summary>在主界面内直接切换到城邦游戏模式（Polis），不播放门廊过渡动画。</summary>
    [RelayCommand]
    private Task SwitchToPolisAsync() => SwitchAppModeCoreAsync(AppMode.Polis, persistConfig: true);

    public Task SwitchAppModeAsync(AppMode targetMode) => SwitchAppModeCoreAsync(targetMode, persistConfig: true);

    private async Task SwitchAppModeCoreAsync(AppMode targetMode, bool persistConfig)
    {
        if (targetMode == AppMode.Polis && !IsGameModeEnabled)
        {
            _logger.Debug("Ignoring switch to AppMode.Polis because GameModeEnabled is disabled in config.json");
            return;
        }

        var modeChanged = ActiveAppMode != targetMode;
        if (IsRightPanelExpanded && modeChanged)
        {
            IsRightPanelExpanded = false;
        }

        if (modeChanged)
        {
            ActiveAppMode = targetMode;
            GameMode?.SetActive(targetMode == AppMode.Polis);
            SyncPolisHostSuppression();
        }

        if (persistConfig)
        {
            await PersistAppModeSelectionAsync(targetMode);
        }

        if (modeChanged && targetMode.IsConversationMode())
        {
            RaiseShellLayoutPropertiesChanged();
            RefreshPinnedConversations();
            OnConversationSearchTextChanged(ConversationSearchText);
        }

        if (modeChanged && targetMode != AppMode.Ergasterion)
        {
            // 切离工坊模式前先落盘并暂存原工坊会话的右侧工作栏与编辑标签，不丢弃其未保存缓冲与排版。
            PersistActiveConversationUiState();
            RightPane.StashActiveSessionState(_activeUiStateConversationId);
        }

        if (targetMode.IsConversationMode())
        {
            EnsureSelectedConversationMatchesMode(targetMode);
        }

        if (targetMode != AppMode.Ergasterion)
        {
            // 非工坊模式（漫游 / 城邦游戏）零工作区监视开销：切入时立即释放工坊工作台与文件监视器，
            // 不必等待 380ms 会话表面切换延迟结束。
            _workspaceService?.SetActiveWorkspace(null);
            if (Workbench != null && (_workbenchHasActiveWorkspace || Workbench.HasWorkspace))
            {
                _workbenchHasActiveWorkspace = false;
                await Workbench.SetWorkspaceAsync(null, preserveEditorTabs: true);
            }
        }
    }

    private async Task PersistAppModeSelectionAsync(AppMode mode)
    {
        try
        {
            if (_configurationSession != null)
            {
                _configurationSession.Current.ActiveAppMode = mode;
                _configurationSession.Current.ModePortalCompleted = true;
                await _configurationSession.SaveNowAsync();
            }
            else if (_configService != null)
            {
                var cfg = _configService.Load();
                cfg.ActiveAppMode = mode;
                cfg.ModePortalCompleted = true;
                await _configService.SaveAsync(cfg);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to persist active app mode selection {Mode}", mode);
        }
    }

    private void EnsureSelectedConversationMatchesMode(AppMode targetMode)
    {
        if (SelectedConversation != null && SelectedConversation.SessionMode == targetMode)
        {
            return;
        }

        if (targetMode == AppMode.Peripatos)
        {
            var candidate = _lastSelectedPeripatosConversation != null && PeripatosConversations.Contains(_lastSelectedPeripatosConversation)
                ? _lastSelectedPeripatosConversation
                : PeripatosConversations.OrderByDescending(s => s.UpdatedAt).FirstOrDefault()
                  ?? CreatePeripatosConversationCore();
            SelectedConversation = candidate;
            return;
        }

        var ergCandidate = _lastSelectedErgasterionConversation != null
                           && ConversationGroups.Any(g => g.Conversations.Contains(_lastSelectedErgasterionConversation))
            ? _lastSelectedErgasterionConversation
            : ConversationGroups.SelectMany(g => g.Conversations).OrderByDescending(s => s.UpdatedAt).FirstOrDefault()
              ?? (ConversationGroups.Count > 0 ? CreateConversationCore(GlobalConversationGroup ?? ConversationGroups[0]) : null);
        if (ergCandidate != null)
        {
            SelectedConversation = ergCandidate;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ActivePageTitle));
        OnPropertyChanged(nameof(ActiveConversationTitle));
        OnPropertyChanged(nameof(LeftPanelToggleTip));
        OnPropertyChanged(nameof(RightPanelToggleTip));
        OnPropertyChanged(nameof(RightPanelExpandTip));
        OnPropertyChanged(nameof(OpenModePortalTooltip));
        RaiseAutoUpdatePromptPropertiesChanged();
    }

    private void OnAutoUpdateStateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) RaiseAutoUpdatePromptPropertiesChanged();
        else Dispatcher.UIThread.Post(RaiseAutoUpdatePromptPropertiesChanged);
    }

    private void RaiseAutoUpdatePromptPropertiesChanged()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(HasUnreadUpdateBadge));
        OnPropertyChanged(nameof(IsUpdatePromptVisible));
        OnPropertyChanged(nameof(ShowUpdatePromptCard));
        OnPropertyChanged(nameof(UpdatePromptTitle));
        OnPropertyChanged(nameof(UpdatePromptVersionText));
        OnPropertyChanged(nameof(UpdatePromptDetailText));
        OnPropertyChanged(nameof(SettingsButtonToolTip));
    }

    internal void WithdrawUpdateNotification() => _autoUpdateCheckService?.WithdrawSystemNotification();

    [RelayCommand]
    private async Task OpenAvailableUpdateDialogAsync()
    {
        var available = _autoUpdateCheckService?.AvailableUpdate;
        if (available == null) return;

        _autoUpdateCheckService?.DismissPromptForCurrentVersion();
        _autoUpdateCheckService?.WithdrawSystemNotification();

        if (_openUpdateDialogAsync != null)
        {
            await _openUpdateDialogAsync(available);
            return;
        }

        if (_updateService == null)
        {
            _logger.Warning("Cannot open update dialog: IUpdateService is not configured.");
            return;
        }

        await UpdateDialogWindow.ShowModalAsync(available, _updateService, _localizationService, MainOwner);
    }

    [RelayCommand]
    private void DismissUpdatePrompt() => _autoUpdateCheckService?.DismissPromptForCurrentVersion();

    private void OnLogsChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _logRefreshPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            Interlocked.Exchange(ref _logRefreshPosted, 0);
            await RefreshCompactLogsAsync();
        });
    }

    /// <summary>
    /// cron 触发的落地点：造一个全新会话、绑定工作区、插入会话树，然后交回给 launcher 去跑。
    ///
    /// 这里有一条绝不能破的规则：**不碰 <see cref="SelectedConversation"/>**。
    /// 整套"每次触发开新 session"的设计就是为了不打断用户正在看的那个会话；
    /// 一旦这里顺手选中新会话，用户的视图会被凭空抢走，等于回到了旧的插消息行为。
    /// </summary>
    public async Task<CronSessionAttachment> AttachScheduledSessionAsync(CronTask task, CronTaskRunRecord run)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => AttachScheduledSessionAsync(task, run));
        }

        var globalGroup = GlobalConversationGroup;
        var targetGroup = string.IsNullOrWhiteSpace(task.WorkspaceId)
            ? globalGroup
            : ConversationGroups.FirstOrDefault(group => group.Workspace?.Id == task.WorkspaceId);

        var workspaceFellBack = !string.IsNullOrWhiteSpace(task.WorkspaceId) && targetGroup == null;
        targetGroup ??= globalGroup ?? ConversationGroups.FirstOrDefault();

        if (targetGroup == null)
        {
            throw new InvalidOperationException("The conversation tree has no group to place the scheduled session in.");
        }

        if (workspaceFellBack)
        {
            _logger.Warning(
                "Cron task {TaskId} targets workspace {WorkspaceId}, which no longer exists; placing its session in the global group",
                task.Id, task.WorkspaceId);
        }

        var chat = CreateChatSession(targetGroup.Workspace);
        // 溯源必须在第一次持久化之前打上，否则首版快照会以普通会话落库，重启后再也认不出它。
        chat.MarkAsScheduledRun(task.Id, run.RunId, run.ScheduledFor);

        var session = new ConversationSessionItemViewModel(chat, targetGroup.Workspace, _conversationStore, null, _localizationService)
        {
            CreatedByCronTaskId = task.Id,
            CronTaskRunId = run.RunId
        };
        // 占位标题在静默标题生成完成之前也能让用户看出这是哪个任务跑出来的。
        session.Title = task.Name;

        WireSession(session);
        targetGroup.Conversations.Insert(0, session);
        RefreshPinnedConversations();
        OnConversationSearchTextChanged(ConversationSearchText);

        _logger.Information(
            "Scheduled session created for cron task {TaskId} run {RunId}: conversation={ConversationId}, workspace={WorkspaceId}",
            task.Id, run.RunId, session.ConversationId, targetGroup.Workspace?.Id);

        return new CronSessionAttachment
        {
            ConversationId = session.ConversationId,
            HistoryId = session.HistoryId,
            WorkspaceFellBack = workspaceFellBack,
            RunInstructionAsync = (instruction, cancellationToken) =>
                Dispatcher.UIThread.InvokeAsync(() => chat.RunScheduledInstructionAsync(instruction, cancellationToken)),
            ReportOutcome = (state, notifyOnCompletion) =>
                RunOnUiThread(() => CompleteScheduledSession(session, state, notifyOnCompletion))
        };
    }

    /// <summary>把一次定时运行的结果反映到会话树条目上，并触发静默标题生成。</summary>
    private void CompleteScheduledSession(
        ConversationSessionItemViewModel session,
        CronRunState state,
        bool notifyOnCompletion)
    {
        session.ApplyScheduledRunOutcome(state, notifyOnCompletion);

        var isFailure = state is CronRunState.Failed or CronRunState.Interrupted;
        // 失败始终提示；成功才看 notifyOnCompletion。托盘本身已会在窗口处于前台时跳过闪烁。
        if (isFailure || notifyOnCompletion)
        {
            App.StartTrayFlashing();
            NotifyScheduledRunCompleted(session, isFailure);
        }

        _ = GenerateSilentTitleAsync(session);
        // 未观察的保存任务一旦抛出，异常会在终结器线程上以 UnobservedTaskException 重新抛出；
        // 与 WireSession 里的 async void 同一族问题，这里一并观察掉。
        _ = ObserveSessionCommandAsync(session.PersistNowAsync(), nameof(session.PersistNowAsync), session);
    }

    /// <summary>
    /// 定时运行结束时的系统通知。这是三个通知场景里最需要它的一个——
    /// 会话是在后台新开的，用户根本不知道发生过什么。
    ///
    /// 用 Normal 而不是 Critical：跑完的任务不阻塞任何东西，
    /// 而且会话树上的未读点/失败点本来就会一直留着，通知消失并不会丢失现场。
    /// </summary>
    private void NotifyScheduledRunCompleted(ConversationSessionItemViewModel session, bool isFailure)
    {
        if (_notifications == null) return;
        // 前台时不发：未读点已经在用户眼前了。
        if (_foregroundProbe?.IsForeground ?? false) return;

        var title = isFailure
            ? _localizationService?.GetString("Notification.Cron.FailedTitle", "A scheduled task did not finish")
              ?? "A scheduled task did not finish"
            : _localizationService?.GetString("Notification.Cron.DoneTitle", "A scheduled task finished")
              ?? "A scheduled task finished";

        _ = _notifications.ShowAsync(new SystemNotificationRequest
        {
            Title = title,
            // 标题此刻是任务名（静默标题生成还没跑完），这正是用户能认出来的那个名字。
            Body = session.Title,
            Urgency = SystemNotificationUrgency.Normal,
            // 按会话取键：每次触发都是一个新会话，所以多次运行不会互相顶掉。
            Key = "athena.cron:" + session.ConversationId
        });
    }

    /// <summary>
    /// 任务页"打开这次运行的会话"的落点。任务页只认 <see cref="IConversationNavigator"/>，
    /// 不直接翻本窗口的集合。
    /// </summary>
    public async Task<bool> TryNavigateToConversationAsync(string? historyId, string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(historyId) && string.IsNullOrWhiteSpace(conversationId)) return false;

        // 选中会话必须在 UI 线程上做，但绝不阻塞等它：await InvokeAsync 会在等待期间
        // 让出调用线程，而 GetAwaiter().GetResult() 会把它钉死——后台线程钉住 UI 线程、
        // UI 线程又在等后台，就是 PersistSessionStateAsync 注释里那种只能强杀的退出死锁。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(
                () => TryNavigateToConversationCore(historyId, conversationId));
        }

        return TryNavigateToConversationCore(historyId, conversationId);
    }

    private bool TryNavigateToConversationCore(string? historyId, string? conversationId)
    {
        var session = AllConversations
            .FirstOrDefault(candidate =>
                (!string.IsNullOrWhiteSpace(historyId) && string.Equals(candidate.HistoryId, historyId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(conversationId) && string.Equals(candidate.ConversationId, conversationId, StringComparison.Ordinal)));

        if (session == null) return false;

        if (session.SessionMode != ActiveAppMode)
        {
            ActiveAppMode = session.SessionMode;
            GameMode?.SetActive(false);
            RaiseShellLayoutPropertiesChanged();
            RefreshPinnedConversations();
            _ = PersistAppModeSelectionAsync(ActiveAppMode);
        }

        if (session.SessionMode == AppMode.Ergasterion)
        {
            var group = ConversationGroups.FirstOrDefault(candidate => candidate.Conversations.Contains(session));
            group?.EnsureSessionVisible(session);
        }

        SelectedConversation = session;
        ReturnToConversation();
        return true;
    }

    private void OnArchiveStaged(object? sender, ConversationArchiveResultEventArgs e)
    {
        RunOnUiThread(() =>
        {
            FindConversation(e.Snapshot)?.SetArchivePending(
                _localizationService?.GetString("History.PendingStatus", "Summarizing") ?? "Summarizing");
        });
    }

    private void OnArchiveCompleted(object? sender, ConversationArchiveResultEventArgs e)
    {
        RunOnUiThread(() => _ = HandleArchiveCompletedAsync(e));
    }

    private async Task HandleArchiveCompletedAsync(ConversationArchiveResultEventArgs e)
    {
        var historyId = e.HistoryItem?.Id ?? e.Snapshot.HistoryId;
        try
        {
            var history = e.HistoryItem
                          ?? (!string.IsNullOrWhiteSpace(e.Snapshot.HistoryId) && _conversationArchiveService != null
                              ? await _conversationArchiveService.LoadByIdAsync(e.Snapshot.HistoryId)
                              : null);
            if (history == null) return;
            UpsertConversationTreeItem(history, e.Snapshot);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Session tree sync after archive completion event failed: {HistoryId}", historyId);
        }
    }

    private void OnArchiveFailed(object? sender, ConversationArchiveResultEventArgs e)
    {
        RunOnUiThread(() =>
        {
            FindConversation(e.Snapshot)?.SetArchiveFailed(
                _localizationService?.GetString("Chat.Archive.RetryLater", "Failed to archive the previous chat; will retry later.")
                ?? "Failed to archive the previous chat; will retry later.");
        });
    }

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private ConversationSessionItemViewModel? FindConversation(ConversationArchiveSnapshot snapshot) =>
        AllConversations
            .FirstOrDefault(session =>
                (!string.IsNullOrWhiteSpace(snapshot.HistoryId)
                 && string.Equals(session.HistoryId, snapshot.HistoryId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(snapshot.ConversationId)
                    && string.Equals(session.ConversationId, snapshot.ConversationId, StringComparison.Ordinal)));

    private void UpsertConversationTreeItem(
        ConversationHistoryItem history,
        ConversationArchiveSnapshot? snapshot = null)
    {
        var session = AllConversations
            .FirstOrDefault(candidate =>
                string.Equals(candidate.HistoryId, history.Id, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(history.ConversationId)
                    && string.Equals(candidate.ConversationId, history.ConversationId, StringComparison.Ordinal)))
            ?? (snapshot == null ? null : FindConversation(snapshot));

        if (session != null)
        {
            // 用户显式命名的标题是权威：归档完成事件可能带着旧 AI 标题晚到。
            if (!session.TitleIsUserDefined)
                session.Title = string.IsNullOrWhiteSpace(history.Summary) ? session.Title : history.Summary;
            session.UpdatedAt = history.UpdatedAt;
            session.IsPinned = history.IsPinned;
            session.WasInterrupted = string.Equals(history.RuntimeStatus, "interrupted", StringComparison.OrdinalIgnoreCase);
            session.SetArchiveCompleted();
            RefreshPinnedConversations();
            return;
        }

        var effectiveMode = history.EffectiveSessionMode;
        if (effectiveMode == AppMode.Peripatos)
        {
            _logger.Information("Peripatos timeline inserting external archive: {HistoryId}", history.Id);
            session = RestoreConversationSession(ArchivedConversation.FromHistory(history), workspace: null, ResolveForkDepth(history));
            session.SetArchiveCompleted();
            WireSession(session);
            PeripatosConversations.Insert(0, session);
            RefreshPinnedConversations();
            OnConversationSearchTextChanged(ConversationSearchText);
            return;
        }

        var group = ConversationGroups.FirstOrDefault(candidate => candidate.Workspace?.Id == history.WorkspaceId)
                    ?? GlobalConversationGroup;
        if (group == null) return;

        _logger.Information("Session tree inserting external archive: {HistoryId}", history.Id);
        session = RestoreConversationSession(ArchivedConversation.FromHistory(history), group.Workspace, ResolveForkDepth(history));
        session.SetArchiveCompleted();
        WireSession(session);
        group.Conversations.Insert(0, session);
        RefreshPinnedConversations();
        OnConversationSearchTextChanged(ConversationSearchText);
        _logger.Information("Session tree inserted external archive: {HistoryId}", history.Id);
    }

    private MainConversationViewModel CreateChatSession(WorkspaceProfile? workspace, bool useInitial = false, AppMode sessionMode = AppMode.Ergasterion)
    {
        // The initial surface already owns a fully composed session. Give it to the
        // first conversation while it is still empty; subsequent sessions are independent.
        var initial = _initialChat;
        _initialChat = null;
        var chat = useInitial && initial != null && ReferenceEquals(initial, MainConversationViewModel)
            ? initial : _chatSessionFactory?.Create()
            ?? new MainConversationViewModel(
                _chatService,
                _configService,
                null,
                null,
                new TokenService(),
                _localizationService,
                archiveService: _conversationArchiveService,
                workspaceService: _workspaceService,
                userInteractionService: _userInteractionService,
                browser: Browser,
                liveTaskStreams: _liveTaskStreams);
        chat.AssignSessionMode(sessionMode);
        chat.AssignWorkspace(sessionMode == AppMode.Peripatos ? null : workspace);
        return chat;
    }

    private ConversationSessionItemViewModel RestoreConversationSession(
        ArchivedConversation history, WorkspaceProfile? workspace, int forkDepth)
    {
        var effectiveWorkspace = history.SessionMode == AppMode.Peripatos ? null : workspace;
        MainConversationViewModel Restore(ConversationHistoryItem item)
        {
            var useInitial = IsConversationTreeLoading && SelectedConversation?.HistoryId == history.Id &&
                MainConversationViewModel is { IsSending: false, Messages.Count: 0, PendingAttachments.Count: 0 } &&
                string.IsNullOrEmpty(MainConversationViewModel.InputText);
            var chat = CreateChatSession(effectiveWorkspace, useInitial, history.SessionMode);
            chat.RestorePersistedConversation(item, history.OwnsReadMessages);
            chat.InputText = item.Draft;
            return chat;
        }

        return new ConversationSessionItemViewModel(history, Restore, effectiveWorkspace, _conversationStore, _localizationService)
        {
            Title = string.IsNullOrWhiteSpace(history.Summary) ? _localizationService?.GetString("Session.Title.NewConversation", "New chat") ?? "New chat" : history.Summary,
            IsPinned = history.IsPinned,
            UpdatedAt = history.UpdatedAt,
            WasInterrupted = string.Equals(history.RuntimeStatus, "interrupted", StringComparison.OrdinalIgnoreCase),
            ForkedFromConversationId = history.ForkedFromConversationId,
            ForkedFromHistoryId = history.ForkedFromHistoryId,
            CreatedByCronTaskId = history.CreatedByCronTaskId,
            CronTaskRunId = history.CronTaskRunId,
            IsOperatedByGlaux = history.IsOperatedByGlaux,
            GlauxOperationTooltip = string.IsNullOrWhiteSpace(history.GlauxLastOperationNote) ? "Glaux 操作过" : history.GlauxLastOperationNote,
            ForkDepth = forkDepth
        };
    }

    public async Task PersistSessionStateAsync()
    {
        // 会话持久化包含真正的异步 I/O（SQLite），且 PersistNowAsync 在非 UI 线程上
        // 需要回到 UI 线程捕获快照。退出流程必须在 UI 线程上 await 本方法：UI 线程在
        // 每次 await 处让出，分发器才能泵送 InvokeAsync 回调，避免“UI 线程同步等待 +
        // 线程池任务等待 UI 线程取快照”的互等死锁（旧实现 GetAwaiter().GetResult()
        // 会把 UI 线程阻塞死，导致应用退出只能强杀）。
        // 退出保存是尽力而为：一个会话写失败不该连累其余会话，更不该把异常抛进退出流程。
        var saves = AllConversations
            .Select(session => ObserveSessionCommandAsync(
                session.PersistNowAsync(), nameof(session.PersistNowAsync), session));
        await Task.WhenAll(saves);
    }

    /// <summary>
    /// 由全部历史条目构建 historyId → 分支深度 映射（0=非分支，1=直接分支，
    /// 2=分支的分支……）。通过 ForkedFromHistoryId 追溯父链；父不在本次加载集合
    /// （如已删除）时按深度 1 计，保证分支图标照常显示。
    /// </summary>
    private static Dictionary<string, int> BuildForkDepthMap(IReadOnlyList<ArchivedConversation> histories)
    {
        var byId = histories.ToDictionary(history => history.Id);
        var depths = new Dictionary<string, int>(histories.Count);

        int DepthOf(ArchivedConversation history)
        {
            if (depths.TryGetValue(history.Id, out var cached)) return cached;

            int depth = 0;
            if (!string.IsNullOrWhiteSpace(history.ForkedFromHistoryId))
            {
                depth = byId.TryGetValue(history.ForkedFromHistoryId, out var parent)
                    ? DepthOf(parent) + 1
                    : 1;
            }

            depths[history.Id] = depth;
            return depth;
        }

        foreach (var history in histories)
        {
            DepthOf(history);
        }

        return depths;
    }

    /// <summary>
    /// 为外部归档单条插入解析分支深度：优先复用当前树中父会话的深度（父会话通常已存在，
    /// 其深度在创建时已计算），否则按直接分支（深度 1）兜底。
    /// </summary>
    private int ResolveForkDepth(ConversationHistoryItem history)
    {
        if (string.IsNullOrWhiteSpace(history.ForkedFromHistoryId)) return 0;

        var parent = AllConversations
            .FirstOrDefault(session => session.HistoryId == history.ForkedFromHistoryId);
        return parent?.ForkDepth + 1 ?? 1;
    }

    private async Task InitializeConversationTreeAsync()
    {
        IsConversationTreeLoading = true;
        try
        {
            DisposeConversationGroups();
            DisposePeripatosConversations();
            var globalGroup = new WorkspaceConversationGroupViewModel(null, _platformPathService?.GetHistoryDirectory() ?? string.Empty, _localizationService);
            WireGroup(globalGroup);
            ConversationGroups.Add(globalGroup);

            var workspaces = _workspaceService == null ? [] : await _workspaceService.LoadAllAsync();
            foreach (var workspace in workspaces)
            {
                var group = new WorkspaceConversationGroupViewModel(workspace, string.Empty, _localizationService);
                WireGroup(group);
                ConversationGroups.Add(group);
            }

            var histories = _conversationStore is IConversationDirectory directory
                ? await directory.ReadDirectoryAsync()
                : _conversationArchiveService == null ? [] :
                    (await _conversationArchiveService.LoadAllAsync()).Select(ArchivedConversation.FromHistory).ToList();
            if (_disposed) return;
            var forkDepths = BuildForkDepthMap(histories);
            var syncScopes = ConversationGroups.Select(group => group.DeferVisibleSync()).ToList();
            try
            {
                foreach (var history in histories.OrderByDescending(item => item.IsPinned).ThenByDescending(item => item.UpdatedAt))
                {
                    if (history.SessionMode == AppMode.Peripatos)
                    {
                        var peripatosSession = RestoreConversationSession(history, workspace: null, forkDepths.GetValueOrDefault(history.Id));
                        WireSession(peripatosSession);
                        PeripatosConversations.Add(peripatosSession);
                    }
                    else
                    {
                        var group = ConversationGroups.FirstOrDefault(candidate => candidate.Workspace?.Id == history.WorkspaceId) ?? globalGroup;
                        var session = RestoreConversationSession(history, group.Workspace, forkDepths.GetValueOrDefault(history.Id));
                        WireSession(session);
                        group.Conversations.Add(session);
                    }
                }
            }
            finally
            {
                foreach (var scope in syncScopes) scope.Dispose();
            }
            RefreshPinnedConversations();

            ConversationSessionItemViewModel initial;
            if (ActiveAppMode == AppMode.Peripatos)
            {
                initial = PeripatosConversations.OrderByDescending(session => session.UpdatedAt).FirstOrDefault()
                          ?? CreatePeripatosConversationCore();
            }
            else
            {
                initial = ConversationGroups.SelectMany(group => group.Conversations).OrderByDescending(session => session.UpdatedAt).FirstOrDefault()
                          ?? CreateConversationCore(globalGroup);
            }
            SelectedConversation = initial;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to initialize multi-session tree");
            if (ConversationGroups.Count == 0)
            {
                var globalGroup = new WorkspaceConversationGroupViewModel(null, _platformPathService?.GetHistoryDirectory() ?? string.Empty, _localizationService);
                WireGroup(globalGroup);
                ConversationGroups.Add(globalGroup);
            }
            SelectedConversation = ActiveAppMode == AppMode.Peripatos
                ? CreatePeripatosConversationCore()
                : CreateConversationCore(ConversationGroups[0]);
        }
        finally
        {
            RefreshTaskWorkspaces();
            IsConversationTreeLoading = false;
            // cron 执行器必须等到这里才启动：工作区分组和会话树都已就位，
            // 第一批到期任务才有地方落。提前启动只会让它们撞上一棵空树。
            await StartCronExecutionAsync();
        }
    }

    private async Task StartCronExecutionAsync()
    {
        if (_cronExecutionWorker != null)
        {
            try
            {
                await _cronExecutionWorker.StartAsync();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to start the cron execution worker");
            }
        }

        if (_glauxProactiveEngine != null)
        {
            try
            {
                _glauxProactiveEngine.Start();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to start the Glaux proactive engine");
            }
        }
    }

    public void NotifyGlauxUserActivity() => _glauxObserver?.NotifyUserActivity();

    public void WithdrawGlauxNotification()
    {
        if (_notifications is { IsSupported: true })
        {
            _ = _notifications.WithdrawAsync(Athena.UI.Services.Glaux.GlauxProactiveEngine.ProactiveNotificationKey);
        }
    }

    [RelayCommand]
    private void CreatePeripatosConversation()
    {
        SelectedConversation = CreatePeripatosConversationCore();
    }

    private ConversationSessionItemViewModel CreatePeripatosConversationCore()
    {
        var chat = CreateChatSession(
            workspace: null,
            useInitial: IsConversationTreeLoading && SelectedConversation == null && !IsGameModeActive,
            sessionMode: AppMode.Peripatos);
        var session = new ConversationSessionItemViewModel(chat, workspace: null, _conversationStore, null, _localizationService, AppMode.Peripatos);
        session.MarkSkipInitialSwitchVeil();
        WireSession(session);
        PeripatosConversations.Insert(0, session);
        return session;
    }

    [RelayCommand]
    private void CreateConversation(WorkspaceConversationGroupViewModel? group)
    {
        if (IsPeripatosMode && group == null)
        {
            CreatePeripatosConversation();
            return;
        }
        group ??= GlobalConversationGroup;
        if (group == null) return;
        SelectedConversation = CreateConversationCore(group);
    }

    private ConversationSessionItemViewModel CreateConversationCore(WorkspaceConversationGroupViewModel group)
    {
        // A newly created chat keeps anything typed into the startup surface.
        var chat = CreateChatSession(group.Workspace, IsConversationTreeLoading && SelectedConversation == null && !IsGameModeActive, AppMode.Ergasterion);
        var session = new ConversationSessionItemViewModel(chat, group.Workspace, _conversationStore, null, _localizationService, AppMode.Ergasterion);
        session.MarkSkipInitialSwitchVeil();
        WireSession(session);
        group.Conversations.Insert(0, session);
        return session;
    }

    [RelayCommand]
    private void SelectConversation(ConversationSessionItemViewModel? session)
    {
        if (session == null) return;
        if (IsRightPanelExpanded)
            IsRightPanelExpanded = false;
        SelectedConversation = session;
    }

    [RelayCommand]
    private void BeginHeaderRename()
    {
        if (SelectedConversation == null) return;
        HeaderRenameText = SelectedConversation.Title;
        IsHeaderRenamingConversation = true;
    }

    [RelayCommand]
    private void CommitHeaderRename()
    {
        if (!IsHeaderRenamingConversation) return;
        IsHeaderRenamingConversation = false;
        if (SelectedConversation != null && !string.IsNullOrWhiteSpace(HeaderRenameText))
        {
            SelectedConversation.RenameCommand.Execute(HeaderRenameText);
            OnPropertyChanged(nameof(ActiveConversationTitle));
        }
    }

    [RelayCommand]
    private void CancelHeaderRename()
    {
        IsHeaderRenamingConversation = false;
        HeaderRenameText = SelectedConversation?.Title ?? string.Empty;
    }

    [RelayCommand]
    private async Task AddWorkspaceAsync()
    {
        if (_workspaceService == null || _userInteractionService == null) return;
        var path = await _userInteractionService.PickFolderAsync(_localizationService?.GetString("Chat.Workspace.SelectFolder", "Select workspace directory") ?? "Select workspace directory");
        if (string.IsNullOrWhiteSpace(path)) return;
        var existing = await _workspaceService.FindByDirectoryAsync(path);
        var group = existing == null ? null : ConversationGroups.FirstOrDefault(candidate => candidate.Workspace?.Id == existing.Id);
        if (group == null)
        {
            var workspace = existing ?? new WorkspaceProfile
            {
                Name = System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)),
                DirectoryPath = path
            };
            if (existing == null) await _workspaceService.SaveAsync(workspace);
            group = new WorkspaceConversationGroupViewModel(workspace, string.Empty, _localizationService);
            WireGroup(group);
            ConversationGroups.Add(group);
        }
        SelectedConversation = CreateConversationCore(group);
    }

    [RelayCommand]
    private async Task DeleteConversationAsync(ConversationSessionItemViewModel? session)
    {
        if (session == null) return;
        _logger.Information("MainWindow deleting conversation: Id={Id}, Title={Title}", session.HistoryId, session.Title);
        if (session.IsRunning) session.Chat.StopResponseCommand.Execute(null);
        if (session.SessionMode == AppMode.Peripatos)
        {
            PeripatosConversations.Remove(session);
            if (ReferenceEquals(_lastSelectedPeripatosConversation, session))
                _lastSelectedPeripatosConversation = null;
        }
        else
        {
            var group = ConversationGroups.FirstOrDefault(candidate => candidate.Conversations.Contains(session));
            group?.Conversations.Remove(session);
            if (ReferenceEquals(_lastSelectedErgasterionConversation, session))
                _lastSelectedErgasterionConversation = null;
        }
        RefreshPinnedConversations();
        if (_conversationStore != null)
        {
            await _conversationStore.DeleteAsync(session.HistoryId);
            _logger.Information("MainWindow conversation deleted: Id={Id}", session.HistoryId);
        }
        else
        {
            _logger.Warning("MainWindow conversation delete not persisted (no store): Id={Id}", session.HistoryId);
        }
        var deletedConvId = session.ConversationId;
        session.Dispose();
        CleanupDeletedConversationResources(deletedConvId);
        if (ReferenceEquals(SelectedConversation, session))
        {
            if (ActiveAppMode == AppMode.Peripatos)
            {
                SelectedConversation = PeripatosConversations.OrderByDescending(candidate => candidate.UpdatedAt).FirstOrDefault()
                    ?? CreatePeripatosConversationCore();
            }
            else
            {
                SelectedConversation = ConversationGroups.SelectMany(candidate => candidate.Conversations).OrderByDescending(candidate => candidate.UpdatedAt).FirstOrDefault()
                    ?? CreateConversationCore(GlobalConversationGroup ?? ConversationGroups[0]);
            }
        }
    }

    private static Window? MainOwner =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    [RelayCommand]
    private void OpenProviderModels() => OpenPage(_providerModelsFactory);

    [RelayCommand]
    private void OpenKnowledgeBase() => SetActivePage(KnowledgeBaseViewModel);

    [RelayCommand]
    private void OpenTasks()
    {
        RefreshTaskWorkspaces();
        SetActivePage(TasksViewModel);
    }

    private void RefreshTaskWorkspaces()
    {
        var editor = TasksViewModel.Editor;
        var workspaces = ConversationGroups.Select(group => group.Workspace)
            .OfType<WorkspaceProfile>()
            .OrderBy(workspace => workspace.Name);
        editor.SetAvailableWorkspaces(workspaces, editor.SelectedWorkspace?.Id);
    }

    [RelayCommand]
    private void OpenSkillsConnectors() => OpenPage(_skillsConnectorsFactory);

    [RelayCommand]
    private void OpenAppSettings() => OpenPage(_appSettingsFactory);

    private void OpenPage<TPage>(Func<TPage>? factory) where TPage : ViewModelBase
    {
        if (ActivePage is TPage) return;
        if (factory == null)
        {
            _logger.Warning("Could not open page {Page}: no view model factory", typeof(TPage).Name);
            return;
        }
        SetActivePage(factory());
    }

    [RelayCommand]
    private void ReturnToConversation() => SetActivePage(null);

    [RelayCommand]
    private void JumpToPendingApproval()
    {
        IsRightPanelExpanded = false;
        if (_approvalQueue is { HasVisiblePending: false }
            && _approvalQueue.Pending.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ConversationId)) is { } pending
            && TryNavigateToConversationCore(null, pending.ConversationId))
        {
            return;
        }

        ReturnToConversation();
    }

    [RelayCommand]
    private void JumpToPendingClarification()
    {
        IsRightPanelExpanded = false;
        if (_clarificationQueue is { HasVisiblePending: false }
            && _clarificationQueue.Pending.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ConversationId)) is { } pending
            && TryNavigateToConversationCore(null, pending.ConversationId))
        {
            return;
        }

        ReturnToConversation();
    }

    private void SetActivePage(ViewModelBase? page)
    {
        var previousPage = ActivePage;
        if (ReferenceEquals(previousPage, page)) return;

        if (previousPage is WorkspaceContextSettingsViewModel previousWorkspace)
            previousWorkspace.CloseRequested -= OnPageCloseRequested;
        else if (previousPage is AppSettingsViewModel previousSettings)
            previousSettings.ReturnToMainRequested -= OnPageCloseRequested;

        if (page is WorkspaceContextSettingsViewModel workspace)
            workspace.CloseRequested += OnPageCloseRequested;
        else if (page is AppSettingsViewModel settings)
            settings.ReturnToMainRequested += OnPageCloseRequested;

        _activePage = page;
        OnPropertyChanged(nameof(ActivePage));
        OnPropertyChanged(nameof(ActivePageTitle));
        OnPropertyChanged(nameof(ActivePageIconKey));
        OnPropertyChanged(nameof(IsConversationPageActive));
        OnPropertyChanged(nameof(IsAnyModalOverlayOpen));
        OnPropertyChanged(nameof(ShowGlauxCornerEntry));
        OnPropertyChanged(nameof(ShowTopRightChatControls));
        OnPropertyChanged(nameof(ShowUpdatePromptCard));
        OnPropertyChanged(nameof(IsBrowserPreviewActive));
        OnPropertyChanged(nameof(IsNativeOfficePreviewSuppressed));
        OnPropertyChanged(nameof(IsRightPaneNativeOccludingBottomRight));
        SyncPolisHostSuppression();

        if (previousPage is IDisposable disposable
            && !ReferenceEquals(previousPage, TasksViewModel)
            && !ReferenceEquals(previousPage, KnowledgeBaseViewModel))
            disposable.Dispose();
    }

    private void OnPageCloseRequested(object? sender, EventArgs e) => ReturnToConversation();

    private void OnGlauxPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GlauxModalViewModel.IsOpen)
            or nameof(GlauxModalViewModel.IsGlauxEntryEnabled))
        {
            OnPropertyChanged(nameof(IsGlauxOpen));
            OnPropertyChanged(nameof(IsAnyModalOverlayOpen));
            OnPropertyChanged(nameof(ShowGlauxCornerEntry));
            OnPropertyChanged(nameof(ShowTopRightChatControls));
            OnPropertyChanged(nameof(ShowUpdatePromptCard));
            OnPropertyChanged(nameof(IsBrowserPreviewActive));
            OnPropertyChanged(nameof(IsNativeOfficePreviewSuppressed));
            OnPropertyChanged(nameof(IsRightPaneNativeOccludingBottomRight));
            SyncPolisHostSuppression();
        }
    }

    [RelayCommand]
    private async Task HandOffConversationToGlauxAsync(ConversationSessionItemViewModel? session)
    {
        if (_glaux == null || session == null) return;
        if (_glauxOrchestrator != null)
        {
            await _glauxOrchestrator.AdoptSessionAsync(session.HistoryId, "从会话菜单交给 Glaux 跟进");
        }
        await _glaux.OpenWithPrefillAsync($"请跟进会话「{session.Title}」（history_id: {session.HistoryId}）：");
    }

    [RelayCommand]
    private async Task OpenDetailedLogsAsync()
    {
        await LogsViewModel.RefreshLogsAsync();
        if (MainOwner is { } owner) await new DetailedLogsWindow(LogsViewModel, _localizationService).ShowDialog(owner);
    }

    [RelayCommand]
    private async Task ToggleLeftPanelAsync()
    {
        if (Config == null || _configurationSession == null) return;
        if (IsPeripatosMode)
            Config.MainLayout.PeripatosLeftPanelCollapsed = !Config.MainLayout.PeripatosLeftPanelCollapsed;
        else
            Config.MainLayout.LeftPanelCollapsed = !Config.MainLayout.LeftPanelCollapsed;
        _logger.Information("MainWindow toggled left panel ({Mode}): Collapsed={Value}", ActiveAppMode, IsLeftPanelCollapsed);
        await _configurationSession.SaveNowAsync();
    }

    [RelayCommand]
    private async Task ToggleRightPanelAsync()
    {
        if (Config == null || _configurationSession == null) return;
        if (IsRightPanelExpanded)
            IsRightPanelExpanded = false;
        // 通知由 OnMainLayoutPropertyChanged 统一抛出，这里只改值和落盘。
        if (IsPeripatosMode)
            Config.MainLayout.PeripatosRightPanelCollapsed = !Config.MainLayout.PeripatosRightPanelCollapsed;
        else
            Config.MainLayout.RightPanelCollapsed = !Config.MainLayout.RightPanelCollapsed;
        _logger.Information("MainWindow toggled right panel ({Mode}): Collapsed={Value}", ActiveAppMode, IsRightPanelCollapsed);
        await _configurationSession.SaveNowAsync();
    }

    [RelayCommand]
    private void ToggleRightPanelExpanded()
    {
        if (IsRightPanelCollapsed) return;
        IsRightPanelExpanded = !IsRightPanelExpanded;
    }

    internal void EnterRightPanelExpanded()
    {
        if (IsRightPanelCollapsed)
            AsyncEventGuard.Run(() => ExpandRightPanelAsync("right panel expand"), nameof(EnterRightPanelExpanded));
        IsRightPanelExpanded = true;
    }

    /// <summary>
    /// 自动展开：工作台/浏览器/新建页在用户主动打开内容时请求可见，并同步持久化配置。
    /// </summary>
    private async Task ExpandRightPanelAsync(string reason)
    {
        if (Config == null || _configurationSession == null || !IsRightPanelCollapsed) return;
        if (IsPeripatosMode)
            Config.MainLayout.PeripatosRightPanelCollapsed = false;
        else
            Config.MainLayout.RightPanelCollapsed = false;
        _logger.Information("MainWindow auto-expanded right panel ({Mode}): Reason={Reason}", ActiveAppMode, reason);
        await _configurationSession.SaveNowAsync();
    }

    private void RaiseShellLayoutPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsLeftPanelCollapsed));
        OnPropertyChanged(nameof(ShowLeftPanel));
        OnPropertyChanged(nameof(ShowLeftSideSplitter));
        OnPropertyChanged(nameof(LeftPanelToggleTip));
        OnPropertyChanged(nameof(IsRightPanelCollapsed));
        OnPropertyChanged(nameof(ShowRightPanelGrid));
        OnPropertyChanged(nameof(ShowRightExpandButton));
        OnPropertyChanged(nameof(ShowRightSideSplitter));
        OnPropertyChanged(nameof(IsConversationPanelVisible));
        OnPropertyChanged(nameof(RightPanelGridColumn));
        OnPropertyChanged(nameof(ShowCollapsedLeftBrandInCenter));
        OnPropertyChanged(nameof(ShowCollapsedLeftBrandInRight));
        OnPropertyChanged(nameof(ShowExpandedApprovalPill));
        OnPropertyChanged(nameof(ShowExpandedClarificationPill));
        OnPropertyChanged(nameof(RightPanelToggleTip));
        OnPropertyChanged(nameof(RightPanelExpandIconKey));
        OnPropertyChanged(nameof(RightPanelExpandTip));
        OnPropertyChanged(nameof(IsBrowserPreviewActive));
        OnPropertyChanged(nameof(IsNativeOfficePreviewSuppressed));
        OnPropertyChanged(nameof(IsRightPaneNativeOccludingBottomRight));
        SyncPolisHostSuppression();
        OnPropertyChanged(nameof(IsPetSuppressedByExpandedRight));
    }

    public Task SaveConfigurationNowAsync() =>
        _configurationSession?.SaveNowAsync() ?? Task.CompletedTask;

    private void OnCurrentConfigChanged(object? sender, AppConfig config)
    {
        ModePortal.IsGameModeEnabled = config.GameModeEnabled;
        OnPropertyChanged(nameof(Config));
        OnPropertyChanged(nameof(IsGameModeEnabled));
        OnPropertyChanged(nameof(IsPolisMode));
        OnPropertyChanged(nameof(IsGameModeActive));
        OnPropertyChanged(nameof(ShowTopRightChatControls));
        OnPropertyChanged(nameof(OpenModePortalTooltip));
        OnPropertyChanged(nameof(PanelTransparency));
        OnPropertyChanged(nameof(ShellPanelOpacity));
        OnPropertyChanged(nameof(PanelGlassEnabled));
        RaiseShellLayoutPropertiesChanged();
        RightPane.NotifyConfigChanged();
        TrackMainLayout(config.MainLayout);
        if (!config.GameModeEnabled && ActiveAppMode == AppMode.Polis)
        {
            AsyncEventGuard.Run(() => SwitchAppModeCoreAsync(AppMode.Ergasterion, persistConfig: false), nameof(OnCurrentConfigChanged));
        }
    }

    private async Task RefreshCompactLogsAsync()
    {
        if (_logService == null || _disposed) return;
        var generation = ++_logQueryGeneration;
        var result = await _logService.QueryLogsAsync(new LogQueryParams
        {
            Page = 1,
            PageSize = 200
        });
        if (_disposed || generation != _logQueryGeneration) return;
        var entries = result.Entries.Select(entry => new LogEntryViewModel(entry)).ToList();
        GlobalErrorCount = entries.Count(entry => entry.Level is "ERROR" or "FATAL");
        CompactLogEntries.ReplaceAll(entries);
        RightPane.NotifyLogsErrorCountChanged(GlobalErrorCount);
    }

    [RelayCommand]
    private async Task ForkConversationAsync(ConversationSessionItemViewModel? source)
    {
        if (source == null || _conversationStore == null) return;

        // 1. 持久化父会话（同时覆盖「父会话尚未归档」的场景——旧实现的 LoadByIdAsync 会
        //    因返回 null 而中止；新流程总是先建行，血缘取自 source.Chat/source.HistoryId）。
        await source.PersistNowAsync();

        // 2. 全量复制（forkPointMessage 为空）：完整保留消息、附件物理克隆、图像续作复制。
        var forkHistoryId = Guid.NewGuid().ToString();
        var forkConversationId = Guid.NewGuid().ToString("N");
        var (snapshot, _) = await source.Chat.CaptureForkSnapshotAsync(
            forkHistoryId, forkConversationId, source.HistoryId,
            source.Title + " · 分支", DateTime.Now,
            isPinned: false, workspaceId: source.WorkspaceId,
            forkPointMessage: null);

        // 3. 落库为全新历史行。
        var fork = ConversationSessionItemViewModel.ToHistoryItem(snapshot);
        await _conversationStore.SaveAsync(fork);

        // 4. 新分支会话（不修改父会话任何状态，严格继承源会话模式）。
        if (source.SessionMode == AppMode.Peripatos)
        {
            var peripatosChat = CreateChatSession(workspace: null, sessionMode: AppMode.Peripatos);
            peripatosChat.RestorePersistedConversation(fork);
            peripatosChat.MarkPersistenceMetadataChanged();
            var peripatosFork = new ConversationSessionItemViewModel(peripatosChat, null, _conversationStore, fork.Id, _localizationService, AppMode.Peripatos)
            {
                Title = fork.Summary,
                UpdatedAt = fork.UpdatedAt,
                ForkedFromConversationId = fork.ForkedFromConversationId,
                ForkedFromHistoryId = fork.ForkedFromHistoryId,
                ForkDepth = source.ForkDepth + 1
            };
            peripatosFork.DisableSilentTitleGeneration();
            WireSession(peripatosFork);
            var peripatosIndex = PeripatosConversations.IndexOf(source);
            PeripatosConversations.Insert(peripatosIndex < 0 ? 0 : peripatosIndex + 1, peripatosFork);
            SelectedConversation = peripatosFork;
            return;
        }

        var group = ConversationGroups.First(candidate => candidate.Conversations.Contains(source));
        var chat = CreateChatSession(group.Workspace, sessionMode: AppMode.Ergasterion);
        chat.RestorePersistedConversation(fork);
        chat.MarkPersistenceMetadataChanged();

        // 5. 插入源下方并选中。
        var session = new ConversationSessionItemViewModel(chat, group.Workspace, _conversationStore, fork.Id, _localizationService, AppMode.Ergasterion)
        {
            Title = fork.Summary,
            UpdatedAt = fork.UpdatedAt,
            ForkedFromConversationId = fork.ForkedFromConversationId,
            ForkedFromHistoryId = fork.ForkedFromHistoryId,
            ForkDepth = source.ForkDepth + 1
        };
        // 分支标题（"父标题 · 分支"）是显式命名，静默标题生成不再覆盖。
        session.DisableSilentTitleGeneration();
        WireSession(session);
        var sourceIndex = group.Conversations.IndexOf(source);
        var insertIndex = sourceIndex < 0 ? 0 : sourceIndex + 1;
        group.Conversations.Insert(insertIndex, session);
        if (insertIndex >= WorkspaceConversationGroupViewModel.CollapsedVisibleLimit)
            group.EnsureSessionVisible(session);
        SelectedConversation = session;
    }

    /// <summary>
    /// 消息级分支：保留 fork 点之前的上下文、丢弃其后消息，fork 点消息回填输入区
    /// （内容 + 附件克隆）。以「先持久化父会话、再建全新分支会话」的安全模式执行，
    /// 父会话在树中原样保留、其历史行不被覆盖。
    /// </summary>
    private async Task ForkFromMessageAsync(ConversationSessionItemViewModel? source, ChatMessage? message)
    {
        if (source == null || message == null || _conversationStore == null) return;
        if (message.Role != "user" || source.Chat.IsSending || source.Chat.IsCompressing) return;

        // 1. 持久的父保存：分支血缘锚点必须真实存在，防止分支后续写入父历史行。
        await source.PersistNowAsync();

        // 2. 非侵入式捕获截断分支（不修改父会话）。
        var forkHistoryId = Guid.NewGuid().ToString();
        var forkConversationId = Guid.NewGuid().ToString("N");
        var (snapshot, pendingClones) = await source.Chat.CaptureForkSnapshotAsync(
            forkHistoryId, forkConversationId, source.HistoryId,
            source.Title + " · 分支", DateTime.Now,
            isPinned: false, workspaceId: source.WorkspaceId,
            forkPointMessage: message);

        // 3. 落库。
        var fork = ConversationSessionItemViewModel.ToHistoryItem(snapshot);
        await _conversationStore.SaveAsync(fork);

        // 4. 新分支会话。
        if (source.SessionMode == AppMode.Peripatos)
        {
            var peripatosChat = CreateChatSession(workspace: null, sessionMode: AppMode.Peripatos);
            peripatosChat.RestorePersistedConversation(fork);
            peripatosChat.InputText = message.Content ?? string.Empty;
            peripatosChat.RestoreAttachmentsToPending(pendingClones, deleteOverflowFiles: false);
            peripatosChat.MarkPersistenceMetadataChanged();
            var peripatosFork = new ConversationSessionItemViewModel(peripatosChat, null, _conversationStore, fork.Id, _localizationService, AppMode.Peripatos)
            {
                Title = fork.Summary,
                UpdatedAt = fork.UpdatedAt,
                ForkedFromConversationId = fork.ForkedFromConversationId,
                ForkedFromHistoryId = fork.ForkedFromHistoryId,
                ForkDepth = source.ForkDepth + 1
            };
            peripatosFork.DisableSilentTitleGeneration();
            WireSession(peripatosFork);
            var peripatosIndex = PeripatosConversations.IndexOf(source);
            PeripatosConversations.Insert(peripatosIndex < 0 ? 0 : peripatosIndex + 1, peripatosFork);
            SelectedConversation = peripatosFork;
            return;
        }

        var group = ConversationGroups.First(candidate => candidate.Conversations.Contains(source));
        var chat = CreateChatSession(group.Workspace, sessionMode: AppMode.Ergasterion);
        chat.RestorePersistedConversation(fork);

        // 5. 回填 fork 点：内容进输入框、附件克隆挂回待发送列表。
        //    restore 内部会清空待发送附件，因此必须在此之后回填。
        chat.InputText = message.Content ?? string.Empty;
        chat.RestoreAttachmentsToPending(pendingClones, deleteOverflowFiles: false);

        // 6. 把 revision 拉到 1：restore 后 _revision 为 0，若用户先编辑回填草稿再发送，
        //    首次 autosave 仍是 revision 0 会触发「同 revision 不同 payload」冲突。
        //    须在会话项订阅之前调用，避免触发多余的同步保存。
        chat.MarkPersistenceMetadataChanged();

        // 7. 插入源下方并选中。
        var session = new ConversationSessionItemViewModel(chat, group.Workspace, _conversationStore, fork.Id, _localizationService, AppMode.Ergasterion)
        {
            Title = fork.Summary,
            UpdatedAt = fork.UpdatedAt,
            ForkedFromConversationId = fork.ForkedFromConversationId,
            ForkedFromHistoryId = fork.ForkedFromHistoryId,
            ForkDepth = source.ForkDepth + 1
        };
        // 分支标题（"父标题 · 分支"）是显式命名，静默标题生成不再覆盖。
        session.DisableSilentTitleGeneration();
        WireSession(session);
        var sourceIndex = group.Conversations.IndexOf(source);
        var insertIndex = sourceIndex < 0 ? 0 : sourceIndex + 1;
        group.Conversations.Insert(insertIndex, session);
        if (insertIndex >= WorkspaceConversationGroupViewModel.CollapsedVisibleLimit)
            group.EnsureSessionVisible(session);
        SelectedConversation = session;
    }

    private void WireSession(ConversationSessionItemViewModel session)
    {
        // 这四个都是 async void 事件处理器：里面抛出的异常没有任何 await 承接，会直接变成
        // 进程级未处理异常。2026-09-14 的闪退就是这么来的——会话流式输出期间点「分支」，
        // 父会话的强制保存撞上 revision 冲突，异常从这里逃逸把应用整个带走。
        // 根因已在持久化层修掉，但「一次会话操作失败不该杀掉应用」本身就是要守的边界。
        session.DeleteRequested += (_, _) => RunSessionCommand(DeleteConversationAsync(session), nameof(DeleteConversationAsync), session);
        session.ForkRequested += (_, _) => RunSessionCommand(ForkConversationAsync(session), nameof(ForkConversationAsync), session);
        session.MessageForkRequested += (_, e) => RunSessionCommand(ForkFromMessageAsync(session, e.Message), nameof(ForkFromMessageAsync), session);
        session.NewConversationRequested += (_, _) =>
        {
            if (session.SessionMode == AppMode.Peripatos)
            {
                CreatePeripatosConversation();
                return;
            }
            var group = ConversationGroups.FirstOrDefault(candidate => candidate.Conversations.Contains(session))
                ?? GlobalConversationGroup
                ?? ConversationGroups.FirstOrDefault();
            CreateConversation(group);
        };
        session.ExportRequested += (_, _) => RunSessionCommand(ExportConversationAsync(session), nameof(ExportConversationAsync), session);
        session.PinChanged += (_, _) => RefreshPinnedConversations();
        RefreshApprovalStates();
    }

    /// <summary>
    /// 观察一个会话操作的结果：失败只记日志，不让异常从 async void 事件处理器逃逸成
    /// 进程级未处理异常。取消不是失败。
    /// </summary>
    private void RunSessionCommand(Task operation, string operationName, ConversationSessionItemViewModel session)
    {
        _ = ObserveSessionCommandAsync(operation, operationName, session);
    }

    private async Task ObserveSessionCommandAsync(Task operation, string operationName, ConversationSessionItemViewModel session)
    {
        try
        {
            await operation;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Conversation command {Operation} failed: {HistoryId}", operationName, session.HistoryId);
        }
    }

    private void WireGroup(WorkspaceConversationGroupViewModel group)
    {
        group.RenameCommitted += async (_, _) =>
        {
            if (group.Workspace != null && _workspaceService != null)
            {
                await _workspaceService.SaveAsync(group.Workspace);
            }
        };
        group.RevealRequested += (_, _) => RevealWorkspace(group);
        group.CopyPathRequested += async (_, _) => await CopyWorkspacePathAsync(group);
        group.ContextSettingsRequested += (_, _) => OpenWorkspaceContextSettings(group);
        group.RelocateRequested += (_, _) => AsyncEventGuard.Run(() => PickAndRelocateWorkspaceAsync(group), nameof(PickAndRelocateWorkspaceAsync));
        group.DeleteRequested += async (_, _) => await DeleteWorkspaceAsync(group);
    }

    /// <summary>会话树菜单"重新定位文件夹…"：挑一个文件夹，交给 <see cref="RelocateWorkspaceAsync"/>。</summary>
    private async Task PickAndRelocateWorkspaceAsync(WorkspaceConversationGroupViewModel group)
    {
        if (group.Workspace == null || _userInteractionService == null) return;
        var path = await _userInteractionService.PickFolderAsync(
            L("MainWindow.Workspace.RelocatePick", "Choose the folder this workspace now lives in"));
        if (string.IsNullOrWhiteSpace(path)) return;
        await RelocateWorkspaceAsync(group.Workspace, path);
    }

    /// <summary>
    /// 重新定位工作区文件夹（设计稿 11.4）：只改 <see cref="WorkspaceProfile.DirectoryPath"/>，Id、名字、
    /// 知识与游戏存档都不动。落盘之后：分组刷新路径、组内每个会话换掉上下文里缓存的目录；
    /// 当前选中的会话正在这个工作区里，就重新激活作用域（工作台按新根目录重载、终端换目录）。
    /// 游戏模式的雾里那个"重新定位"按钮也走这里。返回是否成功；失败已经告诉用户了。
    /// </summary>
    public async Task<bool> RelocateWorkspaceAsync(WorkspaceProfile workspace, string newDirectoryPath)
    {
        if (_workspaceService == null)
        {
            _logger.Warning("Workspace relocation is unavailable: no workspace service in this composition");
            return false;
        }
        try
        {
            await _workspaceService.RelocateAsync(workspace, newDirectoryPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.Warning(ex, "Workspace relocation refused: {WorkspaceId} -> {Path}", workspace.Id, newDirectoryPath);
            if (_userInteractionService != null)
            {
                await _userInteractionService.ConfirmAsync(
                    L("MainWindow.Workspace.RelocateFailedTitle", "Could not relocate the workspace"),
                    ex.Message,
                    L("Common.Confirm", "OK"),
                    L("Common.Cancel", "Close"),
                    showDontAskAgain: false);
            }
            return false;
        }

        foreach (var group in ConversationGroups.Where(candidate => ReferenceEquals(candidate.Workspace, workspace)
                                                                    || candidate.Workspace?.Id == workspace.Id))
        {
            group.NotifyRelocated();
            foreach (var session in group.Conversations) session.LoadedChat?.RefreshWorkspaceDirectory();
        }
        if (SelectedConversation?.Workspace?.Id == workspace.Id)
            ActivateConversationScope(SelectedConversation);
        WorkspaceRelocated?.Invoke(this, workspace);
        return true;
    }

    /// <summary>工作区目录重新定位成功后发布。</summary>
    public event EventHandler<WorkspaceProfile>? WorkspaceRelocated;

    private void RefreshPinnedConversations()
    {
        var pinned = ActiveModeConversations
            .Where(session => session.IsPinned)
            .OrderByDescending(session => session.UpdatedAt)
            .ToList();
        PinnedConversations.Clear();
        foreach (var session in pinned) PinnedConversations.Add(session);
        OnPropertyChanged(nameof(HasPinnedConversations));
    }

    private async Task CopyWorkspacePathAsync(WorkspaceConversationGroupViewModel group)
    {
        if (string.IsNullOrWhiteSpace(group.DirectoryPath)) return;
        var clipboard = MainOwner == null ? null : TopLevel.GetTopLevel(MainOwner)?.Clipboard;
        if (clipboard != null) await clipboard.SetTextAsync(group.DirectoryPath);
    }

    private void RevealWorkspace(WorkspaceConversationGroupViewModel group)
    {
        if (string.IsNullOrWhiteSpace(group.DirectoryPath) || !Directory.Exists(group.DirectoryPath)) return;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("explorer.exe", $"\"{group.DirectoryPath}\"") { UseShellExecute = true }
            : OperatingSystem.IsMacOS()
                ? new ProcessStartInfo("open", $"\"{group.DirectoryPath}\"") { UseShellExecute = true }
                : new ProcessStartInfo("xdg-open", $"\"{group.DirectoryPath}\"") { UseShellExecute = true };
        Process.Start(start);
    }

    private void OpenWorkspaceContextSettings(WorkspaceConversationGroupViewModel group)
    {
        if (group.Workspace == null
            || _workspaceService == null
            || _contextPolicyProvider == null
            || Config == null)
            return;
        SetActivePage(new WorkspaceContextSettingsViewModel(
            group.Workspace,
            Config,
            _contextPolicyProvider,
            _workspaceService,
            _localizationService));
    }

    private async Task DeleteWorkspaceAsync(WorkspaceConversationGroupViewModel group)
    {
        _logger.Information("MainWindow deleting workspace: Name={Name}", group?.Name);
        if (group?.Workspace == null || _workspaceService == null) return;
        if (_userInteractionService == null || !await _userInteractionService.ConfirmAsync(
                _localizationService?.GetString("MainWindow.DeleteWorkspace.Title", "Delete workspace") ?? "Delete workspace",
                string.Format(_localizationService?.GetString("MainWindow.DeleteWorkspace.Message", "Delete \"{0}\"? Workspace knowledge files will be deleted, but conversation history is preserved.") ?? "Delete \"{0}\"? Workspace knowledge files will be deleted, but conversation history is preserved.", group.Name),
                _localizationService?.GetString("MainWindow.Menu.Delete", "Delete") ?? "Delete",
                _localizationService?.GetString("Common.Cancel", "Cancel") ?? "Cancel")) return;
        if (!await _workspaceService.DeleteAsync(group.Workspace.Id)) return;
        await TerminalPanelViewModel.CloseScopeAsync(group.Workspace.Id);

        foreach (var session in group.Conversations)
        {
            if (session.IsRunning) session.Chat.StopResponseCommand.Execute(null);
            PinnedConversations.Remove(session);
        }

        if (SelectedConversation != null && group.Conversations.Contains(SelectedConversation))
        {
            SelectedConversation = ConversationGroups
                .Where(candidate => !ReferenceEquals(candidate, group))
                .SelectMany(candidate => candidate.Conversations)
                .OrderByDescending(session => session.UpdatedAt)
                .FirstOrDefault()
                ?? CreateConversationCore(GlobalConversationGroup ?? ConversationGroups[0]);
        }

        ConversationGroups.Remove(group);
        foreach (var session in group.Conversations) session.Dispose();
        group.Dispose();
        RefreshPinnedConversations();
    }

    private async Task ExportConversationAsync(ConversationSessionItemViewModel session)
    {
        if (_userInteractionService == null) return;
        var safeTitle = string.Concat(session.Title.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        var target = await _userInteractionService.PickSaveFileAsync(
            _localizationService?.GetString("MainWindow.Export.PickerTitle", "Export chat") ?? "Export chat",
            $"{safeTitle}.md",
            _localizationService?.GetString("MainWindow.Export.FileExtension", "Markdown") ?? "Markdown",
            new[] { _localizationService?.GetString("MainWindow.Export.FileFilter", "*.md") ?? "*.md" });
        if (string.IsNullOrWhiteSpace(target)) return;

        var markdown = new StringBuilder()
            .Append("# ").AppendLine(session.Title)
            .AppendLine()
            .Append("> ").AppendLine(string.Format(_localizationService?.GetString("MainWindow.Export.Header", "Exported at: {0}") ?? "Exported at: {0}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")))
            .AppendLine();
        foreach (var message in session.Chat.Messages.Where(message => message.IsVisibleToUser))
        {
            var role = message.Role switch
            {
                "user" => _localizationService?.GetString("MainWindow.Export.Role.User", "You") ?? "You",
                "assistant" => _localizationService?.GetString("MainWindow.Export.Role.Assistant", "Athena") ?? "Athena",
                "system" => _localizationService?.GetString("MainWindow.Export.Role.System", "System") ?? "System",
                _ => message.Role
            };
            markdown.Append("## ").Append(role).Append(" · ")
                .AppendLine(message.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"))
                .AppendLine()
                .AppendLine(message.Content)
                .AppendLine();
            foreach (var attachment in message.Attachments)
            {
                markdown.Append(string.Format(_localizationService?.GetString("MainWindow.Export.Attachment", "- Attachment: {0} ({1})") ?? "- Attachment: {0} ({1})", attachment.DisplayName, attachment.DisplayKind))
                    .AppendLine();
            }
            if (message.Attachments.Count > 0) markdown.AppendLine();
        }
        await File.WriteAllTextAsync(target, markdown.ToString());
    }

    private void RefreshApprovalStates()
    {
        var approvalsByConversation = _approvalQueue?.Pending.ToLookup(item => item.ConversationId);
        var clarificationsByConversation = _clarificationQueue?.Pending.ToLookup(item => item.ConversationId);
        foreach (var session in AllConversations)
        {
            var pendingApprovals = approvalsByConversation?[session.ConversationId];
            session.IsWaitingForApproval = pendingApprovals?.Any() == true;
            if (pendingApprovals != null)
            {
                foreach (var item in pendingApprovals) item.ConversationTitle = session.Title;
            }

            var pendingClarifications = clarificationsByConversation?[session.ConversationId];
            session.IsWaitingForClarification = pendingClarifications?.Any() == true;
            if (pendingClarifications != null)
            {
                foreach (var item in pendingClarifications) item.ConversationTitle = session.Title;
            }

            if (session.LoadedChat is { } loadedChat)
            {
                loadedChat.IsWaitingForUserInteraction = session.IsWaitingForApproval || session.IsWaitingForClarification;
            }
        }
        OnPropertyChanged(nameof(ShowExpandedApprovalPill));
        OnPropertyChanged(nameof(ShowExpandedClarificationPill));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _historySearch?.Cancel();

        SetActivePage(null);
        if (_autoUpdateCheckService != null)
            _autoUpdateCheckService.StateChanged -= OnAutoUpdateStateChanged;
        if (_localizationService != null)
            _localizationService.LanguageChanged -= OnLanguageChanged;
        if (_approvalQueue != null)
            _approvalQueue.Pending.CollectionChanged -= OnApprovalQueueChanged;
        if (_clarificationQueue != null)
            _clarificationQueue.Pending.CollectionChanged -= OnClarificationQueueChanged;
        if (GameMode != null)
            GameMode.ModelReadinessChanged -= OnPolisModelReadinessChanged;
        if (_conversationArchiveService != null)
        {
            _conversationArchiveService.ArchiveStaged -= OnArchiveStaged;
            _conversationArchiveService.ArchiveCompleted -= OnArchiveCompleted;
            _conversationArchiveService.ArchiveFailed -= OnArchiveFailed;
        }
        CancelPendingSurfaceSwapDelay();
        _relativeTimeRefreshTimer?.Stop();
        _relativeTimeRefreshTimer = null;
        _cronSessionLauncher?.DetachHost(this);
        _conversationNavigator?.DetachTarget(this);
        _glauxProactiveEngine?.Stop();
        _glauxOrchestrator?.DetachHost(this);
        if (_glaux != null)
        {
            _glaux.PropertyChanged -= OnGlauxPropertyChanged;
            _glaux.Dispose();
        }
        if (_configurationSession != null)
            _configurationSession.CurrentChanged -= OnCurrentConfigChanged;
        TrackMainLayout(null);
        if (_observedSelectedConversation != null)
        {
            _observedSelectedConversation.PropertyChanged -= OnSelectedConversationPropertyChanged;
            _observedSelectedConversation = null;
        }
        PersistActiveConversationUiState(synchronous: true);
        RightPane.SurfaceVisibilityChanged -= OnRightPaneSurfaceVisibilityChanged;
        RightPane.StateChanged -= OnRightPaneStateChanged;
        RightPane.Dispose();
        if (_logService != null)
            _logService.LogsChanged -= OnLogsChanged;

        ModePortal.ModeEntering -= OnModePortalEntering;
        ModePortal.ModeEntered -= OnModePortalEntered;
        ModePortal.DismissRequested -= OnModePortalDismissed;

        foreach (var session in AllConversations.Distinct())
        {
            session.Dispose();
        }
        DisposePeripatosConversations();
        DisposeConversationGroups();
        PinnedConversations.Clear();
        KnowledgeBaseViewModel.Dispose();
        this.TasksViewModel.Dispose();
        LogsViewModel.Dispose();
        TerminalPanelViewModel.AllTerminalsClosed -= OnAllTerminalsClosed;
        TerminalPanelViewModel.Dispose();
    }

    private void DisposePeripatosConversations()
    {
        foreach (var session in PeripatosConversations) session.Dispose();
        PeripatosConversations.Clear();
    }

    private void DisposeConversationGroups()
    {
        foreach (var group in ConversationGroups) group.Dispose();
        ConversationGroups.Clear();
    }
}
