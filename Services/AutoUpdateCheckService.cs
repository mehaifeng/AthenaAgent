using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services;

/// <summary>
/// 应用自动检查更新服务：在主窗口启动后延迟执行首次静默检测，并按固定间隔周期复检。
/// 网络或远端异常在自动模式下仅记日志、不弹窗打扰用户；发现新版本后暴露给主窗口提示卡片，
/// 若应用当前不在前台则顺带发一条系统通知把用户叫回来。
/// </summary>
public sealed class AutoUpdateCheckService : IAutoUpdateCheckService
{
    public const string UpdateNotificationKey = "athena.app-update";

    public static readonly TimeSpan DefaultStartupDelay = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan DefaultReEnableDelay = TimeSpan.FromSeconds(1);

    private readonly IUpdateService _updateService;
    private readonly IConfigService _configService;
    private readonly ISystemNotificationService? _notifications;
    private readonly IAppForegroundProbe? _foregroundProbe;
    private readonly ILocalizationService? _localizationService;
    private readonly ILogger _logger;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _checkInterval;
    private readonly TimeSpan _reEnableDelay;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Timer _timer;

    private CancellationTokenSource? _autoCheckCts;
    private Task _notificationTail = Task.CompletedTask;
    private UpdateCheckResult? _availableUpdate;
    private string? _dismissedVersion;
    private string? _notifiedVersion;
    private bool _lastAutoCheckEnabled;
    private bool _isChecking;
    private bool _started;
    private bool _disposed;

    public AutoUpdateCheckService(
        IUpdateService updateService,
        IConfigService configService,
        ILogger logger,
        ISystemNotificationService? notifications = null,
        IAppForegroundProbe? foregroundProbe = null,
        ILocalizationService? localizationService = null)
        : this(
            updateService,
            configService,
            logger,
            notifications,
            foregroundProbe,
            localizationService,
            DefaultStartupDelay,
            DefaultCheckInterval,
            DefaultReEnableDelay)
    {
    }

