using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Athena.UI.Controls;

/// <summary>
/// 自定义应用标题栏：跟随主题（浅/深）与全部配色方案，并按三端平台惯例呈现竖直居中的窗口按钮：
/// - Windows / Linux：固定 36px 高度，右侧渲染竖直居中的最小化、最大化/还原、关闭按钮，
///   同时标注 <see cref="Avalonia.Controls.Chrome.WindowDecorationProperties.ElementRoleProperty"/> 以保留
///   Win11 Snap Layouts 与原生命中语义；Linux X11 配合 <c>AthenaWindowDecorationsTheme</c> 提供 1px 主题边框与缩放抓手。
/// - macOS：启用系统默认扩展标题栏高度（<c>-1</c>），隐藏右侧自绘按钮，保留左上角原生红绿灯，
///   并将标题栏高度同步到 <see cref="Window.WindowDecorationMargin"/>.Top，确保原生红绿灯与标题在同一竖直中线上居中。
/// </summary>
public partial class AppTitleBar : UserControl
{
    public const double StandardHeight = 36;
    public const double MacFallbackHeight = 28;
    public const double MacFullScreenHeight = 32;
    private const double InactiveContentOpacity = 0.65;

    public static readonly StyledProperty<string?> TitleTextProperty =
        AvaloniaProperty.Register<AppTitleBar, string?>(nameof(TitleText));

    private Window? _hostWindow;
    private bool? _isMacOSLayoutOverride;

    public AppTitleBar()
    {
        InitializeComponent();
        ApplyPlatformLayout();
    }

    /// <summary>可选标题覆写；留空时自动跟随宿主 <see cref="Window.Title"/>。</summary>
    public string? TitleText
    {
        get => GetValue(TitleTextProperty);
        set => SetValue(TitleTextProperty, value);
    }

    /// <summary>当前是否采用 macOS 原生红绿灯布局（供测试断言与跨端校验使用）。</summary>
    internal bool IsMacOSLayout => _isMacOSLayoutOverride ?? OperatingSystem.IsMacOS();

    /// <summary>测试专用：覆写平台布局分支，使无头套件在同一宿主上同时验证 Windows/Linux 与 macOS 两种布局。</summary>
    internal bool? IsMacOSLayoutOverride
    {
        get => _isMacOSLayoutOverride;
        set
        {
            if (_isMacOSLayoutOverride == value) return;
            _isMacOSLayoutOverride = value;
            ConfigureHostWindowChrome();
            ApplyPlatformLayout();
            SyncFromHostWindow();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleTextProperty)
            UpdateTitleText();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHostWindow(this.FindAncestorOfType<Window>());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachHostWindow();
    }

