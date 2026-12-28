using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>
/// ClawHub 市场标签页 ViewModel：支持浏览、排序、分类筛选、搜索、查看 SKILL.md 详情与安装。
/// 严格不做安装前可用性扫描。
/// </summary>
public sealed partial class SkillMarketplaceViewModel : ViewModelBase, IDisposable
{
    private readonly ISkillMarketplaceService? _marketplace;
    private readonly IWorkspaceService? _workspaceService;
    private readonly ILocalizationService? _localization;
    private readonly IUserInteractionService? _userInteraction;
    private readonly IExternalUrlOpener? _urlOpener;
    private readonly Action<string?> _onNavigateToInstalled;
    private readonly Action _onRefreshInstalled;

    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _detailCts;
    private string? _nextCursor;
    private string? _installFeedbackLocaleKey;
    private string? _installFeedbackFallback;
    private string? _installFeedbackArg;
    private bool _hasLoadedOnce;
    private bool _disposed;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private MarketSortOptionViewModel _selectedSort;
    [ObservableProperty] private MarketCategoryChipViewModel _selectedCategory;
    [ObservableProperty] private ObservableCollection<MarketplaceSkillItemViewModel> _items = new();
    [ObservableProperty] private MarketplaceSkillItemViewModel? _selectedItem;
    [ObservableProperty] private ClawHubSkillDetail? _selectedDetail;
    [ObservableProperty] private bool _isLoadingList;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _isLoadingDetail;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _detailErrorMessage = string.Empty;
    [ObservableProperty] private string _installFeedback = string.Empty;
    [ObservableProperty] private bool _installFeedbackIsError;
    [ObservableProperty] private string? _lastInstalledStableKey;

    public SkillMarketplaceViewModel(
        ISkillMarketplaceService? marketplace,
        IWorkspaceService? workspaceService,
        ILocalizationService? localization,
        IUserInteractionService? userInteraction,
        IExternalUrlOpener? urlOpener,
        Action<string?> onNavigateToInstalled,
        Action onRefreshInstalled)
    {
        _marketplace = marketplace;
        _workspaceService = workspaceService;
        _localization = localization;
        _userInteraction = userInteraction;
        _urlOpener = urlOpener;
        _onNavigateToInstalled = onNavigateToInstalled;
        _onRefreshInstalled = onRefreshInstalled;

        SortOptions = BuildSortOptions();
        _selectedSort = SortOptions[0];
        CategoryChips = BuildCategoryChips();
        _selectedCategory = CategoryChips[0];
        _selectedCategory.IsSelected = true;

        if (_localization != null)
            _localization.LanguageChanged += OnLanguageChanged;
        if (_workspaceService != null)
            _workspaceService.ActiveWorkspaceChanged += OnActiveWorkspaceChanged;
    }

    public IReadOnlyList<MarketSortOptionViewModel> SortOptions { get; }
    public IReadOnlyList<MarketCategoryChipViewModel> CategoryChips { get; }

    public bool HasActiveWorkspace => !string.IsNullOrWhiteSpace(_workspaceService?.ActiveWorkspace?.DirectoryPath);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasDetailError => !string.IsNullOrWhiteSpace(DetailErrorMessage);
    public bool HasInstallFeedback => !string.IsNullOrWhiteSpace(InstallFeedback);
    public bool HasSelectedItem => SelectedItem != null;
    public bool HasSelectionAndNoDetailError => SelectedItem != null && !IsLoadingDetail && !HasDetailError;
    public bool ShowEmptyState => !IsLoadingList && !HasError && Items.Count == 0;
    public bool CanShowJumpToInstalled => !string.IsNullOrWhiteSpace(LastInstalledStableKey) && !InstallFeedbackIsError;
    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool CanInstallSelected => SelectedItem != null && !IsInstalling && !IsSelectedBlocked;
    public bool IsSelectedBlocked => SelectedDetail?.Summary.IsMalwareBlocked == true || SelectedItem?.Summary.IsMalwareBlocked == true;
    public bool IsSelectedSuspicious => !IsSelectedBlocked && (SelectedDetail?.Summary.IsSuspicious == true || SelectedItem?.Summary.IsSuspicious == true);
    public bool HasChangelog => !string.IsNullOrWhiteSpace(SelectedDetail?.Changelog);
    public bool HasLicense => !string.IsNullOrWhiteSpace(SelectedDetail?.License);

