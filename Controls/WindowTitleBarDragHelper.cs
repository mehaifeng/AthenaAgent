using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Athena.UI.Controls;

/// <summary>
/// 统一的自定义标题栏空白区拖拽与双击最大化/还原辅助器：
/// - Windows：对空白拖拽层标注 <see cref="WindowDecorationsElementRole.TitleBar"/>，保留 Win32 原生
///   HTCAPTION 拖动、双击最大化/还原与 Aero Snap / Win11 Snap Assist；同时托管双击逻辑兼容无头测试。
/// - Linux X11 (EnableDrawnDecorations) &amp; macOS：Avalonia 12 的 X11 CSD 命中 TitleBar 后会立即触发
///   _NET_WM_MOVERESIZE 且未实现双击最大化，若在第 1 次 PointerPressed 直接调用 BeginMoveDrag 还会抢占
///   指针抓取导致第 2 次点击的 ClickCount 归 1。因此改为「4px 拖拽阈值 + 420ms/6px 双击判定」：
///   单击并移动 &gt;= 4px 时发起原生 BeginMoveDrag，双击空白区则稳定切换 Normal ↔ Maximized。
/// </summary>
internal sealed class WindowTitleBarDragHelper : IDisposable
{
    private const double DragThresholdDip = 4.0;
    private const double DoubleClickDistanceDip = 6.0;
    private const long DoubleClickWindowMs = 420;

    private readonly Control _host;
    private readonly Control? _nativeDragSurface;
    private readonly Func<Visual, bool>? _extraInteractivePredicate;
    private Window? _window;
    private PointerPressedEventArgs? _pendingDragArgs;
    private Point _pendingDragStart;
    private long _lastBlankPressTicks;
    private Point _lastBlankPressPoint;
    private bool _disposed;

    /// <summary>
    /// 测试专用：覆写是否启用 Windows 原生 <see cref="WindowDecorationsElementRole.TitleBar"/> 角色，
    /// 以便在 Linux/macOS 无头测试中校验 Win32 WM_NCHITTEST 的 <see cref="IInputRoot.HitTestChromeElement"/> 语义。
    /// </summary>
    internal static bool? UseNativeTitleBarRoleOverride { get; set; }

    internal static bool ShouldUseNativeTitleBarRole => UseNativeTitleBarRoleOverride ?? OperatingSystem.IsWindows();

    private WindowTitleBarDragHelper(Control host, Control? nativeDragSurface, Func<Visual, bool>? extraInteractivePredicate)
    {
        _host = host;
        _nativeDragSurface = nativeDragSurface;
        _extraInteractivePredicate = extraInteractivePredicate;
        _host.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble);
        _host.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// 将拖拽与双击最大化行为绑定到指定标题栏容器（宿主应具备透明背景以接收空白区命中）。
    /// 注意：<paramref name="nativeDragSurface"/> 必须是位于交互控件后方的独立背景叶子层（或仅包含
    /// <c>IsHitTestVisible="False"</c> 装饰元素的罩层），绝不可传入包含按钮/标签/输入框的父容器；
    /// 否则 Avalonia 的 <c>HitTestChromeElement</c> 会沿视觉树向上继承 <c>TitleBar</c> 角色，
    /// 导致 Windows 上所有子控件在 <c>WM_NCHITTEST</c> 中被判定为 <c>HTCAPTION</c> 而无法悬停或点击。
    /// </summary>
    public static WindowTitleBarDragHelper Attach(
        Control host,
        Control? nativeDragSurface = null,
        Func<Visual, bool>? extraInteractivePredicate = null)
    {
        if (nativeDragSurface != null)
        {
            ConfigureNativeDragSurface(nativeDragSurface);
        }

        return new WindowTitleBarDragHelper(host, nativeDragSurface, extraInteractivePredicate);
    }

    /// <summary>
    /// 仅在 Windows 上给空白拖拽层标注原生 TitleBar 角色（保留 Win32 HTCAPTION / Snap Assist）；
    /// Linux X11 与 macOS 交由托管拖拽阈值 + 双击判定处理，避免 X11 CSD 吞掉双击最大化。
    /// </summary>
    public static void ConfigureNativeDragSurface(Control dragSurface)
    {
        if (ShouldUseNativeTitleBarRole)
            WindowDecorationProperties.SetElementRole(dragSurface, WindowDecorationsElementRole.TitleBar);
        else
            WindowDecorationProperties.SetElementRole(dragSurface, WindowDecorationsElementRole.User);
    }

