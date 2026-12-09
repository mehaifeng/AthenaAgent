using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace Athena.UI.Controls;

/// <summary>
/// 右侧集成标题栏内的统一标签条：支持鼠标滚轮横向滚动、左右边缘渐隐、左键拖拽重排、
/// 中键关闭以及与紧邻的「+」自定义功能页入口按钮零冲突共存。
/// </summary>
public sealed partial class RightPaneTabBar : UserControl
{
    private const double TabWheelStepDip = 48d;
    private const double TabDragThresholdDip = 6d;
    private const double TabSpacingDip = 2d;
    private const double TabEdgeAutoScrollZoneDip = 24d;
    private const double TabEdgeAutoScrollStepDip = 18d;

    private RightPaneViewModel? _model;
    private bool _attached;
    private double _lastFadeViewportWidth = -1;

    private RightPaneTabItemViewModel? _dragTab;
    private Border? _dragTabBorder;
    private double _dragStartX;
    private bool _isDraggingTab;

    internal bool IsLeftTabEdgeFaded { get; private set; }
    internal bool IsRightTabEdgeFaded { get; private set; }

    public RightPaneTabBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindModel();
        TabStripScrollViewer.ScrollChanged += (_, _) => UpdateTabStripEdgeFade();
        TabStripScrollViewer.SizeChanged += (_, _) => UpdateTabStripEdgeFade();
        UnifiedTabsControl.SizeChanged += (_, _) => UpdateTabStripEdgeFade();
        TabStripScrollViewer.AddHandler(PointerWheelChangedEvent, OnTabStripPointerWheelChanged, RoutingStrategies.Tunnel);

        UnifiedTabsControl.AddHandler(PointerPressedEvent, OnTabsPointerPressed, RoutingStrategies.Tunnel);
        UnifiedTabsControl.AddHandler(PointerMovedEvent, OnTabsPointerMoved, RoutingStrategies.Tunnel);
        UnifiedTabsControl.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        UnifiedTabsControl.AddHandler(PointerCaptureLostEvent, OnTabsPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        BindModel();
        UpdateTabStripEdgeFade();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ResetTabDrag();
        BindModel();
        base.OnDetachedFromVisualTree(e);
    }