    public string SelectedTitle => SelectedDetail?.Summary.EffectiveTitle ?? SelectedItem?.Summary.EffectiveTitle ?? string.Empty;
    public string SelectedIconKey => SelectedDetail != null
        ? SkillIconResolver.ResolveIconKey(
            SelectedDetail.Summary.Slug,
            SelectedDetail.Summary.Summary,
            SelectedDetail.Summary.Categories,
            SelectedDetail.Summary.Icon,
            SelectedDetail.Summary.Topics)
        : SelectedItem?.IconKey ?? SkillIconResolver.DefaultIconKey;
    public string SelectedAuthor => SelectedDetail?.Summary.AuthorLabel ?? SelectedItem?.Summary.AuthorLabel ?? string.Empty;
    public string SelectedVersionBadge => FormatVersion(SelectedDetail?.Summary.LatestVersion ?? SelectedItem?.Summary.LatestVersion);
    public string SelectedDownloadsText => string.Format(Loc("Skills.Market.Downloads", "{0} downloads"), FormatCount(SelectedDetail?.Summary.Downloads ?? SelectedItem?.Summary.Downloads ?? 0));
    public string SelectedStarsText => string.Format(Loc("Skills.Market.Stars", "{0} stars"), FormatCount(SelectedDetail?.Summary.Stars ?? SelectedItem?.Summary.Stars ?? 0));
    public string SelectedLicenseText => HasLicense ? string.Format(Loc("Skills.Market.License", "License: {0}"), SelectedDetail!.License) : string.Empty;
    public string SelectedBodyMarkdown => SelectedDetail?.BodyMarkdown ?? SelectedItem?.Summary.Summary ?? string.Empty;
    public string SelectedChangelog => SelectedDetail?.Changelog ?? string.Empty;
    public string PrimaryInstallButtonText
    {
        get
        {
            if (IsInstalling) return Loc("Skills.Market.Installing", "Installing…");
            if (SelectedItem?.HasAvailableUpdate == true)
                return string.Format(Loc("Skills.UpdateNow", "Update to v{0}"), SelectedItem.Summary.LatestVersion);
            if (SelectedItem?.IsInstalled == true)
                return Loc("Skills.Market.Reinstall", "Reinstall");
            return Loc("Skills.Market.Install", "Install");
        }
    }

    public async Task EnsureLoadedAsync()
    {
        if (_hasLoadedOnce || _marketplace == null) return;
        _hasLoadedOnce = true;
        await LoadPageAsync(append: false, forceRefresh: false);
    }

