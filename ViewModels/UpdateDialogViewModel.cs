using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

/// <summary>
/// 统一的应用更新确认与下载进度弹窗视图模型。
/// 支持由右下角自动更新提示卡片直达，也支持从「关于与更新」手动检查进入。
/// </summary>
public sealed partial class UpdateDialogViewModel : ViewModelBase, IDisposable
{
    private readonly IUpdateService _updateService;
    private readonly ILocalizationService? _localizationService;
    private readonly Action _shutdownApplication;
    private readonly ILogger _logger = Log.ForContext<UpdateDialogViewModel>();
    private CancellationTokenSource? _applyCts;
    private bool _disposed;

    public UpdateDialogViewModel(
        UpdateCheckResult checkResult,
        IUpdateService updateService,
        ILocalizationService? localizationService = null,
        Action? shutdownApplication = null)
    {
        CheckResult = checkResult ?? throw new ArgumentNullException(nameof(checkResult));
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _localizationService = localizationService;
        _shutdownApplication = shutdownApplication ?? DefaultShutdownApplication;
    }

    public UpdateCheckResult CheckResult { get; }

    public string WindowTitle => L("About.Update.Available.Title", "New version available");

    public string CurrentVersion => FormatVersion(CheckResult.CurrentVersion);

    public string LatestVersion => FormatVersion(CheckResult.LatestVersion);

    public string VersionSummary => $"{CurrentVersion} → {LatestVersion}";

    public string PublishedAtText => UpdateDisplayFormatter.FormatPublishedAt(CheckResult, _localizationService);

    public string DownloadSizeText => UpdateDisplayFormatter.FormatDownloadSizeSummary(CheckResult, _localizationService);

    public bool HasDownloadSize => !string.IsNullOrWhiteSpace(DownloadSizeText);

    public string ReleaseNotesText => UpdateDisplayFormatter.BuildReleaseNotesPreview(CheckResult.ReleaseNotes, _localizationService);

    public string ReleaseNotesUrl => CheckResult.ReleaseNotesUrl;

    public bool HasReleaseNotesUrl =>
        Uri.TryCreate(ReleaseNotesUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyUpdate))]
    [NotifyPropertyChangedFor(nameof(CanClose))]
    [NotifyPropertyChangedFor(nameof(CancelButtonText))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelOrCloseCommand))]
    private bool _isApplying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClose))]
    [NotifyCanExecuteChangedFor(nameof(CancelOrCloseCommand))]
    private bool _isLaunchingUpdater;

    [ObservableProperty]
    private bool _isProgressVisible;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _progressStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorMessage = string.Empty;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool CanApplyUpdate => !IsApplying;

    public bool CanClose => !IsLaunchingUpdater;

    public string CancelButtonText => IsApplying
        ? L("Common.Cancel", "Cancel")
        : L("Update.Prompt.Later", "Later");

    public Action? RequestClose { get; set; }

    [RelayCommand(CanExecute = nameof(CanApplyUpdate))]
    private async Task ApplyUpdateAsync()
    {
        if (_disposed || IsApplying) return;

        ErrorMessage = string.Empty;
        IsApplying = true;
        IsLaunchingUpdater = false;
        IsProgressVisible = true;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressStatus = L("About.Update.Progress.Preparing", "Preparing update...");

        _applyCts?.Dispose();
        _applyCts = new CancellationTokenSource();
        var token = _applyCts.Token;

        try
        {
            var progress = new Progress<UpdateProgressInfo>(OnProgressReported);
            var applyResult = await _updateService.PrepareAndLaunchUpdateAsync(CheckResult, progress, token);

            if (token.IsCancellationRequested)
            {
                ResetProgress();
                return;
            }

            if (!applyResult.IsSuccess)
            {
                ResetProgress();
                ErrorMessage = applyResult.IsPermissionDenied
                    ? L("About.Update.PermissionDenied.Message",
                        "Cannot write to the install directory. Please restart Athena with administrator/root privileges, then try again.")
                    : string.Format(
                        CultureInfo.CurrentCulture,
                        L("About.Update.Error.WithReason", "Failed to check or apply update: {0}"),
                        applyResult.ErrorMessage);
                return;
            }

            _shutdownApplication();
        }
        catch (OperationCanceledException)
        {
            _logger.Information("User cancelled in-app update download/preparation.");
            ResetProgress();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Unexpected error while applying update from dialog.");
            ResetProgress();
            ErrorMessage = string.Format(
                CultureInfo.CurrentCulture,
                L("About.Update.Error.WithReason", "Failed to check or apply update: {0}"),
                ex.Message);
        }
        finally
        {
            IsLaunchingUpdater = false;
            IsApplying = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void CancelOrClose()
    {
        if (IsApplying)
        {
            CancelOngoingApply();
            return;
        }

        RequestClose?.Invoke();
    }

    [RelayCommand]
    private void OpenReleaseNotes()
    {
        if (!HasReleaseNotesUrl) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ReleaseNotesUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to open release notes URL: {Url}", ReleaseNotesUrl);
        }
    }

    internal void CancelOngoingApply()
    {
        if (!IsApplying || IsLaunchingUpdater) return;
        try
        {
            _applyCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed on completion.
        }
    }

    private void OnProgressReported(UpdateProgressInfo info)
    {
        void Apply()
        {
            if (_disposed) return;
            IsProgressVisible = true;
            IsProgressIndeterminate = !info.Progress.HasValue;
            ProgressValue = info.Progress.HasValue
                ? Math.Clamp(info.Progress.Value * 100d, 0d, 100d)
                : 0d;
            ProgressStatus = UpdateDisplayFormatter.FormatProgressStatus(info, _localizationService);
            if (info.Stage == UpdateProgressStage.LaunchingUpdater)
            {
                IsLaunchingUpdater = true;
            }
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void ResetProgress()
    {
        IsProgressVisible = false;
        IsProgressIndeterminate = false;
        ProgressValue = 0;
        ProgressStatus = string.Empty;
    }

    private static string FormatVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "v0.0.0";
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? $"v{trimmed[1..]}"
            : $"v{trimmed}";
    }

    private static void DefaultShutdownApplication()
    {
        void Shutdown()
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        }

        if (Dispatcher.UIThread.CheckAccess()) Shutdown();
        else Dispatcher.UIThread.Post(Shutdown);
    }

    private string L(string key, string fallback) =>
        _localizationService?.GetString(key, fallback) ?? fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RequestClose = null;
        try { _applyCts?.Cancel(); }
        catch (ObjectDisposedException)
        {
            // Already disposed on previous completion.
        }
        _applyCts?.Dispose();
        _applyCts = null;
    }
}
