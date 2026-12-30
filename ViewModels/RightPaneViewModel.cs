using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.ViewModels;

public enum RightPaneTabKind
{
    Browser,
    Files,
    Review,
    FileEditor,
    Terminal,
    TerminalMonitor,
    Logs,
    SideChat
}

public sealed partial class SessionArtifactViewModel : ViewModelBase
{
    private readonly RightPaneViewModel _owner;

    public SessionArtifactViewModel(RightPaneViewModel owner, SessionArtifactItem item, string sourceLabel)
    {
        _owner = owner;
        Item = item;
        SourceLabel = sourceLabel;
    }

    public SessionArtifactItem Item { get; }
    public string FullPath => Item.FullPath;
    public string DisplayName => Item.DisplayName;
    public string Subtitle => Item.Subtitle;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string IconKey => Item.IsImage ? "AthenaIconFileImage" : WorkspaceFileIcons.ForFileName(Item.DisplayName);
    public string SourceLabel { get; }
    public bool ExistsOnDisk => Item.ExistsOnDisk;
    public string ToolTipText => Item.FullPath;

    [RelayCommand]
    private Task OpenAsync() => _owner.OpenArtifactAsync(this);
}

public sealed partial class RightPaneTabItemViewModel : ViewModelBase, IDisposable
{
    private readonly RightPaneViewModel _owner;
    private bool _disposed;

    public RightPaneTabItemViewModel(
        RightPaneViewModel owner,
        string id,
        RightPaneTabKind kind,
        string title,
        string iconKey,
        string toolTipText,
        BrowserTabItemViewModel? browserTab = null,
        WorkspaceEditorTabViewModel? editorTab = null,
        TerminalMonitorViewModel? terminalMonitor = null)
    {
        _owner = owner;
        Id = id;
        Kind = kind;
        _title = title;
        _iconKey = iconKey;
        _toolTipText = toolTipText;
        BrowserTab = browserTab;
        EditorTab = editorTab;
        TerminalMonitor = terminalMonitor;

        if (BrowserTab != null)
        {
            BrowserTab.PropertyChanged += OnBrowserTabPropertyChanged;
            SyncFromBrowserTab();
        }
        if (EditorTab != null)
        {
            EditorTab.PropertyChanged += OnEditorTabPropertyChanged;
            SyncFromEditorTab();
        }
        if (TerminalMonitor != null)
        {
            TerminalMonitor.StatusChanged += OnTerminalMonitorStatusChanged;
            SyncFromTerminalMonitor();
        }
    }

    public string Id { get; }
    public RightPaneTabKind Kind { get; }
    public BrowserTabItemViewModel? BrowserTab { get; }
    public WorkspaceEditorTabViewModel? EditorTab { get; }
    public TerminalMonitorViewModel? TerminalMonitor { get; }

    public bool IsBrowserTab => Kind == RightPaneTabKind.Browser;
    public bool IsFileTab => Kind == RightPaneTabKind.FileEditor;
    public bool IsTerminalMonitorTab => Kind == RightPaneTabKind.TerminalMonitor;

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _iconKey;
    [ObservableProperty] private string _toolTipText;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isTask;
    [ObservableProperty] private bool _isMonitorRunning;
    [ObservableProperty] private bool _isMonitorSucceeded;
    [ObservableProperty] private bool _isMonitorFailed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBadge))] private string _badgeText = string.Empty;
    [ObservableProperty] private bool _isErrorBadge;
    [ObservableProperty] private bool _canCloseOthers;
    [ObservableProperty] private bool _canCloseToRight;

    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

    // 浏览器上下文菜单透传
    public bool HasNavigableUrl => BrowserTab?.HasNavigableUrl == true;
    public string MuteMenuHeader => BrowserTab?.MuteMenuHeader ?? string.Empty;
    public string MuteIconKey => BrowserTab?.MuteIconKey ?? "AthenaIconBrowserMute";

    // 文件上下文菜单透传
    public bool CanSaveFile => EditorTab?.CanModify == true;

    [RelayCommand]
    private void Select() => _owner.SelectTab(this);

    [RelayCommand]
    private Task CloseAsync() => _owner.CloseTabAsync(this);

    [RelayCommand]
    private Task CloseOthersAsync() => _owner.CloseOtherTabsAsync(this);

    [RelayCommand]
    private Task CloseToRightAsync() => _owner.CloseTabsToRightAsync(this);

    [RelayCommand]
    private Task CloseAllAsync() => _owner.CloseAllTabsAsync();

    [RelayCommand]
    private void ToggleMute() => BrowserTab?.ToggleMuteCommand.Execute(null);

    [RelayCommand]
    private void OpenExternal() => BrowserTab?.OpenExternalCommand.Execute(null);

    [RelayCommand]
    private void CopyUrl() => BrowserTab?.CopyUrlCommand.Execute(null);

    [RelayCommand]
    private Task CopyFilePathAsync() => _owner.CopyEditorTabPathAsync(EditorTab);

    [RelayCommand]
    private void RevealFileInFolder() => _owner.RevealEditorTabInFolder(EditorTab);

    [RelayCommand]
    private void SaveFile() => _owner.SaveEditorTab(EditorTab);

    [RelayCommand]
    private void CopyMonitorOutput() => TerminalMonitor?.CopyOutputCommand.Execute(null);

    [RelayCommand]
    private void CopyMonitorCommand() => TerminalMonitor?.CopyCommandCommand.Execute(null);

    private void OnTerminalMonitorStatusChanged(object? sender, EventArgs e)
    {
        SyncFromTerminalMonitor();
    }

    private void SyncFromTerminalMonitor()
    {
        if (TerminalMonitor == null) return;
        IsMonitorRunning = TerminalMonitor.IsRunning;
        IsMonitorSucceeded = TerminalMonitor.IsSucceeded;
        IsMonitorFailed = TerminalMonitor.IsFailed;
        var cmd = string.IsNullOrWhiteSpace(TerminalMonitor.Command) ? Title : TerminalMonitor.Command;
        ToolTipText = $"{Title} · {TerminalMonitor.StatusText}\n{cmd}";
    }

    private string? _lastTrackedBrowserUrl;

    private void OnBrowserTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var prevTitle = Title;
        var prevMuted = IsMuted;
        SyncFromBrowserTab();
        var curUrl = BrowserTab?.Address.AbsoluteUri;
        if (!string.Equals(prevTitle, Title, StringComparison.Ordinal)
            || prevMuted != IsMuted
            || !string.Equals(_lastTrackedBrowserUrl, curUrl, StringComparison.Ordinal))
        {
            _lastTrackedBrowserUrl = curUrl;
            _owner.NotifyTabMetadataChanged();
        }
    }

    private void SyncFromBrowserTab()
    {
        if (BrowserTab == null) return;
        Title = BrowserTab.Label;
        IconKey = BrowserTab.TabIconKey;
        ToolTipText = BrowserTab.ToolTipText;
        IsMuted = BrowserTab.IsMuted;
        IsTask = BrowserTab.IsTask;
        _lastTrackedBrowserUrl ??= BrowserTab.Address.AbsoluteUri;
        OnPropertyChanged(nameof(HasNavigableUrl));
        OnPropertyChanged(nameof(MuteMenuHeader));
        OnPropertyChanged(nameof(MuteIconKey));
    }

    private void OnEditorTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        SyncFromEditorTab();
    }

    private void SyncFromEditorTab()
    {
        if (EditorTab == null) return;
        Title = EditorTab.FileName;
        IconKey = WorkspaceFileIcons.ForFileName(EditorTab.FileName);
        ToolTipText = EditorTab.RelativePath.Length > 0 ? EditorTab.RelativePath : EditorTab.FullPath;
        IsDirty = EditorTab.IsDirty;
        OnPropertyChanged(nameof(CanSaveFile));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (BrowserTab != null) BrowserTab.PropertyChanged -= OnBrowserTabPropertyChanged;
        if (EditorTab != null) EditorTab.PropertyChanged -= OnEditorTabPropertyChanged;
        if (TerminalMonitor != null) TerminalMonitor.StatusChanged -= OnTerminalMonitorStatusChanged;
    }
}

