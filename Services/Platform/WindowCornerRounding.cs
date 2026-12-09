using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Serilog;

namespace Athena.UI.Services.Platform;

/// <summary>
/// 统一管理自定义标题栏窗体的四角 5px 圆角：
/// - Normal 态：根内容容器 <c>WindowFrameBorder</c> 设为 <c>CornerRadius="5"</c> + <c>ClipToBounds="True"</c>；
/// - Maximized / FullScreen 态：圆角自动归零贴边；
/// - Windows 11：同步调用 <c>DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUNDSMALL)</c>，
///   保留原生阴影、Snap Layouts 与 CEF HWND 稳定性；
/// - Linux X11：配合窗口 <c>TransparencyLevelHint="Transparent, None"</c> 实现平滑 5px 圆角（仅在真实 X11
///   且无合成器导致 <c>ActualTransparencyLevel == None</c> 时退化为直角不留黑角）。
/// </summary>
internal static class WindowCornerRounding
{
    public const double NormalRadius = 5.0;
    public static readonly CornerRadius NormalCornerRadius = new(NormalRadius);
    public static readonly CornerRadius SquareCornerRadius = new(0);

    private static readonly ConditionalWeakTable<Window, Border?> AttachedWindows = new();
    private static bool _registered;
    private static bool _dwmUnavailable;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        Window.WindowOpenedEvent.AddClassHandler<Window>(OnWindowOpened);
    }

    /// <summary>
    /// 幂等绑定到自定义标题栏窗口（同时兼容脱离 App 生命周期的独立/无头测试窗口及纯代码构造窗口）。
    /// </summary>
    public static void Attach(Window window, Border? frameBorder = null)
    {
        frameBorder ??= TryFindFrameBorder(window);
        ApplyFrameCornerRadius(window, frameBorder);
        ApplyNativeCorners(window);

        if (AttachedWindows.TryGetValue(window, out _))
            return;

        AttachedWindows.Add(window, frameBorder);

        void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.WindowStateProperty
                || e.Property == TopLevel.ActualTransparencyLevelProperty)
            {
                ApplyFrameCornerRadius(window, frameBorder);
            }
        }

        window.PropertyChanged += OnPropertyChanged;
        window.Closed += (_, _) =>
        {
            window.PropertyChanged -= OnPropertyChanged;
            AttachedWindows.Remove(window);
        };
    }

    internal static CornerRadius ResolveFrameCornerRadius(Window window)
    {
        if (window.WindowState is WindowState.Maximized or WindowState.FullScreen)
            return SquareCornerRadius;
        return NormalCornerRadius;
    }

    public static void ApplyFrameCornerRadius(Window window, Border? frameBorder = null)
    {
        frameBorder ??= TryFindFrameBorder(window);
        if (frameBorder == null) return;

        var radius = ResolveFrameCornerRadius(window);

        // 仅在真实 X11 且无合成器（ActualTransparencyLevel == None）时退化为直角，避免圆角外侧露黑块；
        // 无头测试后端没有 XID 句柄，保持 NormalCornerRadius 以校验圆角契约。
        if (radius.TopLeft > 0
            && OperatingSystem.IsLinux()
            && window.IsLoaded
            && window.ActualTransparencyLevel == WindowTransparencyLevel.None
            && window.TryGetPlatformHandle() is { HandleDescriptor: "XID" })
        {
            radius = SquareCornerRadius;
        }

        frameBorder.CornerRadius = radius;
        frameBorder.ClipToBounds = radius.TopLeft > 0;
    }

    private static Border? TryFindFrameBorder(Window window)
    {
        if (NameScope.GetNameScope(window)?.Find("WindowFrameBorder") is Border namedBorder)
            return namedBorder;
        if (window.Content is Border contentBorder && string.Equals(contentBorder.Name, "WindowFrameBorder", StringComparison.Ordinal))
            return contentBorder;
        return null;
    }

    private static void OnWindowOpened(Window window, RoutedEventArgs e)
    {
        if (!window.ExtendClientAreaToDecorationsHint) return;
        Attach(window);
    }

    private static void ApplyNativeCorners(Window window)
    {
        if (!OperatingSystem.IsWindows() || _dwmUnavailable) return;
        var handle = window.TryGetPlatformHandle();
        if (handle is not { HandleDescriptor: "HWND" } || handle.Handle == IntPtr.Zero) return;
        try
        {
            var preference = DwmWindowCornerPreferenceRoundSmall;
            _ = DwmSetWindowAttribute(handle.Handle, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _dwmUnavailable = true;
            Log.Debug(ex, "WindowCornerRounding: DwmSetWindowAttribute unavailable on this Windows build");
        }
    }

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmWindowCornerPreferenceRoundSmall = 3;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);
}
