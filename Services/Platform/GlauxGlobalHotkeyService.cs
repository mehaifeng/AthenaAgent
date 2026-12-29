using System;
using System.Runtime.InteropServices;
using System.Threading;
using Serilog;

namespace Athena.UI.Services.Platform;

/// <summary>
/// 跨平台系统级全局快捷键服务（用于随时呼出 Glaux）。
/// - Windows：通过隐藏消息线程注册 Win32 RegisterHotKey；
/// - macOS / Linux：桌面环境权限与沙箱差异较大时优雅退化为应用内快捷键（不抛异常、不阻塞启动）。
/// </summary>
public interface IGlauxGlobalHotkeyService : IDisposable
{
    bool IsGlobalRegistered { get; }
    event EventHandler? HotkeyPressed;
    bool TryRegister(string gesture);
    void Unregister();
}

public sealed class GlauxGlobalHotkeyService : IGlauxGlobalHotkeyService
{
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Thread? _winLoopThread;
    private uint _winThreadId;
    private bool _isRegistered;
    private bool _disposed;

    public bool IsGlobalRegistered => Volatile.Read(ref _isRegistered);
    public event EventHandler? HotkeyPressed;

    public GlauxGlobalHotkeyService(ILogger logger)
    {
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxGlobalHotkeyService>();
    }

    public bool TryRegister(string gesture)
    {
        if (_disposed) return false;
        if (!GlauxShortcutSpec.TryParse(gesture, out var spec))
        {
            _logger.Warning("Glaux global hotkey gesture could not be parsed: {Gesture}", gesture);
            return false;
        }

        lock (_gate)
        {
            UnregisterLocked();

            if (OperatingSystem.IsWindows())
            {
                return TryRegisterWindowsLocked(spec);
            }

            // macOS 沙箱与 Linux Wayland 对全局快捷键权限要求各异；
            // 不强制索要辅助功能权限，优雅交由主窗体应用内快捷键兜底。
            _logger.Debug("Global OS hotkey registration deferred to in-app shortcut on {OS} for {Gesture}",
                RuntimeInformation.OSDescription, gesture);
            return false;
        }
    }

    public void Unregister()
    {
        lock (_gate)
        {
            UnregisterLocked();
        }
    }

    private bool TryRegisterWindowsLocked(GlauxShortcutSpec spec)
    {
        if (!TryMapWindowsVirtualKey(spec.KeyName, out var vk))
            return false;

        uint mods = 0x4000; // MOD_NOREPEAT
        if (spec.Primary || spec.Control) mods |= 0x0002; // MOD_CONTROL
        if (spec.Alt) mods |= 0x0001; // MOD_ALT
        if (spec.Shift) mods |= 0x0004; // MOD_SHIFT
        if (spec.Meta) mods |= 0x0008; // MOD_WIN

        using var ready = new ManualResetEventSlim(false);
        var registered = false;

        _winLoopThread = new Thread(() =>
        {
            _winThreadId = GetCurrentThreadId();
            const int hotkeyId = 0x474C; // 'GL'
            registered = RegisterHotKey(IntPtr.Zero, hotkeyId, mods, vk);
            ready.Set();
            if (!registered) return;

            try
            {
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == 0x0312 && msg.wParam.ToInt32() == hotkeyId) // WM_HOTKEY
                    {
                        try { HotkeyPressed?.Invoke(this, EventArgs.Empty); }
                        catch (Exception ex) { _logger.Warning(ex, "Glaux global hotkey handler threw"); }
                    }
                    else if (msg.message == 0x0012) // WM_QUIT
                    {
                        break;
                    }
                }
            }
            finally
            {
                UnregisterHotKey(IntPtr.Zero, hotkeyId);
            }
        })
        {
            IsBackground = true,
            Name = "Glaux-WinHotKey"
        };

        _winLoopThread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
        _isRegistered = registered;
        if (registered)
            _logger.Information("Registered Windows global hotkey for Glaux: {Key}", spec.KeyName);
        else
            _logger.Warning("Failed to register Windows global hotkey for Glaux (may already be claimed)");
        return registered;
    }

    private void UnregisterLocked()
    {
        if (!_isRegistered) return;
        _isRegistered = false;
        if (OperatingSystem.IsWindows() && _winThreadId != 0)
        {
            PostThreadMessage(_winThreadId, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
            _winThreadId = 0;
        }
        _winLoopThread = null;
    }

    private static bool TryMapWindowsVirtualKey(string keyName, out uint vk)
    {
        vk = 0;
        if (keyName.Length == 1)
        {
            var ch = char.ToUpperInvariant(keyName[0]);
            if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = ch;
                return true;
            }
        }
        if (keyName.StartsWith('F') && int.TryParse(keyName[1..], out var fn) && fn is >= 1 and <= 12)
        {
            vk = (uint)(0x70 + (fn - 1));
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinMsg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out WinMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