    internal AutoUpdateCheckService(
        IUpdateService updateService,
        IConfigService configService,
        ILogger logger,
        ISystemNotificationService? notifications,
        IAppForegroundProbe? foregroundProbe,
        ILocalizationService? localizationService,
        TimeSpan startupDelay,
        TimeSpan checkInterval,
        TimeSpan reEnableDelay)
    {
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = (logger ?? Log.Logger).ForContext<AutoUpdateCheckService>();
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        _localizationService = localizationService;
        _startupDelay = startupDelay;
        _checkInterval = checkInterval;
        _reEnableDelay = reEnableDelay;

        if (_notifications == null)
        {
            _logger.Debug("AutoUpdateCheckService initialized without system notification service; OS notifications disabled.");
        }

        _lastAutoCheckEnabled = ReadAutoCheckEnabled();
        _configService.ConfigChanged += OnConfigChanged;
        _timer = new Timer(OnTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public UpdateCheckResult? AvailableUpdate
    {
        get { lock (_stateLock) return _availableUpdate; }
    }

    public bool IsPromptVisible
    {
        get
        {
            lock (_stateLock)
            {
                return _availableUpdate != null
                       && !string.Equals(_dismissedVersion, _availableUpdate.LatestVersion, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public bool HasUnreadUpdateBadge
    {
        get { lock (_stateLock) return _availableUpdate != null; }
    }

    public bool IsChecking
    {
        get { lock (_stateLock) return _isChecking; }
    }

    public event EventHandler? StateChanged;

    public void Start()
    {
        lock (_stateLock)
        {
            if (_started || _disposed) return;
            _started = true;
            _lastAutoCheckEnabled = ReadAutoCheckEnabled();
            _timer.Change(_startupDelay, _checkInterval);
        }

        _logger.Information(
            "Auto update check service started (startupDelay={StartupDelay}, interval={Interval})",
            _startupDelay,
            _checkInterval);
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_stateLock)
        {
            if (!_started) return;
            _started = false;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ctsToCancel = _autoCheckCts;
            _autoCheckCts = null;
        }

        CancelOnly(ctsToCancel);
        _logger.Information("Auto update check service stopped");
    }

    public async Task<UpdateCheckResult?> CheckNowAsync(bool isAutomatic = true, CancellationToken cancellationToken = default)
    {
        if (IsDisposed()) return null;
        if (isAutomatic && !ReadAutoCheckEnabled()) return null;

        using var autoCts = isAutomatic ? new CancellationTokenSource() : null;
        using var linkedCts = autoCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, autoCts.Token, cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        var acquiredGate = false;

        try
        {
            if (!await _checkGate.WaitAsync(0, linkedCts.Token).ConfigureAwait(false))
            {
                return AvailableUpdate;
            }

            acquiredGate = true;
            if (isAutomatic)
            {
                lock (_stateLock)
                {
                    if (_disposed) return null;
                    _autoCheckCts = autoCts;
                }
            }

            if (isAutomatic && !ReadAutoCheckEnabled()) return null;

            SetChecking(true);

            var result = await _updateService.CheckForUpdatesAsync(linkedCts.Token).ConfigureAwait(false);
            if (isAutomatic && !ReadAutoCheckEnabled())
            {
                return null;
            }

            if (!result.IsSuccess)
            {
                if (isAutomatic)
                {
                    _logger.Debug("Automatic update check did not succeed: {Error}", result.ErrorMessage);
                }

                return result;
            }

            ApplyCheckResult(result, isAutomatic);
            return result;
        }
        catch (OperationCanceledException)
        {
            _logger.Debug("Update check cancelled (automatic={IsAutomatic})", isAutomatic);
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Unexpected error during update check (automatic={IsAutomatic})", isAutomatic);
            return null;
        }
        finally
        {
            if (autoCts != null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_autoCheckCts, autoCts))
                    {
                        _autoCheckCts = null;
                    }
                }
            }

            if (acquiredGate)
            {
                SetChecking(false);
                try { _checkGate.Release(); }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during app shutdown.
                }
            }
        }
    }

    public void ReportManualCheckResult(UpdateCheckResult result)
    {
        if (result == null || !result.IsSuccess || IsDisposed()) return;
        ApplyCheckResult(result, isAutomatic: false);
    }

    public void DismissPromptForCurrentVersion()
    {
        var changed = false;
        lock (_stateLock)
        {
            if (_availableUpdate != null
                && !string.Equals(_dismissedVersion, _availableUpdate.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                _dismissedVersion = _availableUpdate.LatestVersion;
                changed = true;
            }
        }

        WithdrawSystemNotification();
        if (changed)
        {
            RaiseStateChanged();
        }
    }

    public void WithdrawSystemNotification()
    {
        if (_notifications == null) return;
        lock (_stateLock)
        {
            var previous = _notificationTail;
            _notificationTail = SafeWithdrawAsync(previous);
        }
    }

    private void OnTimerTick(object? state)
    {
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        try
        {
            await CheckNowAsync(isAutomatic: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Scheduled automatic update check tick failed");
        }
    }

    private void OnConfigChanged(object? sender, AppConfig config)
    {
        var enabled = config?.AutoCheckUpdates ?? true;
        CancellationTokenSource? ctsToCancel = null;
        var shouldClear = false;
        var shouldSchedulePromptCheck = false;

        lock (_stateLock)
        {
            if (_disposed) return;
            var wasEnabled = _lastAutoCheckEnabled;
            _lastAutoCheckEnabled = enabled;

            if (!enabled)
            {
                ctsToCancel = _autoCheckCts;
                _autoCheckCts = null;
                if (_availableUpdate != null || _dismissedVersion != null || _notifiedVersion != null)
                {
                    _availableUpdate = null;
                    _dismissedVersion = null;
                    _notifiedVersion = null;
                    shouldClear = true;
                }
            }
            else if (!wasEnabled && _started && _availableUpdate == null)
            {
                shouldSchedulePromptCheck = true;
                _timer.Change(_reEnableDelay, _checkInterval);
            }
        }

        CancelOnly(ctsToCancel);
        if (!enabled)
        {
            WithdrawSystemNotification();
        }

        if (shouldClear)
        {
            RaiseStateChanged();
        }
        else if (shouldSchedulePromptCheck)
        {
            _logger.Information("AutoCheckUpdates re-enabled; scheduling background check");
        }
    }

    private void ApplyCheckResult(UpdateCheckResult result, bool isAutomatic)
    {
        var isForeground = TryReadIsForeground();
        var shouldNotifyOs = false;
        var shouldWithdrawOs = false;
        var stateChanged = false;

        lock (_stateLock)
        {
            if (_disposed) return;

            if (result.IsUpdateAvailable)
            {
                var previousVersion = _availableUpdate?.LatestVersion;
                var wasPromptVisible = _availableUpdate != null
                                       && !string.Equals(_dismissedVersion, _availableUpdate.LatestVersion, StringComparison.OrdinalIgnoreCase);

                _availableUpdate = result;

                // 手动检查发现更新时，用户正在操作更新流程，不额外弹出右下角卡片，仅同步徽点与版本信息。
                if (!isAutomatic)
                {
                    _dismissedVersion = result.LatestVersion;
                    shouldWithdrawOs = true;
                }
                else if (!string.Equals(previousVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    // 若推出了更新的版本号，重新展示提示卡片。
                    if (!string.Equals(_dismissedVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        _dismissedVersion = null;
                    }
                }

                var isPromptVisibleNow = !string.Equals(_dismissedVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase);
                stateChanged = !string.Equals(previousVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase)
                               || wasPromptVisible != isPromptVisibleNow;

                if (isAutomatic
                    && _notifications != null
                    && !isForeground
                    && !string.Equals(_notifiedVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    _notifiedVersion = result.LatestVersion;
                    shouldNotifyOs = true;
                }
            }
            else if (_availableUpdate != null || _dismissedVersion != null || _notifiedVersion != null)
            {
                _availableUpdate = null;
                _dismissedVersion = null;
                _notifiedVersion = null;
                shouldWithdrawOs = true;
                stateChanged = true;
            }
        }

        if (shouldWithdrawOs)
        {
            WithdrawSystemNotification();
        }
        else if (shouldNotifyOs)
        {
            PostUpdateNotification(result);
        }

        if (stateChanged)
        {
            RaiseStateChanged();
        }
    }

    private bool TryReadIsForeground()
    {
        if (_foregroundProbe == null) return false;
        try
        {
            return _foregroundProbe.IsForeground;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not query foreground state for update notification; treating window as foreground.");
            return true;
        }
    }

    private void PostUpdateNotification(UpdateCheckResult result)
    {
        if (_notifications == null) return;

        var title = L("Notification.Update.Title", "New Athena version available");
        var body = string.Format(
            CultureInfo.CurrentCulture,
            L("Notification.Update.Body", "Version {0} is available. Return to Athena to view details and update."),
            result.LatestVersion);

        var request = new SystemNotificationRequest
        {
            Title = title,
            Body = body,
            Urgency = SystemNotificationUrgency.Normal,
            Key = UpdateNotificationKey
        };

        lock (_stateLock)
        {
            var previous = _notificationTail;
            _notificationTail = SafeNotifyAsync(previous, request);
        }
    }

    private async Task SafeNotifyAsync(Task previous, SystemNotificationRequest request)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _notifications!.ShowAsync(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Background update system notification failed");
        }
    }

    private async Task SafeWithdrawAsync(Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _notifications!.WithdrawAsync(UpdateNotificationKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Withdrawing update system notification failed");
        }
    }

    private bool ReadAutoCheckEnabled()
    {
        try
        {
            return _configService.Load().AutoCheckUpdates;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Could not read AutoCheckUpdates from config; defaulting to enabled.");
            return true;
        }
    }

    private void SetChecking(bool value)
    {
        var changed = false;
        lock (_stateLock)
        {
            if (_isChecking != value)
            {
                _isChecking = value;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    private bool IsDisposed()
    {
        lock (_stateLock) return _disposed;
    }

    private string L(string key, string fallback) =>
        _localizationService?.GetString(key, fallback) ?? fallback;

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private static void CancelOnly(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException)
        {
            // Already disposed on completion path.
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            ctsToCancel = _autoCheckCts;
            _autoCheckCts = null;
        }

        _configService.ConfigChanged -= OnConfigChanged;
        _timer.Dispose();
        CancelOnly(ctsToCancel);
        try { _lifetimeCts.Cancel(); }
        catch (ObjectDisposedException)
        {
            // Safe during repeated cleanup.
        }
        _lifetimeCts.Dispose();
        _checkGate.Dispose();
    }
}