/// <summary>
/// 右侧统一工作台协调器：将网页、工作区文件树、差异审查（含 Diff）、文件编辑/预览、终端与系统日志
/// 收敛进同一条顶部标签栏，并提供 Antigravity 风格的自定义「+」功能页选择窗口（网址/搜索 + 功能项 + 工件栏）。
/// </summary>
public sealed partial class RightPaneViewModel : ViewModelBase, IDisposable
{
    public const string FilesTabId = "builtin:files";
    public const string ReviewTabId = "builtin:review";
    public const string TerminalTabId = "builtin:terminal";
    public const string LogsTabId = "builtin:logs";
    public const string SideChatTabId = "builtin:side-chat";
    private const int DefaultVisibleArtifactsLimit = 8;
    private const int MaxMonitorTabsPerConversation = 8;

    private readonly WorkspaceWorkbenchViewModel? _workbench;
    private readonly EmbeddedBrowserViewModel? _browser;
    private readonly TerminalPanelViewModel _terminal;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private readonly Func<AppConfig?> _getConfig;
    private readonly Func<Task> _saveConfigAsync;
    private readonly Func<MainConversationViewModel?> _getActiveConversation;
    private readonly Func<string?> _getKnowledgeBaseDirectory;
    private readonly Func<int> _getErrorCount;
    private readonly ILocalizationService? _localization;
    private readonly Action<string> _requestExpandRightPanel;
    private readonly SideChatViewModel _sideChat;

    private readonly List<SessionArtifactItem> _allArtifacts = new();
    private readonly Dictionary<string, SessionUiStateSnapshot> _warmSnapshotsByConversation = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SavedConversationMonitors> _inMemoryMonitorsByConversation = new(StringComparer.Ordinal);
    private MainConversationViewModel? _observedConversation;
    private string? _activeSessionConversationId;
    private int _sessionSwitchVersion;
    private bool _isSwitchingConversationSession;
    private bool _syncing;
    private bool _pendingEditorSync;
    private bool _pendingEditorSyncActivate;
    private bool _disposed;

    public RightPaneViewModel(
        WorkspaceWorkbenchViewModel? workbench,
        EmbeddedBrowserViewModel? browser,
        TerminalPanelViewModel terminal,
        Func<AppConfig?> getConfig,
        Func<Task> saveConfigAsync,
        Func<MainConversationViewModel?> getActiveConversation,
        Func<string?> getKnowledgeBaseDirectory,
        Func<int> getErrorCount,
        ILocalizationService? localization,
        Action<string> requestExpandRightPanel,
        IChatService? chatService = null,
        IConfigService? configService = null,
        Serilog.ILogger? logger = null,
        ILiveTaskStreamService? liveTaskStreams = null)
    {
        _workbench = workbench;
        _browser = browser;
        _terminal = terminal;
        _liveTaskStreams = liveTaskStreams;
        _getConfig = getConfig;
        _saveConfigAsync = saveConfigAsync;
        _getActiveConversation = getActiveConversation;
        _getKnowledgeBaseDirectory = getKnowledgeBaseDirectory;
        _getErrorCount = getErrorCount;
        _localization = localization;
        _requestExpandRightPanel = requestExpandRightPanel;
        _sideChat = new SideChatViewModel(chatService, configService, localization, getActiveConversation, logger);
        _sideChat.StateChanged += OnSideChatStateChanged;

        if (_workbench != null)
        {
            _workbench.EditorTabs.CollectionChanged += OnWorkbenchEditorTabsChanged;
            _workbench.PropertyChanged += OnWorkbenchPropertyChanged;
            _workbench.RevealTargetRequested += OnWorkbenchRevealTargetRequested;
        }
        if (_browser != null)
        {
            _browser.Tabs.CollectionChanged += OnBrowserTabsChanged;
            _browser.PropertyChanged += OnBrowserPropertyChanged;
            _browser.RevealRequested += OnBrowserRevealRequested;
        }
        if (_localization != null)
            _localization.LanguageChanged += OnLanguageChanged;

        Tabs.CollectionChanged += OnUnifiedTabsChanged;

        SyncFromBrowserTabs(activateNewest: false);
        SyncFromEditorTabs(activateSelected: false);
        EnsureInitialDefaultState();
        AttachConversation(_getActiveConversation());
    }

    public event EventHandler? LauncherFocusRequested;
    public event EventHandler? SurfaceVisibilityChanged;
    public event EventHandler? StateChanged;

    public ObservableCollection<RightPaneTabItemViewModel> Tabs { get; } = new();
    public ObservableCollection<SessionArtifactViewModel> VisibleArtifacts { get; } = new();

    public WorkspaceWorkbenchViewModel? Workbench => _workbench;
    public EmbeddedBrowserViewModel? Browser => _browser;
    public TerminalPanelViewModel Terminal => _terminal;
    public SideChatViewModel SideChat => _sideChat;

    [ObservableProperty] private RightPaneTabItemViewModel? _activeTab;
    [ObservableProperty] private bool _isLauncherActive = true;
    [ObservableProperty] private string _launcherSearchText = string.Empty;
    [ObservableProperty] private string? _launcherNotice;
    [ObservableProperty] private bool _showAllArtifacts;
    [ObservableProperty] private int _totalArtifactCount;

    public bool ShowLauncherContent => IsLauncherActive || ActiveTab == null;
    public bool ShowBrowserContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.Browser;
    public bool ShowFilesContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.Files;
    public bool ShowReviewContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.Review;
    public bool ShowEditorContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.FileEditor;
    public bool ShowWorkbenchContent => ShowFilesContent || ShowReviewContent || ShowEditorContent;
    public bool ShowTerminalContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.Terminal;
    public bool ShowTerminalMonitorContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.TerminalMonitor;
    public TerminalMonitorViewModel? ActiveTerminalMonitor => ShowTerminalMonitorContent ? ActiveTab?.TerminalMonitor : null;
    public bool ShowLogsContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.Logs;
    public bool ShowSideChatContent => !ShowLauncherContent && ActiveTab?.Kind == RightPaneTabKind.SideChat;
    public bool IsOfficePreviewActive => ShowEditorContent && ActiveTab?.EditorTab?.Mode == WorkspaceEditorMode.Office;

    public int SideChatMessageCount => _sideChat.MessageCount;
    public bool HasSideChatMessages => _sideChat.HasMessages;
    public bool IsSideChatSending => _sideChat.IsSending;

    public bool HasWorkspace => _workbench?.HasWorkspace == true;
    public bool HasGitRepository => _workbench?.HasGitRepository == true;
    public int GitChangeCount => _workbench?.GitChangeCount ?? 0;
    public bool HasGitChanges => GitChangeCount > 0;
    public string WorkspaceSubtitle => _workbench?.HasWorkspace == true ? _workbench.WorkspaceName : L("RightPane.Launcher.FilesUnavailable", "No workspace");
    public int ErrorCount => _getErrorCount();
    public bool HasErrors => ErrorCount > 0;

    public bool HasArtifacts => TotalArtifactCount > 0;
    public bool CanToggleAllArtifacts => TotalArtifactCount > DefaultVisibleArtifactsLimit;
    public string ArtifactsToggleLabel => ShowAllArtifacts
        ? L("RightPane.Launcher.ArtifactsCollapse", "Show less")
        : L("RightPane.Launcher.ArtifactsSeeAll", "See all");

    public BrowserSearchEngine CurrentSearchEngine => _getConfig()?.EmbeddedBrowser.SearchEngine ?? BrowserSearchEngine.Bing;
    public bool IsBaiduSelected => CurrentSearchEngine == BrowserSearchEngine.Baidu;
    public bool IsBingSelected => CurrentSearchEngine == BrowserSearchEngine.Bing;
    public bool IsGoogleSelected => CurrentSearchEngine == BrowserSearchEngine.Google;
    public string CurrentSearchEngineLabel => CurrentSearchEngine switch
    {
        BrowserSearchEngine.Baidu => L("Settings.Browser.SearchEngine.Baidu", "Baidu"),
        BrowserSearchEngine.Google => L("Settings.Browser.SearchEngine.Google", "Google"),
        _ => L("Settings.Browser.SearchEngine.Bing", "Bing")
    };

    partial void OnActiveTabChanged(RightPaneTabItemViewModel? oldValue, RightPaneTabItemViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsActive = false;
        if (newValue != null && !IsLauncherActive) newValue.IsActive = true;
        if (oldValue?.EditorTab != null) oldValue.EditorTab.PropertyChanged -= OnActiveEditorTabPropertyChanged;
        if (newValue?.EditorTab != null) newValue.EditorTab.PropertyChanged += OnActiveEditorTabPropertyChanged;
        NotifyContentVisibilityChanged();
        NotifyPersistentStateChanged();
    }

