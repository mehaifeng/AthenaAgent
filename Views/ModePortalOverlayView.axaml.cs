using System;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Athena.UI.Views;

public partial class ModePortalOverlayView : UserControl
{
    private const double EntranceTypographyFadeMs = 480.0;
    private const double SelectionTypographyFadeMs = 560.0;
    private const double DismissTypographyFadeMs = 240.0;

    private ModePortalCanvas? _canvas;
    private Panel? _typographyLayer;
    private Grid? _columnsGrid;
    private Grid? _hitGrid;
    private bool _isAttachedToVisualTree;

    public ModePortalOverlayView()
    {
        InitializeComponent();
        _canvas = this.FindControl<ModePortalCanvas>("PortalCanvas");
        _typographyLayer = this.FindControl<Panel>("PortalTypographyLayer");
        _columnsGrid = this.FindControl<Grid>("PortalColumnsGrid");
        _hitGrid = this.FindControl<Grid>("PortalHitGrid");

        if (_canvas != null)
        {
            _canvas.EntranceChromeReady += OnCanvasEntranceChromeReady;
            _canvas.TransitionStarted += OnCanvasTransitionStarted;
            _canvas.TransitionCompleted += OnCanvasTransitionCompleted;
            _canvas.DismissCompleted += OnCanvasDismissCompleted;
            _canvas.SeamLayoutChanged += OnCanvasSeamLayoutChanged;
        }

        if (_hitGrid != null)
        {
            _hitGrid.PointerMoved += OnHitGridPointerMoved;
            _hitGrid.PointerExited += OnHitGridPointerExited;
        }

        var leftZone = this.FindControl<Border>("PeripatosHitZone");
        if (leftZone != null) leftZone.PointerPressed += (_, e) => OnZonePressed(AppMode.Peripatos, e);

        var midZone = this.FindControl<Border>("ErgasterionHitZone");
        if (midZone != null) midZone.PointerPressed += (_, e) => OnZonePressed(AppMode.Ergasterion, e);

        var rightZone = this.FindControl<Border>("PolisHitZone");
        if (rightZone != null) rightZone.PointerPressed += (_, e) => OnZonePressed(AppMode.Polis, e);

        KeyDown += OnPortalKeyDown;
    }

    private void OnCanvasSeamLayoutChanged(double seam1, double seam2)
    {
        if (_canvas?.ShowPolis != true)
        {
            var leftW = Math.Max(0.10, seam1);
            var rightW = Math.Max(0.10, 1.0 - seam1);
            ApplyGridColumnRatios(_columnsGrid, leftW, rightW, 0.0);
            ApplyGridColumnRatios(_hitGrid, leftW, rightW, 0.0);
            return;
        }

        var w0 = Math.Max(0.10, seam1);
        var w1 = Math.Max(0.10, seam2 - seam1);
        var w2 = Math.Max(0.10, 1.0 - seam2);
        ApplyGridColumnRatios(_columnsGrid, w0, w1, w2);
        ApplyGridColumnRatios(_hitGrid, w0, w1, w2);
    }

