using System;
using Athena.UI.Services.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Athena.UI.Controls;

/// <summary>
/// 次级窗口共用的自定义应用标题栏：跟随主题（浅/深）与全部配色方案，支持空白区拖动与双击最大化/还原，
/// 并按三端平台惯例呈现竖直居中的窗口按钮：
/// - Windows / Linux：固定 38px 高度，右侧渲染竖直居中的最小化、最大化/还原、关闭按钮，
///   同时标注 <see cref="Avalonia.Controls.Chrome.WindowDecorationProperties.ElementRoleProperty"/> 以保留
///   Win11 Snap Layouts 与原生命中语义；Linux X11 配合 <c>AthenaWindowDecorationsTheme</c> 提供 1px 5px 圆角边框与缩放抓手。
/// - macOS：启用系统默认扩展标题栏高度（<c>-1</c>），隐藏右侧自绘按钮，保留左上角原生红绿灯，
///   并将标题栏高度同步到 <see cref="Window.WindowDecorationMargin"/>.Top，确保原生红绿灯与标题在同一竖直中线上居中。
/// </summary>
public partial class AppTitleBar : UserControl
{
    public const double StandardHeight = 38;
    public const double MacFallbackHeight = 28;
    public const double MacFullScreenHeight = 32;
    private const double InactiveContentOpacity = 0.65;

    public static readonly StyledProperty<string?> TitleTextProperty =
        AvaloniaProperty.Register<AppTitleBar, string?>(nameof(TitleText));

    private Window? _hostWindow;
    private WindowTitleBarDragHelper? _dragHelper;
    private bool? _isMacOSLayoutOverride;

    public AppTitleBar()
    {
        InitializeComponent();
        _dragHelper = WindowTitleBarDragHelper.Attach(TitleBarRoot, TitleBarDragArea);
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

    internal void RefreshNativeDragSurface() => _dragHelper?.RefreshNativeDragSurface();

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
        WindowCornerRounding.Attach(_hostWindow);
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
        ConfigureWindowDecorations(_hostWindow, IsMacOSLayout);
    }

    /// <summary>统一配置窗口扩展客户区、标题栏高度与 Avalonia 12 X11 自绘边框主题。</summary>
    internal static void ConfigureWindowDecorations(Window window, bool isMacOSLayout)
    {
        window.WindowDecorations = WindowDecorations.Full;
        window.ExtendClientAreaToDecorationsHint = true;
        window.ExtendClientAreaTitleBarHeightHint = isMacOSLayout ? -1 : StandardHeight;

        var themeKey = window.CanResize
            ? "AthenaWindowDecorationsTheme"
            : "AthenaFixedWindowDecorationsTheme";
        if (Application.Current?.TryFindResource(themeKey, out var resource) == true
            && resource is ControlTheme theme
            && !ReferenceEquals(window.WindowDecorationsTheme, theme))
        {
            window.WindowDecorationsTheme = theme;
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
                TitleBarBrandPanel.Margin = new Thickness(12, 0, 120, 0);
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

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow == null || !_hostWindow.CanMinimize) return;
        _hostWindow.WindowState = WindowState.Minimized;
        e.Handled = true;
    }

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (WindowTitleBarDragHelper.ToggleMaximizeRestore(_hostWindow))
            e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow == null) return;
        _hostWindow.Close();
        e.Handled = true;
    }
}