    public void SyncInstalledBadges()
    {
        if (_marketplace == null) return;
        foreach (var item in Items)
        {
            var record = _marketplace.FindInstallByCanonicalId(item.Summary.CanonicalId);
            item.UpdateInstallRecord(record, _localization);
        }
        OnPropertyChanged(nameof(PrimaryInstallButtonText));
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadPageAsync(append: false, forceRefresh: true);

    [RelayCommand]
    private Task LoadMoreAsync() => HasMore && !IsLoadingMore && !IsLoadingList
        ? LoadPageAsync(append: true, forceRefresh: false)
        : Task.CompletedTask;

    [RelayCommand]
    private Task SearchNowAsync()
    {
        _searchDebounceCts?.Cancel();
        return LoadPageAsync(append: false, forceRefresh: false);
    }

    [RelayCommand]
    private void ClearSearch()
    {
        if (!string.IsNullOrEmpty(SearchQuery))
            SearchQuery = string.Empty;
    }

    [RelayCommand]
    private void SelectCategory(MarketCategoryChipViewModel? chip)
    {
        if (chip == null || ReferenceEquals(chip, SelectedCategory)) return;
        foreach (var candidate in CategoryChips)
            candidate.IsSelected = ReferenceEquals(candidate, chip);
        SelectedCategory = chip;
        _ = LoadPageAsync(append: false, forceRefresh: false);
    }

    [RelayCommand]
    private void SelectItem(MarketplaceSkillItemViewModel? item)
    {
        if (item == null) return;
        SelectedItem = item;
    }

    [RelayCommand]
    private Task InstallToApplicationAsync() => InstallSelectedAsync(SkillSourceScope.Application);

    [RelayCommand]
    private Task InstallToWorkspaceAsync() => InstallSelectedAsync(SkillSourceScope.Project);

    [RelayCommand]
    private void JumpToInstalled()
    {
        _onNavigateToInstalled(LastInstalledStableKey);
    }

    [RelayCommand]
    private void OpenSelectedOnClawHub()
    {
        var url = SelectedDetail?.Summary.WebUrl ?? SelectedItem?.Summary.WebUrl;
        if (!string.IsNullOrWhiteSpace(url))
            _urlOpener?.TryOpen(url);
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearchActive));
        if (!_hasLoadedOnce || _marketplace == null) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebouncedSearchAsync(cts.Token);
    }

    partial void OnSelectedSortChanged(MarketSortOptionViewModel value)
    {
        if (!_hasLoadedOnce || _marketplace == null || IsSearchActive) return;
        _ = LoadPageAsync(append: false, forceRefresh: false);
    }

    partial void OnSelectedItemChanged(MarketplaceSkillItemViewModel? value)
    {
        foreach (var item in Items)
            item.IsSelected = ReferenceEquals(item, value);

        ClearInstallFeedback();
        LastInstalledStableKey = null;
        DetailErrorMessage = string.Empty;
        SelectedDetail = null;
        NotifyDetailPropertiesChanged();

        if (value != null)
        {
            // 严格不触发安装前可用性扫描，只拉取 ClawHub 详情和 SKILL.md 预览。
            _ = LoadDetailAsync(value.Summary);
        }
    }

    partial void OnSelectedDetailChanged(ClawHubSkillDetail? value) => NotifyDetailPropertiesChanged();
    partial void OnIsLoadingListChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyState));
    partial void OnIsLoadingDetailChanged(bool value) => OnPropertyChanged(nameof(HasSelectionAndNoDetailError));
    partial void OnIsInstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstallSelected));
        OnPropertyChanged(nameof(PrimaryInstallButtonText));
    }
    partial void OnErrorMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
    partial void OnDetailErrorMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasDetailError));
        OnPropertyChanged(nameof(HasSelectionAndNoDetailError));
    }
    partial void OnInstallFeedbackChanged(string value)
    {
        OnPropertyChanged(nameof(HasInstallFeedback));
        OnPropertyChanged(nameof(CanShowJumpToInstalled));
    }
    partial void OnInstallFeedbackIsErrorChanged(bool value) => OnPropertyChanged(nameof(CanShowJumpToInstalled));
    partial void OnLastInstalledStableKeyChanged(string? value) => OnPropertyChanged(nameof(CanShowJumpToInstalled));

    private async Task DebouncedSearchAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(300, ct);
            if (!ct.IsCancellationRequested)
                await LoadPageAsync(append: false, forceRefresh: false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LoadPageAsync(bool append, bool forceRefresh)
    {
        if (_marketplace == null) return;

        _listCts?.Cancel();
        _listCts?.Dispose();
        var cts = new CancellationTokenSource();
        _listCts = cts;

        if (append) IsLoadingMore = true;
        else
        {
            IsLoadingList = true;
            ErrorMessage = string.Empty;
            _nextCursor = null;
        }

        try
        {
            var category = SelectedCategory.Key == "all" ? null : SelectedCategory.Key;
            ClawHubPageResult page;
            if (!string.IsNullOrWhiteSpace(SearchQuery))
            {
                page = await _marketplace.SearchAsync(SearchQuery, category, limit: 30, forceRefresh: forceRefresh, cancellationToken: cts.Token);
            }
            else
            {
                page = await _marketplace.BrowseAsync(
                    SelectedSort.Order,
                    category,
                    cursor: append ? _nextCursor : null,
                    limit: 20,
                    forceRefresh: forceRefresh,
                    cancellationToken: cts.Token);
            }

            if (cts.IsCancellationRequested) return;

            var mapped = page.Items.Select(summary =>
            {
                var record = _marketplace.FindInstallByCanonicalId(summary.CanonicalId);
                return new MarketplaceSkillItemViewModel(summary, record, _localization);
            }).ToList();

            if (!append)
            {
                Items = new ObservableCollection<MarketplaceSkillItemViewModel>(mapped);
                if (SelectedItem != null)
                {
                    var match = Items.FirstOrDefault(i => string.Equals(i.Summary.CanonicalId, SelectedItem.Summary.CanonicalId, StringComparison.OrdinalIgnoreCase));
                    SelectedItem = match ?? Items.FirstOrDefault();
                }
                else
                {
                    SelectedItem = Items.FirstOrDefault();
                }
            }
            else
            {
                var existingIds = new HashSet<string>(Items.Select(i => i.Summary.CanonicalId), StringComparer.OrdinalIgnoreCase);
                foreach (var item in mapped)
                {
                    if (existingIds.Add(item.Summary.CanonicalId))
                        Items.Add(item);
                }
            }

            _nextCursor = page.NextCursor;
            HasMore = page.HasMore && string.IsNullOrWhiteSpace(SearchQuery);
            OnPropertyChanged(nameof(ShowEmptyState));
        }
        catch (OperationCanceledException)
        {
        }
        catch (ClawHubApiException ex)
        {
            ErrorMessage = MapApiError(ex);
        }
        catch (Exception ex)
        {
            ErrorMessage = string.Format(Loc("Skills.Error.Generic", "ClawHub request failed: {0}"), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_listCts, cts))
            {
                IsLoadingList = false;
                IsLoadingMore = false;
            }
        }
    }

    private async Task LoadDetailAsync(ClawHubSkillSummary summary)
    {
        if (_marketplace == null) return;

        _detailCts?.Cancel();
        _detailCts?.Dispose();
        var cts = new CancellationTokenSource();
        _detailCts = cts;

        IsLoadingDetail = true;
        DetailErrorMessage = string.Empty;

        try
        {
            var detail = await _marketplace.GetDetailAsync(
                summary.Slug,
                string.IsNullOrWhiteSpace(summary.OwnerHandle) ? null : summary.OwnerHandle,
                forceRefresh: false,
                cancellationToken: cts.Token);
            if (!cts.IsCancellationRequested)
                SelectedDetail = detail;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ClawHubApiException ex)
        {
            if (!cts.IsCancellationRequested)
                DetailErrorMessage = MapApiError(ex);
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                DetailErrorMessage = string.Format(Loc("Skills.Error.Generic", "ClawHub request failed: {0}"), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_detailCts, cts))
                IsLoadingDetail = false;
        }
    }

    private async Task InstallSelectedAsync(SkillSourceScope scope)
    {
        if (_marketplace == null || SelectedItem == null || IsInstalling) return;

        var summary = SelectedDetail?.Summary ?? SelectedItem.Summary;
        if (summary.IsMalwareBlocked)
        {
            InstallFeedbackIsError = true;
            InstallFeedback = Loc("Skills.Market.BlockedNotice", "This Skill is blocked by ClawHub moderation and cannot be installed.");
            return;
        }

        var workspaceDir = scope == SkillSourceScope.Project ? _workspaceService?.ActiveWorkspace?.DirectoryPath : null;
        var isUpdateOrSameSource = SelectedItem.IsInstalled && SelectedItem.InstalledRecord?.Scope == scope;
        var overwrite = isUpdateOrSameSource;

        IsInstalling = true;
        ClearInstallFeedback();
        LastInstalledStableKey = null;

        try
        {
            var result = await _marketplace.InstallFromClawHubAsync(
                summary,
                targetScope: scope,
                workspaceDirectory: workspaceDir,
                overwriteExisting: overwrite);

            if (!result.Success && result.ConflictKind == SkillInstallConflictKind.BuiltInSkill)
            {
                SetLocalizedInstallFeedback(
                    "Skills.Market.BuiltInConflict",
                    "'{0}' conflicts with a built-in Athena Skill. Use 'Install to workspace' instead.",
                    summary.Slug,
                    isError: true);
                return;
            }

            if (!result.Success
                && result.ConflictKind is SkillInstallConflictKind.AlreadyExistsDifferentSource or SkillInstallConflictKind.AlreadyExistsSameSource
                && _userInteraction != null)
            {
                var confirmed = await _userInteraction.ConfirmAsync(
                    Loc("Skills.Market.OverwriteTitle", "Replace existing Skill"),
                    string.Format(Loc("Skills.Market.OverwriteConfirm", "A Skill named '{0}' already exists in this scope. Replace it with the ClawHub version?"), summary.EffectiveTitle),
                    Loc("Skills.Market.OverwriteAction", "Replace"),
                    Loc("Common.Cancel", "Cancel"),
                    showDontAskAgain: false);
                if (!confirmed) return;

                result = await _marketplace.InstallFromClawHubAsync(
                    summary,
                    targetScope: scope,
                    workspaceDirectory: workspaceDir,
                    overwriteExisting: true);
            }

            if (result.Success && result.InstalledSkill != null)
            {
                LastInstalledStableKey = result.InstalledSkill.StableKey;
                if (overwrite)
                {
                    SetLocalizedInstallFeedback(
                        "Skills.Market.UpdatedChecking",
                        "Updated '{0}'. Re-checking compatibility and usability in the background…",
                        result.InstalledSkill.Name,
                        isError: false);
                }
                else
                {
                    SetLocalizedInstallFeedback(
                        "Skills.Market.InstalledChecking",
                        "Installed '{0}'. Checking compatibility and usability in the background…",
                        result.InstalledSkill.Name,
                        isError: false);
                }
                SyncInstalledBadges();
                _onRefreshInstalled();
            }
            else
            {
                ClearInstallFeedback();
                InstallFeedbackIsError = true;
                InstallFeedback = MapInstallError(result);
            }
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private void NotifyDetailPropertiesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedItem));
        OnPropertyChanged(nameof(HasSelectionAndNoDetailError));
        OnPropertyChanged(nameof(CanInstallSelected));
        OnPropertyChanged(nameof(IsSelectedBlocked));
        OnPropertyChanged(nameof(IsSelectedSuspicious));
        OnPropertyChanged(nameof(HasChangelog));
        OnPropertyChanged(nameof(HasLicense));
        OnPropertyChanged(nameof(SelectedTitle));
        OnPropertyChanged(nameof(SelectedIconKey));
        OnPropertyChanged(nameof(SelectedAuthor));
        OnPropertyChanged(nameof(SelectedVersionBadge));
        OnPropertyChanged(nameof(SelectedDownloadsText));
        OnPropertyChanged(nameof(SelectedStarsText));
        OnPropertyChanged(nameof(SelectedLicenseText));
        OnPropertyChanged(nameof(SelectedBodyMarkdown));
        OnPropertyChanged(nameof(SelectedChangelog));
        OnPropertyChanged(nameof(PrimaryInstallButtonText));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        void Refresh()
        {
            foreach (var sort in SortOptions) sort.RefreshLabel(_localization);
            foreach (var chip in CategoryChips) chip.RefreshLabel(_localization);
            foreach (var item in Items) item.RefreshLocalizedText(_localization);
            if (!string.IsNullOrEmpty(_installFeedbackLocaleKey))
            {
                var template = Loc(_installFeedbackLocaleKey, _installFeedbackFallback ?? string.Empty);
                InstallFeedback = _installFeedbackArg != null ? string.Format(template, _installFeedbackArg) : template;
            }
            NotifyDetailPropertiesChanged();
        }

        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private void OnActiveWorkspaceChanged(object? sender, Models.WorkspaceProfile? workspace)
    {
        void Notify() => OnPropertyChanged(nameof(HasActiveWorkspace));
        if (Dispatcher.UIThread.CheckAccess()) Notify();
        else Dispatcher.UIThread.Post(Notify);
    }

    private IReadOnlyList<MarketSortOptionViewModel> BuildSortOptions() =>
    [
        new(ClawHubSortOrder.Downloads, "Skills.Sort.Downloads", "Downloads", _localization),
        new(ClawHubSortOrder.Trending, "Skills.Sort.Trending", "Trending", _localization),
        new(ClawHubSortOrder.Stars, "Skills.Sort.Stars", "Stars", _localization),
        new(ClawHubSortOrder.Updated, "Skills.Sort.Updated", "Recently updated", _localization),
        new(ClawHubSortOrder.Installs, "Skills.Sort.Installs", "Installs", _localization),
        new(ClawHubSortOrder.Newest, "Skills.Sort.Newest", "Newest", _localization)
    ];

    private IReadOnlyList<MarketCategoryChipViewModel> BuildCategoryChips()
    {
        var list = new List<MarketCategoryChipViewModel>
        {
            new("all", "Skills.Category.All", "All", _localization)
        };
        foreach (var cat in ClawHubCategoryCatalog.StandardCategories)
        {
            var (key, fallback) = CategoryLocaleKey(cat);
            list.Add(new MarketCategoryChipViewModel(cat, key, fallback, _localization));
        }
        return list;
    }

    internal static (string Key, string Fallback) CategoryLocaleKey(string category) => category.ToLowerInvariant() switch
    {
        "agents" => ("Skills.Category.Agents", "Agents"),
        "automation" => ("Skills.Category.Automation", "Automation"),
        "communication" => ("Skills.Category.Communication", "Communication"),
        "creative" => ("Skills.Category.Creative", "Creative"),
        "integrations" => ("Skills.Category.Integrations", "Integrations"),
        "knowledge" => ("Skills.Category.Knowledge", "Knowledge"),
        "lifestyle" => ("Skills.Category.Lifestyle", "Lifestyle"),
        "productivity" => ("Skills.Category.Productivity", "Productivity"),
        "research" => ("Skills.Category.Research", "Research"),
        "security" => ("Skills.Category.Security", "Security"),
        _ => ("Skills.Category.Other", "Other")
    };

    private string MapApiError(ClawHubApiException ex) => ex.ErrorCode switch
    {
        "RATE_LIMITED" => Loc("Skills.Error.RateLimited", "ClawHub rate limit reached. Please try again shortly."),
        "NETWORK_ERROR" => Loc("Skills.Error.Network", "Unable to reach ClawHub. Check your network or proxy settings and retry."),
        "TIMEOUT" => Loc("Skills.Error.Timeout", "Connection to ClawHub timed out. Please try again."),
        "NOT_FOUND" => Loc("Skills.Error.NotFound", "This Skill was not found on ClawHub."),
        _ => string.Format(Loc("Skills.Error.Generic", "ClawHub request failed: {0}"), ex.Message)
    };

    private string MapInstallError(SkillMarketInstallResult result) => result.ErrorCode switch
    {
        "RATE_LIMITED" => Loc("Skills.Error.RateLimited", "ClawHub rate limit reached. Please try again shortly."),
        "NETWORK_ERROR" => Loc("Skills.Error.Network", "Unable to reach ClawHub. Check your network or proxy settings and retry."),
        "TIMEOUT" => Loc("Skills.Error.Timeout", "Connection to ClawHub timed out. Please try again."),
        "PLATFORM_BLOCKED" => Loc("Skills.Market.BlockedNotice", "This Skill is blocked by ClawHub moderation and cannot be installed."),
        _ => result.Message
    };

    private void ClearInstallFeedback()
    {
        _installFeedbackLocaleKey = null;
        _installFeedbackFallback = null;
        _installFeedbackArg = null;
        InstallFeedback = string.Empty;
        InstallFeedbackIsError = false;
    }

    private void SetLocalizedInstallFeedback(string localeKey, string fallback, string? arg, bool isError)
    {
        _installFeedbackLocaleKey = localeKey;
        _installFeedbackFallback = fallback;
        _installFeedbackArg = arg;
        InstallFeedbackIsError = isError;
        var template = Loc(localeKey, fallback);
        InstallFeedback = arg != null ? string.Format(template, arg) : template;
    }

    private string Loc(string key, string fallback) => _localization?.GetString(key, fallback) ?? fallback;

    internal static string FormatCount(long count) => count switch
    {
        >= 1_000_000 => (count / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (count / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => count.ToString(CultureInfo.InvariantCulture)
    };

    internal static string FormatVersion(string? version)
        => string.IsNullOrWhiteSpace(version) ? string.Empty : (version.StartsWith('v') ? version : "v" + version);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _listCts?.Cancel();
        _listCts?.Dispose();
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        if (_localization != null)
            _localization.LanguageChanged -= OnLanguageChanged;
        if (_workspaceService != null)
            _workspaceService.ActiveWorkspaceChanged -= OnActiveWorkspaceChanged;
    }
}

