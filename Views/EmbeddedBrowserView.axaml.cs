using Athena.UI.Controls;
using Athena.UI.Services.ComputerUse;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Serilog;
using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Views;

[SuppressMessage("Design", "CA1001",
    Justification = "The cursor overlay and headless resize token are disposed when the view detaches from the visual tree.")]
public sealed partial class EmbeddedBrowserView : UserControl
{
    public static readonly StyledProperty<bool> PreviewEnabledProperty =
        AvaloniaProperty.Register<EmbeddedBrowserView, bool>(nameof(PreviewEnabled));

    private readonly BrowserCursorOverlay _cursorOverlay = new();
    private EmbeddedBrowserViewModel? _model;
    private Window? _owner;
    private ChromeBrowserPage? _page;
    private CancellationTokenSource? _headlessResizeCts;
    private BrowserViewportSize? _lastHeadlessSize;
    private CancellationTokenSource? _frozenPreviewCts;
    private Bitmap? _frozenPreviewBitmap;
    private ChromeBrowserPage? _frozenPreviewPage;
    private int _frozenPreviewVersion;
    private DispatcherTimer? _zoomPollTimer;
    private bool _attached;
    private bool _postLayoutSyncPending;

    private bool CanShowSurface => _attached && PreviewEnabled && IsEffectivelyVisible
        && _owner is not { WindowState: WindowState.Minimized } && _owner is not { IsVisible: false };

    public bool PreviewEnabled
    {
        get => GetValue(PreviewEnabledProperty);
        set => SetValue(PreviewEnabledProperty, value);
    }

    internal ComputerUseCursor? ActiveCursor { get; private set; }
    internal bool IsInteractionShieldActive { get; private set; }
    internal bool HasFrozenPreview => FrozenPreviewImage.IsVisible && FrozenPreviewImage.Source is not null;