    private static void ApplyGridColumnRatios(Grid? grid, double w0, double w1, double w2)
    {
        if (grid == null || grid.ColumnDefinitions.Count < 3) return;
        grid.ColumnDefinitions[0].Width = new GridLength(w0, GridUnitType.Star);
        grid.ColumnDefinitions[1].Width = new GridLength(w1, GridUnitType.Star);
        grid.ColumnDefinitions[2].Width = w2 > 0.0
            ? new GridLength(w2, GridUnitType.Star)
            : new GridLength(0, GridUnitType.Pixel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttachedToVisualTree = true;
        if (IsVisible && DataContext is ModePortalViewModel && _canvas is { IsActive: false })
        {
            SyncCanvasActivation(true);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_isAttachedToVisualTree && IsVisible && DataContext is ModePortalViewModel && _canvas is { IsActive: false })
        {
            SyncCanvasActivation(true);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            SyncCanvasActivation(change.GetNewValue<bool>());
        }
    }

    private void SyncCanvasActivation(bool visible)
    {
        if (!visible)
        {
            _canvas?.SetActive(false);
            SetTypographyOpacity(0.0, animate: false);
            return;
        }

        if (DataContext is ModePortalViewModel vm)
        {
            var (playReverseEntrance, origin) = vm.ConsumeEntranceRequest();
            SetTypographyOpacity(playReverseEntrance ? 0.0 : 1.0, animate: false);
            if (_canvas != null)
            {
                _canvas.SetCurrentValue(ModePortalCanvas.ShowPolisProperty, vm.IsGameModeEnabled);
                _canvas.SetActive(true, playReverseEntrance, origin);
                OnCanvasSeamLayoutChanged(_canvas.CurrentSeam1, _canvas.CurrentSeam2);
            }
            Focus();
            if (!IsFocused)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsVisible && !IsFocused) Focus();
                }, DispatcherPriority.Input);
            }
        }
        else if (_isAttachedToVisualTree)
        {
            SetTypographyOpacity(1.0, animate: false);
            _canvas?.SetActive(true);
        }
    }

    private void SetTypographyOpacity(double targetOpacity, bool animate, double durationMs = SelectionTypographyFadeMs)
    {
        if (_typographyLayer == null) return;
        if (!animate)
        {
            _typographyLayer.Transitions = null;
            _typographyLayer.Opacity = targetOpacity;
            return;
        }

        _typographyLayer.Transitions =
        [
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                Easing = new SineEaseOut()
            }
        ];
        _typographyLayer.Opacity = targetOpacity;
    }

    internal void RequestAnimatedDismiss()
    {
        if (_canvas == null || DataContext is not ModePortalViewModel vm || !vm.CanDismiss || vm.IsTransitioning)
            return;

        vm.NotifyDismissStarted();
        SetTypographyOpacity(0.0, animate: true, DismissTypographyFadeMs);
        _canvas.BeginDismiss();
    }

    private void OnPortalBackClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RequestAnimatedDismiss();
    }

    private void OnHitGridPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_canvas == null) return;
        _canvas.UpdatePointer(e.GetPosition(_canvas));
    }

    private void OnHitGridPointerExited(object? sender, PointerEventArgs e) => _canvas?.ClearPointer();

    private void OnZonePressed(AppMode mode, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (_canvas == null) return;
        var pt = e.GetPosition(_canvas);
        // Resolve mode consistently using canvas seams so clicking during accordion motion always hits visually expected panel
        var w = Math.Max(1.0, _canvas.Bounds.Width);
        var resolved = _canvas.ResolveModeAtNormalizedX(Math.Clamp(pt.X / w, 0.0, 1.0));
        _canvas.BeginSelection(resolved, pt);
    }

    private void OnPortalKeyDown(object? sender, KeyEventArgs e)
    {
        if (_canvas == null || DataContext is not ModePortalViewModel vm || vm.IsTransitioning) return;

        if (e.Key == Key.Escape && vm.CanDismiss)
        {
            RequestAnimatedDismiss();
            e.Handled = true;
            return;
        }

        if (vm.IsEntering) return;

        var maxPanelIndex = vm.IsGameModeEnabled ? 2 : 1;
        if (e.Key == Key.Left)
        {
            var cur = vm.HoveredMode is { } hm ? ModePortalCanvas.PanelIndexOf(hm) : 1;
            var next = Math.Max(0, cur - 1);
            _canvas.SetKeyboardPreview(ModePortalCanvas.ModeOfPanel(next));
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            var cur = vm.HoveredMode is { } hm ? ModePortalCanvas.PanelIndexOf(hm) : 0;
            var next = Math.Min(maxPanelIndex, cur + 1);
            _canvas.SetKeyboardPreview(ModePortalCanvas.ModeOfPanel(next));
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space)
        {
            var chosen = vm.HoveredMode ?? AppMode.Peripatos;
            if (!vm.IsGameModeEnabled && chosen == AppMode.Polis) chosen = AppMode.Ergasterion;
            _canvas.BeginSelection(chosen);
            e.Handled = true;
        }
    }

    internal void SelectModeImmediatelyForTest(AppMode mode) => _canvas?.CompleteImmediately(mode);

    private void OnCanvasEntranceChromeReady(object? sender, EventArgs e)
    {
        if (DataContext is ModePortalViewModel vm) vm.NotifyEntranceChromeReady();
        SetTypographyOpacity(1.0, animate: true, EntranceTypographyFadeMs);
    }

    private void OnCanvasTransitionStarted(object? sender, AppMode mode)
    {
        if (DataContext is ModePortalViewModel vm) vm.NotifyTransitionStarted(mode);
        SetTypographyOpacity(0.0, animate: true, SelectionTypographyFadeMs);
    }

    private void OnCanvasTransitionCompleted(object? sender, AppMode mode)
    {
        if (DataContext is ModePortalViewModel vm) vm.NotifyTransitionCompleted(mode);
    }

    private void OnCanvasDismissCompleted(object? sender, EventArgs e)
    {
        if (DataContext is ModePortalViewModel vm) vm.NotifyDismissCompleted();
    }
}