public sealed partial class MarketSortOptionViewModel : ObservableObject
{
    private readonly string _localeKey;
    private readonly string _fallback;
    [ObservableProperty] private string _label;

    public MarketSortOptionViewModel(ClawHubSortOrder order, string localeKey, string fallback, ILocalizationService? localization)
    {
        Order = order;
        _localeKey = localeKey;
        _fallback = fallback;
        _label = localization?.GetString(localeKey, fallback) ?? fallback;
    }

    public ClawHubSortOrder Order { get; }

    public void RefreshLabel(ILocalizationService? localization)
        => Label = localization?.GetString(_localeKey, _fallback) ?? _fallback;

    public override string ToString() => Label;
}

public sealed partial class MarketCategoryChipViewModel : ObservableObject
{
    private readonly string _localeKey;
    private readonly string _fallback;
    [ObservableProperty] private string _label;
    [ObservableProperty] private bool _isSelected;

    public MarketCategoryChipViewModel(string key, string localeKey, string fallback, ILocalizationService? localization)
    {
        Key = key;
        _localeKey = localeKey;
        _fallback = fallback;
        _label = localization?.GetString(localeKey, fallback) ?? fallback;
    }

    public string Key { get; }

    public void RefreshLabel(ILocalizationService? localization)
        => Label = localization?.GetString(_localeKey, _fallback) ?? _fallback;
}

