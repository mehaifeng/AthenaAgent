using System;
using System.Runtime.InteropServices;
using Athena.UI.Controls;
using Avalonia.Controls;
using Serilog;

namespace Athena.UI.Services.Platform;

/// <summary>
/// macOS 主窗口集成标题栏适配器：
/// Avalonia 12 在启用 <c>ExtendClientAreaToDecorationsHint</c> 时会将 <c>NSWindow.toolbar</c> 置为 <c>nil</c>，
/// 使系统标题栏退化为经典薄标题栏（macOS ≤15 为 28pt，macOS 26+ 为 32pt），导致包含 28px 标签与操作按钮的
/// 三栏集成标题栏显得过矮且拥挤。
/// 本适配器为支持扩展客户区的主窗口挂载透明空 <c>NSToolbar</c> 并设置 <c>NSWindowToolbarStyleUnifiedCompact</c>
/// 与 <c>NSWindowTitlebarSeparatorStyleNone</c>：AppKit 会自动将标题栏高度扩展至 38pt（macOS 11–15）或
/// 40pt（macOS 26+），并原生将左上角红绿灯垂直居中到该高度中线；全屏与无头回退统一保底为
/// <see cref="AppTitleBar.StandardHeight"/>（38px）。
/// </summary>
internal static class MacWindowTitleBar
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ToolbarIdentifier = "AthenaMainWindowToolbar";

    private const nint NSWindowTitleHidden = 1;
    // AppKit raw values: NSWindowToolbarStyle (Automatic=0, Expanded=1, Preference=2, Unified=3, UnifiedCompact=4)
    private const nint NSWindowToolbarStyleUnifiedCompact = 4;
    // AppKit raw values: NSTitlebarSeparatorStyle (Automatic=0, None=1, Line=2, Shadow=3)
    private const nint NSWindowTitlebarSeparatorStyleNone = 1;
    private const nuint NSToolbarDisplayModeIconOnly = 2;

    private const double MinValidNativeTitleBarHeight = 20.0;
    private const double MaxValidNativeTitleBarHeight = 64.0;

    /// <summary>
    /// 计算主窗口标题栏高度：
    /// - Windows / Linux：固定 <see cref="AppTitleBar.StandardHeight"/>（38px）；
    /// - macOS 全屏：使用 <see cref="AppTitleBar.StandardHeight"/>（38px），避免集成标签与按钮被 32px 压挤；
    /// - macOS 普通/最大化态：跟随统一紧凑工具栏的原生高度（macOS 11–15 为 38pt，macOS 26+ 为 40pt），
    ///   且始终不低于 <see cref="AppTitleBar.StandardHeight"/>（38px）。
    /// </summary>
    internal static double ResolveMainWindowHeight(bool isMacOS, WindowState windowState, double nativeTopInset)
    {
        if (!isMacOS)
            return AppTitleBar.StandardHeight;

        if (windowState == WindowState.FullScreen)
            return AppTitleBar.StandardHeight;

        return nativeTopInset > 0
            ? Math.Max(AppTitleBar.StandardHeight, nativeTopInset)
            : AppTitleBar.StandardHeight;
    }

    /// <summary>
    /// 在真实 macOS 宿主窗口上幂等挂载统一紧凑空工具栏，并返回通过 <c>NSWindow.contentLayoutRect</c>
    /// 测得的实时标题栏高度；非 macOS 或无头测试后端安全返回 <c>null</c>。
    /// </summary>
    internal static double? ConfigureUnifiedCompactTitleBar(Window window)
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        var handle = window.TryGetPlatformHandle();
        if (handle is not { HandleDescriptor: "NSWindow" or "NSView" } || handle.Handle == IntPtr.Zero)
            return null;

        try
        {
            var nsWindow = handle.HandleDescriptor == "NSWindow"
                ? handle.Handle
                : Send(handle.Handle, Selector("window"));
            if (nsWindow == 0)
                return null;

            var newlyAttached = EnsureUnifiedCompactToolbar(nsWindow);
            SendVoid(nsWindow, Selector("layoutIfNeeded"));

            if (newlyAttached
                && window.ExtendClientAreaToDecorationsHint
                && window.ExtendClientAreaTitleBarHeightHint < 0)
            {
                // 通知 Avalonia.Native 的 AutoFitContentView 重新读取 getExtendedTitleBarHeight（38/40pt）。
                window.ExtendClientAreaTitleBarHeightHint = 0;
                window.ExtendClientAreaTitleBarHeightHint = -1;
            }

            return TryMeasureTopInset(nsWindow);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug(ex, "MacWindowTitleBar: Objective-C runtime unavailable");
            return null;
        }
    }

    private static bool EnsureUnifiedCompactToolbar(nint nsWindow)
    {
        var selSetToolbarStyle = Selector("setToolbarStyle:");
        var selSetTitlebarSeparatorStyle = Selector("setTitlebarSeparatorStyle:");
        var hasSeparatorStyle = RespondsToSelector(nsWindow, selSetTitlebarSeparatorStyle);

        var newlyAttached = false;
        var toolbar = Send(nsWindow, Selector("toolbar"));
        if (toolbar == 0)
        {
            var nsToolbarClass = GetClass("NSToolbar");
            var nsStringClass = GetClass("NSString");
            if (nsToolbarClass != 0 && nsStringClass != 0)
            {
                var nsIdentifier = SendUtf8(
                    Send(nsStringClass, Selector("alloc")),
                    Selector("initWithUTF8String:"),
                    ToolbarIdentifier);
                try
                {
                    if (nsIdentifier != 0)
                    {
                        var created = SendPtr(
                            Send(nsToolbarClass, Selector("alloc")),
                            Selector("initWithIdentifier:"),
                            nsIdentifier);
                        if (created != 0)
                        {
                            try
                            {
                                SendBool(created, Selector("setAllowsUserCustomization:"), 0);
                                SendBool(created, Selector("setAutosavesConfiguration:"), 0);
                                SendNumber(created, Selector("setDisplayMode:"), NSToolbarDisplayModeIconOnly);
                                SendBool(created, Selector("setVisible:"), 1);
                                if (!hasSeparatorStyle && RespondsToSelector(created, Selector("setShowsBaselineSeparator:")))
                                    SendBool(created, Selector("setShowsBaselineSeparator:"), 0);
                                SendVoidPtr(nsWindow, Selector("setToolbar:"), created);
                                newlyAttached = true;
                            }
                            finally
                            {
                                SendVoid(created, Selector("release"));
                            }
                        }
                    }
                }
                finally
                {
                    if (nsIdentifier != 0)
                        SendVoid(nsIdentifier, Selector("release"));
                }
            }
        }

        if (RespondsToSelector(nsWindow, selSetToolbarStyle))
            SendSigned(nsWindow, selSetToolbarStyle, NSWindowToolbarStyleUnifiedCompact);
        if (hasSeparatorStyle)
            SendSigned(nsWindow, selSetTitlebarSeparatorStyle, NSWindowTitlebarSeparatorStyleNone);

        SendSigned(nsWindow, Selector("setTitleVisibility:"), NSWindowTitleHidden);
        SendBool(nsWindow, Selector("setTitlebarAppearsTransparent:"), 1);

        return newlyAttached;
    }

    private static double? TryMeasureTopInset(nint nsWindow)
    {
        var frame = GetRect(nsWindow, Selector("frame"));
        var layoutRect = GetRect(nsWindow, Selector("contentLayoutRect"));
        if (frame.Height <= 0 || layoutRect.Height <= 0)
            return null;

        var topInset = frame.Height - layoutRect.Height;
        if (topInset is < MinValidNativeTitleBarHeight or > MaxValidNativeTitleBarHeight)
            return null;

        return topInset;
    }

    private static CGRect GetRect(nint obj, nint selector)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            SendRectStret(out var rect, obj, selector);
            return rect;
        }

        return SendRect(obj, selector);
    }

    private static bool RespondsToSelector(nint obj, nint selector)
        => SendBoolResult(obj, Selector("respondsToSelector:"), selector) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendPtr(nint obj, nint selector, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendUtf8(nint obj, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(nint obj, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidPtr(nint obj, nint selector, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendBool(nint obj, nint selector, byte value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBoolResult(nint obj, nint selector, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendSigned(nint obj, nint selector, nint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendNumber(nint obj, nint selector, nuint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern CGRect SendRect(nint obj, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")]
    private static extern void SendRectStret(out CGRect result, nint obj, nint selector);
}
