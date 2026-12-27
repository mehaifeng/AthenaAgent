using Athena.UI.Services.Interfaces;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System.Linq;
using System.Threading;

namespace Athena.UI.Services.Platform;

/// <summary>
/// 桌面端实现：遍历生命周期持有的全部窗口。
///
/// 只读属性，可在任意线程安全读取（定时任务、自动更新等都在后台线程决定是否发系统通知）：
/// Avalonia 12 中 <see cref="Visual.IsVisible"/> 会校验 UI 线程归属，跨线程直接读取会抛出
/// <see cref="System.InvalidOperationException"/>；同时按仓库约束绝不能在后台线程阻塞等待
/// Dispatcher。因此这里在 UI 线程通过窗口类事件实时维护一个原子快照，UI 线程实时计算并刷新，
/// 后台线程无锁读取最新快照。
/// </summary>
public sealed class DesktopAppForegroundProbe : IAppForegroundProbe
{
    private static int _handlersRegistered;
    private static int _cachedForeground;

    public DesktopAppForegroundProbe()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            EnsureInitializedOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(EnsureInitializedOnUiThread);
        }
    }

    public bool IsForeground
    {
        get
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                EnsureInitializedOnUiThread();
                return RefreshCachedForegroundOnUiThread();
            }

            return Volatile.Read(ref _cachedForeground) != 0;
        }
    }

    private static void EnsureInitializedOnUiThread()
    {
        if (Interlocked.CompareExchange(ref _handlersRegistered, 1, 0) == 0)
        {
            Window.IsActiveProperty.Changed.AddClassHandler<Window>((_, _) => RefreshCachedForegroundOnUiThread());
            Visual.IsVisibleProperty.Changed.AddClassHandler<Window>((_, _) => RefreshCachedForegroundOnUiThread());
            Window.WindowOpenedEvent.AddClassHandler<Window>((_, _) => RefreshCachedForegroundOnUiThread());
            Window.WindowClosedEvent.AddClassHandler<Window>((_, _) => RefreshCachedForegroundOnUiThread());
        }

        RefreshCachedForegroundOnUiThread();
    }

    private static bool RefreshCachedForegroundOnUiThread()
    {
        var foreground = ComputeForegroundOnUiThread();
        Volatile.Write(ref _cachedForeground, foreground ? 1 : 0);
        return foreground;
    }

    private static bool ComputeForegroundOnUiThread()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        return desktop.Windows.Any(window => window.IsVisible && window.IsActive);
    }
}