public sealed partial class MarketplaceSkillItemViewModel : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _hasAvailableUpdate;
    [ObservableProperty] private string _stateBadgeText = string.Empty;
    [ObservableProperty] private string _officialBadgeText = string.Empty;
    [ObservableProperty] private string _metaLine = string.Empty;

    public MarketplaceSkillItemViewModel(
        ClawHubSkillSummary summary,
        SkillInstallRecord? installedRecord,
        ILocalizationService? localization)
    {
        Summary = summary;
        InstalledRecord = installedRecord;
        IconKey = SkillIconResolver.ResolveIconKey(
            summary.Slug,
            summary.Summary,
            summary.Categories,
            summary.Icon,
            summary.Topics);
        UpdateInstallRecord(installedRecord, localization);
    }

    public ClawHubSkillSummary Summary { get; }
    public SkillInstallRecord? InstalledRecord { get; private set; }
    public string IconKey { get; }
    public bool HasStateBadge => !string.IsNullOrWhiteSpace(StateBadgeText);
    public bool IsBlocked => Summary.IsMalwareBlocked;

    public void UpdateInstallRecord(SkillInstallRecord? record, ILocalizationService? localization)
    {
        InstalledRecord = record;
        IsInstalled = record != null;
        HasAvailableUpdate = record != null
            && !string.IsNullOrWhiteSpace(Summary.LatestVersion)
            && !string.IsNullOrWhiteSpace(record.InstalledVersion)
            && !string.Equals(Summary.LatestVersion, record.InstalledVersion, StringComparison.OrdinalIgnoreCase);
        RefreshLocalizedText(localization);
    }

    public void RefreshLocalizedText(ILocalizationService? localization)
    {
        string Loc(string key, string fallback) => localization?.GetString(key, fallback) ?? fallback;

        OfficialBadgeText = Summary.IsOfficialPublisher ? Loc("Skills.Market.Official", "Official") : string.Empty;
        if (Summary.IsMalwareBlocked)
            StateBadgeText = Loc("Skills.Market.PlatformBlocked", "Blocked");
        else if (HasAvailableUpdate)
            StateBadgeText = Loc("Skills.Market.HasUpdate", "Update");
        else if (IsInstalled)
            StateBadgeText = Loc("Skills.Market.Installed", "Installed");
        else
            StateBadgeText = string.Empty;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Summary.AuthorLabel)) parts.Add(Summary.AuthorLabel);
        var ver = SkillMarketplaceViewModel.FormatVersion(Summary.LatestVersion);
        if (!string.IsNullOrWhiteSpace(ver)) parts.Add(ver);
        if (Summary.Downloads > 0)
            parts.Add(string.Format(Loc("Skills.Market.Downloads", "{0} downloads"), SkillMarketplaceViewModel.FormatCount(Summary.Downloads)));
        if (Summary.Stars > 0)
            parts.Add(string.Format(Loc("Skills.Market.Stars", "{0} stars"), SkillMarketplaceViewModel.FormatCount(Summary.Stars)));
        MetaLine = string.Join(" · ", parts);
        OnPropertyChanged(nameof(HasStateBadge));
    }
}
