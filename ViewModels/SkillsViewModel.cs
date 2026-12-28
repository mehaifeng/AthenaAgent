using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Models.Skills;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>Skill catalogue and ClawHub marketplace page.</summary>
public partial class SkillsViewModel : ViewModelBase, IDisposable
{
    private readonly ISkillCatalogService? _catalog;
    private readonly IConfigService? _configService;
    private readonly IWorkspaceService? _workspaceService;
    private readonly ILocalizationService? _localization;
    private readonly IUserInteractionService? _userInteraction;
    private readonly ISkillMarketplaceService? _marketplace;
    private readonly ISkillUsabilityService? _usabilityService;
    private readonly IExternalUrlOpener? _urlOpener;
    private AppConfigurationSession? _configurationSession;
    private bool _disposed;
    private int _lastActiveCount;
    private int _lastDisabledCount;
    private int _lastInvalidCount;

    [ObservableProperty] private AppConfig _config = new();
    [ObservableProperty] private ObservableCollection<SkillItemViewModel> _skills = new();
    [ObservableProperty] private ObservableCollection<SkillItemViewModel> _builtInSkills = new();
    [ObservableProperty] private ObservableCollection<SkillItemViewModel> _customSkills = new();
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _applicationSkillsDirectory = string.Empty;
    [ObservableProperty] private bool _isMarketTabSelected;
    [ObservableProperty] private bool _isCheckingUpdates;

    public SkillsViewModel() : this(null, null, null, null, null, null, null, null) { }

    public SkillsViewModel(
        ISkillCatalogService? catalog,
        IConfigService? configService,
        IWorkspaceService? workspaceService,
        ILocalizationService? localization,
        IUserInteractionService? userInteraction,
        ISkillMarketplaceService? marketplace = null,
        ISkillUsabilityService? usabilityService = null,
        IExternalUrlOpener? urlOpener = null)
    {
        _catalog = catalog;
        _configService = configService;
        _workspaceService = workspaceService;
        _localization = localization;
        _userInteraction = userInteraction;
        _marketplace = marketplace;
        _usabilityService = usabilityService;
        _urlOpener = urlOpener;
        ApplicationSkillsDirectory = catalog?.ApplicationSkillsDirectory ?? string.Empty;

        Marketplace = new SkillMarketplaceViewModel(
            marketplace,
            workspaceService,
            localization,
            userInteraction,
            urlOpener,
            onNavigateToInstalled: NavigateToInstalledSkill,
            onRefreshInstalled: RefreshSkills);

        if (_localization != null)
            _localization.LanguageChanged += OnLanguageChanged;
        if (_usabilityService != null)
            _usabilityService.ReportUpdated += OnUsabilityReportUpdated;
        Skills.CollectionChanged += OnSkillsCollectionChanged;
    }

    public SkillMarketplaceViewModel Marketplace { get; }
    public bool IsInstalledTabSelected => !IsMarketTabSelected;
    public bool HasMarketplace => _marketplace != null;
    public bool HasClawHubInstalls => Skills.Any(s => s.IsClawHubSkill);
    public bool HasBuiltInSkills => BuiltInSkills.Count > 0;
    public bool HasCustomSkills => CustomSkills.Count > 0;

    partial void OnSkillsChanging(ObservableCollection<SkillItemViewModel>? oldValue, ObservableCollection<SkillItemViewModel> newValue)
    {
        if (oldValue != null) oldValue.CollectionChanged -= OnSkillsCollectionChanged;
    }

    partial void OnSkillsChanged(ObservableCollection<SkillItemViewModel> value)
    {
        value.CollectionChanged += OnSkillsCollectionChanged;
        RebuildSkillGroups();
    }

    private void OnSkillsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RebuildSkillGroups();

    private void RebuildSkillGroups()
    {
        BuiltInSkills = new ObservableCollection<SkillItemViewModel>(Skills.Where(s => s.Skill.IsBuiltIn));
        CustomSkills = new ObservableCollection<SkillItemViewModel>(Skills.Where(s => !s.Skill.IsBuiltIn));
        OnPropertyChanged(nameof(HasBuiltInSkills));
        OnPropertyChanged(nameof(HasCustomSkills));
        OnPropertyChanged(nameof(HasClawHubInstalls));
    }