    partial void OnIsLauncherActiveChanged(bool value)
    {
        foreach (var tab in Tabs)
            tab.IsActive = !value && ReferenceEquals(tab, ActiveTab);
        NotifyContentVisibilityChanged();
        NotifyPersistentStateChanged();
    }

    partial void OnShowAllArtifactsChanged(bool value)
    {
        RebuildVisibleArtifacts();
        OnPropertyChanged(nameof(ArtifactsToggleLabel));
    }

    private void OnActiveEditorTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceEditorTabViewModel.Mode))
        {
            NotifyContentVisibilityChanged();
            NotifyPersistentStateChanged();
        }
    }

    internal void NotifyTabMetadataChanged() => NotifyPersistentStateChanged();

    private void NotifyPersistentStateChanged()
    {
        if (_disposed || _isSwitchingConversationSession || _syncing) return;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyContentVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowLauncherContent));
        OnPropertyChanged(nameof(ShowBrowserContent));
        OnPropertyChanged(nameof(ShowFilesContent));
        OnPropertyChanged(nameof(ShowReviewContent));
        OnPropertyChanged(nameof(ShowEditorContent));
        OnPropertyChanged(nameof(ShowWorkbenchContent));
        OnPropertyChanged(nameof(ShowTerminalContent));
        OnPropertyChanged(nameof(ShowTerminalMonitorContent));
        OnPropertyChanged(nameof(ActiveTerminalMonitor));
        OnPropertyChanged(nameof(ShowLogsContent));
        OnPropertyChanged(nameof(ShowSideChatContent));
        OnPropertyChanged(nameof(IsOfficePreviewActive));
        SurfaceVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenLauncher()
    {
        LauncherNotice = null;
        _requestExpandRightPanel("right pane launcher");
        IsLauncherActive = true;
        RefreshArtifacts();
        LauncherFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public async Task SubmitLauncherSearchAsync()
    {
        var raw = LauncherSearchText;
        if (string.IsNullOrWhiteSpace(raw)) return;

        if (!EmbeddedBrowser.TryResolveAddressOrSearch(raw, CurrentSearchEngine, out var targetUri, out _))
        {
            LauncherNotice = L("Browser.InvalidAddress", "Enter an HTTP or HTTPS address.");
            return;
        }

        LauncherNotice = null;
        LauncherSearchText = string.Empty;

        if (_browser == null) return;
        _requestExpandRightPanel("launcher web search");
        IsLauncherActive = false;
        await _browser.OpenNewTabUriAsync(targetUri);
        SyncFromBrowserTabs(activateNewest: true);
    }

    [RelayCommand]
    public async Task SetSearchEngineAsync(string? engineName)
    {
        if (string.IsNullOrWhiteSpace(engineName)
            || !Enum.TryParse<BrowserSearchEngine>(engineName, ignoreCase: true, out var engine))
            return;

        var config = _getConfig();
        if (config == null) return;
        if (config.EmbeddedBrowser.SearchEngine == engine) return;

        config.EmbeddedBrowser.SearchEngine = engine;
        NotifySearchEngineChanged();
        await _saveConfigAsync();
    }

    public void NotifyConfigChanged()
    {
        NotifySearchEngineChanged();
    }

    private void NotifySearchEngineChanged()
    {
        OnPropertyChanged(nameof(CurrentSearchEngine));
        OnPropertyChanged(nameof(CurrentSearchEngineLabel));
        OnPropertyChanged(nameof(IsBaiduSelected));
        OnPropertyChanged(nameof(IsBingSelected));
        OnPropertyChanged(nameof(IsGoogleSelected));
    }

    [RelayCommand]
    public void OpenFilesTab()
    {
        LauncherNotice = null;
        _requestExpandRightPanel("open files tab");
        var tab = EnsureSingletonTab(
            FilesTabId,
            RightPaneTabKind.Files,
            ResolveFilesTabTitle(),
            "AthenaIconFolder",
            ResolveFilesTabTitle());
        SelectTab(tab);
    }

    [RelayCommand]
    public async Task OpenReviewTabAsync()
    {
        LauncherNotice = null;
        if (_workbench == null || !_workbench.HasGitRepository)
        {
            LauncherNotice = L("RightPane.Launcher.ReviewUnavailable", "No Git repo");
            return;
        }

        _requestExpandRightPanel("open review tab");
        var tab = EnsureSingletonTab(
            ReviewTabId,
            RightPaneTabKind.Review,
            L("RightPane.Launcher.Review", "Review"),
            "AthenaIconBranch",
            L("Git.Review.Title", "Review"));
        UpdateReviewTabBadge(tab);
        _workbench.IsReviewVisible = true;
        SelectTab(tab);
        await _workbench.RefreshRepositoryStateAsync();
    }

    [RelayCommand]
    public async Task OpenTerminalTabAsync()
    {
        LauncherNotice = null;
        _requestExpandRightPanel("open terminal tab");
        var tab = EnsureSingletonTab(
            TerminalTabId,
            RightPaneTabKind.Terminal,
            L("RightPane.Launcher.Terminal", "Terminal"),
            "AthenaIconTerminal",
            L("Terminal.Header", "Terminal"));
        SelectTab(tab);
        await _terminal.EnsureTerminalAsync();
    }

    [RelayCommand]
    public void OpenLogsTab()
    {
        LauncherNotice = null;
        _requestExpandRightPanel("open logs tab");
        var tab = EnsureSingletonTab(
            LogsTabId,
            RightPaneTabKind.Logs,
            L("RightPane.Launcher.Logs", "System Logs"),
            "AthenaIconLogs",
            L("Logs.Header", "System Logs"));
        UpdateLogsTabBadge(tab);
        SelectTab(tab);
    }

    [RelayCommand]
    public void OpenSideChatTab()
    {
        LauncherNotice = null;
        _requestExpandRightPanel("open side chat tab");
        var tab = EnsureSingletonTab(
            SideChatTabId,
            RightPaneTabKind.SideChat,
            L("RightPane.Launcher.SideQuestion", "Side Question"),
            "AthenaIconConversationAdd",
            L("RightPane.SideChat.Header", "Side Question"));
        UpdateSideChatTabBadge(tab);
        SelectTab(tab);
        _sideChat.RequestInputFocus();
    }

    /// <summary>
    /// 手动把一条运行中或近期执行过的终端命令挂载到右侧工作栏作为只读终端监视器：
    /// - 已挂载同一 RunId 时直接聚焦该标签（幂等不重复）；
    /// - 标签名取命令/脚本名，同名并发任务自动追加 #2/#3 区分；
    /// - 若右侧栏收起（工坊或漫游模式均适用）自动展开。
    /// </summary>
    public TerminalMonitorViewModel? OpenTerminalMonitor(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || _liveTaskStreams == null)
            return null;

        var id = TerminalMonitorTabId(runId);
        var existing = Tabs.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (existing?.TerminalMonitor != null)
        {
            _requestExpandRightPanel("focus terminal monitor");
            SelectTab(existing);
            return existing.TerminalMonitor;
        }

        var snap = _liveTaskStreams.GetRun(runId);
        if (snap == null)
            return null;

        EnforceMonitorTabLimit();

        var monitorVm = new TerminalMonitorViewModel(runId, _liveTaskStreams, _localization);
        var tabTitle = DisambiguateMonitorTabTitle(snap.DisplayTitle);
        var tabItem = new RightPaneTabItemViewModel(
            this,
            id,
            RightPaneTabKind.TerminalMonitor,
            tabTitle,
            "AthenaIconTerminal",
            $"{tabTitle} · {monitorVm.StatusText}\n{snap.Command}",
            terminalMonitor: monitorVm);

        LauncherNotice = null;
        _requestExpandRightPanel("open terminal monitor");
        Tabs.Add(tabItem);
        SelectTab(tabItem);
        return monitorVm;
    }

    private void EnforceMonitorTabLimit()
    {
        var monitors = Tabs.Where(t => t.Kind == RightPaneTabKind.TerminalMonitor).ToList();
        if (monitors.Count < MaxMonitorTabsPerConversation)
            return;

        var victim = monitors.FirstOrDefault(t => t.TerminalMonitor is { IsRunning: false })
                     ?? monitors[0];
        var victimIndex = Tabs.IndexOf(victim);
        var victimVm = victim.TerminalMonitor;
        RemoveUnifiedTabIfPresent(victim, victimIndex);
        victimVm?.Dispose();
    }

    private string DisambiguateMonitorTabTitle(string baseTitle)
    {
        var clean = string.IsNullOrWhiteSpace(baseTitle) ? "terminal" : baseTitle.Trim();
        var existingTitles = new HashSet<string>(
            Tabs.Where(t => t.Kind == RightPaneTabKind.TerminalMonitor).Select(t => t.Title),
            StringComparer.OrdinalIgnoreCase);
        if (!existingTitles.Contains(clean))
            return clean;

        for (var n = 2; n < 100; n++)
        {
            var candidate = $"{clean} #{n}";
            if (!existingTitles.Contains(candidate))
                return candidate;
        }
        return clean;
    }

    public bool IsRunPinnedInMonitor(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return false;
        var id = TerminalMonitorTabId(runId);
        return Tabs.Any(t => string.Equals(t.Id, id, StringComparison.Ordinal));
    }

    [RelayCommand]
    public void ToggleShowAllArtifacts()
    {
        ShowAllArtifacts = !ShowAllArtifacts;
    }

    internal async Task OpenArtifactAsync(SessionArtifactViewModel? artifact)
    {
        if (artifact == null || _workbench == null) return;
        if (!File.Exists(artifact.FullPath))
        {
            LauncherNotice = $"{artifact.DisplayName} · {L("RightPane.Artifact.Missing", "File removed")}";
            RefreshArtifacts();
            return;
        }

        LauncherNotice = null;
        _requestExpandRightPanel("open artifact preview");
        await _workbench.OpenFileByPathAsync(artifact.FullPath, preferMarkdownPreview: artifact.Item.PreferMarkdownPreview);
    }

    public void SelectTab(RightPaneTabItemViewModel? tab)
    {
        if (tab == null || !Tabs.Contains(tab)) return;
        LauncherNotice = null;
        IsLauncherActive = false;
        ActiveTab = tab;

        if (tab.Kind == RightPaneTabKind.Browser && tab.BrowserTab != null && _browser != null)
        {
            _browser.IsOpen = true;
            _browser.SelectTab(tab.BrowserTab);
        }
        else if (tab.Kind == RightPaneTabKind.FileEditor && tab.EditorTab != null && _workbench != null)
        {
            _workbench.SelectedEditorTab = tab.EditorTab;
            _workbench.IsEditorVisible = true;
        }
        else if (tab.Kind == RightPaneTabKind.Review && _workbench != null)
        {
            _workbench.IsReviewVisible = true;
        }
        else if (tab.Kind == RightPaneTabKind.Terminal)
        {
            _ = _terminal.EnsureTerminalAsync();
        }
        else if (tab.Kind == RightPaneTabKind.SideChat)
        {
            _sideChat.RequestInputFocus();
        }
    }

    public bool MoveTab(string tabId, int targetIndex)
    {
        var currentIndex = -1;
        for (var i = 0; i < Tabs.Count; i++)
        {
            if (Tabs[i].Id == tabId) { currentIndex = i; break; }
        }
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= Tabs.Count || currentIndex == targetIndex)
            return false;

        var moved = Tabs[currentIndex];
        Tabs.Move(currentIndex, targetIndex);
        UpdateTabContextMenuFlags();

        if (moved.Kind == RightPaneTabKind.Browser && moved.BrowserTab != null && _browser != null)
        {
            var browserTargetIndex = 0;
            for (var i = 0; i < targetIndex; i++)
            {
                if (Tabs[i].Kind == RightPaneTabKind.Browser) browserTargetIndex++;
            }
            _browser.MoveTab(moved.BrowserTab.Id, browserTargetIndex);
        }

        NotifyPersistentStateChanged();
        return true;
    }

    public async Task CloseTabAsync(RightPaneTabItemViewModel? tab)
    {
        if (tab == null) return;
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;

        if (tab.Kind == RightPaneTabKind.FileEditor && tab.EditorTab != null && _workbench != null)
        {
            await _workbench.CloseEditorTabCommand.ExecuteAsync(tab.EditorTab);
            // 若用户取消关闭未保存文件，tab 仍在 EditorTabs 中，不移除。
            if (_workbench.EditorTabs.Contains(tab.EditorTab))
                return;
            RemoveUnifiedTabIfPresent(tab, index);
            return;
        }

        if (tab.Kind == RightPaneTabKind.Browser && tab.BrowserTab != null && _browser != null)
        {
            var browserId = tab.BrowserTab.Id;
            RemoveUnifiedTabIfPresent(tab, index);
            await _browser.CloseTabByIdAsync(browserId);
            return;
        }

        if (tab.Kind == RightPaneTabKind.Review && _workbench != null)
        {
            _workbench.IsReviewVisible = false;
            _workbench.ClearReviewDiffCommand.Execute(null);
        }

        if (tab.Kind == RightPaneTabKind.SideChat)
        {
            _sideChat.OnTabClosed();
        }

        var monitorToDispose = tab.Kind == RightPaneTabKind.TerminalMonitor ? tab.TerminalMonitor : null;
        RemoveUnifiedTabIfPresent(tab, index);
        monitorToDispose?.Dispose();
    }

    public async Task CloseOtherTabsAsync(RightPaneTabItemViewModel? keep)
    {
        if (keep == null) return;
        var others = Tabs.Where(t => !ReferenceEquals(t, keep)).ToList();
        foreach (var tab in others)
            await CloseTabAsync(tab);
        if (Tabs.Contains(keep))
            SelectTab(keep);
    }

    public async Task CloseTabsToRightAsync(RightPaneTabItemViewModel? anchor)
    {
        if (anchor == null) return;
        var index = Tabs.IndexOf(anchor);
        if (index < 0 || index >= Tabs.Count - 1) return;
        var right = Tabs.Skip(index + 1).ToList();
        foreach (var tab in right)
            await CloseTabAsync(tab);
    }

    public async Task CloseAllTabsAsync()
    {
        var all = Tabs.ToList();
        foreach (var tab in all)
            await CloseTabAsync(tab);
    }

    internal Task CopyEditorTabPathAsync(WorkspaceEditorTabViewModel? tab) =>
        _workbench?.CopyTabPathAsync(tab) ?? Task.CompletedTask;

    internal void RevealEditorTabInFolder(WorkspaceEditorTabViewModel? tab) =>
        _workbench?.RevealTabInFolder(tab);

    internal void SaveEditorTab(WorkspaceEditorTabViewModel? tab)
    {
        if (tab != null && _workbench != null)
            _workbench.SaveFileCommand.Execute(tab);
    }

    public void AttachConversation(MainConversationViewModel? conversation)
    {
        if (ReferenceEquals(_observedConversation, conversation))
        {
            _sideChat.AttachConversation(conversation);
            RefreshArtifacts();
            return;
        }

        if (_observedConversation != null)
        {
            _observedConversation.Messages.CollectionChanged -= OnConversationMessagesChanged;
            _observedConversation.PropertyChanged -= OnConversationPropertyChanged;
            _observedConversation.TerminalMonitorRequested -= OnConversationTerminalMonitorRequested;
        }

        _observedConversation = conversation;
        ShowAllArtifacts = false;

        if (_observedConversation != null)
        {
            _observedConversation.Messages.CollectionChanged += OnConversationMessagesChanged;
            _observedConversation.PropertyChanged += OnConversationPropertyChanged;
            _observedConversation.TerminalMonitorRequested += OnConversationTerminalMonitorRequested;
        }

        _sideChat.AttachConversation(conversation);
        RefreshArtifacts();
    }

    public void RefreshArtifacts()
    {
        if (_disposed) return;
        var conversation = _observedConversation ?? _getActiveConversation();
        var workspaceRoot = _workbench?.HasWorkspace == true
            ? _workbench.WorkspaceRootDirectory
            : null;
        var extracted = SessionArtifactExtractor.Extract(
            conversation?.Messages,
            workspaceRoot,
            _getKnowledgeBaseDirectory());

        _allArtifacts.Clear();
        _allArtifacts.AddRange(extracted);
        TotalArtifactCount = _allArtifacts.Count;
        OnPropertyChanged(nameof(HasArtifacts));
        OnPropertyChanged(nameof(CanToggleAllArtifacts));
        OnPropertyChanged(nameof(ArtifactsToggleLabel));
        RebuildVisibleArtifacts();
    }

    public void NotifyLogsErrorCountChanged(int errorCount)
    {
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(HasErrors));
        var logsTab = Tabs.FirstOrDefault(t => t.Id == LogsTabId);
        if (logsTab != null) UpdateLogsTabBadge(logsTab);
    }

    private void RebuildVisibleArtifacts()
    {
        VisibleArtifacts.Clear();
        var limit = ShowAllArtifacts ? _allArtifacts.Count : Math.Min(DefaultVisibleArtifactsLimit, _allArtifacts.Count);
        for (var i = 0; i < limit; i++)
        {
            var item = _allArtifacts[i];
            VisibleArtifacts.Add(new SessionArtifactViewModel(this, item, FormatArtifactSource(item.Source)));
        }
    }

    private string FormatArtifactSource(SessionArtifactSource source) => source switch
    {
        SessionArtifactSource.GeneratedImage => L("RightPane.Artifact.GeneratedImage", "Generated"),
        SessionArtifactSource.ToolOutput => L("RightPane.Artifact.ToolOutput", "Created"),
        _ => L("RightPane.Artifact.Attachment", "Attachment")
    };

    private void OnConversationTerminalMonitorRequested(object? sender, string runId)
    {
        if (_disposed) return;
        OpenTerminalMonitor(runId);
    }

    private void OnConversationMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _sideChat.NotifyMainConversationChanged();
            RefreshArtifacts();
        }, DispatcherPriority.Background);
    }

    private void OnConversationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainConversationViewModel.IsSending)
            && _observedConversation?.IsSending == false)
        {
            _sideChat.NotifyMainConversationChanged();
            RefreshArtifacts();
        }
    }

    private void EnsureInitialDefaultState()
    {
        if (_workbench?.HasWorkspace == true)
        {
            var filesTab = EnsureSingletonTab(
                FilesTabId,
                RightPaneTabKind.Files,
                ResolveFilesTabTitle(),
                "AthenaIconFolder",
                ResolveFilesTabTitle());
            if (ActiveTab == null)
            {
                ActiveTab = filesTab;
                IsLauncherActive = false;
            }
        }
        else if (Tabs.Count == 0)
        {
            IsLauncherActive = true;
        }
    }

    private RightPaneTabItemViewModel EnsureSingletonTab(
        string id,
        RightPaneTabKind kind,
        string title,
        string iconKey,
        string toolTip)
    {
        var existing = Tabs.FirstOrDefault(t => t.Id == id);
        if (existing != null)
        {
            existing.Title = title;
            existing.ToolTipText = toolTip;
            return existing;
        }

        var created = new RightPaneTabItemViewModel(this, id, kind, title, iconKey, toolTip);
        Tabs.Add(created);
        return created;
    }

    private void RemoveUnifiedTabIfPresent(RightPaneTabItemViewModel tab, int previousIndex)
    {
        if (!Tabs.Remove(tab)) return;
        var wasActive = ReferenceEquals(ActiveTab, tab);
        tab.Dispose();

        // 启动页处于打开态时，关闭任意非激活标签都不应把用户切离启动页。
        if (IsLauncherActive)
        {
            if (wasActive)
                ActiveTab = null;
            return;
        }

        if (!wasActive) return;

        if (Tabs.Count == 0)
        {
            ActiveTab = null;
            IsLauncherActive = true;
            RefreshArtifacts();
        }
        else
        {
            var nextIndex = Math.Clamp(previousIndex, 0, Tabs.Count - 1);
            SelectTab(Tabs[nextIndex]);
        }
    }

    private void OnUnifiedTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateTabContextMenuFlags();
        NotifyPersistentStateChanged();
    }

    /// <summary>
    /// 将当前右侧工作栏的标签顺序、激活标签与启动页状态打包为可持久化快照（不含纯内存瞬态监视器标签）。
    /// </summary>
    public SessionUiStateSnapshot CaptureSessionState(string conversationId)
    {
        var snapshot = new SessionUiStateSnapshot
        {
            ConversationId = conversationId,
            IsLauncherActive = IsLauncherActive,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        var browserOrdinal = 0;
        foreach (var tab in Tabs)
        {
            SessionRightPaneTabState? item = tab.Kind switch
            {
                RightPaneTabKind.Files => new SessionRightPaneTabState { Kind = "Files", Id = FilesTabId },
                RightPaneTabKind.Review => new SessionRightPaneTabState { Kind = "Review", Id = ReviewTabId },
                RightPaneTabKind.Terminal => new SessionRightPaneTabState { Kind = "Terminal", Id = TerminalTabId },
                RightPaneTabKind.Logs => new SessionRightPaneTabState { Kind = "Logs", Id = LogsTabId },
                RightPaneTabKind.SideChat => new SessionRightPaneTabState { Kind = "SideChat", Id = SideChatTabId },
                RightPaneTabKind.FileEditor when tab.EditorTab != null => new SessionRightPaneTabState
                {
                    Kind = "FileEditor",
                    Id = tab.Id,
                    FilePath = tab.EditorTab.FullPath,
                    EditorMode = tab.EditorTab.Mode.ToString()
                },
                RightPaneTabKind.Browser when tab.BrowserTab != null => CaptureBrowserTabState(tab, ref browserOrdinal),
                _ => null
            };
            if (item == null) continue;
            snapshot.Tabs.Add(item);
            if (!IsLauncherActive && ReferenceEquals(tab, ActiveTab))
                snapshot.ActiveTabId = item.Id;
        }

        if (!IsLauncherActive && snapshot.ActiveTabId == null && ActiveTab != null)
            snapshot.ActiveTabId = ActiveTab.Id;

        return snapshot;
    }

    private static SessionRightPaneTabState? CaptureBrowserTabState(RightPaneTabItemViewModel tab, ref int ordinal)
    {
        var bt = tab.BrowserTab;
        if (bt == null) return null;
        var hasUrl = EmbeddedBrowser.IsPageUri(bt.Address);
        var url = hasUrl ? bt.Address.AbsoluteUri : null;
        var id = $"browser-slot:{ordinal++}";
        return new SessionRightPaneTabState
        {
            Kind = "Browser",
            Id = id,
            BrowserUrl = url,
            BrowserTitle = bt.Label,
            BrowserIsMuted = bt.IsMuted
        };
    }

    /// <summary>
    /// 在切走旧会话前先暂存其工作栏与编辑器内存状态（保持后台网页、终端与未保存编辑器缓冲区存活）。
    /// </summary>
    public void StashActiveSessionState(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var key = conversationId.Trim();
        _warmSnapshotsByConversation[key] = CaptureSessionState(key);

        var activeMonitors = Tabs
            .Where(t => t.Kind == RightPaneTabKind.TerminalMonitor && t.TerminalMonitor != null)
            .Select(t => new SavedMonitorEntry(t.Title, t.TerminalMonitor!))
            .ToList();
        var activeMonitorRunId = !IsLauncherActive && ActiveTab?.Kind == RightPaneTabKind.TerminalMonitor
            ? ActiveTab.TerminalMonitor?.RunId
            : null;
        if (activeMonitors.Count > 0)
            _inMemoryMonitorsByConversation[key] = new SavedConversationMonitors(activeMonitors, activeMonitorRunId);
        else
            _inMemoryMonitorsByConversation.Remove(key);

        _workbench?.StashConversationEditorTabs(key);
    }

    /// <summary>
    /// 切换右侧工作栏到目标会话存档（热切复原活标签，冷启动按持久化存档恢复，不自动展开/干扰布局）。
    /// </summary>
    public async Task SwitchConversationSessionAsync(
        string? previousConversationId,
        MainConversationViewModel? nextConversation,
        SessionUiStateSnapshot? persistedSnapshot,
        bool hasWorkspace)
    {
        var nextId = nextConversation?.ConversationId;
        if (!string.IsNullOrWhiteSpace(previousConversationId)
            && !string.Equals(previousConversationId, nextId, StringComparison.Ordinal))
        {
            StashActiveSessionState(previousConversationId);
        }

        var version = ++_sessionSwitchVersion;
        _activeSessionConversationId = nextId;
        var effectiveSnapshot = (!string.IsNullOrWhiteSpace(nextId)
                                 && _warmSnapshotsByConversation.TryGetValue(nextId, out var warm))
            ? warm
            : persistedSnapshot;

        _isSwitchingConversationSession = true;
        _syncing = true;
        try
        {
            ClearCurrentTabWrappers();
            _browser?.SetActiveConversation(nextId);
            AttachConversation(nextConversation);

            var persistedFileTabs = effectiveSnapshot?.Tabs
                .Where(t => string.Equals(t.Kind, "FileEditor", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string? selectedFilePath = null;
            if (effectiveSnapshot?.ActiveTabId != null && persistedFileTabs != null)
            {
                selectedFilePath = persistedFileTabs
                    .FirstOrDefault(t => string.Equals(t.Id, effectiveSnapshot.ActiveTabId, StringComparison.Ordinal))
                    ?.FilePath;
            }

            if (_workbench != null)
            {
                await _workbench.RestoreConversationEditorTabsAsync(nextId, persistedFileTabs, selectedFilePath);
                if (version != _sessionSwitchVersion || _disposed) return;
            }

            RebuildTabsForSession(nextId, effectiveSnapshot, hasWorkspace);
        }
        finally
        {
            if (version == _sessionSwitchVersion)
            {
                _syncing = false;
                _isSwitchingConversationSession = false;
                UpdateTabContextMenuFlags();
                NotifyContentVisibilityChanged();
            }
        }
    }

    public void DiscardConversationState(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var key = conversationId.Trim();
        _warmSnapshotsByConversation.Remove(key);
        if (_inMemoryMonitorsByConversation.Remove(key, out var savedMonitors))
        {
            foreach (var entry in savedMonitors.Entries)
                entry.Monitor.Dispose();
        }
        _workbench?.DiscardConversationEditorTabs(key);
    }

    private void ClearCurrentTabWrappers()
    {
        var oldTabs = Tabs.ToList();
        Tabs.Clear();
        ActiveTab = null;
        foreach (var tab in oldTabs)
            tab.Dispose();
    }

    private void RebuildTabsForSession(string? conversationId, SessionUiStateSnapshot? snapshot, bool hasWorkspace)
    {
        var liveBrowserTabs = _browser?.Tabs.ToList() ?? [];
        var liveEditorTabs = _workbench?.EditorTabs.ToList() ?? [];
        var usedBrowserIds = new HashSet<string>(StringComparer.Ordinal);
        var usedEditorPaths = new HashSet<string>(StringComparer.Ordinal);
        RightPaneTabItemViewModel? matchedActive = null;

        if (snapshot != null)
        {
            var isColdBrowserRestore = liveBrowserTabs.Count == 0 && !string.IsNullOrWhiteSpace(conversationId);
            foreach (var item in snapshot.Tabs)
            {
                RightPaneTabItemViewModel? created = null;
                switch (item.Kind)
                {
                    case "Files":
                        if (hasWorkspace)
                            created = EnsureSingletonTab(FilesTabId, RightPaneTabKind.Files, ResolveFilesTabTitle(), "AthenaIconFolder", ResolveFilesTabTitle());
                        break;
                    case "Review":
                        if (hasWorkspace)
                        {
                            created = EnsureSingletonTab(ReviewTabId, RightPaneTabKind.Review, L("RightPane.Launcher.Review", "Review"), "AthenaIconBranch", L("Git.Review.Title", "Review"));
                            UpdateReviewTabBadge(created);
                        }
                        break;
                    case "Terminal":
                        created = EnsureSingletonTab(TerminalTabId, RightPaneTabKind.Terminal, L("RightPane.Launcher.Terminal", "Terminal"), "AthenaIconTerminal", L("Terminal.Header", "Terminal"));
                        break;
                    case "Logs":
                        created = EnsureSingletonTab(LogsTabId, RightPaneTabKind.Logs, L("RightPane.Launcher.Logs", "System Logs"), "AthenaIconLogs", L("Logs.Header", "System Logs"));
                        UpdateLogsTabBadge(created);
                        break;
                    case "SideChat":
                        created = EnsureSingletonTab(SideChatTabId, RightPaneTabKind.SideChat, L("RightPane.Launcher.SideQuestion", "Side Question"), "AthenaIconConversationAdd", L("RightPane.SideChat.Header", "Side Question"));
                        UpdateSideChatTabBadge(created);
                        break;
                    case "FileEditor":
                        if (!string.IsNullOrWhiteSpace(item.FilePath))
                        {
                            var editorTab = liveEditorTabs.FirstOrDefault(e =>
                                !usedEditorPaths.Contains(e.FullPath)
                                && string.Equals(e.FullPath, item.FilePath, StringComparison.Ordinal));
                            if (editorTab != null)
                            {
                                usedEditorPaths.Add(editorTab.FullPath);
                                created = new RightPaneTabItemViewModel(
                                    this,
                                    EditorTabId(editorTab.FullPath),
                                    RightPaneTabKind.FileEditor,
                                    editorTab.FileName,
                                    WorkspaceFileIcons.ForFileName(editorTab.FileName),
                                    editorTab.RelativePath.Length > 0 ? editorTab.RelativePath : editorTab.FullPath,
                                    editorTab: editorTab);
                                Tabs.Add(created);
                            }
                        }
                        break;
                    case "Browser":
                        if (_browser != null)
                        {
                            BrowserTabItemViewModel? matchedBrowser = null;
                            if (!isColdBrowserRestore)
                            {
                                matchedBrowser = liveBrowserTabs.FirstOrDefault(b =>
                                    !usedBrowserIds.Contains(b.Id)
                                    && !string.IsNullOrWhiteSpace(item.BrowserUrl)
                                    && string.Equals(b.Address.AbsoluteUri, item.BrowserUrl, StringComparison.Ordinal));
                                matchedBrowser ??= liveBrowserTabs.FirstOrDefault(b => !usedBrowserIds.Contains(b.Id));
                            }
                            else if (!string.IsNullOrWhiteSpace(item.BrowserUrl)
                                     && Uri.TryCreate(item.BrowserUrl, UriKind.Absolute, out var restoredUri)
                                     && EmbeddedBrowser.IsPageUri(restoredUri))
                            {
                                var isTargetActive = !snapshot.IsLauncherActive
                                    && string.Equals(snapshot.ActiveTabId, item.Id, StringComparison.Ordinal);
                                var page = _browser.RestorePlaceholderTab(restoredUri, item.BrowserTitle, item.BrowserIsMuted, conversationId!, activate: isTargetActive);
                                matchedBrowser = _browser.Tabs.FirstOrDefault(b => b.Id == page.Id);
                            }

                            if (matchedBrowser != null && usedBrowserIds.Add(matchedBrowser.Id))
                            {
                                created = new RightPaneTabItemViewModel(
                                    this,
                                    BrowserTabId(matchedBrowser.Id),
                                    RightPaneTabKind.Browser,
                                    matchedBrowser.Label,
                                    matchedBrowser.TabIconKey,
                                    matchedBrowser.ToolTipText,
                                    browserTab: matchedBrowser);
                                Tabs.Add(created);
                            }
                        }
                        break;
                }

                if (created != null
                    && !snapshot.IsLauncherActive
                    && string.Equals(snapshot.ActiveTabId, item.Id, StringComparison.Ordinal))
                {
                    matchedActive = created;
                }
            }
        }

        // 附加后台运行中新产生的活网页标签或未列入存档的编辑标签
        if (_browser != null)
        {
            foreach (var bt in _browser.Tabs)
            {
                if (!usedBrowserIds.Add(bt.Id)) continue;
                Tabs.Add(new RightPaneTabItemViewModel(
                    this,
                    BrowserTabId(bt.Id),
                    RightPaneTabKind.Browser,
                    bt.Label,
                    bt.TabIconKey,
                    bt.ToolTipText,
                    browserTab: bt));
            }
        }

        foreach (var editorTab in liveEditorTabs)
        {
            if (!usedEditorPaths.Add(editorTab.FullPath)) continue;
            Tabs.Add(new RightPaneTabItemViewModel(
                this,
                EditorTabId(editorTab.FullPath),
                RightPaneTabKind.FileEditor,
                editorTab.FileName,
                WorkspaceFileIcons.ForFileName(editorTab.FileName),
                editorTab.RelativePath.Length > 0 ? editorTab.RelativePath : editorTab.FullPath,
                editorTab: editorTab));
        }

        // 恢复该会话纯内存态的只读终端监视器标签（切换会话期间后台流保持实时更新，重启后不复活失效监视器）
        if (!string.IsNullOrWhiteSpace(conversationId)
            && _inMemoryMonitorsByConversation.Remove(conversationId, out var restoredMonitors))
        {
            foreach (var entry in restoredMonitors.Entries)
            {
                var tabId = TerminalMonitorTabId(entry.Monitor.RunId);
                var tab = new RightPaneTabItemViewModel(
                    this,
                    tabId,
                    RightPaneTabKind.TerminalMonitor,
                    entry.Title,
                    "AthenaIconTerminal",
                    $"{entry.Title} · {entry.Monitor.StatusText}\n{entry.Monitor.Command}",
                    terminalMonitor: entry.Monitor);
                Tabs.Add(tab);
                if (string.Equals(entry.Monitor.RunId, restoredMonitors.ActiveRunId, StringComparison.Ordinal))
                    matchedActive = tab;
            }
        }

        if (snapshot == null)
        {
            if (hasWorkspace && Tabs.Count == 0)
            {
                var filesTab = EnsureSingletonTab(FilesTabId, RightPaneTabKind.Files, ResolveFilesTabTitle(), "AthenaIconFolder", ResolveFilesTabTitle());
                ActiveTab = filesTab;
                IsLauncherActive = false;
            }
            else if (Tabs.Count > 0)
            {
                ActiveTab = Tabs[0];
                IsLauncherActive = false;
            }
            else
            {
                ActiveTab = null;
                IsLauncherActive = true;
            }
            return;
        }

        if (snapshot.IsLauncherActive)
        {
            ActiveTab = matchedActive;
            IsLauncherActive = true;
            RefreshArtifacts();
            return;
        }

        var targetActive = matchedActive ?? Tabs.FirstOrDefault();
        if (targetActive == null)
        {
            ActiveTab = null;
            IsLauncherActive = true;
            RefreshArtifacts();
            return;
        }

        IsLauncherActive = false;
        ActiveTab = targetActive;
        SyncActiveTabSurfaceOnRestore(targetActive);
    }

    private void SyncActiveTabSurfaceOnRestore(RightPaneTabItemViewModel tab)
    {
        if (tab.Kind == RightPaneTabKind.Browser && tab.BrowserTab != null && _browser != null)
        {
            _browser.IsOpen = true;
            _browser.SelectTab(tab.BrowserTab);
        }
        else if (tab.Kind == RightPaneTabKind.FileEditor && tab.EditorTab != null && _workbench != null)
        {
            _workbench.SelectedEditorTab = tab.EditorTab;
            _workbench.IsEditorVisible = true;
        }
        else if (tab.Kind == RightPaneTabKind.Review && _workbench != null)
        {
            _workbench.IsReviewVisible = true;
        }
        else if (tab.Kind == RightPaneTabKind.Terminal)
        {
            _ = _terminal.EnsureTerminalAsync();
        }
    }

    private void UpdateTabContextMenuFlags()
    {
        for (var i = 0; i < Tabs.Count; i++)
        {
            Tabs[i].CanCloseOthers = Tabs.Count > 1;
            Tabs[i].CanCloseToRight = i < Tabs.Count - 1;
        }
    }

    private void OnBrowserTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncFromBrowserTabs(activateNewest: e.Action == NotifyCollectionChangedAction.Add && _browser?.IsOpen == true);
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EmbeddedBrowserViewModel.ActivePage) && !_syncing)
        {
            if (_browser?.ActivePage is { } activePage)
            {
                var tab = Tabs.FirstOrDefault(t => t.Kind == RightPaneTabKind.Browser && t.BrowserTab?.Id == activePage.Id);
                if (tab != null && !IsLauncherActive && ActiveTab?.Kind == RightPaneTabKind.Browser)
                    ActiveTab = tab;
            }
        }
        else if (e.PropertyName == nameof(EmbeddedBrowserViewModel.IsOpen)
                 && !_syncing
                 && _browser?.IsOpen == false
                 && ActiveTab?.Kind == RightPaneTabKind.Browser)
        {
            var fallback = Tabs.FirstOrDefault(t => t.Kind != RightPaneTabKind.Browser);
            if (fallback != null)
            {
                SelectTab(fallback);
            }
            else
            {
                ActiveTab = null;
                IsLauncherActive = true;
                RefreshArtifacts();
            }
        }
    }

    private void OnBrowserRevealRequested(object? sender, EventArgs e)
    {
        _requestExpandRightPanel("browser reveal");
        SyncFromBrowserTabs(activateNewest: true);
        if (_browser?.ActivePage is { } activePage)
        {
            var tab = Tabs.FirstOrDefault(t => t.Kind == RightPaneTabKind.Browser && t.BrowserTab?.Id == activePage.Id);
            if (tab != null)
            {
                IsLauncherActive = false;
                ActiveTab = tab;
            }
        }
    }

    private void SyncFromBrowserTabs(bool activateNewest)
    {
        if (_browser == null || _syncing) return;
        _syncing = true;
        try
        {
            var liveIds = new HashSet<string>(_browser.Tabs.Select(t => BrowserTabId(t.Id)), StringComparer.Ordinal);
            for (var i = Tabs.Count - 1; i >= 0; i--)
            {
                if (Tabs[i].Kind == RightPaneTabKind.Browser && !liveIds.Contains(Tabs[i].Id))
                    RemoveUnifiedTabIfPresent(Tabs[i], i);
            }

            RightPaneTabItemViewModel? newlyAdded = null;
            foreach (var browserTab in _browser.Tabs)
            {
                var id = BrowserTabId(browserTab.Id);
                if (Tabs.Any(t => t.Id == id)) continue;
                var item = new RightPaneTabItemViewModel(
                    this,
                    id,
                    RightPaneTabKind.Browser,
                    browserTab.Label,
                    browserTab.TabIconKey,
                    browserTab.ToolTipText,
                    browserTab: browserTab);
                Tabs.Add(item);
                newlyAdded = item;
            }

            // 同步直接通过 EmbeddedBrowserViewModel.MoveTab 发生的顺序变化，保留非网页标签位置。
            var browserSlot = 0;
            var reordered = false;
            for (var b = 0; b < _browser.Tabs.Count; b++)
            {
                while (browserSlot < Tabs.Count && Tabs[browserSlot].Kind != RightPaneTabKind.Browser)
                    browserSlot++;
                if (browserSlot >= Tabs.Count) break;

                var expectedId = BrowserTabId(_browser.Tabs[b].Id);
                if (Tabs[browserSlot].Id != expectedId)
                {
                    var existingIndex = -1;
                    for (var j = browserSlot + 1; j < Tabs.Count; j++)
                    {
                        if (Tabs[j].Id == expectedId) { existingIndex = j; break; }
                    }
                    if (existingIndex >= 0)
                    {
                        Tabs.Move(existingIndex, browserSlot);
                        reordered = true;
                    }
                }
                browserSlot++;
            }
            if (reordered)
                UpdateTabContextMenuFlags();

            if (activateNewest && newlyAdded != null)
            {
                IsLauncherActive = false;
                ActiveTab = newlyAdded;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnWorkbenchEditorTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncFromEditorTabs(activateSelected: false);
    }

    private void OnWorkbenchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceWorkbenchViewModel.HasWorkspace)
            or nameof(WorkspaceWorkbenchViewModel.WorkspaceName))
        {
            OnPropertyChanged(nameof(HasWorkspace));
            OnPropertyChanged(nameof(WorkspaceSubtitle));
            HandleWorkspaceChanged();
        }
        else if (e.PropertyName is nameof(WorkspaceWorkbenchViewModel.HasGitRepository)
                 or nameof(WorkspaceWorkbenchViewModel.GitChangeCount))
        {
            OnPropertyChanged(nameof(HasGitRepository));
            OnPropertyChanged(nameof(GitChangeCount));
            OnPropertyChanged(nameof(HasGitChanges));

            var reviewTab = Tabs.FirstOrDefault(t => t.Id == ReviewTabId);
            if (reviewTab != null)
            {
                if (_workbench?.HasGitRepository != true)
                    RemoveUnifiedTabIfPresent(reviewTab, Tabs.IndexOf(reviewTab));
                else
                    UpdateReviewTabBadge(reviewTab);
            }
        }
        else if (e.PropertyName == nameof(WorkspaceWorkbenchViewModel.SelectedEditorTab)
                 && !_syncing
                 && _workbench?.SelectedEditorTab is { } selected
                 && ActiveTab?.Kind == RightPaneTabKind.FileEditor)
        {
            var match = Tabs.FirstOrDefault(t => ReferenceEquals(t.EditorTab, selected));
            if (match != null) ActiveTab = match;
        }
    }

    private void HandleWorkspaceChanged()
    {
        if (_workbench == null || _isSwitchingConversationSession) return;
        if (_workbench.HasWorkspace)
        {
            var filesTab = Tabs.FirstOrDefault(t => t.Id == FilesTabId);
            if (filesTab != null)
            {
                filesTab.Title = ResolveFilesTabTitle();
                filesTab.ToolTipText = ResolveFilesTabTitle();
            }
            else if (Tabs.Count == 0)
            {
                filesTab = EnsureSingletonTab(
                    FilesTabId,
                    RightPaneTabKind.Files,
                    ResolveFilesTabTitle(),
                    "AthenaIconFolder",
                    ResolveFilesTabTitle());
                ActiveTab = filesTab;
                IsLauncherActive = false;
            }
        }
        else
        {
            // 切到全局对话（无工作区）：移除依赖工作区的 Files 与 Review 标签，保留网页/终端/日志与全局打开的文件。
            for (var i = Tabs.Count - 1; i >= 0; i--)
            {
                if (Tabs[i].Kind is RightPaneTabKind.Files or RightPaneTabKind.Review)
                    RemoveUnifiedTabIfPresent(Tabs[i], i);
            }
        }

        RefreshArtifacts();
    }

    private void OnWorkbenchRevealTargetRequested(object? sender, WorkbenchRevealTarget target)
    {
        _requestExpandRightPanel($"workbench reveal: {target}");
        switch (target)
        {
            case WorkbenchRevealTarget.Review:
                var reviewTab = EnsureSingletonTab(
                    ReviewTabId,
                    RightPaneTabKind.Review,
                    L("RightPane.Launcher.Review", "Review"),
                    "AthenaIconBranch",
                    L("Git.Review.Title", "Review"));
                UpdateReviewTabBadge(reviewTab);
                SelectTab(reviewTab);
                break;

            case WorkbenchRevealTarget.Files:
                OpenFilesTab();
                break;

            case WorkbenchRevealTarget.FileEditor:
                SyncFromEditorTabs(activateSelected: true);
                break;
        }
    }

    private void SyncFromEditorTabs(bool activateSelected)
    {
        if (_workbench == null) return;
        if (_syncing)
        {
            _pendingEditorSync = true;
            _pendingEditorSyncActivate |= activateSelected;
            return;
        }

        do
        {
            _pendingEditorSync = false;
            var shouldActivate = activateSelected || _pendingEditorSyncActivate;
            _pendingEditorSyncActivate = false;
            RightPaneTabItemViewModel? tabToActivate = null;

            _syncing = true;
            try
            {
                var liveTabs = new HashSet<WorkspaceEditorTabViewModel>(_workbench.EditorTabs);
                for (var i = Tabs.Count - 1; i >= 0; i--)
                {
                    if (Tabs[i].Kind == RightPaneTabKind.FileEditor
                        && (Tabs[i].EditorTab == null || !liveTabs.Contains(Tabs[i].EditorTab!)))
                    {
                        RemoveUnifiedTabIfPresent(Tabs[i], i);
                    }
                }

                foreach (var editorTab in _workbench.EditorTabs)
                {
                    if (Tabs.Any(t => ReferenceEquals(t.EditorTab, editorTab))) continue;
                    var item = new RightPaneTabItemViewModel(
                        this,
                        EditorTabId(editorTab.FullPath),
                        RightPaneTabKind.FileEditor,
                        editorTab.FileName,
                        WorkspaceFileIcons.ForFileName(editorTab.FileName),
                        editorTab.RelativePath.Length > 0 ? editorTab.RelativePath : editorTab.FullPath,
                        editorTab: editorTab);
                    Tabs.Add(item);
                }

                if (shouldActivate && _workbench.SelectedEditorTab is { } selected)
                    tabToActivate = Tabs.FirstOrDefault(t => ReferenceEquals(t.EditorTab, selected));
            }
            finally
            {
                _syncing = false;
            }

            if (tabToActivate != null && Tabs.Contains(tabToActivate))
            {
                IsLauncherActive = false;
                ActiveTab = tabToActivate;
            }

            activateSelected = false;
        }
        while (_pendingEditorSync);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            foreach (var tab in Tabs)
            {
                switch (tab.Kind)
                {
                    case RightPaneTabKind.Files:
                        tab.Title = ResolveFilesTabTitle();
                        tab.ToolTipText = ResolveFilesTabTitle();
                        break;
                    case RightPaneTabKind.Review:
                        tab.Title = L("RightPane.Launcher.Review", "Review");
                        tab.ToolTipText = L("Git.Review.Title", "Review");
                        break;
                    case RightPaneTabKind.Terminal:
                        tab.Title = L("RightPane.Launcher.Terminal", "Terminal");
                        tab.ToolTipText = L("Terminal.Header", "Terminal");
                        break;
                    case RightPaneTabKind.Logs:
                        tab.Title = L("RightPane.Launcher.Logs", "System Logs");
                        tab.ToolTipText = L("Logs.Header", "System Logs");
                        break;
                    case RightPaneTabKind.SideChat:
                        tab.Title = L("RightPane.Launcher.SideQuestion", "Side Question");
                        tab.ToolTipText = L("RightPane.SideChat.Header", "Side Question");
                        break;
                }
            }
            OnPropertyChanged(nameof(WorkspaceSubtitle));
            OnPropertyChanged(nameof(ArtifactsToggleLabel));
            NotifySearchEngineChanged();
            RebuildVisibleArtifacts();
        });
    }

    private void UpdateReviewTabBadge(RightPaneTabItemViewModel tab)
    {
        var count = _workbench?.GitChangeCount ?? 0;
        tab.BadgeText = count > 0 ? count.ToString() : string.Empty;
        tab.IsErrorBadge = false;
    }

    private void UpdateLogsTabBadge(RightPaneTabItemViewModel tab)
    {
        var errors = _getErrorCount();
        tab.BadgeText = errors > 0 ? errors.ToString() : string.Empty;
        tab.IsErrorBadge = errors > 0;
    }

    private void OnSideChatStateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(SideChatMessageCount));
        OnPropertyChanged(nameof(HasSideChatMessages));
        OnPropertyChanged(nameof(IsSideChatSending));
        var sideTab = Tabs.FirstOrDefault(t => t.Id == SideChatTabId);
        if (sideTab != null) UpdateSideChatTabBadge(sideTab);
    }

    private void UpdateSideChatTabBadge(RightPaneTabItemViewModel tab)
    {
        var count = _sideChat.MessageCount;
        tab.BadgeText = _sideChat.IsSending ? "…" : count > 0 ? count.ToString() : string.Empty;
        tab.IsErrorBadge = false;
    }

    private string ResolveFilesTabTitle() =>
        _workbench?.HasWorkspace == true && !string.IsNullOrWhiteSpace(_workbench.WorkspaceName)
            ? _workbench.WorkspaceName
            : L("RightPane.Launcher.Files", "Workspace Files");

    private static string BrowserTabId(string pageId) => $"browser:{pageId}";
    private static string EditorTabId(string fullPath) => $"editor:{fullPath}";
    private static string TerminalMonitorTabId(string runId) => $"monitor:{runId}";

    private sealed record SavedMonitorEntry(string Title, TerminalMonitorViewModel Monitor);
    private sealed record SavedConversationMonitors(List<SavedMonitorEntry> Entries, string? ActiveRunId);

    private string L(string key, string fallback) =>
        _localization?.GetString(key, fallback) ?? fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_workbench != null)
        {
            _workbench.EditorTabs.CollectionChanged -= OnWorkbenchEditorTabsChanged;
            _workbench.PropertyChanged -= OnWorkbenchPropertyChanged;
            _workbench.RevealTargetRequested -= OnWorkbenchRevealTargetRequested;
        }
        if (_browser != null)
        {
            _browser.Tabs.CollectionChanged -= OnBrowserTabsChanged;
            _browser.PropertyChanged -= OnBrowserPropertyChanged;
            _browser.RevealRequested -= OnBrowserRevealRequested;
        }
        if (_localization != null)
            _localization.LanguageChanged -= OnLanguageChanged;
        if (_observedConversation != null)
        {
            _observedConversation.Messages.CollectionChanged -= OnConversationMessagesChanged;
            _observedConversation.PropertyChanged -= OnConversationPropertyChanged;
            _observedConversation.TerminalMonitorRequested -= OnConversationTerminalMonitorRequested;
            _observedConversation = null;
        }
        if (ActiveTab?.EditorTab != null)
            ActiveTab.EditorTab.PropertyChanged -= OnActiveEditorTabPropertyChanged;
        Tabs.CollectionChanged -= OnUnifiedTabsChanged;
        _sideChat.StateChanged -= OnSideChatStateChanged;
        _sideChat.Dispose();
        foreach (var tab in Tabs)
        {
            var monitor = tab.TerminalMonitor;
            tab.Dispose();
            monitor?.Dispose();
        }
        foreach (var saved in _inMemoryMonitorsByConversation.Values)
            foreach (var entry in saved.Entries)
                entry.Monitor.Dispose();
        _inMemoryMonitorsByConversation.Clear();
    }
}
