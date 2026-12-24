using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.GameMode;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Preview;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels.GameMode;

public enum PolisPageState
{
    None,
    Loading,
    Ready,
    Failed
}

public enum PolisFailureStage
{
    Create,
    Navigation,
    Page,
    Timeout,
    ProcessGone
}

/// <summary>
/// 独立城邦游戏模式 ViewModel（彻底解绑工作区、会话树、文件监听、定时任务与 Agent 执行）：
/// - 严格模型准入门禁：按应用供应商配置 Fast（高并发 4–24 路）+ Narrative 模型，未配置前游戏不可游玩；
/// - 多存档槽位大厅（最多 6 城邦独立存档，旧版或损坏存档提示文件损坏且仅支持删除）；
/// - 独立城邦时钟、天气、四季、自由建造经营、物理资源与仓库、政治点数政策、海陆城防、治安内乱与终局编年史；
/// - 高并发活跃 AI 编排（市民心智、智能敌军指挥官、政务顾问、动态外交危机导演、舆论与史官）。
/// </summary>
public sealed partial class GameModeViewModel : ViewModelBase, IDisposable
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan SimTickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NpcPlannerInterval = TimeSpan.FromSeconds(14);
    private static readonly TimeSpan AutoSaveInterval = TimeSpan.FromSeconds(25);
    internal TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions PageJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly AppConfigurationSession _configuration;
    private readonly OfficePreviewHost _previewHost;
    private readonly IPolisSaveStore _saveStore;
    private readonly IPolisSettingsStore _settingsStore;
    private readonly IPolisAiEngine _aiEngine;
    private readonly ILocalizationService _localization;
    private readonly PolisAssetStore _assetStore;
    private readonly ILogger _logger = Log.ForContext<GameModeViewModel>();

    private Action? _openModePortalAction;
    private Action? _openAppProvidersAction;
    private IPolisPageChannel? _page;
    private readonly List<object> _outbox = new();
    private readonly DispatcherTimer _flushTimer;
    private readonly DispatcherTimer _simTimer;
    private readonly DispatcherTimer _plannerTimer;
    private readonly DispatcherTimer _autoSaveTimer;
    private DispatcherTimer? _readyTimer;
    private bool _disposed;

    // 活跃游玩态
    private PolisSaveDocument? _activeSave;
    private IReadOnlyList<PolisCitizen> _citizens = Array.Empty<PolisCitizen>();
    private IReadOnlyList<PolisGuardUnit> _guards = Array.Empty<PolisGuardUnit>();
    private readonly Dictionary<string, PolisCitizen> _citizensById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _citizenNamesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<PolisTalkTurn>> _talkHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _doorRounds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeAmbientPairs = new(StringComparer.Ordinal);
    private CancellationTokenSource? _chorusCts;
    private CancellationTokenSource? _sessionCts;
    private int _plannerRunning;
    private int _directorRunning;
    private int _chronicleRunning;
    private int _commanderRunning;
    private int _battleReportRunning;
    private int _lastCommanderRaidDay = -99;
    private int _lastStreetConflictDay = -99;
    private DateTimeOffset _lastStreetConflictUtc = DateTimeOffset.MinValue;
    private double _timeScale = 1.0;
    private bool _dirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowLobbyOverlay))]
    [NotifyPropertyChangedFor(nameof(ShowSettingsOverlay))]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    private bool _isHostOverlaySuppressed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowLobbyOverlay))]
    [NotifyPropertyChangedFor(nameof(CanPlay))]
    private bool _isModelReady;

    [ObservableProperty] private string? _fastModelError;
    [ObservableProperty] private string? _narrativeModelError;
    [ObservableProperty] private string _modelStatusSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowLobbyOverlay))]
    [NotifyPropertyChangedFor(nameof(ShowSettingsOverlay))]
    private bool _isLobbyOpen = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    [NotifyPropertyChangedFor(nameof(ShowLobbyOverlay))]
    [NotifyPropertyChangedFor(nameof(ShowSettingsOverlay))]
    private bool _isSettingsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(HasFailure))]
    private PolisPageState _pageState = PolisPageState.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewVisible))]
    private string? _pageUrl;

    [ObservableProperty] private string? _failureTitle;
    [ObservableProperty] private string? _failureMessage;
    [ObservableProperty] private string? _failureDetails;
    [ObservableProperty] private string _activeCityBanner = "雅典娜的城邦";
    [ObservableProperty] private string _aiTelemetryBadge = "AI 并发就绪";
    [ObservableProperty] private string _settingsFeedback = string.Empty;
    [ObservableProperty] private bool _settingsFeedbackIsError;

    // 多存档大厅
    public ObservableCollection<PolisSaveSlotMeta> SaveSlots { get; } = new();
    [ObservableProperty] private string _newCityName = "艾吉翁";
    [ObservableProperty] private string _lobbyError = string.Empty;
    [ObservableProperty] private bool _hasActiveSession;

    // 游戏内供应商模型设置页状态
    public ObservableCollection<OpenAiProviderConfiguration> Providers { get; } = new();
    public ObservableCollection<string> FastAvailableModels { get; } = new();
    public ObservableCollection<string> NarrativeAvailableModels { get; } = new();

    [ObservableProperty] private OpenAiProviderConfiguration? _selectedFastProvider;
    [ObservableProperty] private string _fastModelId = string.Empty;
    [ObservableProperty] private int _fastMaxConcurrency = PolisGameSettings.DefaultFastConcurrency;

    [ObservableProperty] private OpenAiProviderConfiguration? _selectedNarrativeProvider;
    [ObservableProperty] private string _narrativeModelId = string.Empty;
    [ObservableProperty] private double _defaultTimeScale = 1.0;

    public bool CanPlay => IsModelReady;
    public bool IsLoading => PageState == PolisPageState.Loading;
    public bool HasFailure => PageState == PolisPageState.Failed;
    public bool ShowSettingsOverlay => IsActive && IsSettingsOpen;
    public bool ShowLobbyOverlay => IsActive && !IsSettingsOpen && (!IsModelReady || IsLobbyOpen);
    public bool IsWebViewVisible => IsActive && IsModelReady && !IsLobbyOpen && !IsSettingsOpen && !IsHostOverlaySuppressed && !HasFailure && PageUrl != null;

    /// <summary>模型就绪状态变动时通知外壳刷新三模式门廊提示徽标。</summary>
    public event EventHandler<bool>? ModelReadinessChanged;

    public GameModeViewModel(
        AppConfigurationSession configuration,
        OfficePreviewHost previewHost,
        IPolisSaveStore saveStore,
        IPolisSettingsStore settingsStore,
        IPolisAiEngine aiEngine,
        ILocalizationService localization,
        PolisAssetStore assetStore)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
        _saveStore = saveStore ?? throw new ArgumentNullException(nameof(saveStore));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _aiEngine = aiEngine ?? throw new ArgumentNullException(nameof(aiEngine));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _assetStore = assetStore ?? throw new ArgumentNullException(nameof(assetStore));

        _flushTimer = new DispatcherTimer(FlushInterval, DispatcherPriority.Background, (_, _) => FlushOutbox());
        _simTimer = new DispatcherTimer(SimTickInterval, DispatcherPriority.Background, (_, _) => OnSimulationTick());
        _plannerTimer = new DispatcherTimer(NpcPlannerInterval, DispatcherPriority.Background, (_, _) => TriggerConcurrentNpcPlanning());
        _autoSaveTimer = new DispatcherTimer(AutoSaveInterval, DispatcherPriority.Background, (_, _) => _ = AutoSaveIfDirtyAsync());

        _configuration.CurrentChanged += OnAppConfigSaved;
        _localization.LanguageChanged += OnLanguageChanged;

        RefreshProvidersAndSettings();
    }

    public void AttachHostCallbacks(Action openModePortal, Action openAppProviders)
    {
        _openModePortalAction = openModePortal;
        _openAppProvidersAction = openAppProviders;
    }

    public void SetHostOverlaySuppressed(bool suppressed)
    {
        if (IsHostOverlaySuppressed == suppressed) return;
        IsHostOverlaySuppressed = suppressed;
        if (!suppressed)
            RefreshProvidersAndSettings();
    }

    public void SetWindowVisible(bool visible)
    {
        if (PageState == PolisPageState.Ready)
            Enqueue(new { type = "visibility", visible });
        if (!visible)
            StopSimulationTimers();
        else if (IsActive && HasActiveSession)
            StartSimulationTimers();
    }

    /// <summary>由 MainWindow 在切入/切出 AppMode.Polis 时调用。</summary>
    public void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        if (active)
        {
            RefreshProvidersAndSettings();
            _ = RefreshSaveSlotsAsync();
            if (!IsModelReady)
            {
                IsLobbyOpen = true;
                IsSettingsOpen = false;
            }
            else if (_activeSave != null && PageUrl != null)
            {
                StartSimulationTimers();
            }
            else
            {
                IsLobbyOpen = true;
            }
        }
        else
        {
            StopSimulationTimers();
            _ = AutoSaveIfDirtyAsync();
        }
    }

    partial void OnSelectedFastProviderChanged(OpenAiProviderConfiguration? value)
    {
        FastAvailableModels.Clear();
        if (value == null) return;
        foreach (var m in value.Models.Where(x => x.IsAvailable && !string.IsNullOrWhiteSpace(x.Id)))
            FastAvailableModels.Add(m.Id);
        if (string.IsNullOrWhiteSpace(FastModelId) && FastAvailableModels.Count > 0)
            FastModelId = FastAvailableModels[0];
    }

    partial void OnSelectedNarrativeProviderChanged(OpenAiProviderConfiguration? value)
    {
        NarrativeAvailableModels.Clear();
        if (value == null) return;
        foreach (var m in value.Models.Where(x => x.IsAvailable && !string.IsNullOrWhiteSpace(x.Id)))
            NarrativeAvailableModels.Add(m.Id);
        if (string.IsNullOrWhiteSpace(NarrativeModelId) && NarrativeAvailableModels.Count > 0)
            NarrativeModelId = NarrativeAvailableModels[0];
    }

    public void RefreshProvidersAndSettings()
    {
        var settings = _settingsStore.Load();
        var cfg = _configuration.Current;

        Providers.Clear();
        foreach (var p in cfg.AiModels.Providers) Providers.Add(p);

        SelectedFastProvider = Providers.FirstOrDefault(p => string.Equals(p.Id, settings.FastRole.ProviderId, StringComparison.Ordinal))
            ?? Providers.FirstOrDefault();
        FastModelId = !string.IsNullOrWhiteSpace(settings.FastRole.Model) ? settings.FastRole.Model : FastAvailableModels.FirstOrDefault() ?? string.Empty;
        FastMaxConcurrency = settings.EffectiveFastConcurrency;

        SelectedNarrativeProvider = Providers.FirstOrDefault(p => string.Equals(p.Id, settings.NarrativeRole.ProviderId, StringComparison.Ordinal))
            ?? Providers.FirstOrDefault();
        NarrativeModelId = !string.IsNullOrWhiteSpace(settings.NarrativeRole.Model) ? settings.NarrativeRole.Model : NarrativeAvailableModels.FirstOrDefault() ?? string.Empty;
        DefaultTimeScale = settings.EffectiveTimeScale;
        _timeScale = DefaultTimeScale;

        RevalidateModels();
    }

    private void RevalidateModels()
    {
        var result = _aiEngine.ValidateConfiguration();
        var changed = IsModelReady != result.IsReady;
        IsModelReady = result.IsReady;
        FastModelError = result.FastError;
        NarrativeModelError = result.NarrativeError;
        ModelStatusSummary = result.IsReady
            ? $"快模型：{result.FastEffective!.Value.Model}（并发 {FastMaxConcurrency}） · 叙事模型：{result.NarrativeEffective!.Value.Model}"
            : "尚未完成游戏模型配置（高并发快模型与叙事模型均须就绪方能进入城邦）";
        UpdateTelemetryBadge();
        CreateAndPlaySlotCommand.NotifyCanExecuteChanged();
        LoadAndPlaySlotCommand.NotifyCanExecuteChanged();
        if (changed) ModelReadinessChanged?.Invoke(this, IsModelReady);
    }

    [RelayCommand]
    private void OpenModePortal() => _openModePortalAction?.Invoke();

    [RelayCommand]
    private void OpenAppProviders() => _openAppProvidersAction?.Invoke();

    [RelayCommand]
    private void OpenSettings()
    {
        RefreshProvidersAndSettings();
        SettingsFeedback = string.Empty;
        // 游玩中直接在 3D 游戏画面里以游戏自身前端技术栈展开设置弹窗，不关闭游戏画面
        if (IsWebViewVisible && PageState == PolisPageState.Ready)
        {
            PushSettingsToPage(open: true);
            return;
        }
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsOpen = false;
        if (!IsModelReady) IsLobbyOpen = true;
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var current = _settingsStore.Load();
        var updated = current with
        {
            FastRole = new PolisModelBinding(SelectedFastProvider?.Id ?? string.Empty, (FastModelId ?? string.Empty).Trim()),
            FastMaxConcurrency = Math.Clamp(FastMaxConcurrency, PolisGameSettings.MinFastConcurrency, PolisGameSettings.MaxFastConcurrency),
            NarrativeRole = new PolisModelBinding(SelectedNarrativeProvider?.Id ?? string.Empty, (NarrativeModelId ?? string.Empty).Trim()),
            DefaultTimeScale = DefaultTimeScale >= 1.5 ? 2.0 : 1.0
        };

        var check = PolisModelConfigValidator.Validate(updated, _configuration.Current.AiModels.Providers, _configuration.Current.AiModels.ModelMetadataProfiles);
        await _settingsStore.SaveAsync(updated);
        _timeScale = updated.EffectiveTimeScale;
        RevalidateModels();

        if (check.IsReady)
        {
            SettingsFeedbackIsError = false;
            SettingsFeedback = "游戏模型配置已保存并激活！现在可以创建或载入城邦存档。";
            IsSettingsOpen = false;
        }
        else
        {
            SettingsFeedbackIsError = true;
            SettingsFeedback = string.Join("；", new[] { check.FastError, check.NarrativeError }.Where(s => !string.IsNullOrEmpty(s)));
        }
        if (PageState == PolisPageState.Ready)
            PushSettingsToPage(open: false);
    }

    private async Task SaveSettingsFromPageAsync(PolisSettingsUpdatePayload payload)
    {
        var current = _settingsStore.Load();
        var updated = current with
        {
            FastRole = new PolisModelBinding(payload.FastProviderId, payload.FastModel),
            FastMaxConcurrency = Math.Clamp(payload.FastMaxConcurrency, PolisGameSettings.MinFastConcurrency, PolisGameSettings.MaxFastConcurrency),
            NarrativeRole = new PolisModelBinding(payload.NarrativeProviderId, payload.NarrativeModel),
            DefaultTimeScale = payload.DefaultTimeScale >= 1.5 ? 2.0 : 1.0,
            AiAutonomyLevel = payload.AiAutonomyLevel ?? current.AiAutonomyLevel,
            Difficulty = payload.Difficulty ?? current.Difficulty,
            GraphicsQuality = payload.GraphicsQuality ?? current.GraphicsQuality,
            DefaultCameraMode = payload.DefaultCameraMode ?? current.DefaultCameraMode
        };

        var check = PolisModelConfigValidator.Validate(updated, _configuration.Current.AiModels.Providers, _configuration.Current.AiModels.ModelMetadataProfiles);
        if (!check.IsReady)
        {
            var err = string.Join("；", new[] { check.FastError, check.NarrativeError }.Where(s => !string.IsNullOrEmpty(s)));
            SettingsFeedbackIsError = true;
            SettingsFeedback = err;
            PushSettingsToPage(open: true, feedback: err, feedbackIsError: true, closeOnSuccess: false);
            return;
        }

        await _settingsStore.SaveAsync(updated);
        RefreshProvidersAndSettings();
        _timeScale = updated.EffectiveTimeScale;
        SettingsFeedbackIsError = false;
        SettingsFeedback = "游戏模型配置已保存并生效！";

        if (PageState == PolisPageState.Ready)
        {
            Enqueue(new { type = "time-scale", scale = _timeScale });
            PushSettingsToPage(open: false, feedback: SettingsFeedback, feedbackIsError: false, closeOnSuccess: true);
            Enqueue(new { type = "toast", text = "城邦 AI 模型配置已保存并立即生效！" });
        }
    }

    [RelayCommand]
    private async Task RefreshSaveSlotsAsync()
    {
        try
        {
            var slots = await _saveStore.ListSlotsAsync();
            SaveSlots.Clear();
            foreach (var s in slots) SaveSlots.Add(s);
            LobbyError = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to list polis save slots");
            LobbyError = "读取存档列表失败，请重试。";
        }
    }

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private async Task CreateAndPlaySlotAsync()
    {
        if (!IsModelReady)
        {
            LobbyError = "请先在「游戏设置」中按供应商配置快模型与叙事模型。";
            return;
        }
        try
        {
            var doc = await _saveStore.CreateSlotAsync(NewCityName);
            await RefreshSaveSlotsAsync();
            await EnterSlotAsync(doc);
        }
        catch (Exception ex)
        {
            LobbyError = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private async Task LoadAndPlaySlotAsync(string? slotId)
    {
        if (!IsModelReady || string.IsNullOrWhiteSpace(slotId)) return;
        var slot = SaveSlots.FirstOrDefault(s => string.Equals(s.SlotId, slotId, StringComparison.Ordinal));
        if (slot is { IsCorrupted: true })
        {
            LobbyError = "存档文件已损坏，无法载入，请删除。";
            return;
        }
        var doc = await _saveStore.LoadSlotAsync(slotId);
        if (doc == null)
        {
            LobbyError = "存档文件已损坏，无法载入，请删除。";
            await RefreshSaveSlotsAsync();
            return;
        }
        await EnterSlotAsync(doc);
    }

    [RelayCommand]
    private async Task DeleteSlotAsync(string? slotId)
    {
        if (string.IsNullOrWhiteSpace(slotId)) return;
        if (_activeSave != null && string.Equals(_activeSave.SlotId, slotId, StringComparison.Ordinal))
        {
            CloseActiveSession();
        }
        await _saveStore.DeleteSlotAsync(slotId);
        await RefreshSaveSlotsAsync();
    }

    [RelayCommand]
    private async Task ReturnToLobbyAsync()
    {
        await AutoSaveIfDirtyAsync();
        StopSimulationTimers();
        IsSettingsOpen = false;
        IsLobbyOpen = true;
        await RefreshSaveSlotsAsync();
    }

    [RelayCommand]
    private void ResumeActiveSession()
    {
        if (!IsModelReady || _activeSave == null) return;
        IsSettingsOpen = false;
        IsLobbyOpen = false;
        StartSimulationTimers();
    }

    [RelayCommand]
    private void RetryPage()
    {
        FailureTitle = FailureMessage = FailureDetails = null;
        PageUrl = null;
        PageState = PolisPageState.None;
        if (_activeSave != null && IsModelReady)
            EnsurePageLoaded();
    }

    private async Task EnterSlotAsync(PolisSaveDocument doc)
    {
        await AutoSaveIfDirtyAsync();
        CancelSessionAi();
        _sessionCts = new CancellationTokenSource();
        _activeSave = doc;
        _talkHistory.Clear();
        _doorRounds.Clear();
        _activeAmbientPairs.Clear();
        _lastStreetConflictDay = doc.Conflicts
            .Where(c => c.Kind is "brawl" or "shove")
            .Select(c => c.StartedDay)
            .DefaultIfEmpty(-99)
            .Max();
        _lastStreetConflictUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(60);
        _dirty = false;
        HasActiveSession = true;
        RebuildCitizens();
        ActiveCityBanner = BuildBannerText(doc);
        IsSettingsOpen = false;
        IsLobbyOpen = false;

        var settings = _settingsStore.Load();
        if (!string.Equals(settings.LastSlotId, doc.SlotId, StringComparison.Ordinal))
            _ = _settingsStore.SaveAsync(settings with { LastSlotId = doc.SlotId });

        EnsurePageLoaded();
        if (PageState == PolisPageState.Ready)
            PushFullStateToPage();
        StartSimulationTimers();
    }

    private void CloseActiveSession()
    {
        CancelSessionAi();
        StopSimulationTimers();
        _activeSave = null;
        HasActiveSession = false;
        ActiveCityBanner = "雅典娜的城邦";
        IsLobbyOpen = true;
    }

    private void EnsurePageLoaded()
    {
        if (PageUrl != null) return;
        try
        {
            PageState = PolisPageState.Loading;
            var lang = _localization.CurrentLanguage;
            PageUrl = _previewHost.BuildPolisUrl(lang, night: false);
            StartReadyTimeout();
        }
        catch (Exception ex)
        {
            FailPage(PolisFailureStage.Create, "城邦场景服务未能启动", ex.Message);
        }
    }

    // —— 页面生命周期桥接（由 PolisView.axaml.cs 调用） ——

    internal void AttachPage(IPolisPageChannel page)
    {
        _page = page;
        _flushTimer.Start();
    }

    internal void DetachPage(IPolisPageChannel page)
    {
        if (!ReferenceEquals(_page, page)) return;
        _page = null;
        _flushTimer.Stop();
        _readyTimer?.Stop();
        _outbox.Clear();
        if (PageState != PolisPageState.Failed) PageState = PolisPageState.None;
    }

    internal void OnPageCreateFailed(Exception ex)
        => FailPage(PolisFailureStage.Create, "无法创建 3D 游戏视图", ex.Message);

    internal void OnNavigationCompleted(bool success)
    {
        if (!success) FailPage(PolisFailureStage.Navigation, "城邦页面加载失败", "WebView navigation reported failure.");
    }

    internal void OnPageProcessGone(string reason)
        => FailPage(PolisFailureStage.ProcessGone, "游戏渲染进程意外中止", reason);

    internal void OnPageMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        var ctx = BuildIntentContext();
        var res = PolisIntents.Validate(body, ctx);
        if (!res.Accepted)
        {
            _logger.Debug("Rejected polis intent: {Reason}", res.Rejection);
            return;
        }
        HandleIntent(res.Intent!);
    }

    private PolisIntentContext BuildIntentContext()
    {
        var citizens = _citizensById.Keys.ToHashSet(StringComparer.Ordinal);
        var residents = PolisResidents.All.Select(PolisResidents.Slug).ToHashSet(StringComparer.Ordinal);
        var plots = _activeSave?.Plots.Select(p => p.PlotId).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var events = _activeSave?.Events.Select(e => e.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var conflicts = _activeSave?.Conflicts.Select(c => c.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var buildings = _activeSave?.Map?.Buildings.Select(b => b.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var puddles = _activeSave?.Map?.FloodPuddles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var walls = _activeSave?.Map?.Walls.Select(w => w.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        return new PolisIntentContext(citizens, residents, plots, events, conflicts, buildings, puddles, walls);
    }

    private void HandleIntent(PolisIntent intent)
    {
        switch (intent.Type)
        {
            case PolisIntentType.Ready:
                _readyTimer?.Stop();
                PageState = PolisPageState.Ready;
                PushInitToPage();
                if (_activeSave != null) PushFullStateToPage();
                return;

            case PolisIntentType.Failed:
                FailPage(PolisFailureStage.Page, intent.Reason ?? "WebGL 初始化失败", intent.Detail ?? "");
                return;

            case PolisIntentType.OpenPortal:
                OpenModePortal();
                return;
            case PolisIntentType.OpenSettings:
                OpenSettings();
                return;
            case PolisIntentType.SaveSettings:
                _ = SaveSettingsFromPageAsync(intent.Settings!);
                return;
            case PolisIntentType.OpenAppProviders:
                OpenAppProviders();
                return;
            case PolisIntentType.OpenSaves:
                _ = ReturnToLobbyAsync();
                return;
        }

        if (_activeSave == null || !IsModelReady) return;

        switch (intent.Type)
        {
            case PolisIntentType.SavePlayer:
                _activeSave = _activeSave with { Player = new PolisPlayerProgress(intent.X!.Value, intent.Z!.Value, intent.Zoom) };
                _dirty = true;
                break;

            case PolisIntentType.SetTimeScale:
                _timeScale = intent.TimeScale!.Value;
                Enqueue(new { type = "time-scale", scale = _timeScale });
                break;

            case PolisIntentType.OnboardingAdvance:
                AdvanceOnboarding();
                break;

            case PolisIntentType.ClearRuin:
                ApplyWorldAction(PolisWorldSimulation.ClearRuin(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.BuildPlot:
                ApplyWorldAction(PolisWorldSimulation.StartBuild(_activeSave, intent.TargetId!, intent.BuildingKind!.Value));
                break;

            case PolisIntentType.UpgradePlot:
                ApplyWorldAction(PolisWorldSimulation.UpgradeBuilding(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.RepairPlot:
                ApplyWorldAction(PolisWorldSimulation.RepairBuilding(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.PlaceBuilding:
                ApplyWorldAction(PolisMapMutations.PlaceBuilding(_activeSave, intent.BuildingTypeV2!.Value, intent.X!.Value, intent.Z!.Value, intent.RotationDeg ?? 0));
                break;

            case PolisIntentType.DemolishBuilding:
                ApplyWorldAction(PolisMapMutations.DemolishOrClearBuilding(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.UpgradeBuilding:
                ApplyWorldAction(PolisMapMutations.StartUpgrade(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.RepairBuilding:
                ApplyWorldAction(PolisMapMutations.StartRepair(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.PaintRoads:
                ApplyWorldAction(PolisMapMutations.PaintRoads(_activeSave, intent.RoadTiles!, intent.RoadKind!.Value));
                break;

            case PolisIntentType.RemoveRoads:
                ApplyWorldAction(PolisMapMutations.RemoveRoads(_activeSave, intent.RoadTiles!));
                break;

            case PolisIntentType.DrainFlood:
                ApplyWorldAction(PolisMapMutations.DrainFloodPuddle(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.SetCameraMode:
                _activeSave = _activeSave with { CameraMode = intent.CameraMode! };
                _dirty = true;
                PushWorldToPage();
                break;

            case PolisIntentType.RepairWall:
                ApplyWorldAction(PolisWallTopology.RepairWallPiece(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.UpgradeWall:
                ApplyWorldAction(PolisWallTopology.UpgradeWallPiece(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.ToggleWallGate:
                ApplyWorldAction(PolisWallTopology.ToggleWallGate(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.EnactPolicy:
                ApplyWorldAction(PoliticsEngine.EnactPolicy(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.RepealPolicy:
                ApplyWorldAction(PoliticsEngine.RepealPolicy(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.BuildWarship:
                ApplyWorldAction(NavalCombatEngine.BuildWarTrireme(_activeSave, intent.TargetId));
                break;

            case PolisIntentType.SetMilitaryStance:
                _activeSave = _activeSave with { MilitaryStance = intent.TargetId! };
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "toast", text = intent.TargetId == "alert" ? "全城进入战备戒严状态，守军火力提升！" : intent.TargetId == "sortie" ? "舰队与城防重步兵已领命主动出击！" : "城防部队恢复常规巡防姿态。" });
                break;

            case PolisIntentType.TradeShip:
                ApplyWorldAction(PolisWorldSimulation.TradeWithMerchantShip(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.InteractProp:
                ApplyWorldAction(PolisWorldSimulation.InteractWorldProp(_activeSave, intent.TargetId!));
                break;

            case PolisIntentType.ResolveEvent:
                ApplyWorldAction(PolisWorldSimulation.ResolveEventOption(_activeSave, intent.TargetId!, intent.SecondaryId!));
                break;

            case PolisIntentType.ResolveConflict:
                ApplyWorldAction(PolisWorldSimulation.ResolveStreetConflict(_activeSave, intent.TargetId!, intent.SecondaryId!, DateTimeOffset.UtcNow));
                break;

            case PolisIntentType.RallyDefense:
                var raid = _activeSave.Conflicts.FirstOrDefault(c => !c.Resolved && c.Kind == "raid");
                if (raid != null)
                    ApplyWorldAction(PolisWorldSimulation.ResolveStreetConflict(_activeSave, raid.Id, "defend", DateTimeOffset.UtcNow));
                else
                    Enqueue(new { type = "toast", text = "号角响彻城墙，弓箭手与巡逻卫队齐声应诺！城邦戒备森严。" });
                break;

            case PolisIntentType.EnactDecree:
                ApplyWorldAction(PolisWorldSimulation.EnactDecree(_activeSave, intent.TargetId!));
                if (_activeSave != null && !_activeSave.Onboarding.Completed && _activeSave.Onboarding.Step >= 2)
                {
                    _activeSave = _activeSave with { Onboarding = _activeSave.Onboarding with { Step = 3, Completed = true } };
                    _dirty = true;
                    PushWorldToPage();
                }
                break;

            case PolisIntentType.MeetResident:
                var slug = PolisResidents.Slug(intent.Resident!.Value);
                if (!_activeSave.MetResidents.Contains(slug, StringComparer.Ordinal))
                {
                    _activeSave = _activeSave with { MetResidents = _activeSave.MetResidents.Append(slug).ToList() };
                    _dirty = true;
                }
                break;

            case PolisIntentType.AthenaChat:
                if (!_activeSave.Onboarding.Completed && _activeSave.Onboarding.Step == 0)
                {
                    _activeSave = _activeSave with { Onboarding = _activeSave.Onboarding with { Step = 1 } };
                    _dirty = true;
                    PushWorldToPage();
                }
                _ = RunAthenaChatAsync(intent.Text!);
                break;

            case PolisIntentType.Chat:
                if (!_activeSave.Onboarding.Completed && _activeSave.Onboarding.Step == 2)
                {
                    _activeSave = _activeSave with { Onboarding = _activeSave.Onboarding with { Step = 3 } };
                    _dirty = true;
                    PushWorldToPage();
                }
                _ = RunCitizenChatAsync(intent.TargetId!, intent.Text!, intent.Overheard, intent.ThroughDoor, intent.States);
                break;

            case PolisIntentType.Chorus:
                _ = RunChorusAsync(intent.Text!, intent.Speakers!, intent.States);
                break;

            case PolisIntentType.AmbientChat:
                _ = RunAmbientChatAsync(intent.TargetId!, intent.SecondaryId!, intent.States);
                break;

            case PolisIntentType.Knock:
                HandleKnock(intent.Speakers!);
                break;

            case PolisIntentType.CallOut:
                HandleCallOut(intent.TargetId!);
                break;

            case PolisIntentType.EnterEndless:
                _activeSave = _activeSave with { Story = _activeSave.Story with { Act = 4, EndlessMode = true } };
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "toast", text = "已步入无尽沙盒纪元，愿「" + _activeSave.CityName + "」世代长青！" });
                break;

            case PolisIntentType.RequestChronicle:
                _ = GenerateChronicleAsync();
                break;
        }
    }

    private void ApplyWorldAction(PolisActionResult result)
    {
        if (!result.Ok)
        {
            Enqueue(new { type = "toast", text = result.Message, warn = true });
            return;
        }
        _activeSave = result.Doc;
        _dirty = true;
        RebuildCitizens();
        ActiveCityBanner = BuildBannerText(_activeSave);
        PushWorldToPage();
        PushCitizensAndRelationsToPage();
        Enqueue(new { type = "toast", text = result.Message });
        if (!string.IsNullOrWhiteSpace(result.RumorTopic))
            _ = SpawnRumorFromFactAsync(result.RumorTopic);
        _ = AutoSaveIfDirtyAsync();
    }

    private void AdvanceOnboarding()
    {
        if (_activeSave == null || _activeSave.Onboarding.Completed) return;
        var next = _activeSave.Onboarding.Step + 1;
        _activeSave = _activeSave with { Onboarding = _activeSave.Onboarding with { Step = Math.Min(3, next), Completed = next >= 3 } };
        _dirty = true;
        PushWorldToPage();
    }

    // —— 模拟定时推进 ——

    private void StartSimulationTimers()
    {
        if (!_simTimer.IsEnabled) _simTimer.Start();
        if (!_plannerTimer.IsEnabled) _plannerTimer.Start();
        if (!_autoSaveTimer.IsEnabled) _autoSaveTimer.Start();
    }

    private void StopSimulationTimers()
    {
        _simTimer.Stop();
        _plannerTimer.Stop();
        _autoSaveTimer.Stop();
    }

    private void OnSimulationTick()
    {
        if (!IsActive || _activeSave == null || !IsModelReady || IsLobbyOpen || IsSettingsOpen) return;
        UpdateTelemetryBadge();
        if (_timeScale <= 0) return;

        var prevSiege = _activeSave.ActiveSiege;
        var step = PolisWorldSimulation.AdvanceTime(_activeSave, realSeconds: 1.0, timeScale: _timeScale);
        _activeSave = step.Doc;
        _dirty = true;
        ActiveCityBanner = BuildBannerText(_activeSave);

        if (prevSiege is { Resolved: false } && _activeSave.ActiveSiege is { Resolved: true } endedBattle)
            _ = RunBattleReportAsync(_activeSave, endedBattle);

        if (step.DayRolled)
        {
            var cfg = _settingsStore.Load();
            var raidInterval = cfg.Difficulty == "siege" ? 3 : cfg.Difficulty == "gentle" ? 7 : 5;
            if (_activeSave.Day >= 4
                && _activeSave.Day - _lastCommanderRaidDay >= raidInterval
                && (_activeSave.ActiveSiege == null || _activeSave.ActiveSiege.Resolved)
                && !_activeSave.Fleet.Any(s => string.Equals(s.Side, "pirate", StringComparison.OrdinalIgnoreCase)))
            {
                _lastCommanderRaidDay = _activeSave.Day;
                _ = RunAiEnemyCommanderAsync();
            }
        }

        if (step.CompletedPlots.Count > 0 || step.DayRolled)
        {
            RebuildCitizens();
            PushWorldToPage();
            PushCitizensAndRelationsToPage();
        }
        else
        {
            var m = _activeSave.Map;
            var econ = LogisticsAndLaborEngine.Summarize(m);
            Enqueue(new
            {
                type = "world-tick",
                day = _activeSave.Day,
                hour = _activeSave.HourOfDay,
                season = _activeSave.Season.ToString().ToLowerInvariant(),
                weather = _activeSave.Weather.ToString().ToLowerInvariant(),
                resources = _activeSave.Resources,
                warehouseStock = new
                {
                    food = m.TotalAvailableInWarehouses(PolisResourceType.Food),
                    timber = m.TotalAvailableInWarehouses(PolisResourceType.Timber),
                    stone = m.TotalAvailableInWarehouses(PolisResourceType.Stone),
                    metal = m.TotalAvailableInWarehouses(PolisResourceType.Metal),
                    crafts = m.TotalAvailableInWarehouses(PolisResourceType.Crafts),
                    silver = m.TotalAvailableInWarehouses(PolisResourceType.Silver)
                },
                economy = new
                {
                    population = econ.Population,
                    housingCapacity = econ.HousingCapacity,
                    employed = econ.EmployedWorkers,
                    workerSlots = econ.TotalWorkerSlots,
                    idleLaborers = econ.IdleLaborers,
                    activeHaulers = econ.ActiveHaulers,
                    storageUsed = econ.StorageUsed,
                    storageCapacity = econ.StorageCapacity,
                    pausedFullBuildings = econ.PausedFullBuildings
                },
                plots = _activeSave.Plots.Where(p => p.Condition == PolisPlotCondition.UnderConstruction)
                    .Select(p => new { id = p.PlotId, progress = p.ConstructionProgress }).ToList(),
                v2BuildingProgress = m.Buildings
                    .Where(b => b.Condition is PolisBuildingCondition.Construction or PolisBuildingCondition.Upgrading)
                    .Select(b => new { id = b.Id, progress = b.BuildProgress, health = b.Health }).ToList(),
                v2BuildingStorage = m.Buildings
                    .Where(b => b.IsOperational && b.LocalStorage.Count > 0)
                    .Select(b => new
                    {
                        id = b.Id,
                        storage = b.LocalStorage.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value)
                    }).ToList(),
                politicalPower = _activeSave.PoliticalPower,
                domesticOrder = DomesticOrderEngine.Evaluate(_activeSave),
                militaryStance = _activeSave.MilitaryStance,
                fleet = _activeSave.Fleet,
                activeSiege = _activeSave.ActiveSiege
            });
        }

        foreach (var n in step.Notices) Enqueue(new { type = "toast", text = n });
        if (step.TriggerDirectorEvent) _ = RunAiDirectorEventAsync();
        if (step.TriggerActEnding) _ = GenerateChronicleAsync();
    }

    // —— 高并发活跃 AI 编排（市民心智、流言传播、外交危机导演、敌军战术指挥、顾问与编年史） ——

    private void TriggerConcurrentNpcPlanning()
    {
        if (!IsActive || _activeSave == null || !IsModelReady || IsLobbyOpen || IsSettingsOpen)
            return;
        if (Interlocked.CompareExchange(ref _plannerRunning, 1, 0) != 0) return;
        _ = RunConcurrentNpcPlanningAsync();
    }

    private async Task RunConcurrentNpcPlanningAsync()
    {
        try
        {
            var doc = _activeSave;
            if (doc == null) return;
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var cfg = _settingsStore.Load();
            var maxLivingBatch = cfg.AiAutonomyLevel == "high" ? 12 : cfg.AiAutonomyLevel == "low" ? 4 : 8;
            var lang = _localization.CurrentLanguage;

            // V2 活体市民心智并发规划（直接驱动 3D 行为并写入 PolisLivingCitizen.Memories）
            var livingSample = doc.Map.LivingCitizens.OrderBy(_ => Random.Shared.Next()).Take(maxLivingBatch).ToList();
            if (livingSample.Count > 0)
            {
                var livingIds = livingSample.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
                var mindPrompt = PolisStoryAndChronicleService.BuildLivingCitizenMindPrompt(doc, livingSample, lang);
                var mindReply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, mindPrompt, null, ct).ConfigureAwait(false);
                var mindActions = mindReply.Status == PolisTalkStatus.Ok
                    ? PolisStoryAndChronicleService.ParseLivingCitizenMind(mindReply.Text, livingIds)
                    : Array.Empty<PolisLivingMindAction>();

                if (mindActions.Count > 0)
                {
                    var actionById = mindActions.ToDictionary(a => a.CitizenId, StringComparer.Ordinal);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                        var updatedLiving = _activeSave.Map.LivingCitizens.Select(c =>
                        {
                            if (!actionById.TryGetValue(c.Id, out var act)) return c;
                            var mems = (c.Memories ?? Array.Empty<string>()).Append($"第{_activeSave.Day}日：{act.Thought}").TakeLast(5).ToList();
                            return c with { Mood = act.Mood, Memories = mems };
                        }).ToList();
                        _activeSave = _activeSave with { Map = _activeSave.Map with { LivingCitizens = updatedLiving } };
                        _dirty = true;
                        Enqueue(new
                        {
                            type = "npc-plans",
                            plans = mindActions.Select(a => new { id = a.CitizenId, goal = a.Goal, site = "agora", mood = a.Mood, line = a.Thought }).ToList()
                        });
                    });
                }
            }

            var street = _citizens.Where(c => c.OnStreet && !doc.DetainedUntilDay.ContainsKey(c.Id)).ToList();
            if (street.Count == 0) return;

            var world = BuildWorldFacts(doc);
            var now = DateTimeOffset.UtcNow;
            var rng = Random.Shared;
            var picked = street.OrderBy(_ => rng.Next()).Take(maxLivingBatch).ToList();
            var validIds = picked.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var personMap = street.ToDictionary(c => c.Id, c => ToRelationPerson(c, doc), StringComparer.Ordinal);

            // 拆分成 2 组高并发同时发送给 Fast LLM 池！
            var batches = new List<List<PolisCitizen>>();
            for (var i = 0; i < picked.Count; i += 6)
                batches.Add(picked.Skip(i).Take(6).ToList());

            var tasks = batches.Select(async batch =>
            {
                var rows = batch.Select(c =>
                {
                    var p = personMap[c.Id];
                    var toYou = PolisRelations.ToYou(p, doc.Relations, now).Score;
                    var rival = street.Where(o => o.Id != c.Id)
                        .Select(o => (Other: o, Score: PolisRelations.Between(p, personMap[o.Id], doc.Relations, now)))
                        .OrderBy(x => x.Score).FirstOrDefault();
                    string? rivalId = rival.Other != null && rival.Score <= -20 ? rival.Other.Id : null;
                    string? rivalName = rivalId != null ? _citizenNamesById.GetValueOrDefault(rivalId) : null;
                    return (c.Id, _citizenNamesById.GetValueOrDefault(c.Id, c.Id), PolisTrades.ByKey(c.Trade).Zh,
                            PolisTalk.TemperamentName(c.Seed, lang), toYou, rivalId, rivalName);
                }).ToList();

                var prompt = PolisAiDirector.BuildNpcBatchPlanPrompt(world, rows, lang);
                var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, null, ct).ConfigureAwait(false);
                return reply.Status == PolisTalkStatus.Ok ? PolisAiDirector.ParseNpcBatchPlans(reply.Text, validIds) : Array.Empty<PolisNpcIntentPlan>();
            }).ToArray();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var plans = results.SelectMany(x => x).ToList();
            if (plans.Count == 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                // 更新记忆并检测是否由 AI 规划触发街头推搡 / 斗殴冲突！
                var mems = _activeSave.CitizenMemories.ToDictionary(m => m.CitizenId, StringComparer.Ordinal);
                var conflicts = _activeSave.Conflicts.ToList();
                var utcNow = DateTimeOffset.UtcNow;
                var canTriggerConflict = PolisWorldSimulation.IsStreetConflictAllowed(
                    _activeSave, _lastStreetConflictDay, utcNow - _lastStreetConflictUtc);
                var effectivePlans = new List<PolisNpcIntentPlan>(plans.Count);

                foreach (var pl in plans)
                {
                    var effectiveGoal = pl.Goal;
                    if (pl.Goal is "shove_rival" or "start_brawl")
                    {
                        var triggered = false;
                        if (canTriggerConflict && _citizensById.TryGetValue(pl.CitizenId, out var aggr))
                        {
                            // 优先选择真正的死对头，绝不随便拉路人充数
                            var aggrPerson = personMap.GetValueOrDefault(aggr.Id);
                            PolisCitizen? victim = null;
                            var rivalScore = 0;
                            if (!string.IsNullOrEmpty(pl.TargetCitizenId)
                                && _citizensById.TryGetValue(pl.TargetCitizenId, out var explicitVictim)
                                && explicitVictim.Id != aggr.Id && explicitVictim.OnStreet
                                && !_activeSave.DetainedUntilDay.ContainsKey(explicitVictim.Id))
                            {
                                victim = explicitVictim;
                                rivalScore = aggrPerson != null && personMap.TryGetValue(victim.Id, out var vp)
                                    ? PolisRelations.Between(aggrPerson, vp, _activeSave.Relations, utcNow)
                                    : 0;
                            }
                            else if (aggrPerson != null)
                            {
                                var worst = street
                                    .Where(s => s.Id != aggr.Id && personMap.ContainsKey(s.Id))
                                    .Select(s => (Citizen: s, Score: PolisRelations.Between(aggrPerson, personMap[s.Id], _activeSave.Relations, utcNow)))
                                    .OrderBy(x => x.Score)
                                    .FirstOrDefault();
                                victim = worst.Citizen;
                                rivalScore = worst.Score;
                            }

                            if (victim != null && PolisWorldSimulation.TryEvaluateStreetConflictCause(
                                    _activeSave, rivalScore, pl.Mood, pl.Line, out var cause))
                            {
                                triggered = true;
                                canTriggerConflict = false;
                                _lastStreetConflictDay = _activeSave.Day;
                                _lastStreetConflictUtc = utcNow;
                                var kind = pl.Goal == "start_brawl" ? "brawl" : "shove";
                                var aName = _citizenNamesById.GetValueOrDefault(aggr.Id, aggr.Id);
                                var vName = _citizenNamesById.GetValueOrDefault(victim.Id, victim.Id);
                                // 落在合法街口（半格处，确保在可行走街道上，不穿模进建筑；双方将从当前位置走去碰头）
                                var streetX = (Math.Clamp(aggr.PlotX, -1, 1) + 0.5) * 18.0;
                                var streetZ = (Math.Clamp(aggr.PlotZ, -1, 0) + 0.5) * 18.0;
                                conflicts.Add(new PolisConflictIncident(
                                    Id: $"cf_{Guid.NewGuid().ToString("N")[..6]}",
                                    Kind: kind,
                                    Title: kind == "brawl" ? $"{aName}与{vName}在街上扭打起来！" : $"{aName}与{vName}发生激烈推搡！",
                                    X: streetX,
                                    Z: streetZ,
                                    AggressorIds: new[] { aggr.Id },
                                    VictimIds: new[] { victim.Id },
                                    Severity: kind == "brawl" ? 2 : 1,
                                    StartedDay: _activeSave.Day,
                                    GuardDispatched: false,
                                    Cause: cause));
                                Enqueue(new { type = "toast", text = $"街头风波：{aName}与{vName}因{cause}起了争执，目击路人将去通知巡逻卫兵；若无人劝阻，卫兵警告无效后将依法逮捕送监。" });
                            }
                        }

                        if (!triggered)
                            effectiveGoal = pl.Mood is "angry" or "restless" ? "protest" : "gossip";
                    }

                    var adjustedPlan = effectiveGoal == pl.Goal ? pl : pl with { Goal = effectiveGoal };
                    effectivePlans.Add(adjustedPlan);
                    var notes = mems.TryGetValue(pl.CitizenId, out var prev) ? prev.RecentNotes.ToList() : new List<string>();
                    if (!string.IsNullOrWhiteSpace(pl.Line)) notes.Add($"第{_activeSave.Day}日：{pl.Line}");
                    mems[pl.CitizenId] = new PolisCitizenMemory(pl.CitizenId, pl.Mood, effectiveGoal, pl.TargetSite, pl.Line, notes.TakeLast(4).ToList());
                }

                _activeSave = _activeSave with { CitizenMemories = mems.Values.ToList(), Conflicts = conflicts };
                _dirty = true;
                Enqueue(new
                {
                    type = "npc-plans",
                    plans = effectivePlans.Select(p => new { id = p.CitizenId, goal = p.Goal, site = p.TargetSite, mood = p.Mood, line = p.Line, targetId = p.TargetCitizenId }).ToList()
                });
                PushWorldToPage();
                UpdateTelemetryBadge();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Debug(ex, "Concurrent NPC planner batch failed"); }
        finally { Interlocked.Exchange(ref _plannerRunning, 0); }
    }

    private async Task RunAiDirectorEventAsync()
    {
        if (Interlocked.CompareExchange(ref _directorRunning, 1, 0) != 0) return;
        try
        {
            var doc = _activeSave;
            if (doc == null || doc.Events.Count(e => !e.Resolved) >= 2) return;
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var prompt = PolisStoryAndChronicleService.BuildV2CrisisPrompt(doc, _localization.CurrentLanguage);
            var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, null, ct).ConfigureAwait(false);
            if (reply.Status != PolisTalkStatus.Ok) return;
            var validIds = doc.Map.LivingCitizens.Select(c => c.Id)
                .Concat(_citizensById.Keys)
                .ToHashSet(StringComparer.Ordinal);
            var ev = PolisStoryAndChronicleService.ParseV2Crisis(reply.Text, doc.Day, validIds);
            if (ev == null) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                _activeSave = _activeSave with { Events = _activeSave.Events.Append(ev).TakeLast(12).ToList() };
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "toast", text = $"城邦风波：【{ev.Title}】——点击顶部「政务法典」查看与决策！" });
            });
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _directorRunning, 0); }
    }

    private async Task RunAiEnemyCommanderAsync()
    {
        if (Interlocked.CompareExchange(ref _commanderRunning, 1, 0) != 0) return;
        try
        {
            var doc = _activeSave;
            if (doc == null) return;
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var cfg = _settingsStore.Load();
            var prompt = PolisEnemyCommanderService.BuildTacticalPlanPrompt(doc, cfg.Difficulty, _localization.CurrentLanguage);
            var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, null, ct).ConfigureAwait(false);
            var plan = PolisEnemyCommanderService.ParseTacticalPlan(
                reply.Status == PolisTalkStatus.Ok ? reply.Text : null,
                doc.Map, cfg.Difficulty, doc.Day);

            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                var (next, summary) = PolisEnemyCommanderService.ExecuteTacticalPlan(_activeSave, plan);
                _activeSave = next;
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "toast", warn = true, text = $"敌军动向：{summary}" });
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Debug(ex, "AI enemy commander cycle failed"); }
        finally { Interlocked.Exchange(ref _commanderRunning, 0); }
    }

    private async Task RunBattleReportAsync(PolisSaveDocument doc, PolisSiegeBattle battle)
    {
        if (Interlocked.CompareExchange(ref _battleReportRunning, 1, 0) != 0) return;
        try
        {
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var prompt = PolisStoryAndChronicleService.BuildBattleReportPrompt(doc, battle, _localization.CurrentLanguage);
            var reply = await _aiEngine.CompleteAsync(PolisAiTier.Narrative, prompt, null, ct).ConfigureAwait(false);
            var won = string.Equals(battle.Phase, "victory", StringComparison.OrdinalIgnoreCase);
            var dispatch = reply.Status == PolisTalkStatus.Ok && !string.IsNullOrWhiteSpace(reply.Text)
                ? reply.Text.Trim()
                : won
                    ? $"「{battle.Title}」告捷，城墙守军与全城居民合力击退了来犯之敌。"
                    : $"「{battle.Title}」战罢，城防受创，急需修补城墙与安抚民心。";

            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                var entry = new PolisChronicleEntry(_activeSave.Day, _activeSave.Season, won ? $"守城大捷：{battle.Title}" : $"城防血战：{battle.Title}", dispatch);
                _activeSave = _activeSave with { Story = _activeSave.Story with { Chronicle = _activeSave.Story.Entries.Append(entry).TakeLast(24).ToList() } };
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "toast", text = $"史官战报：{dispatch}" });
            });
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _battleReportRunning, 0); }
    }

    private async Task SpawnRumorFromFactAsync(string factTopic)
    {
        try
        {
            var doc = _activeSave;
            if (doc == null) return;
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var prompt = PolisAiDirector.BuildRumorMutationPrompt(BuildWorldFacts(doc), factTopic, _localization.CurrentLanguage);
            var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, null, ct).ConfigureAwait(false);
            var parsed = reply.Status == PolisTalkStatus.Ok ? PolisAiDirector.ParseRumorMutation(reply.Text) : null;
            if (parsed == null) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                var rumor = new PolisRumor($"rm_{Guid.NewGuid().ToString("N")[..6]}", factTopic, parsed.Value.Text, parsed.Value.Sentiment, _activeSave.Day, 1,
                    _citizens.Where(c => c.OnStreet).Take(4).Select(c => c.Id).ToList());
                _activeSave = _activeSave with { Rumors = _activeSave.Rumors.Append(rumor).TakeLast(8).ToList() };
                _dirty = true;
                PushWorldToPage();
            });
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunAthenaChatAsync(string text)
    {
        var doc = _activeSave;
        if (doc == null) return;
        var ct = _sessionCts?.Token ?? CancellationToken.None;
        var lang = _localization.CurrentLanguage;
        var hist = _talkHistory.GetValueOrDefault(PolisRelations.AthenaId, Array.Empty<PolisTalkTurn>());
        var prompt = PolisAdvisorService.BuildStrategicAdvicePrompt(doc, L("Polis.Ui.AthenaName", "雅典娜"), hist, text, lang);

        Enqueue(new { type = "talk", who = PolisRelations.AthenaId, text = "", done = false });
        var reply = await _aiEngine.CompleteAsync(PolisAiTier.Narrative, prompt, visible =>
        {
            Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = PolisRelations.AthenaId, text = visible, done = false }));
        }, ct).ConfigureAwait(false);

        Dispatcher.UIThread.Post(() =>
        {
            var final = reply.Status == PolisTalkStatus.Ok ? reply.Text! : "我正思忖爱琴海上的风向，稍后再与你细说。";
            if (reply.Status == PolisTalkStatus.Ok)
                _talkHistory[PolisRelations.AthenaId] = PolisTalk.Remember(hist, text, final);
            Enqueue(new { type = "talk", who = PolisRelations.AthenaId, text = final, done = true, status = reply.Status.ToString().ToLowerInvariant() });
            UpdateTelemetryBadge();
        });
    }

    private async Task RunCitizenChatAsync(string whoId, string text, bool overheard, bool throughDoor, IReadOnlyDictionary<string, (string? Where, string? Doing)>? states)
    {
        var doc = _activeSave;
        if (doc == null) return;
        var ct = _sessionCts?.Token ?? CancellationToken.None;
        var lang = _localization.CurrentLanguage;
        var now = DateTimeOffset.UtcNow;
        var (speaker, person) = ResolveSpeakerAndPerson(whoId, doc, lang);
        if (speaker == null || person == null) return;

        var rel = PolisRelations.ToYou(person, doc.Relations, now);
        var athenaScore = PolisRelations.ToAthena(person, doc.Relations, now).Score;
        string? doorOutcome = null;
        if (throughDoor)
        {
            var round = _doorRounds.GetValueOrDefault(whoId, 0) + 1;
            _doorRounds[whoId] = round;
            doorOutcome = round < rel.Patience ? "stay" : rel.ComesOut ? "out" : "away";
        }

        var st = states != null && states.TryGetValue(whoId, out var found) ? found : (null, null);
        var isDetained = doc.DetainedUntilDay.TryGetValue(whoId, out var releaseDay) && releaseDay > doc.Day;
        var effectiveWhere = isDetained ? "prison" : st.Where;
        var effectiveDoing = isDetained ? "detained" : st.Doing;
        string? detentionPrompt = null;
        if (isDetained)
        {
            var daysLeft = Math.Max(1, releaseDay - doc.Day);
            detentionPrompt = PolisTalk.IsChinese(lang)
                ? $"【坐牢状态】你因在街头推搡斗殴且无视巡逻卫兵警告，已被逮捕收押在城北「城邦监牢」的铁栅院里，现穿着统一的灰褐色粗麻囚衣，距刑满获释还有 {daysLeft} 天。此刻执政官站在铁栅栏外探视与你说话，你非常清楚自己正在坐牢，言语中必须体现你身处监牢的处境（结合自身脾气：或懊悔认错、或抱怨牢饭与铁栅、或发誓出去不再惹事），切勿假装自己正在城里自由逛街或干活。"
                : $"[IN PRISON] You were arrested by the patrol guard after ignoring warnings during a street fight and are now locked inside the barred yard of the northern Polis Prison wearing coarse prisoner garb, with {daysLeft} day(s) remaining. The Archon is speaking to you from outside the bars. You clearly know you are in jail—reflect your imprisonment in character and never pretend you are walking free.";
        }
        var moment = PolisTalk.MomentText(new PolisMoment(doc.HourOfDay, doc.Weather, effectiveWhere, effectiveDoing), _citizensById.TryGetValue(whoId, out var c0) ? c0.Trade : null, lang);
        var mem = doc.CitizenMemories.FirstOrDefault(m => m.CitizenId == whoId);
        var memText = mem is { RecentNotes.Count: > 0 } ? $"你最近记挂的事：{string.Join("；", mem.RecentNotes)}" : null;

        var ctx = new PolisTalkContext(
            Attitude: PolisTalk.AttitudeText(rel.Band, lang),
            AthenaRegard: PolisTalk.AthenaRegardText(PolisRelations.BandOf(athenaScore), lang),
            Door: doorOutcome,
            Moment: moment,
            PersonalMemory: memText,
            Night: PolisWorldSimulation.IsNightHour(doc.HourOfDay),
            Detention: detentionPrompt);

        var hist = _talkHistory.GetValueOrDefault(whoId, Array.Empty<PolisTalkTurn>());
        var userLine = overheard ? PolisTalk.Overheard(text, lang) : text;
        var prompt = PolisTalk.BuildChat(BuildWorldFacts(doc), speaker, ctx, hist, userLine, lang);

        Enqueue(new { type = "talk", who = whoId, text = "", done = false, door = doorOutcome });
        var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, visible =>
        {
            Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = whoId, text = visible, done = false, door = doorOutcome }));
        }, ct).ConfigureAwait(false);

        Dispatcher.UIThread.Post(() =>
        {
            var final = reply.Status == PolisTalkStatus.Ok ? reply.Text! : "我一时走了神，改日再聊吧。";
            if (reply.Status == PolisTalkStatus.Ok && _activeSave != null && _activeSave.SlotId == doc.SlotId)
            {
                _talkHistory[whoId] = PolisTalk.Remember(hist, text, final);
                var ev = doorOutcome == "away" ? PolisRelationEvent.SentAway : overheard ? PolisRelationEvent.Overheard : PolisRelationEvent.Chat;
                _activeSave = _activeSave with { Relations = PolisRelations.RecordPlayerEvent(_activeSave.Relations, whoId, ev, DateTimeOffset.UtcNow) };
                _dirty = true;
                PushRelationsToPage();
            }
            Enqueue(new { type = "talk", who = whoId, text = final, done = true, status = reply.Status.ToString().ToLowerInvariant(), door = reply.Status == PolisTalkStatus.Ok ? doorOutcome : "stay" });
            UpdateTelemetryBadge();
        });
    }

    private async Task RunChorusAsync(string text, IReadOnlyList<string> speakers, IReadOnlyDictionary<string, (string? Where, string? Doing)>? states)
    {
        _chorusCts?.Cancel();
        _chorusCts?.Dispose();
        _chorusCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts?.Token ?? CancellationToken.None);
        var ct = _chorusCts.Token;
        var doc = _activeSave;
        if (doc == null || speakers.Count == 0) return;

        var spoke = new List<string>();
        var earlier = new List<(string Name, string Text, string? Ties)>();
        var lang = _localization.CurrentLanguage;
        var world = BuildWorldFacts(doc);
        var now = DateTimeOffset.UtcNow;

        try
        {
            for (var i = 0; i < speakers.Count; i++)
            {
                var id = speakers[i];
                var (speaker, person) = ResolveSpeakerAndPerson(id, doc, lang);
                if (speaker == null || person == null) break;
                var rel = PolisRelations.ToYou(person, doc.Relations, now);
                var st = states != null && states.TryGetValue(id, out var found) ? found : (null, null);
                var ctx = new PolisTalkContext(
                    Attitude: PolisTalk.AttitudeText(rel.Band, lang),
                    Moment: PolisTalk.MomentText(new PolisMoment(doc.HourOfDay, doc.Weather, st.Where, st.Doing), null, lang),
                    Night: world.Night);

                var prompt = i == 0
                    ? PolisTalk.BuildChat(world, speaker, ctx, _talkHistory.GetValueOrDefault(id, Array.Empty<PolisTalkTurn>()), PolisTalk.Overheard(text, lang), lang)
                    : PolisTalk.BuildChorusLine(world, speaker, ctx, text, earlier, lang);

                Enqueue(new { type = "talk", who = id, text = "", done = false });
                var reply = await _aiEngine.CompleteAsync(PolisAiTier.Fast, prompt, visible =>
                {
                    Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = id, text = visible, done = false }));
                }, ct).ConfigureAwait(false);

                if (reply.Status != PolisTalkStatus.Ok) break;
                spoke.Add(id);
                earlier.Add((speaker.Name, reply.Text!, null));
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeSave != null && _activeSave.SlotId == doc.SlotId)
                    {
                        _activeSave = _activeSave with { Relations = PolisRelations.RecordPlayerEvent(_activeSave.Relations, id, PolisRelationEvent.Overheard, DateTimeOffset.UtcNow) };
                        _dirty = true;
                    }
                    Enqueue(new { type = "talk", who = id, text = reply.Text!, done = true, status = "ok" });
                });
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                Enqueue(new { type = "chorus-end", who = speakers, spoke, status = spoke.Count > 0 ? "ok" : "failed" });
                PushRelationsToPage();
            });
        }
    }

    private async Task RunAmbientChatAsync(string idA, string idB, IReadOnlyDictionary<string, (string? Where, string? Doing)>? states)
    {
        var doc = _activeSave;
        if (doc == null) return;
        var pairKey = string.CompareOrdinal(idA, idB) < 0 ? $"{idA}|{idB}" : $"{idB}|{idA}";
        // 允许城中最多 3 组街头对话同时并发！
        lock (_activeAmbientPairs)
        {
            if (_activeAmbientPairs.Count >= 3 || !_activeAmbientPairs.Add(pairKey))
            {
                Enqueue(new { type = "ambient-end", a = idA, b = idB, status = "busy" });
                return;
            }
        }

        try
        {
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var lang = _localization.CurrentLanguage;
            var world = BuildWorldFacts(doc);
            var (spA, pA) = ResolveSpeakerAndPerson(idA, doc, lang);
            var (spB, pB) = ResolveSpeakerAndPerson(idB, doc, lang);
            if (spA == null || spB == null || pB == null) return;

            var now = DateTimeOffset.UtcNow;
            var tiesA = idA == PolisRelations.AthenaId ? null : pA != null ? PolisTalk.TiesText(PolisRelations.BandOf(PolisRelations.Between(pA, pB, doc.Relations, now)), spB.Name, lang) : null;
            var tiesB = idA == PolisRelations.AthenaId
                ? PolisTalk.AthenaRegardText(PolisRelations.BandOf(PolisRelations.ToAthena(pB, doc.Relations, now).Score), lang)
                : pA != null ? PolisTalk.TiesText(PolisRelations.BandOf(PolisRelations.Between(pB, pA, doc.Relations, now)), spA.Name, lang) : null;

            var promptA = PolisTalk.BuildAmbientLine(world, spA, spB, null, lang, tiesA);
            Enqueue(new { type = "talk", who = idA, text = "", done = false });
            var repA = await _aiEngine.CompleteAsync(PolisAiTier.Fast, promptA, v =>
                Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = idA, text = v, done = false })), ct).ConfigureAwait(false);
            if (repA.Status != PolisTalkStatus.Ok) return;

            Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = idA, text = repA.Text!, done = true, status = "ok" }));

            var promptB = PolisTalk.BuildAmbientLine(world, spB, spA, repA.Text, lang, tiesB);
            Enqueue(new { type = "talk", who = idB, text = "", done = false });
            var repB = await _aiEngine.CompleteAsync(PolisAiTier.Fast, promptB, v =>
                Dispatcher.UIThread.Post(() => Enqueue(new { type = "talk", who = idB, text = v, done = false })), ct).ConfigureAwait(false);
            if (repB.Status != PolisTalkStatus.Ok) return;

            Dispatcher.UIThread.Post(() =>
            {
                Enqueue(new { type = "talk", who = idB, text = repB.Text!, done = true, status = "ok" });
                if (_activeSave != null && _activeSave.SlotId == doc.SlotId)
                {
                    _activeSave = _activeSave with { Relations = PolisRelations.RecordPairDelta(_activeSave.Relations, idA, idB, 1.5, 1.5, DateTimeOffset.UtcNow) };
                    _dirty = true;
                    PushRelationsToPage();
                }
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_activeAmbientPairs) _activeAmbientPairs.Remove(pairKey);
            Dispatcher.UIThread.Post(() => Enqueue(new { type = "ambient-end", a = idA, b = idB, status = "ok" }));
        }
    }

    private void HandleKnock(IReadOnlyList<string> heard)
    {
        if (_activeSave == null) return;
        var now = DateTimeOffset.UtcNow;
        var ledger = _activeSave.Relations;
        var pestered = new List<string>();
        var ignoring = new List<string>();
        var answering = new List<string>();

        foreach (var id in heard)
        {
            _doorRounds.Remove(id);
            if (PolisRelations.IsIgnoring(ledger, id, now))
            {
                ignoring.Add(id);
                continue;
            }
            if (PolisRelations.IsPestering(ledger, id, now))
            {
                ledger = PolisRelations.RecordPlayerEvent(ledger, id, PolisRelationEvent.Pestered, now);
                pestered.Add(id);
            }
            else
            {
                ledger = PolisRelations.RecordPlayerEvent(ledger, id, PolisRelationEvent.Knock, now);
                answering.Add(id);
            }
        }
        _activeSave = _activeSave with { Relations = ledger };
        _dirty = true;
        PushRelationsToPage();
        Enqueue(new { type = "knock-reply", who = answering, pestered, ignoring });
    }

    private void HandleCallOut(string id)
    {
        if (_activeSave == null || !_citizensById.TryGetValue(id, out var c)) return;
        var now = DateTimeOffset.UtcNow;
        var person = ToRelationPerson(c, _activeSave);
        var rel = PolisRelations.ToYou(person, _activeSave.Relations, now);
        var ok = rel.Opens && !PolisRelations.IsIgnoring(_activeSave.Relations, id, now);
        _activeSave = _activeSave with
        {
            Relations = PolisRelations.RecordPlayerEvent(_activeSave.Relations, id, ok ? PolisRelationEvent.CalledOut : PolisRelationEvent.Refused, now)
        };
        _dirty = true;
        PushRelationsToPage();
        Enqueue(new { type = "call-out-reply", who = id, @out = ok });
    }

    private async Task GenerateChronicleAsync()
    {
        if (_activeSave == null || Interlocked.CompareExchange(ref _chronicleRunning, 1, 0) != 0) return;
        try
        {
            var doc = _activeSave;
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            var prompt = PolisStoryAndChronicleService.BuildV2ChroniclePrompt(doc, _localization.CurrentLanguage);
            var reply = await _aiEngine.CompleteAsync(PolisAiTier.Narrative, prompt, null, ct).ConfigureAwait(false);
            var text = reply.Status == PolisTalkStatus.Ok
                ? reply.Text!
                : $"「{doc.CityName}」历经 {doc.Day} 日风雨，已铸就属于凡人与雅典娜共同的荣光。";
            Dispatcher.UIThread.Post(() =>
            {
                if (_activeSave == null || _activeSave.SlotId != doc.SlotId) return;
                _activeSave = _activeSave with { Story = _activeSave.Story with { FinalChronicleNarrative = text } };
                _dirty = true;
                PushWorldToPage();
                Enqueue(new { type = "chronicle", title = $"《{_activeSave.CityName}编年史》", ethos = _activeSave.Story.Ethos, text, entries = _activeSave.Story.Entries });
                _ = AutoSaveIfDirtyAsync();
            });
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _chronicleRunning, 0); }
    }

    // —— 数据推送至 Three.js ——

    private void PushInitToPage()
    {
        var tables = PolisLocale.BuildTables(L);
        var zh = PolisTalk.IsChinese(_localization.CurrentLanguage);
        var catalog = PolisBuildings.Catalog.Select(s => new
        {
            kind = s.Slug,
            name = zh ? s.ZhName : s.EnName,
            desc = zh ? s.ZhDesc : s.EnDesc,
            silver = s.SilverCost,
            timber = s.TimberCost,
            stone = s.StoneCost,
            housing = s.HousingCapacity,
            dailySilver = s.DailySilver,
            dailyFood = s.DailyFood,
            dailyCrafts = s.DailyCrafts,
            defense = s.DefenseBonus
        }).ToList();
        var decrees = PolisDecrees.Catalog.Select(d => new
        {
            id = d.Id,
            title = zh ? d.ZhTitle : d.EnTitle,
            summary = zh ? d.ZhSummary : d.EnSummary
        }).ToList();

        var catalogV2 = PolisBuildingCatalog.All.Select(s => new
        {
            type = s.Slug,
            category = s.Category.ToString().ToLowerInvariant(),
            name = zh ? s.ZhName : s.EnName,
            desc = zh ? s.ZhDesc : s.EnDesc,
            width = s.WidthM,
            depth = s.DepthM,
            maxLevel = PolisBuildingCatalog.MaxLevel,
            requiresCoast = s.RequiresCoast,
            requiresNearNode = s.RequiresNearNode?.ToString().ToLowerInvariant(),
            fertileBonus = s.FertileBonus,
            isFortification = s.IsFortification,
            isUnique = s.IsUnique,
            housing = s.HousingLv1,
            workers = s.WorkerSlotsLv1,
            storage = s.StorageCapacityLv1,
            primaryOutput = s.PrimaryOutput?.ToString().ToLowerInvariant(),
            outputPerWorkerPerDay = s.OutputPerWorkerPerDay,
            radius = s.ServiceRadiusM,
            appeal = s.AppealImpact,
            defense = s.DefensePower,
            politicalCost = s.PoliticalCost,
            cost = new
            {
                timber = s.TimberCost,
                stone = s.StoneCost,
                metal = s.MetalCost,
                silver = s.SilverCost
            }
        }).ToList();

        var policyCatalogV2 = PolisPolicyCatalog.All.Select(p => new
        {
            id = p.Id,
            domain = p.Domain,
            title = p.ZhTitle,
            summary = p.ZhSummary,
            prosCons = p.ZhProsCons,
            politicalCost = p.PoliticalCost,
            resourceCost = p.ResourceCost.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
            factionDeltas = p.FactionApprovalDeltas.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
            moraleDelta = p.MoraleImmediateDelta
        }).ToList();

        var manifest = _assetStore.LoadManifest();
        Enqueue(new
        {
            type = "init",
            lang = _localization.CurrentLanguage,
            tables,
            buildingCatalog = catalog,
            buildingCatalogV2 = catalogV2,
            policyCatalogV2,
            decreeCatalog = decrees,
            assets = manifest.Assets.ToDictionary(
                k => k.Key,
                v => new
                {
                    model = v.Value.Model,
                    scale = v.Value.Scale,
                    rotateY = v.Value.RotateY,
                    offset = v.Value.Offset,
                    animations = v.Value.Animations,
                    rig = v.Value.Rig
                })
        });
        PushSettingsToPage(open: false);
    }

    private void PushSettingsToPage(bool open, string? feedback = null, bool feedbackIsError = false, bool closeOnSuccess = false)
    {
        var settings = _settingsStore.Load();
        var providers = _configuration.Current.AiModels.Providers.Select(p => new
        {
            id = p.Id,
            name = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName,
            models = p.Models
                .Where(m => m.IsAvailable && !string.IsNullOrWhiteSpace(m.Id))
                .Select(m => m.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList()
        }).ToList();

        var check = _aiEngine.ValidateConfiguration();
        Enqueue(new
        {
            type = "settings-state",
            open,
            closeOnSuccess,
            isReady = check.IsReady,
            fastProviderId = settings.FastRole.ProviderId,
            fastModel = settings.FastRole.Model,
            fastMaxConcurrency = settings.EffectiveFastConcurrency,
            narrativeProviderId = settings.NarrativeRole.ProviderId,
            narrativeModel = settings.NarrativeRole.Model,
            defaultTimeScale = settings.EffectiveTimeScale,
            aiAutonomyLevel = settings.AiAutonomyLevel,
            difficulty = settings.Difficulty,
            graphicsQuality = settings.GraphicsQuality,
            defaultCameraMode = settings.DefaultCameraMode,
            fastError = check.FastError,
            narrativeError = check.NarrativeError,
            feedback = feedback ?? string.Empty,
            feedbackIsError,
            providers
        });
    }

    private void PushFullStateToPage()
    {
        if (_activeSave == null) return;
        PushWorldToPage();
        PushCitizensAndRelationsToPage();
    }

    private void PushWorldToPage()
    {
        if (_activeSave == null) return;
        var doc = _activeSave;
        Enqueue(new
        {
            type = "world",
            slotId = doc.SlotId,
            cityName = doc.CityName,
            seed = doc.Seed,
            day = doc.Day,
            hour = doc.HourOfDay,
            season = doc.Season.ToString().ToLowerInvariant(),
            weather = doc.Weather.ToString().ToLowerInvariant(),
            timeScale = _timeScale,
            resources = doc.Resources,
            politicalPower = doc.PoliticalPower,
            maxPolicySlots = PoliticsEngine.ComputeMaxPolicySlots(doc.Map),
            domesticOrder = DomesticOrderEngine.Evaluate(doc),
            militaryStance = doc.MilitaryStance,
            fleet = doc.Fleet,
            activeSiege = doc.ActiveSiege,
            cameraMode = doc.CameraMode,
            mapV2 = BuildMapV2Payload(doc),
            factions = doc.Factions.ToDictionary(k => k.Key.ToString().ToLowerInvariant(), v => v.Value),
            activeDecrees = doc.ActiveDecrees,
            merchantShip = doc.MerchantShip,
            onboarding = new { step = doc.Onboarding.Step, completed = doc.Onboarding.Completed, hint = BuildOnboardingOrActHint(doc) },
            story = new { act = doc.Story.Act, ethos = doc.Story.Ethos, endingUnlocked = doc.Story.EndingUnlocked, endlessMode = doc.Story.EndlessMode, hasChronicle = !string.IsNullOrEmpty(doc.Story.FinalChronicleNarrative), entries = doc.Story.Entries.TakeLast(12).ToList() },
            plots = doc.Plots.Select(p => new
            {
                id = p.PlotId,
                x = p.X,
                z = p.Z,
                order = p.Order,
                condition = p.Condition.ToString().ToLowerInvariant(),
                kind = p.Kind.HasValue ? PolisBuildings.SpecOf(p.Kind.Value).Slug : null,
                targetKind = p.TargetKind.HasValue ? PolisBuildings.SpecOf(p.TargetKind.Value).Slug : null,
                level = p.Level,
                progress = p.ConstructionProgress,
                health = p.Health,
                name = p.CustomName ?? (p.Kind.HasValue ? PolisBuildings.SpecOf(p.Kind.Value).ZhName : "待建空地")
            }).ToList(),
            events = doc.Events.Where(e => !e.Resolved).ToList(),
            rumors = doc.Rumors.TakeLast(6).ToList(),
            conflicts = doc.Conflicts.Where(c => !c.Resolved || c.StartedDay >= doc.Day - 1).TakeLast(8).ToList(),
            player = doc.Player
        });
    }

    private void PushCitizensAndRelationsToPage()
    {
        if (_activeSave == null) return;
        var doc = _activeSave;
        var zh = PolisTalk.IsChinese(_localization.CurrentLanguage);
        var census = PolisCitizens.Census(_citizens, _guards);
        object ProjectCitizen(PolisCitizen c)
        {
            var t = PolisTrades.ByKey(c.Trade);
            var mem = doc.CitizenMemories.FirstOrDefault(m => m.CitizenId == c.Id);
            return new
            {
                id = c.Id,
                seed = c.Seed,
                female = c.Female,
                name = _citizenNamesById[c.Id],
                home = c.Home,
                homeName = c.HomeName,
                age = c.Age.ToString().ToLowerInvariant(),
                trade = c.Trade,
                tradeName = zh ? t.Zh : t.En,
                workSlot = c.WorkSlot,
                temper = PolisTalk.TemperamentName(c.Seed, _localization.CurrentLanguage),
                nightOwl = c.NightOwl,
                faction = c.Faction.ToString().ToLowerInvariant(),
                detained = doc.DetainedUntilDay.ContainsKey(c.Id),
                mood = mem?.Mood ?? "calm",
                goal = mem?.CurrentGoal ?? "work"
            };
        }

        var residents = PolisResidents.All.Select(kind =>
        {
            var slug = PolisResidents.Slug(kind);
            var entry = PolisLocale.Residents.First(r => r.Kind == slug);
            var trade = L(entry.NameKey, entry.NameFallback);
            var greek = L(entry.GreekKey, entry.GreekFallback);
            var intros = L(entry.IntroKey, entry.IntroFallback).Split('|', StringSplitOptions.RemoveEmptyEntries);
            return new
            {
                kind = slug,
                name = greek,
                trade,
                greekName = greek,
                met = doc.MetResidents.Contains(slug, StringComparer.Ordinal),
                intro = intros.Length > 0 ? intros[doc.Day % intros.Length] : ""
            };
        }).ToList();

        Enqueue(new
        {
            type = "citizens",
            street = _citizens.Where(c => c.OnStreet).Select(ProjectCitizen).ToList(),
            indoors = _citizens.Where(c => !c.OnStreet).Select(ProjectCitizen).ToList(),
            guards = _guards.Select(g => new { id = g.Id, name = g.Name, role = g.Role, seed = g.Seed, station = g.StationId, x = g.HomeX, z = g.HomeZ }).ToList(),
            residents,
            census = new { total = census.Total, street = census.OnStreet, indoors = census.Indoors, guards = census.Guards, archers = census.WallArchers }
        });

        PushRelationsToPage();
    }

    private void PushRelationsToPage()
    {
        if (_activeSave == null) return;
        var doc = _activeSave;
        var now = DateTimeOffset.UtcNow;
        var you = new Dictionary<string, object>(StringComparer.Ordinal);
        var athena = new Dictionary<string, object>(StringComparer.Ordinal);
        var people = new List<PolisRelationPerson>();

        foreach (var c in _citizens)
        {
            var p = ToRelationPerson(c, doc);
            people.Add(p);
            var v = PolisRelations.ToYou(p, doc.Relations, now);
            you[p.Id] = new { score = v.Score, band = PolisRelations.BandKey(v.Band), patience = v.Patience, opens = v.Opens, comesOut = v.ComesOut, why = v.Why, talk = PolisRelations.Talkativeness[Math.Clamp(p.Temperament, 0, PolisRelations.Talkativeness.Count - 1)] };
            var a = PolisRelations.ToAthena(p, doc.Relations, now);
            athena[p.Id] = new { score = a.Score, band = PolisRelations.BandKey(PolisRelations.BandOf(a.Score)), why = a.Why };
        }
        foreach (var rk in PolisResidents.All)
        {
            var p = PolisRelations.ResidentPerson(rk, doc.Resources.Morale);
            people.Add(p);
            var v = PolisRelations.ToYou(p, doc.Relations, now);
            you[p.Id] = new { score = v.Score, band = PolisRelations.BandKey(v.Band), patience = v.Patience, opens = v.Opens, comesOut = v.ComesOut, why = v.Why, talk = 0.65 };
            var a = PolisRelations.ToAthena(p, doc.Relations, now);
            athena[p.Id] = new { score = a.Score, band = PolisRelations.BandKey(PolisRelations.BandOf(a.Score)), why = a.Why };
        }

        var streetSet = people.Where(p => p.IsResident || (_citizensById.TryGetValue(p.Id, out var c) && c.OnStreet)).ToList();
        var pairs = new List<object[]>();
        for (var i = 0; i < streetSet.Count; i++)
        {
            for (var j = i + 1; j < streetSet.Count; j++)
            {
                var ab = PolisRelations.Between(streetSet[i], streetSet[j], doc.Relations, now);
                var ba = PolisRelations.Between(streetSet[j], streetSet[i], doc.Relations, now);
                if (Math.Abs(ab) >= 18 || Math.Abs(ba) >= 18)
                    pairs.Add(new object[] { streetSet[i].Id, streetSet[j].Id, ab, ba });
            }
        }
        Enqueue(new { type = "relations", you, athena, pairs });
    }

    // —— 辅助方法 ——

    private void RebuildCitizens()
    {
        if (_activeSave == null) return;
        _citizens = PolisCitizens.Derive(_activeSave);
        _guards = PolisCitizens.DeriveGuards(_activeSave);
        _citizensById.Clear();
        _citizenNamesById.Clear();
        var male = L("Polis.Citizen.NamesMale", PolisLocale.Citizen.First(c => c.JsKey == "namesMale").Fallback);
        var female = L("Polis.Citizen.NamesFemale", PolisLocale.Citizen.First(c => c.JsKey == "namesFemale").Fallback);
        var nth = L("Polis.Citizen.NameNth", "{0}（{1}）");
        foreach (var c in _citizens)
        {
            _citizensById[c.Id] = c;
            _citizenNamesById[c.Id] = PolisCitizens.NameFor(c, male, female, nth);
        }
    }

    private PolisRelationPerson ToRelationPerson(PolisCitizen c, PolisSaveDocument doc)
    {
        var plot = doc.Plots.FirstOrDefault(p => p.PlotId == c.PlotId);
        return PolisRelations.CitizenPerson(c, plot?.Condition ?? PolisPlotCondition.Healthy, doc.Resources.Morale);
    }

    private (PolisSpeaker? Speaker, PolisRelationPerson? Person) ResolveSpeakerAndPerson(string id, PolisSaveDocument doc, string lang)
    {
        if (id == PolisRelations.AthenaId)
            return (PolisTalk.AthenaSpeaker(L("Polis.Ui.AthenaName", "雅典娜"), lang), null);

        if (id.StartsWith(PolisIntents.ResidentSpeakerPrefix, StringComparison.Ordinal)
            && PolisResidents.TryParse(id[PolisIntents.ResidentSpeakerPrefix.Length..], out var rk))
        {
            var entry = PolisLocale.Residents.First(r => r.Kind == PolisResidents.Slug(rk));
            var trade = L(entry.NameKey, entry.NameFallback);
            var greek = L(entry.GreekKey, entry.GreekFallback);
            var persona = L(entry.PersonaKey, entry.PersonaFallback);
            var sp = new PolisSpeaker(greek, PolisResidents.IsFemale(rk), PolisResidents.AgeOf(rk), new PolisPersona(trade, "", "", ""), "", Portrait: persona);
            return (sp, PolisRelations.ResidentPerson(rk, doc.Resources.Morale));
        }

        if (_citizensById.TryGetValue(id, out var c))
        {
            var housemates = _citizens.Count(o => o.PlotId == c.PlotId) - 1;
            var sp = new PolisSpeaker(_citizenNamesById[id], c.Female, c.Age, PolisTalk.PersonaFor(c.Seed, c.Trade, lang), PolisTalk.HomeText(c, housemates, lang));
            return (sp, ToRelationPerson(c, doc));
        }
        return (null, null);
    }

    private static object BuildMapV2Payload(PolisSaveDocument doc)
    {
        var m = doc.Map;
        var econ = LogisticsAndLaborEngine.Summarize(m);
        return new
        {
            territoryRadiusM = m.TerritoryRadiusM,
            floodLevel = m.FloodLevel,
            totalStorageCapacity = econ.StorageCapacity,
            economy = new
            {
                population = econ.Population,
                housingCapacity = econ.HousingCapacity,
                employed = econ.EmployedWorkers,
                workerSlots = econ.TotalWorkerSlots,
                idleLaborers = econ.IdleLaborers,
                activeHaulers = econ.ActiveHaulers,
                storageUsed = econ.StorageUsed,
                storageCapacity = econ.StorageCapacity,
                pausedFullBuildings = econ.PausedFullBuildings
            },
            warehouseStock = new
            {
                food = m.TotalAvailableInWarehouses(PolisResourceType.Food),
                timber = m.TotalAvailableInWarehouses(PolisResourceType.Timber),
                stone = m.TotalAvailableInWarehouses(PolisResourceType.Stone),
                metal = m.TotalAvailableInWarehouses(PolisResourceType.Metal),
                crafts = m.TotalAvailableInWarehouses(PolisResourceType.Crafts),
                silver = m.TotalAvailableInWarehouses(PolisResourceType.Silver)
            },
            buildings = m.Buildings.Select(b =>
            {
                var spec = PolisBuildingCatalog.SpecOf(b.Type);
                return new
                {
                    id = b.Id,
                    type = spec.Slug,
                    category = spec.Category.ToString().ToLowerInvariant(),
                    name = b.CustomName,
                    x = b.X,
                    z = b.Z,
                    rotationDeg = b.RotationDeg,
                    width = spec.WidthM,
                    depth = spec.DepthM,
                    condition = b.Condition.ToString().ToLowerInvariant(),
                    level = b.Level,
                    targetLevel = b.TargetLevel,
                    maxLevel = PolisBuildingCatalog.MaxLevel,
                    progress = b.BuildProgress,
                    health = b.Health,
                    onFire = b.OnFire,
                    fireIntensity = b.FireIntensity,
                    workersAssigned = econ.WorkersByBuilding.GetValueOrDefault(b.Id, 0),
                    assignedWorkers = econ.WorkersByBuilding.GetValueOrDefault(b.Id, 0),
                    workerSlots = spec.WorkerSlotsAtLevel(Math.Max(1, b.Level)),
                    storageCap = spec.StorageCapacityAtLevel(Math.Max(1, b.Level)),
                    storage = b.LocalStorage.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
                    siteMaterials = b.SiteMaterials.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
                    repairCost = spec.RepairCostDict(fromBurned: b.Condition is PolisBuildingCondition.Ruin or PolisBuildingCondition.Burned)
                        .ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
                    upgradeCost = b.Level < PolisBuildingCatalog.MaxLevel
                        ? spec.UpgradeCostDict(Math.Max(1, b.Level)).ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value)
                        : new Dictionary<string, int>(),
                    salvageYield = spec.RuinSalvageDict().ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value)
                };
            }).ToList(),
            roads = m.Roads.Select(r => new
            {
                gx = r.GX,
                gz = r.GZ,
                kind = r.Kind.ToString().ToLowerInvariant(),
                wrecked = r.Wrecked
            }).ToList(),
            walls = m.Walls.Select(w => new
            {
                id = w.Id,
                type = w.Type switch
                {
                    PolisBuildingType.WallGate => "wall_gate",
                    PolisBuildingType.WatchTower => "watch_tower",
                    PolisBuildingType.WallStair => "wall_stair",
                    _ => "wall_segment"
                },
                x = w.X,
                z = w.Z,
                rotationDeg = w.RotationDeg,
                length = w.LengthM,
                level = w.Level,
                condition = w.Condition.ToString().ToLowerInvariant(),
                health = w.Health,
                gateClosed = w.GateClosed,
                repairCost = PolisWallTopology.RepairCostFor(w).ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
                upgradeCost = w.Level < PolisWallTopology.MaxWallLevel
                    ? PolisWallTopology.UpgradeCostFor(w).ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value)
                    : new Dictionary<string, int>()
            }).ToList(),
            floodPuddles = m.FloodPuddles.Select(p => new
            {
                id = p.Id,
                x = p.X,
                z = p.Z,
                rx = p.RadiusX,
                rz = p.RadiusZ,
                waterLevel = p.WaterLevel,
                drainCost = new { timber = 4, stone = 2 }
            }).ToList(),
            resourceNodes = m.ResourceNodes.Select(n => new
            {
                id = n.Id,
                kind = n.Kind.ToString().ToLowerInvariant(),
                x = n.X,
                z = n.Z,
                radius = n.RadiusM,
                remaining = n.Remaining,
                maxCapacity = n.MaxCapacity
            }).ToList(),
            livingCitizens = m.LivingCitizens.Select(c => new
            {
                id = c.Id,
                seed = c.Seed,
                name = c.Name,
                female = c.Female,
                age = c.Age.ToString().ToLowerInvariant(),
                homeId = c.HomeBuildingId,
                workId = c.WorkplaceBuildingId,
                role = c.Role,
                faction = c.Faction.ToString().ToLowerInvariant(),
                health = c.Health,
                hunger = c.Hunger,
                morale = c.Morale,
                mood = c.Mood,
                goal = c.CurrentGoal,
                carryingResource = c.CarryingResource?.ToString().ToLowerInvariant(),
                carryingAmount = c.CarryingAmount
            }).ToList()
        };
    }

    private PolisWorldFacts BuildWorldFacts(PolisSaveDocument doc)
    {
        var zh = PolisTalk.IsChinese(_localization.CurrentLanguage);
        var decreeNames = doc.ActiveDecrees.Select(PolisDecrees.Find).Where(d => d != null).Select(d => zh ? d!.ZhTitle : d!.EnTitle).ToList();
        var buildingNames = doc.Map.Buildings.Where(b => b.IsOperational).Select(b => b.CustomName).ToList();
        var rumors = doc.Rumors.TakeLast(4).Select(r => r.Text).ToList();
        return new PolisWorldFacts(doc.CityName, doc.Day, doc.HourOfDay, doc.Season, doc.Weather, _citizens.Count, doc.Resources, doc.Story.Act, decreeNames, buildingNames, rumors);
    }

    private static string BuildOnboardingOrActHint(PolisSaveDocument doc)
    {
        if (!doc.Onboarding.Completed)
        {
            return doc.Onboarding.Step switch
            {
                0 => "① 查看洪灾后的城邦现况，或向雅典娜请教初期复兴策略",
                1 => "② 清理灾后废墟回收建材，并规划建造第一批民生与仓储设施",
                _ => "③ 在政务面板中消耗政治点数与物资颁布首项城邦政策"
            };
        }
        return doc.Story.Act switch
        {
            1 => "第一幕·灾后立城：清墟排水、安居垦荒、恢复粮仓与城防",
            2 => "第二幕·兴邦之路：扩张海贸、平衡民意政策、防范内外袭扰",
            3 => "第三幕·定鼎纪元：击退海陆强敌，铸就永垂青史的爱琴海强邦",
            _ => "无尽纪元：自由规划、颁布法典、治理永不落幕的爱琴海城邦"
        };
    }

    private string BuildBannerText(PolisSaveDocument doc)
    {
        var hh = (int)Math.Floor(doc.HourOfDay) % 24;
        var mm = (int)Math.Floor((doc.HourOfDay - Math.Floor(doc.HourOfDay)) * 60);
        var season = PolisTalk.SeasonName(doc.Season, true);
        var weather = PolisTalk.WeatherName(doc.Weather, true);
        return $"{doc.CityName} · 第 {doc.Day} 日 {hh:00}:{mm:00} · {season} · {weather}";
    }

    private void UpdateTelemetryBadge()
    {
        if (!IsModelReady)
        {
            AiTelemetryBadge = "未配置模型（游戏已锁定）";
            return;
        }
        var t = _aiEngine.GetTelemetry();
        AiTelemetryBadge = $"AI 活跃 · 并发 {t.FastInFlight}/{t.FastMaxConcurrency} · 累计 {t.TotalFastCalls + t.TotalNarrativeCalls}";
    }

    private void Enqueue(object message)
    {
        if (_disposed) return;
        _outbox.Add(message);
    }

    private void FlushOutbox()
    {
        if (_page == null || _outbox.Count == 0) return;
        var batch = _outbox.ToArray();
        _outbox.Clear();
        var json = JsonSerializer.Serialize(batch, PageJson);
        var script = $"window.polis && window.polis.receive({JsonSerializer.Serialize(json)})";
        _ = InvokeScriptSafeAsync(_page, script);
    }

    private async Task InvokeScriptSafeAsync(IPolisPageChannel page, string script)
    {
        try { await page.InvokeScriptAsync(script).ConfigureAwait(false); }
        catch (Exception ex) { _logger.Debug(ex, "Polis script push failed"); }
    }

    private void StartReadyTimeout()
    {
        _readyTimer?.Stop();
        _readyTimer = new DispatcherTimer(ReadyTimeout, DispatcherPriority.Background, (_, _) =>
        {
            _readyTimer?.Stop();
            if (PageState == PolisPageState.Loading)
                FailPage(PolisFailureStage.Timeout, "城邦页面响应超时", "Timed out waiting for page ready intent.");
        });
        _readyTimer.Start();
    }

    private void FailPage(PolisFailureStage stage, string title, string details)
    {
        _readyTimer?.Stop();
        PageState = PolisPageState.Failed;
        FailureTitle = title;
        FailureMessage = $"故障阶段：{stage}。你可以点击重试，或通过左上角切换回其他模式。";
        FailureDetails = details;
        PageUrl = null;
        _logger.Warning("Polis failure ({Stage}): {Title} - {Details}", stage, title, details);
    }

    private async Task AutoSaveIfDirtyAsync()
    {
        if (!_dirty || _activeSave == null) return;
        _dirty = false;
        try { await _saveStore.SaveSlotAsync(_activeSave, _citizens.Count).ConfigureAwait(false); }
        catch (Exception ex) { _logger.Warning(ex, "Failed to auto-save polis slot {Slot}", _activeSave.SlotId); }
    }

    private void CancelSessionAi()
    {
        _chorusCts?.Cancel();
        _chorusCts?.Dispose();
        _chorusCts = null;
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;
    }

    private void OnAppConfigSaved(object? sender, AppConfig e)
        => Dispatcher.UIThread.Post(() =>
        {
            RefreshProvidersAndSettings();
            if (PageState == PolisPageState.Ready)
                PushSettingsToPage(open: false);
        });

    private void OnLanguageChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => { if (PageState == PolisPageState.Ready) PushInitToPage(); });

    private string L(string key, string fallback)
    {
        var value = _localization.GetString(key);
        return string.IsNullOrEmpty(value) || value == key ? fallback : value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configuration.CurrentChanged -= OnAppConfigSaved;
        _localization.LanguageChanged -= OnLanguageChanged;
        StopSimulationTimers();
        _flushTimer.Stop();
        _readyTimer?.Stop();
        CancelSessionAi();
    }
}