    partial void OnIsMarketTabSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsInstalledTabSelected));
        if (value)
        {
            _ = Marketplace.EnsureLoadedAsync();
            Marketplace.SyncInstalledBadges();
        }
    }

    [RelayCommand]
    private void SelectInstalledTab() => IsMarketTabSelected = false;

    [RelayCommand]
    private void SelectMarketTab() => IsMarketTabSelected = true;

    private void NavigateToInstalledSkill(string? stableKey)
    {
        IsMarketTabSelected = false;
        RefreshSkills();
        if (!string.IsNullOrWhiteSpace(stableKey))
        {
            var match = Skills.FirstOrDefault(s => string.Equals(s.Skill.StableKey, stableKey, StringComparison.OrdinalIgnoreCase));
            if (match != null) match.IsExpanded = true;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        void Refresh()
        {
            foreach (var item in Skills)
                item.RefreshLocalizedText();
            RefreshStatus();
        }

        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private void OnUsabilityReportUpdated(object? sender, SkillUsabilityReportUpdatedEventArgs e)
    {
        void Apply()
        {
            var target = Skills.FirstOrDefault(s => string.Equals(s.Skill.StableKey, e.StableKey, StringComparison.OrdinalIgnoreCase));
            target?.ApplyUsabilityReport(e.Report, isChecking: e.Report.OverallStatus == SkillUsabilityStatus.Checking);
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    public void Initialize(AppConfigurationSession configurationSession)
    {
        if (_configurationSession != null)
            _configurationSession.CurrentChanged -= OnCurrentConfigChanged;
        if (_workspaceService != null)
            _workspaceService.ActiveWorkspaceChanged -= OnActiveWorkspaceChanged;
        _disposed = false;
        _configurationSession = configurationSession;
        Config = configurationSession.Current;
        configurationSession.CurrentChanged += OnCurrentConfigChanged;
        if (_workspaceService != null)
            _workspaceService.ActiveWorkspaceChanged += OnActiveWorkspaceChanged;
        RefreshSkills();
    }

    private void OnActiveWorkspaceChanged(object? sender, WorkspaceProfile? workspace) => RefreshSkills();

    [RelayCommand]
    private void RefreshSkills()
    {
        if (_catalog == null) return;
        var expandedKeys = new HashSet<string>(
            Skills.Where(s => s.IsExpanded).Select(s => s.Skill.StableKey),
            StringComparer.OrdinalIgnoreCase);

        var workspacePath = _workspaceService?.ActiveWorkspace?.DirectoryPath;
        var snapshot = _catalog.GetSnapshot(workspacePath, forceRefresh: true);
        // 内置 Skill 始终置顶，其下显示本地、工作区与 ClawHub 安装的 Skill。
        var ordered = snapshot.Skills
            .OrderByDescending(skill => skill.IsBuiltIn)
            .ThenByDescending(skill => skill.IsEffective)
            .ThenBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase);
        Skills = new ObservableCollection<SkillItemViewModel>(ordered.Select(skill =>
        {
            var installRecord = _marketplace?.GetInstallRecord(skill.StableKey);
            var report = _usabilityService?.GetCachedReport(skill.StableKey);
            var isChecking = _usabilityService?.IsChecking(skill.StableKey) == true;
            var vm = new SkillItemViewModel(skill, SetSkillEnabledAsync, installRecord, report, isChecking, _localization)
            {
                IsExpanded = expandedKeys.Contains(skill.StableKey)
            };
            return vm;
        }));
        _lastActiveCount = snapshot.EffectiveSkills.Count;
        _lastInvalidCount = snapshot.Skills.Count(skill => skill.HasErrors);
        _lastDisabledCount = snapshot.Skills.Count(skill => !skill.IsEnabled);
        RefreshStatus();
        Marketplace.SyncInstalledBadges();
    }

    private void RefreshStatus()
    {
        Status = string.Format(
            GetString("Skills.Status.Summary", "{0} active · {1} disabled · {2} issues"),
            _lastActiveCount,
            _lastDisabledCount,
            _lastInvalidCount);
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (_marketplace == null || IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        try
        {
            var updates = await _marketplace.CheckUpdatesAsync();
            RefreshSkills();
            Status = updates.Count == 0
                ? GetString("Skills.UpdatesNone", "All installed ClawHub Skills are up to date.")
                : string.Format(GetString("Skills.UpdatesFound", "{0} Skill update(s) available."), updates.Count);
        }
        catch (Exception ex)
        {
            Status = string.Format(GetString("Skills.Error.Generic", "ClawHub request failed: {0}"), ex.Message);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private async Task UpdateInstalledSkillAsync(SkillItemViewModel? item)
    {
        if (item?.InstallRecord == null || _marketplace == null) return;
        var rec = item.InstallRecord;
        var summary = new ClawHubSkillSummary
        {
            OwnerHandle = rec.OwnerHandle,
            Slug = rec.Slug,
            DisplayName = string.IsNullOrWhiteSpace(rec.DisplayName) ? rec.Slug : rec.DisplayName,
            LatestVersion = rec.LatestKnownVersion ?? string.Empty
        };
        var workspaceDir = rec.Scope == SkillSourceScope.Project ? _workspaceService?.ActiveWorkspace?.DirectoryPath : null;
        var result = await _marketplace.InstallFromClawHubAsync(
            summary,
            targetScope: rec.Scope,
            workspaceDirectory: workspaceDir,
            overwriteExisting: true);
        RefreshSkills();
        Status = result.Success
            ? string.Format(GetString("Skills.Market.UpdatedChecking", "Updated '{0}'. Re-checking compatibility and usability in the background…"), item.Skill.Name)
            : result.Message;
    }

    [RelayCommand]
    private void RecheckSkill(SkillItemViewModel? item)
    {
        if (item == null || _usabilityService == null) return;
        item.ApplyUsabilityReport(
            new SkillUsabilityReport
            {
                StableKey = item.Skill.StableKey,
                SkillName = item.Skill.Name,
                OverallStatus = SkillUsabilityStatus.Checking
            },
            isChecking: true);
        _usabilityService.TriggerBackgroundAnalysis(item.Skill, forceRecheck: true);
    }

    [RelayCommand]
    private async Task ConfirmUsabilityItemAsync(SkillRequirementDisplayItem? item)
    {
        if (item == null || _usabilityService == null) return;
        await _usabilityService.SetRequirementConfirmedAsync(item.StableKey, item.ItemKey, confirmed: true);
    }

    [RelayCommand]
    private async Task UndoConfirmUsabilityItemAsync(SkillRequirementDisplayItem? item)
    {
        if (item == null || _usabilityService == null) return;
        await _usabilityService.SetRequirementConfirmedAsync(item.StableKey, item.ItemKey, confirmed: false);
    }

    [RelayCommand]
    private async Task ConfirmAllPendingUsabilityAsync(SkillItemViewModel? item)
    {
        if (item == null || _usabilityService == null) return;
        await _usabilityService.ConfirmAllPendingAsync(item.Skill.StableKey);
    }

    [RelayCommand]
    private void OpenClawHubPage(SkillItemViewModel? item)
    {
        var rec = item?.InstallRecord;
        if (rec == null || string.IsNullOrWhiteSpace(rec.Slug)) return;
        var url = string.IsNullOrWhiteSpace(rec.OwnerHandle)
            ? $"https://clawhub.ai/skills/{Uri.EscapeDataString(rec.Slug)}"
            : $"https://clawhub.ai/{Uri.EscapeDataString(rec.OwnerHandle)}/skills/{Uri.EscapeDataString(rec.Slug)}";
        _urlOpener?.TryOpen(url);
    }

    [RelayCommand]
    private async Task SetSkillEnabledAsync(SkillItemViewModel? item)
    {
        if (item == null || _configService == null) return;
        var key = item.Skill.StableKey;
        if (item.IsEnabled)
        {
            while (Config.DisabledSkillKeys.Remove(key)) { }
        }
        else if (!Config.DisabledSkillKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            Config.DisabledSkillKeys.Add(key);
        }
        RefreshSkills();
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void ToggleExpanded(SkillItemViewModel? item)
    {
        if (item != null) item.IsExpanded = !item.IsExpanded;
    }

    [RelayCommand]
    private void OpenSkillsDirectory() => OpenPath(ApplicationSkillsDirectory);

    [RelayCommand]
    private void OpenSkillFile(SkillItemViewModel? item)
    {
        if (item != null) OpenPath(item.Skill.SkillFilePath);
    }

    [RelayCommand]
    private async Task ImportArchiveAsync()
    {
        if (_catalog == null || _userInteraction == null) return;
        var files = await _userInteraction.PickFilesAsync(
            GetString("Skills.ImportArchivePicker", "Select one Skill ZIP archive"),
            "ZIP archives", ["*.zip"], allowMultiple: false);
        if (files.Count == 1) await ImportSkillAsync(files[0], isArchive: true);
    }

    [RelayCommand]
    private async Task ImportFolderAsync()
    {
        if (_catalog == null || _userInteraction == null) return;
        var folder = await _userInteraction.PickFolderAsync(GetString("Skills.ImportFolderPicker", "Select one Skill folder"));
        if (!string.IsNullOrWhiteSpace(folder)) await ImportSkillAsync(folder, isArchive: false);
    }

    [RelayCommand]
    private async Task DeleteSkillAsync(SkillItemViewModel? item)
    {
        if (item == null || !item.CanDelete || _catalog == null || _userInteraction == null) return;
        var confirmed = await _userInteraction.ConfirmAsync(
            GetString("Skills.DeleteTitle", "Remove Skill"),
            string.Format(GetString("Skills.DeleteConfirm", "Remove the Skill '{0}'? This cannot be undone."), item.Skill.Name),
            GetString("Skills.Delete", "Remove"),
            GetString("Common.Cancel", "Cancel"));
        if (!confirmed) return;

        if (await _catalog.DeleteSkillAsync(item.Skill))
        {
            if (_configService != null)
            {
                while (Config.DisabledSkillKeys.Remove(item.Skill.StableKey)) { }
            }
            _marketplace?.NotifySkillRemoved(item.Skill.StableKey);
            if (_marketplace == null)
                _usabilityService?.RemoveReport(item.Skill.StableKey);
            RefreshSkills();
        }
        else
        {
            Status = GetString("Skills.DeleteFailed", "Could not remove this Skill.");
        }
    }

    private async Task ImportSkillAsync(string sourcePath, bool isArchive)
    {
        if (_catalog == null) return;
        var validation = await _catalog.ValidateImportAsync(sourcePath, isArchive);
        if (!validation.IsValid)
        {
            Status = validation.Message;
            return;
        }
        var result = await _catalog.ImportAsync(sourcePath, isArchive);
        Status = result.Message;
        if (result.IsValid)
        {
            if (result.InstalledSkill != null)
            {
                // 本地导入的新增 Skill 同样触发安装后快速模型兼容性与可用性检查
                if (_marketplace != null)
                    _marketplace.NotifyLocalSkillInstalled(result.InstalledSkill);
                else
                    _usabilityService?.TriggerBackgroundAnalysis(result.InstalledSkill, forceRecheck: true);
            }
            RefreshSkills();
        }
    }

    private static void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not open {Path} in the system file manager", path);
        }
    }

    private string GetString(string key, string fallback) => _localization?.GetString(key, fallback) ?? fallback;

    private void OnCurrentConfigChanged(object? sender, AppConfig config)
    {
        Config = config;
        RefreshSkills();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Skills.CollectionChanged -= OnSkillsCollectionChanged;
        Marketplace.Dispose();
        if (_configurationSession != null)
            _configurationSession.CurrentChanged -= OnCurrentConfigChanged;
        if (_workspaceService != null)
            _workspaceService.ActiveWorkspaceChanged -= OnActiveWorkspaceChanged;
        if (_localization != null)
            _localization.LanguageChanged -= OnLanguageChanged;
        if (_usabilityService != null)
            _usabilityService.ReportUpdated -= OnUsabilityReportUpdated;
        _configurationSession = null;
    }
}

public partial class SkillItemViewModel : ViewModelBase
{
    private readonly Func<SkillItemViewModel?, Task> _onEnabledChanged;
    private readonly ILocalizationService? _localization;
    private SkillUsabilityReport? _usabilityReport;
    private bool _isCheckingUsability;

    public SkillDescriptor Skill { get; }
    public SkillInstallRecord? InstallRecord { get; }
    public string IconKey => SkillIconResolver.ResolveIconKey(
        Skill.Name,
        Skill.Description,
        InstallRecord?.Categories,
        InstallRecord?.IconHint);

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private IReadOnlyList<SkillRequirementDisplayItem> _softwareItems = Array.Empty<SkillRequirementDisplayItem>();
    [ObservableProperty] private IReadOnlyList<SkillRequirementDisplayItem> _credentialItems = Array.Empty<SkillRequirementDisplayItem>();
    [ObservableProperty] private IReadOnlyList<SkillRequirementDisplayItem> _capabilityItems = Array.Empty<SkillRequirementDisplayItem>();

    public SkillItemViewModel(
        SkillDescriptor skill,
        Func<SkillItemViewModel?, Task> onEnabledChanged,
        SkillInstallRecord? installRecord = null,
        SkillUsabilityReport? usabilityReport = null,
        bool isCheckingUsability = false,
        ILocalizationService? localization = null)
    {
        Skill = skill;
        InstallRecord = installRecord;
        _isEnabled = skill.IsEnabled;
        _onEnabledChanged = onEnabledChanged;
        _localization = localization;
        _usabilityReport = usabilityReport;
        _isCheckingUsability = isCheckingUsability || usabilityReport?.OverallStatus == SkillUsabilityStatus.Checking;
        RebuildUsabilityDisplay();
    }

    public bool IsClawHubSkill => InstallRecord != null
        && string.Equals(InstallRecord.Provider, "clawhub", StringComparison.OrdinalIgnoreCase);

    public bool HasAvailableUpdate => InstallRecord?.HasAvailableUpdate == true;
    public bool HasVersion => !string.IsNullOrWhiteSpace(InstallRecord?.InstalledVersion);
    public string VersionText => HasVersion ? SkillMarketplaceViewModel.FormatVersion(InstallRecord!.InstalledVersion) : string.Empty;
    public string UpdateAvailableText => HasAvailableUpdate
        ? string.Format(Loc("Skills.UpdateAvailable", "Update v{0}"), InstallRecord!.LatestKnownVersion)
        : string.Empty;
    public string UpdateNowText => HasAvailableUpdate
        ? string.Format(Loc("Skills.UpdateNow", "Update to v{0}"), InstallRecord!.LatestKnownVersion)
        : string.Empty;

    /// <summary>内置 Skill 已有顶部「内置」分组头，不再在卡片右侧重复显示来源标签。</summary>
    public bool ShowSourceBadge => !Skill.IsBuiltIn;

    public string SourceLabel => Skill.IsBuiltIn
        ? Loc("Skills.Source.BuiltIn", "Built-in")
        : Skill.SourceScope == SkillSourceScope.Project
            ? Loc("Skills.Source.Project", "Workspace")
            : IsClawHubSkill
                ? Loc("Skills.Source.ClawHub", "ClawHub")
                : Loc("Skills.Source.Local", "Local");

    public string StatusLabel => Skill.HasErrors
        ? Loc("SubAgent.StatusBadge.Invalid", "Invalid")
        : !IsEnabled
            ? Loc("SubAgent.StatusBadge.Disabled", "Disabled")
            : !Skill.IsEffective
                ? Loc("SubAgent.StatusBadge.Shadowed", "Shadowed")
                : Loc("SubAgent.StatusBadge.Active", "Active");

    public string Diagnostics => string.Join(Environment.NewLine, Skill.ValidationIssues.Select(issue => issue.Message));
    public string Resources => Skill.ResourceDirectories.Count == 0
        ? Loc("SubAgent.Resources.Empty", "No bundled resources")
        : string.Join(", ", Skill.ResourceDirectories);

    public bool CanDelete => !Skill.IsBuiltIn;

    public SkillUsabilityStatus EffectiveUsabilityStatus => _isCheckingUsability
        ? SkillUsabilityStatus.Checking
        : _usabilityReport?.OverallStatus ?? SkillUsabilityStatus.NotChecked;

    public bool ShowUsabilityBadge => EffectiveUsabilityStatus != SkillUsabilityStatus.NotChecked;
    public bool IsUsabilityChecking => EffectiveUsabilityStatus == SkillUsabilityStatus.Checking;
    public bool IsUsabilityNotChecked => EffectiveUsabilityStatus == SkillUsabilityStatus.NotChecked;
    public bool IsUsabilityReady => EffectiveUsabilityStatus == SkillUsabilityStatus.Ready;
    public bool IsUsabilityWarning => EffectiveUsabilityStatus is SkillUsabilityStatus.MissingRequirements or SkillUsabilityStatus.NeedsConfirmation;
    public bool IsUsabilityDanger => EffectiveUsabilityStatus is SkillUsabilityStatus.Incompatible or SkillUsabilityStatus.CheckFailed;
    public bool CanRecheckUsability => !IsUsabilityChecking;
    public bool CanConfirmAllPending => EffectiveUsabilityStatus == SkillUsabilityStatus.NeedsConfirmation
        && (SoftwareItems.Any(i => i.CanConfirm) || CredentialItems.Any(i => i.CanConfirm) || CapabilityItems.Any(i => i.CanConfirm));

    public string RecheckButtonText => IsUsabilityNotChecked
        ? Loc("Skills.Usability.Check", "Check usability")
        : Loc("Skills.Usability.Recheck", "Re-check");

    public string UsabilityStatusText => EffectiveUsabilityStatus switch
    {
        SkillUsabilityStatus.Checking => Loc("Skills.Usability.Status.Checking", "Checking…"),
        SkillUsabilityStatus.Ready => Loc("Skills.Usability.Status.Ready", "Ready"),
        SkillUsabilityStatus.MissingRequirements => Loc("Skills.Usability.Status.MissingRequirements", "Missing requirements"),
        SkillUsabilityStatus.NeedsConfirmation => Loc("Skills.Usability.Status.NeedsConfirmation", "Needs confirmation"),
        SkillUsabilityStatus.Incompatible => Loc("Skills.Usability.Status.Incompatible", "Incompatible"),
        SkillUsabilityStatus.CheckFailed => Loc("Skills.Usability.Status.CheckFailed", "Check failed"),
        _ => Loc("Skills.Usability.Status.NotChecked", "Not checked")
    };

    public string UsabilitySummary
    {
        get
        {
            if (IsUsabilityChecking)
                return Loc("Skills.Usability.CheckingHint", "Fast model is inspecting the Skill directory and checking local prerequisites…");
            if (IsUsabilityNotChecked)
                return Loc("Skills.Usability.NotCheckedHint", "No usability check has been run yet. Click the button to let the fast model inspect this Skill directory and check local prerequisites.");
            return _usabilityReport?.GetSummary(IsChineseLocale) ?? string.Empty;
        }
    }

    public bool HasUsabilityDetails => !IsUsabilityChecking && !IsUsabilityNotChecked && EffectiveUsabilityStatus != SkillUsabilityStatus.CheckFailed;
    public bool HasOsInfo => HasUsabilityDetails && (_usabilityReport?.SupportedOs.Count > 0 || _usabilityReport?.CurrentOsCompatible == false);
    public bool IsOsCompatible => _usabilityReport?.CurrentOsCompatible != false;
    public string OsCompatibilityText
    {
        get
        {
            if (!HasOsInfo || _usabilityReport == null) return string.Empty;
            var osList = string.Join(", ", _usabilityReport.SupportedOs);
            var baseLine = _usabilityReport.CurrentOsCompatible
                ? string.Format(Loc("Skills.Usability.OsCompatible", "Compatible with this OS (supports: {0})"), osList)
                : string.Format(Loc("Skills.Usability.OsIncompatible", "Not compatible with this OS (requires: {0})"), osList);
            var note = _usabilityReport.GetOsNote(IsChineseLocale);
            return string.IsNullOrWhiteSpace(note) ? baseLine : $"{baseLine} — {note}";
        }
    }

    public bool HasSoftwareItems => HasUsabilityDetails && SoftwareItems.Count > 0;
    public bool HasCredentialItems => HasUsabilityDetails && CredentialItems.Count > 0;
    public bool HasCapabilityItems => HasUsabilityDetails && CapabilityItems.Count > 0;
    public bool ShowNoRequirementsHint => HasUsabilityDetails && !HasSoftwareItems && !HasCredentialItems && !HasCapabilityItems && IsOsCompatible;
    public bool ShowChatCredentialHint => HasCredentialItems;

    public void ApplyUsabilityReport(SkillUsabilityReport? report, bool isChecking)
    {
        _usabilityReport = report;
        _isCheckingUsability = isChecking || report?.OverallStatus == SkillUsabilityStatus.Checking;
        RebuildUsabilityDisplay();
        NotifyUsabilityProperties();
    }

    public void RefreshLocalizedText()
    {
        RebuildUsabilityDisplay();
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(Resources));
        OnPropertyChanged(nameof(UpdateAvailableText));
        OnPropertyChanged(nameof(UpdateNowText));
        NotifyUsabilityProperties();
    }

    private void RebuildUsabilityDisplay()
    {
        if (_usabilityReport == null || EffectiveUsabilityStatus is SkillUsabilityStatus.NotChecked or SkillUsabilityStatus.Checking or SkillUsabilityStatus.CheckFailed)
        {
            SoftwareItems = Array.Empty<SkillRequirementDisplayItem>();
            CredentialItems = Array.Empty<SkillRequirementDisplayItem>();
            CapabilityItems = Array.Empty<SkillRequirementDisplayItem>();
            return;
        }

        var isZh = IsChineseLocale;
        SoftwareItems = _usabilityReport.SoftwareDependencies.Select(dep =>
        {
            var title = string.IsNullOrWhiteSpace(dep.MinVersion) ? dep.Name : $"{dep.Name} (>= {dep.MinVersion})";
            if (!dep.Required) title += $" · {Loc("Skills.Usability.Optional", "Optional")}";
            var detailParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(dep.DetectedVersion)) detailParts.Add($"v{dep.DetectedVersion}");
            var purpose = dep.GetPurpose(isZh);
            if (!string.IsNullOrWhiteSpace(purpose)) detailParts.Add(purpose);
            return new SkillRequirementDisplayItem(
                Skill.StableKey,
                SkillUsabilityReport.MakeSoftwareKey(dep.Name),
                title,
                MapRequirementStatusText(dep.Status, isCredential: false, dep.UserConfirmed),
                string.Join(" — ", detailParts),
                dep.Status,
                dep.UserConfirmed);
        }).ToArray();

        CredentialItems = _usabilityReport.Credentials.Select(cred =>
        {
            var title = cred.Name;
            if (!cred.Required) title += $" · {Loc("Skills.Usability.Optional", "Optional")}";
            var detailParts = new List<string>();
            if (cred.EnvVars.Count > 0)
                detailParts.Add(string.Format(Loc("Skills.Usability.EnvVars", "Env vars: {0}"), string.Join(", ", cred.EnvVars)));
            if (!string.IsNullOrWhiteSpace(cred.CliTool))
                detailParts.Add(string.Format(Loc("Skills.Usability.CliLogin", "CLI login: {0}"), cred.CliTool));
            var hint = cred.GetHint(isZh);
            if (!string.IsNullOrWhiteSpace(hint)) detailParts.Add(hint);
            else
            {
                var purpose = cred.GetPurpose(isZh);
                if (!string.IsNullOrWhiteSpace(purpose)) detailParts.Add(purpose);
            }
            return new SkillRequirementDisplayItem(
                Skill.StableKey,
                SkillUsabilityReport.MakeCredentialKey(cred.Name),
                title,
                MapRequirementStatusText(cred.Status, isCredential: true, cred.UserConfirmed),
                string.Join(" · ", detailParts),
                cred.Status,
                cred.UserConfirmed);
        }).ToArray();

        CapabilityItems = _usabilityReport.Capabilities.Select(cap =>
        {
            var title = cap.Name;
            if (!cap.Required) title += $" · {Loc("Skills.Usability.Optional", "Optional")}";
            return new SkillRequirementDisplayItem(
                Skill.StableKey,
                SkillUsabilityReport.MakeCapabilityKey(cap.Name),
                title,
                MapRequirementStatusText(cap.Status, isCredential: false, cap.UserConfirmed),
                cap.GetNote(isZh),
                cap.Status,
                cap.UserConfirmed);
        }).ToArray();
    }

    private void NotifyUsabilityProperties()
    {
        OnPropertyChanged(nameof(EffectiveUsabilityStatus));
        OnPropertyChanged(nameof(ShowUsabilityBadge));
        OnPropertyChanged(nameof(IsUsabilityChecking));
        OnPropertyChanged(nameof(IsUsabilityNotChecked));
        OnPropertyChanged(nameof(IsUsabilityReady));
        OnPropertyChanged(nameof(IsUsabilityWarning));
        OnPropertyChanged(nameof(IsUsabilityDanger));
        OnPropertyChanged(nameof(CanRecheckUsability));
        OnPropertyChanged(nameof(CanConfirmAllPending));
        OnPropertyChanged(nameof(RecheckButtonText));
        OnPropertyChanged(nameof(UsabilityStatusText));
        OnPropertyChanged(nameof(UsabilitySummary));
        OnPropertyChanged(nameof(HasUsabilityDetails));
        OnPropertyChanged(nameof(HasOsInfo));
        OnPropertyChanged(nameof(IsOsCompatible));
        OnPropertyChanged(nameof(OsCompatibilityText));
        OnPropertyChanged(nameof(HasSoftwareItems));
        OnPropertyChanged(nameof(HasCredentialItems));
        OnPropertyChanged(nameof(HasCapabilityItems));
        OnPropertyChanged(nameof(ShowNoRequirementsHint));
        OnPropertyChanged(nameof(ShowChatCredentialHint));
    }

    private string MapRequirementStatusText(SkillRequirementStatus status, bool isCredential, bool userConfirmed)
    {
        if (userConfirmed && status == SkillRequirementStatus.Satisfied)
            return Loc("Skills.Usability.Req.Confirmed", "Confirmed");
        return status switch
        {
            SkillRequirementStatus.Satisfied => isCredential
                ? Loc("Skills.Usability.Cred.Present", "Configured")
                : Loc("Skills.Usability.Req.Satisfied", "Satisfied"),
            SkillRequirementStatus.Missing => isCredential
                ? Loc("Skills.Usability.Cred.Missing", "Not configured")
                : Loc("Skills.Usability.Req.Missing", "Missing"),
            SkillRequirementStatus.Unsupported => Loc("Skills.Usability.Req.Unsupported", "Unsupported"),
            _ => Loc("Skills.Usability.Req.NeedsConfirmation", "Needs confirmation")
        };
    }

    private bool IsChineseLocale
    {
        get
        {
            var svc = _localization ?? App.Services?.GetService(typeof(ILocalizationService)) as ILocalizationService;
            return svc?.CurrentLanguage?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ?? true;
        }
    }

    private string Loc(string key, string fallback)
    {
        var svc = _localization ?? App.Services?.GetService(typeof(ILocalizationService)) as ILocalizationService;
        return svc?.GetString(key, fallback) ?? fallback;
    }

    partial void OnIsEnabledChanged(bool value) => _ = _onEnabledChanged(this);
}

public sealed record SkillRequirementDisplayItem(
    string StableKey,
    string ItemKey,
    string Title,
    string StatusText,
    string Detail,
    SkillRequirementStatus Status,
    bool UserConfirmed = false)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public bool IsSatisfied => Status == SkillRequirementStatus.Satisfied;
    public bool IsMissing => Status == SkillRequirementStatus.Missing;
    public bool IsNeedsConfirmation => Status == SkillRequirementStatus.NeedsConfirmation;
    public bool IsUnsupported => Status == SkillRequirementStatus.Unsupported;
    public bool CanConfirm => Status == SkillRequirementStatus.NeedsConfirmation;
    public bool CanUndoConfirm => UserConfirmed && Status == SkillRequirementStatus.Satisfied;
}
