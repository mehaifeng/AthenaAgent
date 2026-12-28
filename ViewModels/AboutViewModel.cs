using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.Views;
using Avalonia.Threading;
using Ursa.Controls;
using Serilog;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.ViewModels;

public partial class AboutViewModel : ViewModelBase, IDisposable
{
    private const string RepositoryUrl = "https://github.com/mehaifeng/AthenaAgent";
    private const string EnglishGuideUrl = "https://github.com/mehaifeng/AthenaAgent/blob/main/Docs/Athena_User_Guide_EN.md";
    private const string ChineseGuideUrl = "https://github.com/mehaifeng/AthenaAgent/blob/main/Docs/Athena_User_Guide_CN.md";
    private readonly ILocalizationService? _localizationService;
    private readonly IUpdateService? _updateService;
    private readonly AppConfigurationSession? _configurationSession;
    private readonly IAutoUpdateCheckService? _autoUpdateCheckService;
    private readonly Func<UpdateCheckResult, Task>? _openUpdateDialogAsync;
    private readonly IModelMetadataCatalog? _metadataCatalog;
    private readonly ILogger _logger = Log.ForContext<AboutViewModel>();
    private AppConfig? _trackedConfig;
    private bool _disposed;

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private string _currentVersion;

    /// <summary>本次启动耗时文案（如 "486 ms"）；设计时或未记录时为 "—"。</summary>
    [ObservableProperty]
    private string _startupDurationText;

    public string ModelCatalogText => _metadataCatalog is { Current.Models.Count: > 0 } catalog
        ? string.Format(
            CultureInfo.CurrentCulture,
            GetString("About.ModelCatalogSummary", "{0} · {1:N0} models"),
            catalog.Current.CatalogVersion,
            catalog.Current.Models.Count)
        : "—";

    public bool CanCheckForUpdates => !IsCheckingUpdates;

    public bool CanToggleAutoCheckUpdates => _configurationSession != null;

    public bool AutoCheckUpdates
    {
        get => _configurationSession?.Current.AutoCheckUpdates ?? true;
        set
        {
            if (_configurationSession == null) return;
            if (_configurationSession.Current.AutoCheckUpdates == value) return;
            _configurationSession.Current.AutoCheckUpdates = value;
            OnPropertyChanged();
        }
    }

    public UpdateCheckResult? AvailableUpdate => _autoUpdateCheckService?.AvailableUpdate;

    public bool HasAvailableUpdate => AvailableUpdate != null;

    public string AvailableUpdateSummary => AvailableUpdate == null
        ? string.Empty
        : string.Format(
            CultureInfo.CurrentCulture,
            GetString("About.Update.Banner.Summary", "New version {0} is available."),
            AvailableUpdate.LatestVersion);

    public string AvailableUpdateDetail => AvailableUpdate == null
        ? string.Empty
        : UpdateDisplayFormatter.FormatDownloadSizeSummary(AvailableUpdate, _localizationService);

    public bool HasAvailableUpdateDetail => !string.IsNullOrWhiteSpace(AvailableUpdateDetail);

    public AboutViewModel() : this(null, null) { }

    public AboutViewModel(
        ILocalizationService? localizationService,
        IUpdateService? updateService = null,
        AppConfigurationSession? configurationSession = null,
        IAutoUpdateCheckService? autoUpdateCheckService = null,
        Func<UpdateCheckResult, Task>? openUpdateDialogAsync = null,
        IModelMetadataCatalog? metadataCatalog = null)
    {
        _localizationService = localizationService;
        _updateService = updateService;
        _configurationSession = configurationSession;
        _autoUpdateCheckService = autoUpdateCheckService;
        _openUpdateDialogAsync = openUpdateDialogAsync;
        _metadataCatalog = metadataCatalog;
        _currentVersion = _updateService?.GetCurrentVersion() ?? "0.0.0";
        _startupDurationText = App.StartupDuration is { } duration
            ? $"{duration.TotalMilliseconds:0} ms"
            : "—";
        if (_configurationSession != null)
        {
            _configurationSession.CurrentChanged += OnConfigurationCurrentChanged;
            TrackConfig(_configurationSession.Current);
        }

        if (_autoUpdateCheckService != null)
        {
            _autoUpdateCheckService.StateChanged += OnAutoUpdateStateChanged;
        }

        if (_localizationService != null)
        {
            _localizationService.LanguageChanged += OnLanguageChanged;
        }
    }

    partial void OnIsCheckingUpdatesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckForUpdates));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task OpenAvailableUpdateAsync()
    {
        var available = AvailableUpdate;
        if (available == null || _updateService == null) return;

        _autoUpdateCheckService?.DismissPromptForCurrentVersion();
        _autoUpdateCheckService?.WithdrawSystemNotification();
        await OpenUpdateDialogAsync(available);
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateService == null)
        {
            await MessageBox.ShowAsync(
                message: GetString("About.Update.Error.NoService", "Update service is not available."),
                title: GetString("About.Update.Error.Title", "Update Error"),
                button: MessageBoxButton.OK,
                icon: MessageBoxIcon.Error);
            return;
        }

        IsCheckingUpdates = true;
        try
        {
            var checkResult = await _updateService.CheckForUpdatesAsync();
            CurrentVersion = checkResult.CurrentVersion;
            if (!checkResult.IsSuccess)
            {
                await MessageBox.ShowAsync(
                    message: string.Format(
                        CultureInfo.CurrentCulture,
                        GetString("About.Update.Error.WithReason", "Failed to check updates: {0}"),
                        checkResult.ErrorMessage),
                    title: GetString("About.Update.Error.Title", "Update Error"),
                    button: MessageBoxButton.OK,
                    icon: MessageBoxIcon.Error);
                return;
            }

            _autoUpdateCheckService?.ReportManualCheckResult(checkResult);

            if (!checkResult.IsUpdateAvailable)
            {
                await MessageBox.ShowAsync(
                    message: string.Format(
                        CultureInfo.CurrentCulture,
                        GetString("About.Update.UpToDate.Message", "You are on the latest version ({0})."),
                        checkResult.CurrentVersion),
                    title: GetString("About.Update.UpToDate.Title", "No Update Available"),
                    button: MessageBoxButton.OK,
                    icon: MessageBoxIcon.Information);
                return;
            }

            await OpenUpdateDialogAsync(checkResult);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Unexpected error during update flow.");
            await MessageBox.ShowAsync(
                message: string.Format(
                    CultureInfo.CurrentCulture,
                    GetString("About.Update.Error.WithReason", "Failed to check updates: {0}"),
                    ex.Message),
                title: GetString("About.Update.Error.Title", "Update Error"),
                button: MessageBoxButton.OK,
                icon: MessageBoxIcon.Error);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private void OpenDocumentation()
    {
        var language = _localizationService?.CurrentLanguage ?? "en-US";
        var guideUrl = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? ChineseGuideUrl
            : EnglishGuideUrl;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = guideUrl,
                UseShellExecute = true
            });
            _logger.Information("Opened guide url: {GuideUrl} for language {Language}", guideUrl, language);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to open guide url: {GuideUrl}", guideUrl);
        }
    }

    [RelayCommand]
    private void OpenGitHub()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = RepositoryUrl,
                UseShellExecute = true
            });
            _logger.Information("Opened GitHub repository: {RepositoryUrl}", RepositoryUrl);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to open GitHub repository: {RepositoryUrl}", RepositoryUrl);
        }
    }

    private Task OpenUpdateDialogAsync(UpdateCheckResult checkResult)
    {
        if (_openUpdateDialogAsync != null)
        {
            return _openUpdateDialogAsync(checkResult);
        }

        if (_updateService == null) return Task.CompletedTask;
        return UpdateDialogWindow.ShowModalAsync(checkResult, _updateService, _localizationService);
    }

    private void TrackConfig(AppConfig? config)
    {
        if (_trackedConfig != null)
        {
            _trackedConfig.PropertyChanged -= OnConfigPropertyChanged;
        }

        _trackedConfig = config;
        if (_trackedConfig != null)
        {
            _trackedConfig.PropertyChanged += OnConfigPropertyChanged;
        }
    }

    private void OnConfigurationCurrentChanged(object? sender, AppConfig config)
    {
        TrackConfig(config);
        OnPropertyChanged(nameof(AutoCheckUpdates));
    }

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppConfig.AutoCheckUpdates))
        {
            OnPropertyChanged(nameof(AutoCheckUpdates));
        }
    }

    private void OnAutoUpdateStateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) RaiseAvailableUpdateChanged();
        else Dispatcher.UIThread.Post(RaiseAvailableUpdateChanged);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RaiseAvailableUpdateChanged();
        OnPropertyChanged(nameof(ModelCatalogText));
    }

    private void RaiseAvailableUpdateChanged()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(AvailableUpdate));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(AvailableUpdateSummary));
        OnPropertyChanged(nameof(AvailableUpdateDetail));
        OnPropertyChanged(nameof(HasAvailableUpdateDetail));
    }

    private string GetString(string key, string fallback)
    {
        return _localizationService?.GetString(key, fallback) ?? fallback;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TrackConfig(null);
        if (_configurationSession != null)
        {
            _configurationSession.CurrentChanged -= OnConfigurationCurrentChanged;
        }
        if (_autoUpdateCheckService != null)
        {
            _autoUpdateCheckService.StateChanged -= OnAutoUpdateStateChanged;
        }
        if (_localizationService != null)
        {
            _localizationService.LanguageChanged -= OnLanguageChanged;
        }
    }
}