    public EmbeddedBrowserView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindModel();
        BrowserSurface.SizeChanged += (_, _) =>
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        };
        CefHost.SizeChanged += (_, _) =>
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        };
        CefHost.NativeHandleChanged += _ =>
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        };
        AddressBox.GotFocus += (_, _) => _model?.SetAddressEditing(true);
        AddressBox.LostFocus += (_, _) => _model?.SetAddressEditing(false);
        AddHandler(KeyDownEvent, OnBrowserKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            _owner = owner;
            owner.PropertyChanged += OnOwnerPropertyChanged;
            owner.ScalingChanged += OnOwnerScalingChanged;
            owner.PositionChanged += OnOwnerPositionChanged;
        }
        BindModel();
        SchedulePostLayoutSync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _postLayoutSyncPending = false;
        if (_owner is not null)
        {
            _owner.PropertyChanged -= OnOwnerPropertyChanged;
            _owner.ScalingChanged -= OnOwnerScalingChanged;
            _owner.PositionChanged -= OnOwnerPositionChanged;
        }
        _owner = null;
        _headlessResizeCts?.Cancel();
        _headlessResizeCts?.Dispose();
        _headlessResizeCts = null;
        UpdateZoomPollTimer(active: false);
        _zoomPollTimer = null;
        ClearFrozenPreview();
        _cursorOverlay.Dispose();
        if (_page is not null)
        {
            _page.CursorChanged -= OnCursorChanged;
            _page.ViewportChanged -= OnCursorChanged;
            _page = null;
        }
        _model?.DetachSurface();
        BindModel();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PreviewEnabledProperty || change.Property == IsVisibleProperty)
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        }
    }

    private void OnOwnerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty)
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        }
    }

    private void OnOwnerScalingChanged(object? sender, EventArgs e)
    {
        SyncSurfaceAndCursor();
        SchedulePostLayoutSync();
    }

    private void SchedulePostLayoutSync()
    {
        if (!_attached || _postLayoutSyncPending)
            return;
        _postLayoutSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _postLayoutSyncPending = false;
            if (_attached)
                SyncSurfaceAndCursor();
        }, DispatcherPriority.Loaded);
    }

    private void OnOwnerPositionChanged(object? sender, EventArgs e) => RefreshCursor();

    private void BindModel()
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.TaskFrameCaptured -= OnTaskFrameCaptured;
            _model.SetClipboardHandler(null);
        }
        _model = _attached ? DataContext as EmbeddedBrowserViewModel : null;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.TaskFrameCaptured += OnTaskFrameCaptured;
            _model.SetClipboardHandler(CopyTextToTopLevelClipboardAsync);
            CefHost.SetRuntimeDirectory(_model.RuntimeDirectory);
        }
        SyncSurfaceAndCursor();
    }

    private Task CopyTextToTopLevelClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        return clipboard is not null ? clipboard.SetTextAsync(text) : Task.CompletedTask;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EmbeddedBrowserViewModel.CurrentPage) or nameof(EmbeddedBrowserViewModel.HasPage)
            or nameof(EmbeddedBrowserViewModel.HasLivePage) or nameof(EmbeddedBrowserViewModel.ActivePage))
        {
            SyncSurfaceAndCursor();
            SchedulePostLayoutSync();
        }
        else if (e.PropertyName is nameof(EmbeddedBrowserViewModel.CanTakeOver)
                 or nameof(EmbeddedBrowserViewModel.CanResume)
                 or nameof(EmbeddedBrowserViewModel.IsTaskInteractionLocked))
        {
            RefreshCursor();
        }
    }

    private void SyncSurfaceAndCursor()
    {
        var visible = CanShowSurface;
        var page = visible && _model?.CurrentPage is { IsPlaceholder: false } live ? live : null;

        if (!ReferenceEquals(page, _page))
        {
            if (_page is not null)
            {
                _page.CursorChanged -= OnCursorChanged;
                _page.ViewportChanged -= OnCursorChanged;
            }
            _page = page;
            _lastHeadlessSize = null;
            if (_page is not null)
            {
                _page.CursorChanged += OnCursorChanged;
                _page.ViewportChanged += OnCursorChanged;
            }
        }

        if (_model is not null)
        {
            var bounds = CefHost.IsVisible && CefHost.Bounds.Width > 0 && CefHost.Bounds.Height > 0
                ? CefHost.Bounds
                : BrowserSurface.Bounds;
            var scale = _owner?.RenderScaling ?? 1d;
            BrowserViewportSize? measuredSize = bounds.Width > 0 && bounds.Height > 0
                ? new BrowserViewportSize(
                    Math.Max(1, (int)Math.Round(bounds.Width)),
                    Math.Max(1, (int)Math.Round(bounds.Height)),
                    scale)
                : null;

            if (visible && measuredSize is { } surfaceSize)
            {
                ClearFrozenPreview();
                _model.UpdateSurface(CefHost.NativeHandle, surfaceSize, visible: page is not null, displayedPage: page, displayScale: scale);
                if (CefNativeBridge.IsHeadlessRuntime && page is not null && surfaceSize != _lastHeadlessSize)
                {
                    _lastHeadlessSize = surfaceSize;
                    ScheduleHeadlessResize(page, surfaceSize);
                }
            }
            else
            {
                _model.UpdateSurface(CefHost.NativeHandle, measuredSize, visible: false, displayedPage: null, displayScale: scale);
                UpdateFrozenPreviewBackdrop();
            }
        }
        else
        {
            ClearFrozenPreview();
        }

        UpdateZoomPollTimer(active: visible && page is { IsPlaceholder: false } && !CefNativeBridge.IsHeadlessRuntime);
        RefreshCursor();
    }

    private void UpdateZoomPollTimer(bool active)
    {
        if (!active)
        {
            _zoomPollTimer?.Stop();
            return;
        }
        if (_zoomPollTimer is null)
        {
            _zoomPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _zoomPollTimer.Tick += (_, _) =>
            {
                if (_attached && CanShowSurface && _model is { HasLivePage: true })
                    _model.PollActiveZoom();
            };
        }
        if (!_zoomPollTimer.IsEnabled)
            _zoomPollTimer.Start();
    }

    private void OnBrowserKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null || !_model.HasLivePage || _model.IsTaskInteractionLocked || AddressBox.IsFocused)
            return;

        var mods = e.KeyModifiers;
        var primaryMod = OperatingSystem.IsMacOS()
            ? mods.HasFlag(KeyModifiers.Meta) && !mods.HasFlag(KeyModifiers.Control) && !mods.HasFlag(KeyModifiers.Alt)
            : mods.HasFlag(KeyModifiers.Control) && !mods.HasFlag(KeyModifiers.Alt) && !mods.HasFlag(KeyModifiers.Meta);
        if (!primaryMod)
            return;

        if (e.Key is Key.OemPlus or Key.Add)
        {
            _model.ZoomInCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key is Key.OemMinus or Key.Subtract)
        {
            _model.ZoomOutCommand.Execute(null);
            e.Handled = true;
        }
        else if (!mods.HasFlag(KeyModifiers.Shift) && e.Key is Key.D0 or Key.NumPad0)
        {
            _model.ZoomResetCommand.Execute(null);
            e.Handled = true;
        }
    }

    private bool ShouldFreezeBehindOverlay(out ChromeBrowserPage? livePage)
    {
        livePage = null;
        if (CanShowSurface || !_attached || !IsEffectivelyVisible || PreviewEnabled)
            return false;
        if (_model is null
            || _owner is { WindowState: WindowState.Minimized } || _owner is { IsVisible: false })
            return false;
        if (_model.CurrentPage is not { IsPlaceholder: false } current || current.Address == EmbeddedBrowser.Blank)
            return false;
        livePage = current;
        return true;
    }

    private void UpdateFrozenPreviewBackdrop()
    {
        if (!ShouldFreezeBehindOverlay(out var livePage) || livePage is null)
        {
            ClearFrozenPreview();
            return;
        }

        if (ReferenceEquals(_frozenPreviewPage, livePage) && (_frozenPreviewBitmap is not null || _frozenPreviewCts is not null))
            return;

        _frozenPreviewCts?.Cancel();
        _frozenPreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _frozenPreviewCts = cts;
        _frozenPreviewPage = livePage;
        var version = Interlocked.Increment(ref _frozenPreviewVersion);

        if (livePage.IsTask && _model?.LatestTaskFrameImage is { Length: > 0 } cachedFrame)
            _ = DecodeAndApplyFrozenBitmapAsync(cachedFrame, livePage, version, cts.Token);

        _ = CaptureAndApplyFrozenPreviewAsync(livePage, version, cts.Token);
    }

    private async Task CaptureAndApplyFrozenPreviewAsync(ChromeBrowserPage page, int version, CancellationToken token)
    {
        var bytes = await page.CaptureViewportSnapshotAsync(token).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0 || token.IsCancellationRequested)
            return;
        await DecodeAndApplyFrozenBitmapAsync(bytes, page, version, token).ConfigureAwait(false);
    }

    private void OnTaskFrameCaptured(byte[] imageBytes)
    {
        if (imageBytes.Length == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_attached || !ShouldFreezeBehindOverlay(out var livePage) || livePage is null || !livePage.IsTask)
                return;
            _frozenPreviewPage = livePage;
            var version = Volatile.Read(ref _frozenPreviewVersion);
            var token = _frozenPreviewCts?.Token ?? CancellationToken.None;
            _ = DecodeAndApplyFrozenBitmapAsync(imageBytes, livePage, version, token);
        });
    }

    private async Task DecodeAndApplyFrozenBitmapAsync(byte[] imageBytes, ChromeBrowserPage page, int version, CancellationToken token)
    {
        Bitmap? decoded = null;
        try
        {
            decoded = await Task.Run(() =>
            {
                using var stream = new MemoryStream(imageBytes, writable: false);
                return new Bitmap(stream);
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            decoded?.Dispose();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested
                || version != Volatile.Read(ref _frozenPreviewVersion)
                || !ShouldFreezeBehindOverlay(out var activePage)
                || !ReferenceEquals(activePage, page))
            {
                decoded.Dispose();
                return;
            }

            var previous = _frozenPreviewBitmap;
            _frozenPreviewBitmap = decoded;
            FrozenPreviewImage.Source = decoded;
            FrozenPreviewImage.IsVisible = true;
            previous?.Dispose();
        });
    }

    private void ClearFrozenPreview()
    {
        Interlocked.Increment(ref _frozenPreviewVersion);
        _frozenPreviewCts?.Cancel();
        _frozenPreviewCts?.Dispose();
        _frozenPreviewCts = null;
        _frozenPreviewPage = null;
        FrozenPreviewImage.IsVisible = false;
        FrozenPreviewImage.Source = null;
        _frozenPreviewBitmap?.Dispose();
        _frozenPreviewBitmap = null;
    }

    private void ScheduleHeadlessResize(ChromeBrowserPage page, BrowserViewportSize size)
    {
        _headlessResizeCts?.Cancel();
        _headlessResizeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _headlessResizeCts = cts;
        _ = ApplyHeadlessResizeAsync(page, size, cts);
    }

    private static async Task ApplyHeadlessResizeAsync(ChromeBrowserPage page, BrowserViewportSize size, CancellationTokenSource cts)
    {
        try
        {
            await page.ResizeAsync(size, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Debug("Headless CEF viewport resize ended: {Error}", ex.Message);
        }
    }

    private void OnCursorChanged(ChromeBrowserPage page) => Dispatcher.UIThread.Post(() =>
    {
        if (ReferenceEquals(_page, page)) RefreshCursor();
    });

    private void RefreshCursor()
    {
        var viewingTaskTab = CanShowSurface && _page?.IsTask == true;
        var lockInteraction = viewingTaskTab && _model?.IsTaskInteractionLocked == true;
        var showPausedCursor = viewingTaskTab && _model?.CanResume == true;
        var cursor = lockInteraction
            ? (_page?.Cursor ?? ComputerUseCursor.Observe(null))
            : (showPausedCursor ? _page?.Cursor : null);

        var wasLocked = IsInteractionShieldActive;
        IsInteractionShieldActive = lockInteraction;
        ActiveCursor = cursor;

        if (lockInteraction && !wasLocked)
            _model?.SetSurfaceFocus(false);

        if (cursor is null || _owner is null || BrowserSurface.Bounds is not { Width: > 0, Height: > 0 } bounds)
        {
            _cursorOverlay.Hide();
            return;
        }

        var topLeft = BrowserSurface.PointToScreen(new Point(0, 0));
        var bottomRight = BrowserSurface.PointToScreen(new Point(bounds.Width, bounds.Height));
        var region = new PixelRect(topLeft, bottomRight);
        var scale = OperatingSystem.IsMacOS() ? 1d : _owner.RenderScaling;
        _cursorOverlay.Show(
            _owner,
            region,
            scale,
            cursor,
            blockUserInput: lockInteraction,
            shieldBadgeText: _model?.ShieldBadgeText,
            shieldBlockedHintText: _model?.ShieldBlockedHintText);
    }
}