    /// <summary>重新应用当前平台的原生拖拽表面角色（供无头测试切换模拟 Windows 平台时调用）。</summary>
    internal void RefreshNativeDragSurface()
    {
        if (_nativeDragSurface != null)
        {
            ConfigureNativeDragSurface(_nativeDragSurface);
        }
    }

    /// <summary>切换窗体最大化与还原状态（尊重 CanResize / CanMaximize）。</summary>
    public static bool ToggleMaximizeRestore(Window? window)
    {
        if (window == null || !window.CanResize || !window.CanMaximize)
            return false;

        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        return true;
    }

    private Window? ResolveWindow()
    {
        if (_window != null && ReferenceEquals(TopLevel.GetTopLevel(_host), _window))
            return _window;
        _window = _host.FindAncestorOfType<Window>() ?? TopLevel.GetTopLevel(_host) as Window;
        return _window;
    }

    private bool IsInteractiveSource(object? source)
    {
        if (source is not Visual visual)
            return false;

        for (Visual? current = visual; current != null && !ReferenceEquals(current, _host); current = current.GetVisualParent())
        {
            if (current is Button or TextBox or ComboBox or MenuItem or ScrollBar or Thumb
                or Slider or CheckBox or RadioButton or ToggleSwitch or NumericUpDown
                or ListBoxItem or TabItem or Calendar or DatePicker)
            {
                return true;
            }

            if (current is Control control
                && (control.Classes.Contains("titlebar-interactive")
                    || control.Classes.Contains("right-pane-tab")
                    || control.Classes.Contains("window-caption-btn")))
            {
                return true;
            }

            if (_extraInteractivePredicate != null && _extraInteractivePredicate(current))
                return true;
        }

        return false;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed) return;
        if (e.Handled || IsInteractiveSource(e.Source))
        {
            // 若前一次按下命中交互控件（例如 '+' 或标签关闭按钮触发重排后位移），清除空白区双击状态，
            // 避免第 2 次点击落到新露出的空白处时因 e.ClickCount == 2 误触发窗口最大化。
            _lastBlankPressTicks = 0;
            _pendingDragArgs = null;
            return;
        }
        var window = ResolveWindow();
        if (window == null) return;
        if (!e.GetCurrentPoint(_host).Properties.IsLeftButtonPressed) return;
        var now = Environment.TickCount64;
        var pos = e.GetPosition(window);
        // 两次点击都必须落在空白拖拽区，避免第 1 次点击交互按钮（如 '+' 导致标签收窄移位）后，
        // 第 2 次点击落在刚露出的空白区且携带 OS ClickCount==2 而误触发最大化。
        var isDoubleClick = _lastBlankPressTicks > 0
            && Distance(pos, _lastBlankPressPoint) <= DoubleClickDistanceDip
            && (e.ClickCount == 2 || now - _lastBlankPressTicks <= DoubleClickWindowMs);

        if (isDoubleClick)
        {
            _pendingDragArgs = null;
            _lastBlankPressTicks = 0;
            ToggleMaximizeRestore(window);
            e.Handled = true;
            return;
        }

        _lastBlankPressTicks = now;
        _lastBlankPressPoint = pos;
        _pendingDragArgs = e;
        _pendingDragStart = pos;
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_disposed || _pendingDragArgs == null) return;
        var window = ResolveWindow();
        if (window == null)
        {
            _pendingDragArgs = null;
            return;
        }

        if (!e.GetCurrentPoint(_host).Properties.IsLeftButtonPressed)
        {
            _pendingDragArgs = null;
            return;
        }

        var current = e.GetPosition(window);
        if (Distance(current, _pendingDragStart) < DragThresholdDip)
            return;

        var pressArgs = _pendingDragArgs;
        _pendingDragArgs = null;
        _lastBlankPressTicks = 0;
        window.BeginMoveDrag(pressArgs);
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e) => _pendingDragArgs = null;

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _pendingDragArgs = null;

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        _host.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
        _host.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        _host.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
    }
}