    private void AttachHostWindow(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window)) return;
        DetachHostWindow();
        _hostWindow = window;
        if (_hostWindow == null) return;

        ConfigureHostWindowChrome();
        _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
        ApplyPlatformLayout();
        SyncFromHostWindow();
    }

    private void DetachHostWindow()
    {
        if (_hostWindow == null) return;
        _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
        _hostWindow = null;
    }

    private void ConfigureHostWindowChrome()
    {
        if (_hostWindow == null) return;

        _hostWindow.WindowDecorations = WindowDecorations.Full;
        _hostWindow.ExtendClientAreaToDecorationsHint = true;
        _hostWindow.ExtendClientAreaTitleBarHeightHint = IsMacOSLayout ? -1 : StandardHeight;

        var themeKey = _hostWindow.CanResize
            ? "AthenaWindowDecorationsTheme"
            : "AthenaFixedWindowDecorationsTheme";
        if (Application.Current?.TryFindResource(themeKey, out var resource) == true
            && resource is ControlTheme theme
            && !ReferenceEquals(_hostWindow.WindowDecorationsTheme, theme))
        {
            _hostWindow.WindowDecorationsTheme = theme;
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.TitleProperty)
        {
            UpdateTitleText();
        }
        else if (e.Property == Window.WindowStateProperty
                 || e.Property == Window.WindowDecorationMarginProperty
                 || e.Property == Window.CanMinimizeProperty
                 || e.Property == Window.CanMaximizeProperty
                 || e.Property == Window.CanResizeProperty
                 || e.Property == WindowBase.IsActiveProperty)
        {
            if (e.Property == Window.CanResizeProperty)
                ConfigureHostWindowChrome();
            SyncFromHostWindow();
        }
    }

    private void ApplyPlatformLayout()
    {
        var mac = IsMacOSLayout;
        if (TitleBarCaptionButtons != null)
            TitleBarCaptionButtons.IsVisible = !mac;

        if (TitleBarBrandPanel != null)
        {
            if (mac)
            {
                TitleBarBrandPanel.HorizontalAlignment = HorizontalAlignment.Center;
                var fullScreen = _hostWindow?.WindowState == WindowState.FullScreen;
                TitleBarBrandPanel.Margin = fullScreen
                    ? new Thickness(16, 0, 16, 0)
                    : new Thickness(80, 0, 80, 0);
            }
            else
            {
                TitleBarBrandPanel.HorizontalAlignment = HorizontalAlignment.Left;
                TitleBarBrandPanel.Margin = new Thickness(12, 0, 126, 0);
            }
        }

        Height = ResolveHeight(mac, _hostWindow);
    }

    private void SyncFromHostWindow()
    {
        UpdateTitleText();
        ApplyPlatformLayout();

        if (_hostWindow == null) return;

        var isMaximized = _hostWindow.WindowState == WindowState.Maximized;
        if (TitleBarMaximizeIcon != null)
            TitleBarMaximizeIcon.IsVisible = !isMaximized;
        if (TitleBarRestoreIcon != null)
            TitleBarRestoreIcon.IsVisible = isMaximized;

        if (TitleBarMinimizeButton != null)
            TitleBarMinimizeButton.IsVisible = _hostWindow.CanMinimize;
        if (TitleBarMaximizeButton != null)
            TitleBarMaximizeButton.IsVisible = _hostWindow.CanMaximize && _hostWindow.CanResize;

        var contentOpacity = _hostWindow.IsActive ? 1.0 : InactiveContentOpacity;
        if (TitleBarBrandPanel != null)
            TitleBarBrandPanel.Opacity = contentOpacity;
        if (TitleBarCaptionButtons != null)
            TitleBarCaptionButtons.Opacity = contentOpacity;
    }

    private void UpdateTitleText()
    {
        if (TitleBarTitleText == null) return;
        TitleBarTitleText.Text = !string.IsNullOrEmpty(TitleText)
            ? TitleText
            : _hostWindow?.Title ?? string.Empty;
    }

    internal static double ResolveHeight(bool isMacOS, Window? hostWindow)
    {
        if (!isMacOS) return StandardHeight;
        if (hostWindow?.WindowState == WindowState.FullScreen) return MacFullScreenHeight;
        var nativeTop = hostWindow?.WindowDecorationMargin.Top ?? 0;
        return nativeTop > 0 ? nativeTop : MacFallbackHeight;
    }

    private void OnDragAreaPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_hostWindow == null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            if (_hostWindow.CanResize && _hostWindow.CanMaximize)
                ToggleMaximizeRestore();
        }
        else
        {
            _hostWindow.BeginMoveDrag(e);
        }

        e.Handled = true;
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow == null || !_hostWindow.CanMinimize) return;
        _hostWindow.WindowState = WindowState.Minimized;
        e.Handled = true;
    }

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow == null || !_hostWindow.CanResize || !_hostWindow.CanMaximize) return;
        ToggleMaximizeRestore();
        e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow == null) return;
        _hostWindow.Close();
        e.Handled = true;
    }

    private void ToggleMaximizeRestore()
    {
        if (_hostWindow == null) return;
        _hostWindow.WindowState = _hostWindow.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }
}
