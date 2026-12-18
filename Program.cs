using Avalonia;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI;

#if !IOS
class Program
{
    private static string CrashLogPath = null!;

    // 单实例：保持对命名互斥量的静态引用，防止被 GC 回收（否则其终结器
    // 会释放互斥量，导致运行期间可被多开）。进程退出时操作系统自动释放句柄。
    private static Mutex? _singleInstanceMutex;

    // 命名互斥量名称（含固定 GUID 避免与其他程序冲突）。未加前缀即位于会话本地
    // 命名空间（Windows 的 Local\），故不同登录用户各自允许一个实例。
    private const string SingleInstanceMutexName = "Athena.UI-SingleInstance-9F2A4C7E-3B1D-4E8A-9C6F-A1B2C3D4E5F6";

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 注册代码页提供程序：Windows 上的 PowerShell/cmd 按系统 OEM 代码页（中文系统为 GBK/936）
        // 向管道写输出，.NET Core 默认不内置这些代码页，注册后 CliService 才能按它们解码。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 启动早期崩溃日志（Serilog 尚未初始化前的异常兜底）
        CrashLogPath = Path.Combine(AppContext.BaseDirectory, "AthenaData", "Logs", "crash.log");
        Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);

        // 单实例检测：通过命名互斥量确保有且仅有一个应用实例运行。
        // createdNew 为 false 说明已有实例持有该互斥量，直接退出本次启动。
        var mutexName = args.Length == 0 ? SingleInstanceMutexName : args[0] switch
        {
            "--computer-use-demo" => $"{SingleInstanceMutexName}-ComputerUseDemo",
            "--computer-use-target" => $"{SingleInstanceMutexName}-ComputerUseTarget-{Environment.ProcessId}",
            _ => SingleInstanceMutexName
        };
        _singleInstanceMutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        if (!createdNew)
        {
            WriteCrashLog("SingleInstance", null, "Another Athena instance is already running; startup was canceled.");
            return;
        }

        // macOS 上在任何后台线程、Serilog/SQLite 或 Avalonia 启动前预加载 CEF framework：
        // Chromium 的 PartitionAlloc 静态构造器在 dlopen 期间会短暂注销再重新注册系统 DefaultMallocZone，
        // 若延迟到运行期加载，与并发执行 free/malloc_zone_free 的线程（如 libsqlite3mc）竞态会触发
        // TryFreeDefaultFallbackToFindZoneAndFree 的 brk #0 陷阱并在 CoreCLR 下持锁死锁。
        if (OperatingSystem.IsMacOS())
            Services.ComputerUse.CefNativeBridge.TryPreloadFramework();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // Local time zone initialization and the diagnostic file can run alongside Avalonia.
        // Capture the event time here and flush the banner before a fatal error or exit.
        var started = DateTimeOffset.UtcNow;
        var startupLog = Task.Run(() =>
        {
            var time = started.ToLocalTime();
            WriteCrashLog("Startup", null, "Process started.", time);
            WriteCrashLog("Startup", null, $"BaseDirectory: {AppContext.BaseDirectory}", time);
            WriteCrashLog("Startup", null, $"Runtime: {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}", time);
            WriteCrashLog("Startup", null, $"OS: {Environment.OSVersion}", time);
            WriteCrashLog("Startup", null, $"64-bit: {Environment.Is64BitProcess}", time);
        });

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            startupLog.GetAwaiter().GetResult();
            WriteCrashLog("Main.Fatal", ex);
            throw;
        }
        finally
        {
            startupLog.GetAwaiter().GetResult();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => App.ConfigureArc(AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // macOS 专用（其他平台忽略此选项）：Avalonia 12 默认优先 Metal 后端，
            // 连续出帧时中间调颜色会产生肉眼可见的频闪（Metal 后端尚不稳定，
            // 参见 AvaloniaUI/Avalonia#14829、#17025），故退回 OpenGL。
            // CEF 原生子视图独立使用 Metal 合成器，与 Avalonia 互不干扰。
            .With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = [AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software]
            })
            // Linux X11/XWayland 启用客户端自绘装饰，使 ExtendClientAreaToDecorationsHint 生效并挂载
            // AthenaWindowDecorationsTheme（1px 主题边框 + 宽裕缩放抓手），未扩展客户区的窗口保持原样。
#pragma warning disable AVALONIA_X11_CSD
            .With(new X11PlatformOptions
            {
                EnableDrawnDecorations = true
            })
#pragma warning restore AVALONIA_X11_CSD
            .WithInterFont()
            .LogToTrace());

    private static void WriteCrashLog(string source, Exception? ex, string? message = null, DateTimeOffset? timestamp = null)
    {
        try
        {
            var line = $"[{timestamp ?? DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {message ?? ex?.Message ?? "(no message)"}";
            if (ex != null)
                line += Environment.NewLine + ex;

            File.AppendAllText(CrashLogPath, line + Environment.NewLine);
        }
        catch
        {
            // 写日志本身不能再抛异常
        }
    }
}
#endif