    private void BindModel()
    {
        if (_model != null)
        {
            _model.Tabs.CollectionChanged -= OnTabsCollectionChanged;
            _model.PropertyChanged -= OnModelPropertyChanged;
        }
        _model = _attached ? DataContext as RightPaneViewModel : null;
        if (_model != null)
        {
            _model.Tabs.CollectionChanged += OnTabsCollectionChanged;
            _model.PropertyChanged += OnModelPropertyChanged;
        }
        UpdateTabStripEdgeFade();
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_attached) return;
            UpdateTabStripEdgeFade();
            if (!_isDraggingTab && e.Action == NotifyCollectionChangedAction.Add)
                BringActiveTabIntoView();
        }, DispatcherPriority.Render);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RightPaneViewModel.ActiveTab) or nameof(RightPaneViewModel.IsLauncherActive))
        {
            if (!_isDraggingTab)
                Dispatcher.UIThread.Post(BringActiveTabIntoView, DispatcherPriority.Render);
        }
    }

    private void OnTabStripPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var extent = TabStripScrollViewer.Extent.Width;
        var viewport = TabStripScrollViewer.Viewport.Width;
        var maxOffset = Math.Max(0d, extent - viewport);
        if (maxOffset <= 0.5) return;

        var rawDelta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? -e.Delta.X : -e.Delta.Y;
        if (Math.Abs(rawDelta) < 0.0001) return;

        var nextX = Math.Clamp(TabStripScrollViewer.Offset.X + rawDelta * TabWheelStepDip, 0d, maxOffset);
        TabStripScrollViewer.Offset = new Vector(nextX, 0d);
        e.Handled = true;
        UpdateTabStripEdgeFade();
    }

    private void UpdateTabStripEdgeFade()
    {
        var viewport = TabStripScrollViewer.Viewport.Width;
        var extent = TabStripScrollViewer.Extent.Width;
        var offset = TabStripScrollViewer.Offset.X;
        var hasOverflow = extent > viewport + 1d && viewport > 1d;
        var hasLeft = hasOverflow && offset > 1d;
        var hasRight = hasOverflow && (offset + viewport) < extent - 1d;

        if (hasLeft == IsLeftTabEdgeFaded && hasRight == IsRightTabEdgeFaded
            && (!hasOverflow || Math.Abs(viewport - _lastFadeViewportWidth) <= 2d))
            return;

        IsLeftTabEdgeFaded = hasLeft;
        IsRightTabEdgeFaded = hasRight;
        _lastFadeViewportWidth = viewport;

        if (!hasLeft && !hasRight)
        {
            TabStripScrollViewer.OpacityMask = null;
            return;
        }

        var fadeWidth = Math.Min(32d, viewport * 0.26);
        var fadeFraction = Math.Clamp(fadeWidth / Math.Max(1d, viewport), 0.04, 0.45);
        var opaque = Colors.Black;
        var transparent = Color.FromArgb(0, 0, 0, 0);
        var stops = new GradientStops();
        if (hasLeft)
        {
            stops.Add(new GradientStop(transparent, 0d));
            stops.Add(new GradientStop(opaque, fadeFraction));
        }
        else
        {
            stops.Add(new GradientStop(opaque, 0d));
        }

        if (hasRight)
        {
            stops.Add(new GradientStop(opaque, 1d - fadeFraction));
            stops.Add(new GradientStop(transparent, 1d));
        }
        else
        {
            stops.Add(new GradientStop(opaque, 1d));
        }

        TabStripScrollViewer.OpacityMask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0d, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1d, 0.5, RelativeUnit.Relative),
            GradientStops = stops
        };
    }

    private void BringActiveTabIntoView()
    {
        if (!_attached || _model == null || _model.ShowLauncherContent || _model.ActiveTab == null)
            return;
        var index = _model.Tabs.IndexOf(_model.ActiveTab);
        if (index < 0) return;
        if (UnifiedTabsControl.ContainerFromIndex(index) is not Control container) return;

        var viewport = TabStripScrollViewer.Viewport.Width;
        var extent = TabStripScrollViewer.Extent.Width;
        var maxOffset = Math.Max(0d, extent - viewport);
        if (maxOffset <= 0.5)
        {
            UpdateTabStripEdgeFade();
            return;
        }

        var left = container.Bounds.Left;
        var right = container.Bounds.Right;
        var current = TabStripScrollViewer.Offset.X;
        var next = current;
        if (left < current)
            next = left;
        else if (right > current + viewport)
            next = right - viewport;

        next = Math.Clamp(next, 0d, maxOffset);
        if (Math.Abs(next - current) > 0.5)
            TabStripScrollViewer.Offset = new Vector(next, 0d);
        UpdateTabStripEdgeFade();
    }

    private void OnTabsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model == null || e.Source is not Visual sourceVisual) return;
        var props = e.GetCurrentPoint(UnifiedTabsControl).Properties;
        var tabBorder = FindTabBorderFromSource(sourceVisual, out var hitCloseButton);
        if (tabBorder == null || tabBorder.DataContext is not RightPaneTabItemViewModel tab)
            return;

        if (props.IsMiddleButtonPressed)
        {
            _ = _model.CloseTabAsync(tab);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed || hitCloseButton)
            return;

        _model.SelectTab(tab);
        _dragTab = tab;
        _dragTabBorder = tabBorder;
        _dragStartX = e.GetPosition(UnifiedTabsControl).X;
        _isDraggingTab = false;
        e.Pointer.Capture(UnifiedTabsControl);
    }

    private void OnTabsPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTab == null || _model == null) return;
        if (!e.GetCurrentPoint(UnifiedTabsControl).Properties.IsLeftButtonPressed)
        {
            ResetTabDrag();
            return;
        }

        var currentX = e.GetPosition(UnifiedTabsControl).X;
        var deltaX = currentX - _dragStartX;
        if (!_isDraggingTab)
        {
            if (Math.Abs(deltaX) < TabDragThresholdDip) return;
            _isDraggingTab = true;
            if (_dragTabBorder != null)
                _dragTabBorder.ZIndex = 10;
        }

        var scrollPos = e.GetPosition(TabStripScrollViewer).X;
        var viewport = TabStripScrollViewer.Viewport.Width;
        var maxOffset = Math.Max(0d, TabStripScrollViewer.Extent.Width - viewport);
        if (maxOffset > 0.5)
        {
            if (scrollPos < TabEdgeAutoScrollZoneDip && TabStripScrollViewer.Offset.X > 0d)
            {
                TabStripScrollViewer.Offset = new Vector(Math.Max(0d, TabStripScrollViewer.Offset.X - TabEdgeAutoScrollStepDip), 0d);
                UpdateTabStripEdgeFade();
            }
            else if (scrollPos > viewport - TabEdgeAutoScrollZoneDip && TabStripScrollViewer.Offset.X < maxOffset)
            {
                TabStripScrollViewer.Offset = new Vector(Math.Min(maxOffset, TabStripScrollViewer.Offset.X + TabEdgeAutoScrollStepDip), 0d);
                UpdateTabStripEdgeFade();
            }
        }

        var currentIndex = _model.Tabs.IndexOf(_dragTab);
        if (currentIndex < 0)
        {
            ResetTabDrag();
            return;
        }

        while (UnifiedTabsControl.ContainerFromIndex(currentIndex) is Control currentContainer)
        {
            var draggedCenter = currentContainer.Bounds.Center.X + deltaX;
            if (deltaX > 0 && currentIndex < _model.Tabs.Count - 1
                && UnifiedTabsControl.ContainerFromIndex(currentIndex + 1) is Control nextContainer
                && draggedCenter > nextContainer.Bounds.Center.X)
            {
                var shift = nextContainer.Bounds.Width + TabSpacingDip;
                ClearDraggedBorderTransform();
                if (!_model.MoveTab(_dragTab.Id, currentIndex + 1)) break;
                _dragStartX += shift;
                deltaX = currentX - _dragStartX;
                currentIndex++;
                UnifiedTabsControl.UpdateLayout();
                RebindDraggedBorder(_dragTab);
                continue;
            }
            if (deltaX < 0 && currentIndex > 0
                && UnifiedTabsControl.ContainerFromIndex(currentIndex - 1) is Control prevContainer
                && draggedCenter < prevContainer.Bounds.Center.X)
            {
                var shift = prevContainer.Bounds.Width + TabSpacingDip;
                ClearDraggedBorderTransform();
                if (!_model.MoveTab(_dragTab.Id, currentIndex - 1)) break;
                _dragStartX -= shift;
                deltaX = currentX - _dragStartX;
                currentIndex--;
                UnifiedTabsControl.UpdateLayout();
                RebindDraggedBorder(_dragTab);
                continue;
            }
            break;
        }

        if (_dragTabBorder != null)
            _dragTabBorder.RenderTransform = new TranslateTransform(deltaX, 0d);
        e.Handled = true;
    }

    private void OnTabsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragTab == null) return;
        if (Equals(e.Pointer.Captured, UnifiedTabsControl))
            e.Pointer.Capture(null);
        ResetTabDrag();
    }

    private void OnTabsPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => ResetTabDrag();

    private void ClearDraggedBorderTransform()
    {
        if (_dragTabBorder == null) return;
        _dragTabBorder.RenderTransform = null;
        _dragTabBorder.ZIndex = 0;
    }

    private void RebindDraggedBorder(RightPaneTabItemViewModel tab)
    {
        if (_model == null) return;
        var index = _model.Tabs.IndexOf(tab);
        if (index < 0) return;
        if (UnifiedTabsControl.ContainerFromIndex(index) is Control container)
        {
            _dragTabBorder = container.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("right-pane-tab"));
            if (_dragTabBorder != null)
                _dragTabBorder.ZIndex = 10;
        }
    }

    private void ResetTabDrag()
    {
        ClearDraggedBorderTransform();
        _dragTab = null;
        _dragTabBorder = null;
        _isDraggingTab = false;
    }

    private static Border? FindTabBorderFromSource(Visual source, out bool hitCloseButton)
    {
        hitCloseButton = false;
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current is Button button && button.Classes.Contains("right-tab-close"))
                hitCloseButton = true;
            if (current is Border border && border.Classes.Contains("right-pane-tab"))
                return border;
        }
        return null;
    }
}
