using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Markup.Xaml;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Athena.UI.Services;
using Athena.UI.Services.Cron;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Preview;
using Athena.UI.Services.SubAgents;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Notifications;
using Athena.UI.Services.Platform;
using Athena.UI.Services.Skills;
using Athena.UI.Services.ModelMetadata;
using Athena.UI.Services.OrcaRouter;
using Athena.UI.Services.Context;
using Athena.UI.Services.ConfigSurface;
using Athena.UI.Services.VirtualPet;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Athena.UI.Markup;
using Athena.UI.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using TKCode.Arc;

namespace Athena.UI;

public partial class App : Application, IAsyncDisposable
{
    /// <summary>
    /// 服务提供者（用于依赖注入）
    /// </summary>
    public static IServiceProvider? Services { get; private set; }

    /// <summary>
    /// 是否正在退出应用程序
    /// </summary>
    public bool IsQuitting { get; private set; }

    /// <summary>
    /// 引导页选择的起手 prompt：主窗口就绪后写入聊天输入框（一次性）。
    /// </summary>
    public static string? PendingStarterPrompt { get; set; }

    /// <summary>
    /// 平台路径服务
    /// </summary>
    private static IPlatformPathService? _platformPathService;

    /// <summary>
    /// 本次启动耗时（进程启动 → 框架初始化完成、主窗口已创建）。
    /// 供 About 页展示启动性能，用户可直接感知原生应用的启动速度。
    /// </summary>
    public static TimeSpan? StartupDuration { get; private set; }

    /// <summary>启动计时起点：App 类型首次加载时记录（≈进程启动瞬间）。</summary>
    private static readonly DateTime StartupTimestamp = DateTime.UtcNow;

    private bool _syncingArcTheme;

    /// <summary>
    /// 统一注册 TKCode.Arc 的 CodeEditor / DiffEditor（PieceTree + Monarch 语法高亮），
    /// 供桌面入口与无头测试共用。ArcBaseTheme 仅补齐 Semi 未提供的缺失基类主题，不覆盖 Semi 控件外观。
    /// </summary>
    public static AppBuilder ConfigureArc(AppBuilder builder)
        => builder.UseArc(arc => arc
            .UseArcCodeEditor()
            .WithTheme(t => t
                .Appearance(ArcAppearance.System)
                .Accent(ArcAccentPreset.Neutral)
                .MonoFontFamily(new FontFamily(
                    "Cascadia Code, Consolas, Monaco, Menlo, Courier New, Courier, Noto Sans CJK SC, Microsoft YaHei, PingFang SC, Monospace"))));

    public override void Initialize()
    {
        // Optional parsers and nodes must be registered before XAML creates a renderer.
        MarkdownConfiguration.Configure();

        // 初始化平台路径服务（需要在日志之前初始化）
        _platformPathService = new DesktopPlatformPathService();

        // 初始化 Serilog
        var logDir = _platformPathService.GetLogDirectory();
        var dbPath = Path.Combine(logDir, "logs.db");

        Log.Logger = SerilogConfiguration.CreateLogger(dbPath);
        Log.Information("Application starting... Platform: Desktop");

        AvaloniaXamlLoader.Load(this);
        var (dark, light) = GetColorSchemeDictionaries("Default");
        Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
        Resources.ThemeDictionaries[ThemeVariant.Light] = light;
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
        => SyncArcThemeToCurrentVariant();

    internal void SyncArcThemeToCurrentVariant()
    {
        if (_syncingArcTheme) return;
        ArcThemeManager manager;
        try
        {
            manager = ArcTheme.Manager;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var targetAppearance = RequestedThemeVariant == ThemeVariant.Dark
            ? ArcAppearance.Dark
            : RequestedThemeVariant == ThemeVariant.Light
                ? ArcAppearance.Light
                : ArcAppearance.System;
        var expectedIsDark = ActualThemeVariant == ThemeVariant.Dark;
        if (manager.IsDark == expectedIsDark && manager.State.Appearance == targetAppearance)
            return;

        _syncingArcTheme = true;
        try
        {
            ArcTheme.Apply(t => t.Appearance(targetAppearance));
        }
        finally
        {
            _syncingArcTheme = false;
        }
    }

    private void TrayIcon_OnClicked(object? sender, EventArgs e)
    {
        StopTrayFlashing();
        ShowMainWindow();
    }

    private void MenuShow_OnClick(object? sender, EventArgs e)
    {
        StopTrayFlashing();
        ShowMainWindow();
    }

    private void MenuQuit_OnClick(object? sender, EventArgs e)
    {
        StopTrayFlashing();
        IsQuitting = true;
        // 与 macOS Dock/⌘Q 退出共用同一套异步清理流程（保存会话、释放服务、最后 Shutdown）。
        _ = ShutdownAndCleanupAsync();
    }

    private void ShowMainWindow()
    {
        StopTrayFlashing();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
        {
            desktop.MainWindow.Show();
            desktop.MainWindow.WindowState = WindowState.Normal;
            desktop.MainWindow.Activate();
        }
    }

    private System.Threading.CancellationTokenSource? _flashCts;
    private bool _disposed;
    private bool _shutdownCleanupInProgress;
    private bool _shutdownCleanupCompleted;

    /// <summary>退出清理的兜底时限：超过后不再等待，直接继续退出流程，避免任何服务卡死阻塞退出。</summary>
    private static readonly TimeSpan ShutdownCleanupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 开始托盘图标闪烁
    /// </summary>
    public static void StartTrayFlashing()
    {
        if (Current is App app)
        {
            // 检查窗口是否处于活跃状态且可见。如果是，则不闪烁。
            if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
            {
                if (desktop.MainWindow.IsVisible && desktop.MainWindow.IsActive)
                {
                    Log.Debug("Window is in the foreground active state; skipping flash notification");
                    return;
                }
            }
            app.InternalStartFlashing();
        }
    }

    /// <summary>
    /// 停止托盘图标闪烁
    /// </summary>
    public static void StopTrayFlashing()
    {
        if (Current is App app)
        {
            app.InternalStopFlashing();
        }
    }

    private void InternalStartFlashing()
    {
        if (_flashCts != null) return; // 已经在闪烁

        _flashCts = new System.Threading.CancellationTokenSource();
        var token = _flashCts.Token;

        Task.Run(async () =>
        {
            try
            {
                // 在 UI 线程获取托盘图标实例、原始图标和窗口可见性状态
                var (trayIcon, originalIcon) = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync<(TrayIcon?, WindowIcon?)>(() =>
                {
                    var ti = TrayIcon.GetIcons(this)?.FirstOrDefault();
                    return (ti, ti?.Icon);
                });
                if (trayIcon == null || originalIcon == null) return;

                bool isIconVisible = true;

                while (!token.IsCancellationRequested)
                {
                    // 每次切换前在 UI 线程检查窗口是否已激活
                    bool isActive = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var desktop = this.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                        var win = desktop?.MainWindow;
                        return win != null && win.IsVisible && win.IsActive;
                    });

                    if (isActive)
                    {
                        Log.Debug("Window activated; stopping tray flashing");
                        break;
                    }

                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        trayIcon.Icon = isIconVisible ? null : originalIcon;
                        isIconVisible = !isIconVisible;
                    });
                    await Task.Delay(500, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "Tray flashing loop encountered an error");
            }
            finally
            {
                // 恢复原始图标并确保可见
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var trayIcon = TrayIcon.GetIcons(this)?.FirstOrDefault();
                    if (trayIcon != null)
                    {
                        if (trayIcon.Icon == null)
                        {
                            try
                            {
                                trayIcon.Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Athena.UI/Assets/Athena.ico")));
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(ex, "Failed to restore tray icon");
                            }
                        }
                        trayIcon.IsVisible = true;
                    }
                });
            }
        }, token);
    }

    private void InternalStopFlashing()
    {
        _flashCts?.Cancel();
        _flashCts?.Dispose();
        _flashCts = null;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Log.Information("Starting framework initialization...");

        // WebView 原生宿主（Office 预览）挂载失败发生在 async-void 调度器延续里，
        // 业务代码无法 try/catch。仅对原生挂载类失败标记已处理并回退二进制占位；
        // 其余未处理异常保持原有崩溃路径（AppDomain.UnhandledException → crash.log）。
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;

        // Linux 上 Avalonia 不替 X11 窗口切换系统标题栏的浅/深色，这里补上（其他平台为空操作）。
        Athena.UI.Services.Platform.LinuxWindowFrameTheme.Register();
        Athena.UI.Services.Platform.WindowCornerRounding.Register();

        // CEF 原生桥接：macOS 要求 cef_initialize / do_message_loop_work / cef_shutdown 运行在主线程；
        // 无头环境（Avalonia.Headless）自动启用 Windowless 模式。
        CefNativeBridge.IsHeadlessRuntime = ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime;
        CefNativeBridge.RunOnMainThreadAsync = static action =>
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
        };
        CefNativeBridge.PostToMainThread = static action => Avalonia.Threading.Dispatcher.UIThread.Post(action);

        // 配置依赖注入
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        // 桌面平台使用经典桌面生命周期
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 获取配置服务并加载初始主题（尚无配置文件时自动跟随系统主题）
            var configService = Services.GetRequiredService<IConfigService>();
            var config = configService.Load();
            var hasPersistedConfig = !string.IsNullOrWhiteSpace(configService.ConfigFilePath)
                                     && File.Exists(configService.ConfigFilePath);
            var systemPrefersLight = PlatformSettings?.GetColorValues()?.ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Light;
            var initialTheme = ModePortalGate.ResolvePortalIsLightTheme(config, hasPersistedConfig, systemPrefersLight)
                ? "Light"
                : "Dark";
            if (!hasPersistedConfig)
            {
                config.Theme = initialTheme;
            }
            SetTheme(initialTheme);
            // 配色方案必须在创建任何窗口之前应用（Applier 只在主窗口 ViewModel 解析后才构造，
            // 首次引导走 OnboardingWindow 时不会触发它）。
            SetColorScheme(config.ColorScheme);

            if (desktop.Args is ["--computer-use-target", var x, var y]
                && int.TryParse(x, out var left) && int.TryParse(y, out var top))
            {
                var localization = Services.GetRequiredService<ILocalizationService>();
                desktop.ShutdownRequested += OnShutdownRequested;
                desktop.MainWindow = new ComputerUseTargetWindow
                {
                    Position = new PixelPoint(left, top),
                    ConfirmationLabel = localization.GetString("ComputerUse.DemoRecorded", "Confirmed")
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }

            if (desktop.Args is ["--computer-use-demo"])
            {
                desktop.ShutdownRequested += OnShutdownRequested;
                desktop.MainWindow = new ComputerUseWindow(Services.GetRequiredService<ComputerUseService>(),
                    Services.GetRequiredService<ILocalizationService>(), demoOnly: true);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            if (config.OnboardingCompleted)
                Services.GetRequiredService<ConversationArchiveStore>().PrepareStartupDirectory(Markup.ChatMarkdownDocuments.PrepareHistory);

            // 更新托盘菜单文本（NativeMenu 不支持 XAML 绑定）
            UpdateTrayMenuText();

            // macOS: 处理 Dock 右键退出
            desktop.ShutdownRequested += OnShutdownRequested;

            // MCP 生命周期：启动时连接已启用服务器并订阅配置变更（后台，不阻塞 UI 首屏）。
            var mcpLifecycle = Services.GetService<Athena.UI.Services.Mcp.McpLifecycleService>();
            if (mcpLifecycle != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await mcpLifecycle.StartAsync(); }
                    catch (Exception ex) { Log.Error(ex, "Failed to start MCP lifecycle"); }
                });
            }

            // 异步服务已在 OnShutdownRequested 中随 DI 容器释放；
            // 最终退出事件只负责等待日志管线冲刷余量。
            desktop.Exit += (_, _) =>
            {
                Log.Information("Application exiting");
                Log.CloseAndFlush();
            };

            if (!config.OnboardingCompleted)
            {
                // 首次启动：完成引导后创建主窗口，并在原位交接。
                // 引导窗口存活期间主窗口尚不存在，须临时切到显式退出模式，
                // 否则引导窗关闭即触发 OnLastWindowClose 退出整个应用。
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var onboarding = new OnboardingWindow(new OnboardingViewModel(
                    configService,
                    Services.GetService<ILocalizationService>(),
                    Services.GetService<IChatService>(),
                    Services.GetService<IModelCatalogService>(),
                    Services.GetService<IOrcaRouterConnectService>()));
                desktop.MainWindow = onboarding;

                var handoffDone = false;
                // 初始化和主窗体从一开始就使用相同尺寸。设置卡片退场后，
                // 主窗体在原位接棒：中间对话区先出现，左右栏随后进入。
                onboarding.HandoffRequested = async () =>
                {
                    if (handoffDone) return;
                    handoffDone = true;
                    try
                    {
                        var mainWindow = CreateMainWindow(desktop, onboardingHandoff: true);
                        mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                        await onboarding.PlayHandoffExitAsync();

                        mainWindow.Width = onboarding.ClientSize.Width;
                        mainWindow.Height = onboarding.ClientSize.Height;
                        mainWindow.WindowState = onboarding.WindowState;
                        mainWindow.Position = onboarding.Position;
                        mainWindow.Show();
                        // 部分平台在 Show 后会按启动策略重定位，再钉一次保持原位交接。
                        mainWindow.Position = onboarding.Position;
                        onboarding.Close();
                        desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
                        Log.Information("Main window created (onboarding panel entrance)");
                    }
                    catch (OperationCanceledException) when (onboarding.HandoffWasCancelled)
                    {
                        // 用户在交接期间关窗：不能留下显式退出模式下的隐藏进程。
                        Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
                    }
                    catch
                    {
                        handoffDone = false;
                        desktop.MainWindow = onboarding;
                        throw; // OnboardingWindow restores the form; AsyncEventGuard logs the failure.
                    }
                };

                // 标题栏关闭不能绕过最小配置；完成状态只由向导校验成功后写入。
                onboarding.Closed += (_, _) =>
                {
                    if (handoffDone) return;
                    handoffDone = true;
                    var current = configService.Load();
                    if (!current.OnboardingCompleted)
                    {
                        desktop.Shutdown();
                        return;
                    }
                    ShowMainWindow(desktop, onboardingHandoff: true);
                    desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
                };
                onboarding.Show();
                Log.Information("First-launch onboarding window shown");
            }
            else
            {
                ShowMainWindow(desktop);
            }
        }

        base.OnFrameworkInitializationCompleted();

        // 主窗口已创建并显示，记录本次启动耗时（About 页展示）。
        StartupDuration = DateTime.UtcNow - StartupTimestamp;
        Log.Information("Framework initialization completed in {StartupMs}ms",
            StartupDuration.HasValue ? StartupDuration.Value.TotalMilliseconds.ToString("0") : "?");
    }

    private static void OnDispatcherUnhandledException(object? sender, Avalonia.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        if (OfficePreviewBridge.HandleAttachFailure(e.Exception))
        {
            Log.Warning(e.Exception, "Office preview native host attach failed; falling back to binary placeholder");
            e.Handled = true;
            return;
        }
        // 游戏模式页面的原生挂载失败（设计稿 12.5 第 1 处的异步那一半）：交给游戏模式在游戏区显示原因，
        // Warning 由它写；各平台（包括 Linux 的 WebKitGTK）走同一条路。
        if (NativeWebViewPolisPage.HandleAttachFailure(e.Exception)) e.Handled = true;
    }

    /// <summary>
    /// 创建并显示主窗口。
    /// </summary>
    private void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop, bool onboardingHandoff = false)
    {
        var mainWindow = CreateMainWindow(desktop, onboardingHandoff);
        mainWindow.Show();
        Log.Information("Main window created");
    }

    /// <summary>
    /// 创建主窗口但不显示（初始化交接在 Show 前准备内容与位置）。
    /// </summary>
    private MainWindow CreateMainWindow(IClassicDesktopStyleApplicationLifetime desktop, bool onboardingHandoff = false)
    {
        // 从 DI 容器获取 ViewModel
        var mainViewModel = Services!.GetRequiredService<MainWindowViewModel>();

        // 启动知识库定期整理后台服务（单例惰性创建，须显式解析以启动计时器）
        Services!.GetRequiredService<IKnowledgeBaseMaintenanceService>().Start();
        // 启动应用自动检查更新后台服务（默认开启，启动后延迟静默检测，不阻塞首屏）
        Services!.GetRequiredService<IAutoUpdateCheckService>().Start();

        // 若配置未手动选择过模式（或设置了调试覆盖环境变量），仅触发一次模式选择门廊。
        var portalShown = mainViewModel.TryActivateStartupModePortal();

        var mainWindow = new MainWindow
        {
            DataContext = mainViewModel,
        };
        desktop.MainWindow = mainWindow;

        // 引导页选择的起手 prompt：预填聊天输入框（一次性）。
        if (!string.IsNullOrEmpty(PendingStarterPrompt))
        {
            mainViewModel.MainConversationViewModel.InputText = PendingStarterPrompt;
            PendingStarterPrompt = null;
        }

        if (onboardingHandoff && !portalShown)
        {
            // Show 前准备透明度；第一帧就绪后启动一次入场。没有满幕版画或额外停留，
            // 也不携带旧主题值，托盘恢复不会重播或回滚运行期间的主题。
            mainWindow.PrepareOnboardingEntrance();
        }
        else if (!portalShown)
        {
            var initialEntranceShown = false;
            mainWindow.Opened += (_, _) => AsyncEventGuard.Run(async () =>
            {
                if (initialEntranceShown) return;
                initialEntranceShown = true;
                await Task.Delay(100);
                if (mainWindow.IsVisible) await mainWindow.PlayStartupFocusEntranceAsync();
            }, "MainWindowStartupEntrance");
        }

        return mainWindow;
    }

    private async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // macOS Dock 右键退出时，确保真正退出
        IsQuitting = true;

        // 首次关闭请求先暂停退出，异步释放 DI 容器内的 Computer Use/MCP 等服务。
        // 释放完成后的第二次 Shutdown 会直接放行并触发 Exit。
        if (_shutdownCleanupCompleted) return;
        e.Cancel = true;
        if (_shutdownCleanupInProgress) return;

        await ShutdownAndCleanupAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _flashCts?.Cancel();
        _flashCts?.Dispose();
        _flashCts = null;

        var services = Services;
        Services = null;
        if (services is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else if (services is IDisposable disposable)
            disposable.Dispose();

        await CefNativeBridge.ShutdownProcessAsync().ConfigureAwait(false);
    }

    private async Task PersistSessionStateAsync()
    {
        try
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow?.DataContext is MainWindowViewModel viewModel)
            {
                await viewModel.PersistSessionStateAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save main conversation session state");
        }
    }

    /// <summary>
    /// 统一的退出清理流程：保存会话状态、释放主窗口 ViewModel 与 DI 容器，最后真正关闭应用。
    /// 全程带限时兜底——任何服务卡死（如 MCP/浏览器/PTY 释放）都不会阻止应用退出。
    /// 必须在 UI 线程上调用（OnShutdownRequested / 托盘退出均满足）。
    /// </summary>
    private async Task ShutdownAndCleanupAsync()
    {
        if (_shutdownCleanupInProgress || _shutdownCleanupCompleted) return;
        _shutdownCleanupInProgress = true;
        try
        {
            var cleanup = CleanupAsync();
            var winner = await Task.WhenAny(cleanup, Task.Delay(ShutdownCleanupTimeout));
            if (winner != cleanup)
            {
                Log.Warning(
                    "Shutdown cleanup exceeded {TimeoutSeconds} seconds; forcing exit to continue",
                    ShutdownCleanupTimeout.TotalSeconds);
                _ = cleanup.ContinueWith(
                    static (task, _) =>
                    {
                        if (task.IsFaulted)
                            Log.Error(task.Exception, "Background shutdown task finally failed");
                    },
                    System.Threading.Tasks.TaskScheduler.Default);
            }
            else
            {
                try
                {
                    await cleanup;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Shutdown cleanup failed");
                }
            }
        }
        finally
        {
            _shutdownCleanupInProgress = false;
            _shutdownCleanupCompleted = true;
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        }
    }

    private async Task CleanupAsync()
    {
        try
        {
            if (Services?.GetService(typeof(Athena.UI.Services.Platform.IGlauxGlobalHotkeyService)) is Athena.UI.Services.Platform.IGlauxGlobalHotkeyService glauxHotkey)
                glauxHotkey.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to unregister Glaux global hotkey");
        }

        try
        {
            if (Services?.GetService(typeof(IGlauxProactiveEngine)) is IGlauxProactiveEngine glauxEngine)
                glauxEngine.Stop();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop the Glaux proactive engine");
        }

        // cron 执行器必须在这里显式 await 停机：它的 IDisposable 刻意不做 sync-over-async，
        // 只有这条路径能把在途运行的终态真正写回磁盘（否则要等下次启动才收敛为 Interrupted）。
        try
        {
            if (Services?.GetService(typeof(CronExecutionWorker)) is CronExecutionWorker cronWorker)
                await cronWorker.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop the cron execution worker");
        }

        try
        {
            if (Services?.GetService(typeof(IAgentShellSessionService)) is IAgentShellSessionService shellSessions)
                await shellSessions.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to dispose agent shell sessions");
        }

        try
        {
            if (Services?.GetService(typeof(IBackgroundJobService)) is IBackgroundJobService backgroundJobs)
                await backgroundJobs.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop background jobs");
        }

        try
        {
            await PersistSessionStateAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save main conversation session state");
        }

        try
        {
            if (Services?.GetService(typeof(MainWindowViewModel)) is MainWindowViewModel viewModel)
                viewModel.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to dispose main window ViewModel");
        }

        try
        {
            await DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to dispose application services");
        }
    }

    /// <summary>
    /// 更新托盘菜单文本（支持多语言）
    /// </summary>
    private void UpdateTrayMenuText()
    {
        try
        {
            var localizationService = Services?.GetService<ILocalizationService>();
            if (localizationService == null) return;

            var trayIcons = TrayIcon.GetIcons(this);
            var trayIcon = trayIcons?.FirstOrDefault();
            if (trayIcon?.Menu?.Items is { } items)
            {
                if (items.Count > 0 && items[0] is NativeMenuItem showItem)
                    showItem.Header = localizationService.GetString("Tray.Show", "显示主窗口");
                if (items.Count > 1 && items[1] is NativeMenuItem quitItem)
                    quitItem.Header = localizationService.GetString("Tray.Quit", "退出");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to update tray menu text");
        }
    }

    /// <summary>
    /// 主题变更事件广播，供各 ViewModel 同步状态用
    /// </summary>
    public static event Action<string>? ThemeChanged;

    /// <summary>
    /// 配色方案变更事件广播（明暗切换走 ThemeChanged；配色方案切换走本事件）。
    /// </summary>
    public static event Action<string>? ColorSchemeChanged;

    private static string _currentColorScheme = "Default";
    private static readonly Dictionary<string, (ResourceDictionary Dark, ResourceDictionary Light)> _schemeDictionaries = new();

    public static string CurrentColorScheme => _currentColorScheme;

    public static string NormalizeColorScheme(string? name) => Models.AppPalettes.Normalize(name);

    /// <summary>Cached complete dictionaries, shared by the app and thumbnail resource copies.</summary>
    public static (ResourceDictionary Dark, ResourceDictionary Light) GetColorSchemeDictionaries(string schemeName)
    {
        var scheme = Models.AppPalettes.Get(schemeName);
        if (_schemeDictionaries.TryGetValue(scheme.Name, out var cached)) return cached;
        var pair = (Athena.UI.Styles.ThemeResources.Create(scheme, true), Athena.UI.Styles.ThemeResources.Create(scheme, false));
        _schemeDictionaries[scheme.Name] = pair;
        return pair;
    }

    /// <summary>
    /// 全局设置配色方案：整体替换 ThemeDictionaries 的 Dark/Light 条目，所有 DynamicResource 消费者即时重绘。
    /// 幂等（与当前方案相同则无操作）；加载失败保持当前方案。须在 UI 线程调用。
    /// </summary>
    /// <param name="schemeName">AppPalettes 中的方案名（大小写不敏感）</param>
    public static void SetColorScheme(string schemeName)
    {
        if (Current is not App app) return;
        var scheme = NormalizeColorScheme(schemeName);
        if (string.Equals(scheme, _currentColorScheme, StringComparison.Ordinal)) return;

        ResourceDictionary dark, light;
        try
        {
            (dark, light) = GetColorSchemeDictionaries(scheme);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load color scheme {Scheme}; keeping current scheme", scheme);
            return;
        }

        app.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = light;
        _currentColorScheme = scheme;
        Log.Information("Color scheme switched to: {Scheme}", scheme);
        ColorSchemeChanged?.Invoke(scheme);
    }

    /// <summary>
    /// 全局设置主题
    /// </summary>
    /// <param name="themeName">"Dark" 或 "Light"</param>
    public static async void SetTheme(string themeName)
    {
        if (Current == null) return;

        var isDark = themeName?.ToLower() != "light";
        var theme = isDark ? ThemeVariant.Dark : ThemeVariant.Light;

        // 运行期主题切换使用背景聚焦过渡；初始化交接单独使用三栏入场。
        if (Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is Views.MainWindow mainWindow)
        {
            await mainWindow.TransitionThemeAsync(themeName ?? "Dark");
        }
        else
        {
            // 非桌面环境或窗口未就绪时直接切换
            Current.RequestedThemeVariant = theme;
        }
        Log.Information("Theme switched to: {Theme}", theme);

        // 广播给所有订阅者（配置会话 / 对话视图模型同步按钮状态）
        ThemeChanged?.Invoke(themeName ?? "Dark");
    }

    /// <summary>
    /// 配置服务依赖注入
    /// </summary>
    private static void ConfigureServices(IServiceCollection services)
    {
        Log.Debug("Configuring dependency injection services...");

        // 平台路径服务（单例）
        services.AddSingleton<IPlatformPathService>(_platformPathService!);

        // 本地化服务（单例）
        services.AddSingleton<ILocalizationService, LocalizationService>();

        // cron 调度求值（单例）
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddSingleton<ICronScheduleService>(sp =>
        {
            var localizationService = sp.GetRequiredService<ILocalizationService>();
            return new CronScheduleService(localizationService, Log.ForContext<CronScheduleService>());
        });

        // 日志服务（单例）
        services.AddSingleton<ILogService, LogService>();

        // CLI 服务（单例）
        services.AddSingleton<ICliService, CliService>();
        services.AddSingleton<ITerminalSessionManager>(sp =>
            new TerminalSessionManager(Log.ForContext<TerminalSessionManager>()));
        services.AddSingleton<TerminalPanelViewModel>();
        services.AddSingleton<ISystemAudioService>(sp =>
        {
            var cliService = sp.GetRequiredService<ICliService>();
            var logger = Log.ForContext<SystemAudioService>();
            return new SystemAudioService(cliService, logger);
        });
        services.AddSingleton<IScreenCaptureService>(sp =>
        {
            var cliService = sp.GetRequiredService<ICliService>();
            var logger = Log.ForContext<ScreenCaptureService>();
            return new ScreenCaptureService(cliService, logger);
        });
        // 系统通知（应用不在前台时把用户叫回来）与「应用是否在前台」的探针。
        // 通知服务读配置开关，所以依赖 IConfigService；注册顺序无所谓，DI 惰性求值。
        services.AddSingleton<IAppForegroundProbe, DesktopAppForegroundProbe>();
        services.AddSingleton<ISystemNotificationService>(sp =>
            new SystemNotificationService(
                sp.GetRequiredService<ICliService>(),
                Log.ForContext<SystemNotificationService>(),
                sp.GetService<IConfigService>()));

        // 配置服务（单例）
        services.AddSingleton<IConfigService, ConfigService>();
        services.AddSingleton<Athena.UI.Services.ExecutionTimeline.ExecutionTimelineService>(sp =>
            new Athena.UI.Services.ExecutionTimeline.ExecutionTimelineService(
                sp.GetRequiredService<IConfigService>(), sp.GetRequiredService<IPlatformPathService>(), Log.Logger));
        services.AddSingleton<AppConfigurationSession>();
        services.AddSingleton<AppConfigurationApplier>();
        services.AddSingleton<IPetDexCatalogService>(sp =>
            new PetDexCatalogService(
                sp.GetRequiredService<IPlatformPathService>(),
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                Log.ForContext<PetDexCatalogService>()));
        // 虚拟宠物：养成状态是全应用单例（每个会话一个 ViewModel，但窗口上只有一只宠物）。
        services.AddSingleton<IPetProfileStore>(sp =>
            new PetProfileStore(
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<PetProfileStore>()));
        services.AddSingleton<IVirtualPetProgressionService>(sp =>
            new VirtualPetProgressionService(
                sp.GetRequiredService<IPetProfileStore>(),
                sp.GetRequiredService<ISystemClock>(),
                Log.ForContext<VirtualPetProgressionService>()));
        services.AddSingleton<IPetChatterService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            return new PetChatterService(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                sp.GetRequiredService<ILocalizationService>(),
                sp.GetRequiredService<ISystemClock>(),
                () => configService.Load().VirtualPetChatterEnabled,
                Log.ForContext<PetChatterService>());
        });
        services.AddSingleton<ConversationExecutionCoordinator>();
        services.AddSingleton(sp => new GitBranchService(sp.GetRequiredService<ConversationExecutionCoordinator>().RepositoryActivity));
        services.AddSingleton<ChatSessionFactory>();
        services.AddSingleton<WorkspaceOperationCoordinator>();
        services.AddSingleton<ICommitMessageGenerator>(sp =>
            new CommitMessageGenerator(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                sp.GetRequiredService<IPromptService>(),
                Log.ForContext<CommitMessageGenerator>()));
        // 游戏模式的外部资产（AthenaData/Game/assets）：资产清单可以把任何一件程序化资产换成 glTF，回环服务从这里取模型
        services.AddSingleton(sp => new Athena.UI.Services.GameMode.PolisAssetStore(
            Path.Combine(sp.GetRequiredService<IPlatformPathService>().GetAppDataDirectory(), "Game", "assets"), Log.Logger));
        services.AddSingleton(sp => new OfficePreviewHost(sp.GetRequiredService<Athena.UI.Services.GameMode.PolisAssetStore>()));
        // 当前工作区唯一的递归监视器：工作台与游戏模式共用，不各开一个（设计稿 11.2）。
        services.AddSingleton<IWorkspaceWatcherService, WorkspaceWatcherService>();
        services.AddSingleton<WorkspaceWorkbenchViewModel>(sp =>
            new WorkspaceWorkbenchViewModel(
                sp.GetRequiredService<WorkspaceOperationCoordinator>(),
                sp.GetRequiredService<IPlatformPathService>(),
                sp.GetRequiredService<IUserInteractionService>(),
                sp.GetRequiredService<IWorkspaceWatcherService>(),
                sp.GetRequiredService<GitBranchService>(),
                sp.GetService<ICommitMessageGenerator>(),
                sp.GetService<ILocalizationService>(),
                sp.GetService<OfficePreviewHost>()));
        // 独立城邦游戏模式（彻底解绑工作区、会话、定时任务与文件监听）：
        // 多存档存于 AthenaData/Game/saves/，游戏独立设置存于 AthenaData/Game/settings.json，外部资产存于 AthenaData/Game/assets/。
        services.AddSingleton<Athena.UI.Services.GameMode.IPolisSaveStore>(sp =>
            new Athena.UI.Services.GameMode.PolisSaveStore(sp.GetRequiredService<IPlatformPathService>(), Log.Logger));
        services.AddSingleton<Athena.UI.Services.GameMode.IPolisSettingsStore>(sp =>
            new Athena.UI.Services.GameMode.PolisSettingsStore(
                Path.Combine(sp.GetRequiredService<IPlatformPathService>().GetAppDataDirectory(), "Game", "settings.json"), Log.Logger));
        services.AddSingleton<Athena.UI.Services.GameMode.IPolisAiEngine>(sp =>
            new Athena.UI.Services.GameMode.PolisAiEngine(
                sp.GetRequiredService<Athena.UI.Services.GameMode.IPolisSettingsStore>(),
                sp.GetRequiredService<IConfigService>(),
                Log.Logger));
        services.AddSingleton<Athena.UI.ViewModels.GameMode.GameModeViewModel>(sp =>
            new Athena.UI.ViewModels.GameMode.GameModeViewModel(
                sp.GetRequiredService<AppConfigurationSession>(),
                sp.GetRequiredService<OfficePreviewHost>(),
                sp.GetRequiredService<Athena.UI.Services.GameMode.IPolisSaveStore>(),
                sp.GetRequiredService<Athena.UI.Services.GameMode.IPolisSettingsStore>(),
                sp.GetRequiredService<Athena.UI.Services.GameMode.IPolisAiEngine>(),
                sp.GetRequiredService<ILocalizationService>(),
                sp.GetRequiredService<Athena.UI.Services.GameMode.PolisAssetStore>()));
        services.AddSingleton<AboutViewModel>(sp =>
            new AboutViewModel(
                sp.GetService<ILocalizationService>(),
                sp.GetService<IUpdateService>(),
                sp.GetRequiredService<AppConfigurationSession>(),
                sp.GetService<IAutoUpdateCheckService>(),
                metadataCatalog: sp.GetService<IModelMetadataCatalog>()));
        services.AddSingleton<ToolApprovalModePickerViewModel>();
        services.AddTransient<AppSettingsViewModel>();
        services.AddTransient<ProviderModelsViewModel>();
        // 单例：单飞闸门归它所有，两个窗口不能各起一次授权（两个 state 会互相污染）。
        // 端点配置在组合根加载；缺失或被改坏时服务自报不可用，入口保持禁用。
        services.AddSingleton<IExternalUrlOpener>(_ =>
            new ShellExternalUrlOpener(Log.ForContext<ShellExternalUrlOpener>()));
        services.AddSingleton<IOrcaRouterConnectService>(sp =>
            new OrcaRouterConnectService(
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                sp.GetRequiredService<IExternalUrlOpener>(),
                Log.ForContext<OrcaRouterConnectService>(),
                OrcaRouterEndpoints.Load(Log.ForContext<OrcaRouterEndpoints>())));
        services.AddTransient<SkillsViewModel>(sp =>
        {
            var viewModel = new SkillsViewModel(
                sp.GetService<ISkillCatalogService>(),
                sp.GetService<IConfigService>(),
                sp.GetService<IWorkspaceService>(),
                sp.GetService<ILocalizationService>(),
                sp.GetService<IUserInteractionService>(),
                sp.GetService<ISkillMarketplaceService>(),
                sp.GetService<ISkillUsabilityService>(),
                sp.GetService<IExternalUrlOpener>());
            viewModel.Initialize(sp.GetRequiredService<AppConfigurationSession>());
            return viewModel;
        });
        services.AddTransient<McpConnectionsViewModel>(sp =>
        {
            var viewModel = new McpConnectionsViewModel(
                sp.GetService<IConfigService>(),
                sp.GetService<ILocalizationService>());
            viewModel.Initialize(sp.GetRequiredService<AppConfigurationSession>());
            return viewModel;
        });
        services.AddTransient<SpeechSettingsViewModel>();
        services.AddTransient<ImageGenerationSettingsViewModel>();
        services.AddTransient<WebSearchSettingsViewModel>();
        services.AddTransient<DocumentParserSettingsViewModel>();
        services.AddTransient<SkillsConnectorsViewModel>();

        // Token 统计服务（单例，跨页面同步）
        services.AddSingleton<ITokenService, TokenService>();

        // 系统文件服务（单例）
        services.AddSingleton<IFileSystemService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var pathService = sp.GetRequiredService<IPlatformPathService>();
            var logger = Log.ForContext<FileSystemService>();
            return new FileSystemService(configService, pathService, logger);
        });

        // cron 任务栈（单例）。依赖方向严格单向：
        //   worker -> (task service, session launcher)，launcher 的宿主由主窗口在运行期挂载。
        // 执行器刻意不在这里 Start：必须等主窗口、工作区与会话树就绪之后才启动，
        // 否则第一批到期任务会撞上一棵还不存在的会话树。
        services.AddSingleton<ICronTaskStore>(sp =>
            new CronTaskStore(sp.GetRequiredService<IPlatformPathService>(), Log.Logger));
        services.AddSingleton<ICronTaskService>(sp => new CronTaskService(
            sp.GetRequiredService<ICronTaskStore>(),
            sp.GetRequiredService<ICronScheduleService>(),
            sp.GetRequiredService<ISystemClock>(),
            Log.Logger));
        services.AddSingleton<ICronTaskReader>(sp => sp.GetRequiredService<ICronTaskService>());
        services.AddSingleton<ICronSessionLauncher>(_ => new CronSessionLauncher(Log.Logger));
        services.AddSingleton<IConversationNavigator>(_ => new ConversationNavigator(Log.Logger));
        services.AddSingleton<CronExecutionWorker>(sp => new CronExecutionWorker(
            sp.GetRequiredService<ICronTaskService>(),
            sp.GetRequiredService<ICronSessionLauncher>(),
            sp.GetRequiredService<ISystemClock>(),
            Log.Logger));

        // Embedding 服务（单例，用于向量语义检索）
        services.AddSingleton<IEmbeddingService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var config = configService.Load();
            var logger = Log.ForContext<OpenAIEmbeddingService>();
            var localizationService = sp.GetService<ILocalizationService>();
            try
            {
                var embedding = OpenAiModelRuntimeFactory.Resolve(config, Athena.UI.Models.AiModelRole.Embedding);
                Log.Information(
                    "Embedding service initialized, provider: {Provider}, model: {Model}",
                    embedding.ProviderDisplayName,
                    embedding.Model);
            }
            catch (InvalidOperationException)
            {
                Log.Information("Embedding service initialized without a configured provider/model");
            }
            return new OpenAIEmbeddingService(config, logger, localizationService);
        });

        // 知识库服务（单例）
        services.AddSingleton<IKnowledgeBaseService>(sp =>
        {
            var logger = Log.ForContext<KnowledgeBaseService>();
            var embeddingService = sp.GetService<IEmbeddingService>();
            var platformPathService = sp.GetRequiredService<IPlatformPathService>();
            var service = new KnowledgeBaseService(logger, embeddingService, platformPathService);

            // 异步初始化（加载向量缓存）
            _ = Task.Run(async () =>
            {
                try
                {
                    await service.InitializeAsync();
                    Log.Information("Knowledge base service initialized");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to initialize knowledge base service");
                }
            });

            return service;
        });

        // Function 相关类（使用工厂方法提供 Logger）
        services.AddSingleton<CronTaskFunctions>(sp => new CronTaskFunctions(
            sp.GetRequiredService<ICronTaskService>(),
            sp.GetRequiredService<ICronScheduleService>(),
            sp.GetRequiredService<CronExecutionWorker>(),
            Log.Logger));

        services.AddSingleton<KnowledgeBaseFunctions>(sp =>
        {
            var knowledgeBase = sp.GetRequiredService<IKnowledgeBaseService>();
            var configService = sp.GetService<IConfigService>();
            var logger = Log.ForContext<KnowledgeBaseFunctions>();
            return new KnowledgeBaseFunctions(knowledgeBase, logger, configService);
        });

        services.AddSingleton<IUserProfileService>(sp =>
            new UserProfileService(
                sp.GetRequiredService<IPlatformPathService>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<UserProfileService>(),
                sp.GetService<IWorkspaceKnowledgeCompressor>()));

        services.AddSingleton<ConfigurationFunctions>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var configSurface = sp.GetRequiredService<IConfigSurfaceService>();
            var logger = Log.ForContext<ConfigurationFunctions>();
            return new ConfigurationFunctions(configService, configSurface, sp, logger);
        });

        services.AddSingleton<FileSystemFunctions>(sp =>
        {
            var fileSystemService = sp.GetRequiredService<IFileSystemService>();
            var knowledgeBaseService = sp.GetRequiredService<IKnowledgeBaseService>();
            var workspaceService = sp.GetService<IWorkspaceService>();
            var documentParserService = sp.GetService<IDocumentParserService>();
            var userProfileService = sp.GetService<IUserProfileService>();
            var logger = Log.ForContext<FileSystemFunctions>();
            return new FileSystemFunctions(fileSystemService, knowledgeBaseService, logger, workspaceService, documentParserService, userProfileService);
        });

        services.AddSingleton<IAgentShellSessionService>(sp =>
            new Athena.UI.Services.Shell.AgentShellSessionService(
                Log.ForContext<Athena.UI.Services.Shell.AgentShellSessionService>(),
                sp.GetRequiredService<IBackgroundJobService>()));

        services.AddSingleton<CliFunctions>(sp =>
        {
            var shellSessions = sp.GetRequiredService<IAgentShellSessionService>();
            var configService = sp.GetRequiredService<IConfigService>();
            var sessionAccessor = sp.GetRequiredService<IConversationSessionAccessor>();
            var logger = Log.ForContext<CliFunctions>();
            return new CliFunctions(shellSessions, configService, logger, sessionAccessor);
        });

        // Web Search 服务
        services.AddSingleton<IWebSearchService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var logger = Log.ForContext<WebSearchService>();
            var localizationService = sp.GetService<ILocalizationService>();
            return new WebSearchService(configService, logger, localizationService);
        });

        services.AddSingleton<IUpdateService>(sp =>
        {
            var logger = Log.ForContext<AppUpdateService>();
            return new AppUpdateService(logger);
        });

        services.AddSingleton<IAutoUpdateCheckService>(sp =>
            new AutoUpdateCheckService(
                sp.GetRequiredService<IUpdateService>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<AutoUpdateCheckService>(),
                sp.GetService<ISystemNotificationService>(),
                sp.GetService<IAppForegroundProbe>(),
                sp.GetService<ILocalizationService>()));

        services.AddSingleton<IAttachmentStoreService>(sp =>
        {
            var pathService = sp.GetRequiredService<IPlatformPathService>();
            var logger = Log.ForContext<AttachmentStoreService>();
            return new AttachmentStoreService(pathService, logger);
        });

        services.AddSingleton<IDocumentParserService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var logger = Log.ForContext<Services.Parsers.MinerUDocumentParserService>();
            return new Services.Parsers.MinerUDocumentParserService(configService, logger);
        });

        services.AddSingleton<IConversationSessionAccessor, ConversationSessionAccessor>();
        services.AddSingleton<IUserInteractionService, AvaloniaUserInteractionService>();

        services.AddSingleton<ConversationArchiveStore>(sp =>
            new ConversationArchiveStore(
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<ConversationArchiveStore>()));
        services.AddSingleton<IConversationArchiveStore>(sp => sp.GetRequiredService<ConversationArchiveStore>());
        services.AddSingleton<IConversationArchiveReader>(sp => sp.GetRequiredService<ConversationArchiveStore>());
        services.AddSingleton<IConversationDraftStore>(sp => sp.GetRequiredService<ConversationArchiveStore>());
        services.AddSingleton<ConversationHistoryFunctions>(sp =>
            new ConversationHistoryFunctions(
                sp.GetRequiredService<IConversationArchiveReader>(),
                Log.ForContext<ConversationHistoryFunctions>(),
                sp.GetService<IWorkspaceService>()));
        services.AddSingleton<IConversationTitleGenerator>(sp =>
            new ConversationTitleGenerator(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                sp.GetRequiredService<IPromptService>(),
                Log.ForContext<ConversationTitleGenerator>(),
                sp.GetService<ILocalizationService>()));
        services.AddSingleton<IWorkspaceKnowledgeCompressor>(sp =>
            new WorkspaceKnowledgeCompressor(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                Log.ForContext<WorkspaceKnowledgeCompressor>()));

        services.AddSingleton<IWorkspaceService>(sp =>
        {
            var platformPathService = sp.GetRequiredService<IPlatformPathService>();
            var configService = sp.GetService<IConfigService>();
            var knowledgeCompressor = sp.GetService<IWorkspaceKnowledgeCompressor>();
            var logger = Log.ForContext<WorkspaceService>();
            return new WorkspaceService(platformPathService, logger, configService, knowledgeCompressor);
        });

        services.AddSingleton<IImageGenerationSessionService>(sp =>
        {
            var pathService = sp.GetRequiredService<IPlatformPathService>();
            var logger = Log.ForContext<ImageGenerationSessionService>();
            return new ImageGenerationSessionService(pathService, logger);
        });

        services.AddSingleton<IImageGenerationService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var attachmentStoreService = sp.GetRequiredService<IAttachmentStoreService>();
            var logger = Log.ForContext<OpenAIImageGenerationService>();
            return new OpenAIImageGenerationService(configService, attachmentStoreService, logger);
        });

        services.AddSingleton<WebSearchFunctions>(sp =>
        {
            var webSearchService = sp.GetRequiredService<IWebSearchService>();
            var logger = Log.ForContext<WebSearchFunctions>();
            return new WebSearchFunctions(webSearchService, logger);
        });

        services.AddSingleton<WebFetchFunctions>(sp =>
        {
            // 重定向必须手工跟随（每一跳都要重新做地址校验），因此这里关掉自动跳转；
            // 超时由工具按调用方给的预算逐次控制，HttpClient 自身不设上限。
            var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false };
            var client = new System.Net.Http.HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            // 匿名 UA 会被相当多的站点（维基媒体等）直接 403，缺省下载因此常常无谓失败。
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"AthenaAgent/{System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0"} (+https://github.com/mehaifeng/AthenaAgent)");
            return new WebFetchFunctions(
                sp.GetRequiredService<IFileSystemService>(), client, Log.ForContext<WebFetchFunctions>());
        });

        services.AddSingleton<ImageGenerationFunctions>(sp =>
        {
            var imageGenerationService = sp.GetRequiredService<IImageGenerationService>();
            var imageGenerationSessionService = sp.GetRequiredService<IImageGenerationSessionService>();
            var conversationSessionAccessor = sp.GetRequiredService<IConversationSessionAccessor>();
            var logger = Log.ForContext<ImageGenerationFunctions>();
            return new ImageGenerationFunctions(imageGenerationService, imageGenerationSessionService, conversationSessionAccessor, logger);
        });

        services.AddSingleton(_ => MarkdownWebPreview.Create());
        services.AddSingleton<EmbeddedBrowser>();
        services.AddSingleton(sp => new ComputerUseService(sp.GetRequiredService<IConfigService>(),
            Log.ForContext<ComputerUseService>(), sp.GetRequiredService<EmbeddedBrowser>(),
            sp.GetRequiredService<ModelRoleProbeService>()) { CursorDisplay = new Athena.UI.Controls.DesktopCursorDisplay() });
        services.AddSingleton<EmbeddedBrowserViewModel>();
        services.AddSingleton<ComputerUseFunctions>();

        // 猫头鹰呈现对象的工厂：实现挂在 ViewModels 层，编排器只认 ISubAgentPresenterFactory。
        // 依赖方向由此变成 ViewModels → Services，服务层不再 new 任何 ViewModel。
        services.AddSingleton<ISubAgentPresenterFactory>(sp =>
            new SubAgentPresenterFactory(sp.GetService<ILocalizationService>()));

        // 子代理编排器（单例）。惰性解析 IFunctionRegistry（经 IServiceProvider）以断开构造环。
        services.AddSingleton<ISubAgentOrchestrator>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var logger = Log.ForContext<SubAgentOrchestrator>();
            return new SubAgentOrchestrator(configService, sp, logger);
        });

        services.AddSingleton<IBackgroundJobService>(_ =>
            new Athena.UI.Services.BackgroundJobs.BackgroundJobService(
                Log.ForContext<Athena.UI.Services.BackgroundJobs.BackgroundJobService>()));

        services.AddSingleton<ITaskPlanService>(_ =>
            new Athena.UI.Services.TaskPlan.TaskPlanService(
                Log.ForContext<Athena.UI.Services.TaskPlan.TaskPlanService>()));

        services.AddSingleton<TaskPlanFunctions>(sp =>
            new TaskPlanFunctions(
                sp.GetRequiredService<ITaskPlanService>(),
                sp.GetRequiredService<IConversationSessionAccessor>(),
                Log.ForContext<TaskPlanFunctions>()));

        services.AddSingleton<BackgroundJobFunctions>(sp =>
            new BackgroundJobFunctions(
                sp.GetRequiredService<IBackgroundJobService>(),
                sp.GetRequiredService<IConversationSessionAccessor>(),
                sp.GetRequiredService<ConversationExecutionCoordinator>()));

        services.AddSingleton<SubAgentFunctions>(sp =>
        {
            var orchestrator = sp.GetRequiredService<ISubAgentOrchestrator>();
            var logger = Log.ForContext<SubAgentFunctions>();
            var backgroundJobs = sp.GetRequiredService<IBackgroundJobService>();
            var sessionAccessor = sp.GetRequiredService<IConversationSessionAccessor>();
            return new SubAgentFunctions(orchestrator, logger, backgroundJobs, sessionAccessor);
        });

        services.AddSingleton<DocumentParserFunctions>(sp =>
        {
            var documentParserService = sp.GetRequiredService<IDocumentParserService>();
            var fileSystemService = sp.GetRequiredService<IFileSystemService>();
            var logger = Log.ForContext<DocumentParserFunctions>();
            return new DocumentParserFunctions(documentParserService, fileSystemService, logger);
        });

        services.AddSingleton<Athena.UI.Services.Spreadsheets.XlsxPackageService>();
        services.AddSingleton<SpreadsheetFunctions>(sp =>
            new SpreadsheetFunctions(
                sp.GetRequiredService<IFileSystemService>(),
                sp.GetRequiredService<Athena.UI.Services.Spreadsheets.XlsxPackageService>(),
                Log.ForContext<SpreadsheetFunctions>()));

        services.AddSingleton<Athena.UI.Services.Documents.DocxPackageService>();
        services.AddSingleton<DocumentFunctions>(sp =>
            new DocumentFunctions(
                sp.GetRequiredService<IFileSystemService>(),
                sp.GetRequiredService<Athena.UI.Services.Documents.DocxPackageService>(),
                Log.ForContext<DocumentFunctions>()));

        services.AddSingleton<Athena.UI.Services.Presentations.PptxPackageService>();
        services.AddSingleton<PresentationFunctions>(sp =>
            new PresentationFunctions(
                sp.GetRequiredService<IFileSystemService>(),
                sp.GetRequiredService<Athena.UI.Services.Presentations.PptxPackageService>(),
                Log.ForContext<PresentationFunctions>()));

        services.AddSingleton<global::Ptc.Core.IPtcScriptRuntime, global::Ptc.JavaScript.JintScriptRuntime>();
        services.AddSingleton<global::Ptc.Core.IPtcExecutor, global::Ptc.Core.PtcExecutor>();
        services.AddSingleton<Services.Ptc.AthenaPtcRunStore>(sp =>
            new Services.Ptc.AthenaPtcRunStore(sp.GetRequiredService<IPlatformPathService>(), Log.Logger));
        services.AddSingleton<PtcFunctions>(sp => new PtcFunctions(
            sp.GetRequiredService<global::Ptc.Core.IPtcExecutor>(), sp.GetRequiredService<IConfigService>(),
            () => sp.GetRequiredService<IFunctionRegistry>(), // Lazy: Registry -> functions -> host -> Registry.
            sp.GetRequiredService<IConversationSessionAccessor>(), sp.GetRequiredService<IFileSystemService>(),
            sp.GetRequiredService<IPlatformPathService>(), sp.GetRequiredService<Services.Ptc.AthenaPtcRunStore>(), Log.Logger));

        // Function Registry（单例）
        // 主窗体内的工具审批队列。服务层只依赖接口。
        services.AddSingleton<ApprovalQueueViewModel>(sp =>
            new ApprovalQueueViewModel(
                sp.GetService<IConversationSessionAccessor>(),
                Log.ForContext<ApprovalQueueViewModel>(),
                sp.GetService<ILocalizationService>(),
                sp.GetService<ISystemNotificationService>(),
                sp.GetService<IAppForegroundProbe>()));
        services.AddSingleton<IToolApprovalPrompter>(sp => sp.GetRequiredService<ApprovalQueueViewModel>());

        services.AddSingleton<ClarificationQueueViewModel>(sp =>
            new ClarificationQueueViewModel(
                sp.GetService<IConversationSessionAccessor>(),
                Log.ForContext<ClarificationQueueViewModel>(),
                sp.GetService<ILocalizationService>(),
                sp.GetService<ISystemNotificationService>(),
                sp.GetService<IAppForegroundProbe>()));
        services.AddSingleton<IUserClarificationPrompter>(sp => sp.GetRequiredService<ClarificationQueueViewModel>());
        services.AddSingleton<ClarificationFunctions>(sp =>
            new ClarificationFunctions(
                sp.GetService<IUserClarificationPrompter>(),
                sp.GetRequiredService<IConversationSessionAccessor>(),
                sp.GetRequiredService<ConversationExecutionCoordinator>(),
                Log.ForContext<ClarificationFunctions>()));

        // 工具审批服务（策略大脑 + 审计）。被 FunctionRegistry 这个唯一 chokepoint 调用。
        services.AddSingleton<IAiToolApprovalEvaluator>(sp =>
            new AiToolApprovalEvaluator(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                Log.ForContext<AiToolApprovalEvaluator>()));

        services.AddSingleton<IToolApprovalService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var prompter = sp.GetService<IToolApprovalPrompter>();
            var sessionAccessor = sp.GetService<IConversationSessionAccessor>();
            var aiEvaluator = sp.GetService<IAiToolApprovalEvaluator>();
            var localizationService = sp.GetService<ILocalizationService>();
            return new ToolApprovalService(configService, prompter, Log.ForContext<ToolApprovalService>(), sessionAccessor, aiEvaluator, localizationService,
                sp.GetRequiredService<ConversationExecutionCoordinator>(), sp.GetRequiredService<IPlatformPathService>(),
                sp.GetService<IAgentShellSessionService>());
        });

        // --- MCP 扩展（Model Context Protocol）---
        // Registry 是工具索引；ClientManager 兼任 IMcpToolHost（拉起 stdio 子进程 + 提供只读快照）；
        // DiscoveryFunctions 是暴露给主模型的三枚 meta-tool 的实现。
        services.AddSingleton<Athena.UI.Services.Mcp.McpToolRegistry>();
        services.AddSingleton<Athena.UI.Services.Mcp.McpPromptResourceRegistry>();
        services.AddSingleton<Athena.UI.Services.Mcp.McpClientManager>(sp =>
            new Athena.UI.Services.Mcp.McpClientManager(
                sp.GetRequiredService<Athena.UI.Services.Mcp.McpToolRegistry>(),
                Log.ForContext<Athena.UI.Services.Mcp.McpClientManager>(),
                sp.GetRequiredService<Athena.UI.Services.Mcp.McpPromptResourceRegistry>()));
        services.AddSingleton<Athena.UI.Services.Mcp.IMcpToolHost>(sp =>
            sp.GetRequiredService<Athena.UI.Services.Mcp.McpClientManager>());
        services.AddSingleton<Athena.UI.Services.Mcp.IMcpPromptHost>(sp =>
            sp.GetRequiredService<Athena.UI.Services.Mcp.McpClientManager>());
        services.AddSingleton<Athena.UI.Services.Mcp.IMcpResourceHost>(sp =>
            sp.GetRequiredService<Athena.UI.Services.Mcp.McpClientManager>());
        services.AddSingleton<Athena.UI.Services.Mcp.IMcpServerController>(sp =>
            sp.GetRequiredService<Athena.UI.Services.Mcp.McpClientManager>());
        // 服务器管理工具：经审批弹窗新增/移除 MCP 服务器；保存配置即触发热重启。
        services.AddSingleton<Athena.UI.Services.Mcp.McpManagementFunctions>(sp =>
            new Athena.UI.Services.Mcp.McpManagementFunctions(
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<Athena.UI.Services.Mcp.McpManagementFunctions>()));
        // 生命周期服务：启动时按配置连接、配置变更热重启、退出时释放子进程。
        services.AddSingleton<Athena.UI.Services.Mcp.McpLifecycleService>(sp =>
            new Athena.UI.Services.Mcp.McpLifecycleService(
                sp.GetRequiredService<Athena.UI.Services.Mcp.IMcpServerController>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<Athena.UI.Services.Mcp.McpLifecycleService>()));

        // --- Agent Skills & ClawHub Marketplace ---
        services.AddSingleton<ISkillCatalogService>(sp =>
            new SkillCatalogService(
                sp.GetRequiredService<IPlatformPathService>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<SkillCatalogService>(),
                sp.GetService<IWorkspaceService>()));
        services.AddSingleton<SkillMarketplaceStateStore>(sp =>
            new SkillMarketplaceStateStore(
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<SkillMarketplaceStateStore>()));
        services.AddSingleton<SkillDirectoryInspector>();
        services.AddSingleton<ISkillEnvironmentProbeBackend>(sp =>
            new LocalSkillEnvironmentProbeBackend(
                sp.GetService<ICliService>(),
                sp.GetService<IConfigService>(),
                sp.GetService<Athena.UI.Services.Mcp.IMcpToolHost>()));
        services.AddSingleton<SkillEnvironmentProber>();
        services.AddSingleton<ISkillUsabilityService>(sp =>
            new SkillUsabilityService(
                sp.GetRequiredService<OpenAiModelRuntimeFactory>(),
                sp.GetRequiredService<SkillDirectoryInspector>(),
                sp.GetRequiredService<SkillEnvironmentProber>(),
                sp.GetRequiredService<SkillMarketplaceStateStore>(),
                Log.ForContext<SkillUsabilityService>()));
        services.AddSingleton<IClawHubClient>(_ =>
            new ClawHubClient(Log.ForContext<ClawHubClient>()));
        services.AddSingleton<ISkillMarketplaceService>(sp =>
            new SkillMarketplaceService(
                sp.GetRequiredService<IClawHubClient>(),
                sp.GetRequiredService<ISkillCatalogService>(),
                sp.GetRequiredService<SkillMarketplaceStateStore>(),
                sp.GetRequiredService<SkillDirectoryInspector>(),
                Log.ForContext<SkillMarketplaceService>(),
                sp.GetService<ISkillUsabilityService>()));
        services.AddSingleton<SkillFunctions>(sp =>
            new SkillFunctions(
                sp.GetRequiredService<ISkillCatalogService>(),
                Log.ForContext<SkillFunctions>(),
                sp.GetService<IConversationSessionAccessor>(),
                sp.GetService<ISkillUsabilityService>()));

        // --- Composer 指令与上下文引用服务（/、$、@）---
        services.AddSingleton<Athena.UI.Services.Composer.WorkspaceMentionIndexService>(sp =>
            new Athena.UI.Services.Composer.WorkspaceMentionIndexService(
                Log.ForContext<Athena.UI.Services.Composer.WorkspaceMentionIndexService>(),
                sp.GetService<IWorkspaceWatcherService>()));
        services.AddSingleton<Athena.UI.Services.Composer.IComposerSuggestionService>(sp =>
            new Athena.UI.Services.Composer.ComposerSuggestionService(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<ISkillCatalogService>(),
                sp.GetRequiredService<Athena.UI.Services.Mcp.IMcpPromptHost>(),
                sp.GetRequiredService<Athena.UI.Services.Mcp.IMcpResourceHost>(),
                sp.GetRequiredService<Athena.UI.Services.Composer.WorkspaceMentionIndexService>(),
                sp.GetRequiredService<IKnowledgeBaseService>(),
                sp.GetRequiredService<ILocalizationService>(),
                Log.ForContext<Athena.UI.Services.Composer.ComposerSuggestionService>()));
        services.AddSingleton<Athena.UI.Services.Composer.IComposerTurnResolver>(sp =>
            new Athena.UI.Services.Composer.ComposerTurnResolver(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<ISkillCatalogService>(),
                sp.GetRequiredService<Athena.UI.Services.Mcp.IMcpPromptHost>(),
                sp.GetRequiredService<Athena.UI.Services.Mcp.IMcpResourceHost>(),
                sp.GetRequiredService<Athena.UI.Services.Composer.WorkspaceMentionIndexService>(),
                sp.GetRequiredService<IFileSystemService>(),
                sp.GetRequiredService<IKnowledgeBaseService>(),
                sp.GetRequiredService<ILocalizationService>(),
                Log.ForContext<Athena.UI.Services.Composer.ComposerTurnResolver>()));

        // --- Glaux 核心存储、永续记忆、回收站与跨模式编排栈 ---
        services.AddSingleton<Athena.UI.Services.Glaux.GlauxDatabase>(sp =>
            new Athena.UI.Services.Glaux.GlauxDatabase(
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxDatabase>()));
        services.AddSingleton<IGlauxThreadStore>(sp =>
            new Athena.UI.Services.Glaux.GlauxThreadStore(
                sp.GetRequiredService<Athena.UI.Services.Glaux.GlauxDatabase>()));
        services.AddSingleton<IGlauxAuditLedger>(sp =>
            new Athena.UI.Services.Glaux.GlauxAuditLedger(
                sp.GetRequiredService<Athena.UI.Services.Glaux.GlauxDatabase>()));
        services.AddSingleton<IGlauxRecycleBin>(sp =>
        {
            var bin = new Athena.UI.Services.Glaux.GlauxRecycleBin(
                sp.GetRequiredService<Athena.UI.Services.Glaux.GlauxDatabase>(),
                sp.GetRequiredService<IPlatformPathService>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxRecycleBin>());
            _ = Task.Run(async () =>
            {
                try { await bin.PurgeExpiredAsync(); }
                catch (Exception ex) { Log.Warning(ex, "Startup Glaux recycle-bin expiry purge failed"); }
            });
            return bin;
        });
        services.AddSingleton<IGlauxNoteStore>(sp =>
            new Athena.UI.Services.Glaux.GlauxNoteStore(
                sp.GetRequiredService<Athena.UI.Services.Glaux.GlauxDatabase>()));
        services.AddSingleton<IGlauxMemoryIndexService>(sp =>
            new Athena.UI.Services.Glaux.GlauxMemoryIndexService(
                sp.GetRequiredService<Athena.UI.Services.Glaux.GlauxDatabase>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxMemoryIndexService>(),
                sp.GetService<IEmbeddingService>()));
        services.AddSingleton<IGlauxCompactionCoordinator>(sp =>
            new Athena.UI.Services.Glaux.GlauxCompactionCoordinator(
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxMemoryIndexService>(),
                sp.GetRequiredService<IConfigService>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxCompactionCoordinator>()));
        services.AddSingleton<IGlauxSessionOrchestrator>(sp =>
            new Athena.UI.Services.Glaux.GlauxSessionOrchestrator(
                sp.GetRequiredService<IWorkspaceService>(),
                sp.GetRequiredService<IConversationArchiveStore>(),
                sp.GetRequiredService<IConversationArchiveReader>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                sp.GetRequiredService<IGlauxRecycleBin>(),
                sp.GetRequiredService<IGlauxAuditLedger>(),
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxSessionOrchestrator>(),
                sp.GetService<ICronTaskService>()));
        services.AddSingleton<GlauxMemoryFunctions>(sp =>
            new GlauxMemoryFunctions(
                sp.GetRequiredService<IGlauxMemoryIndexService>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                sp.GetRequiredService<IGlauxRecycleBin>(),
                sp.GetRequiredService<IGlauxAuditLedger>(),
                Log.ForContext<GlauxMemoryFunctions>()));
        services.AddSingleton<GlauxOrchestrationFunctions>(sp =>
            new GlauxOrchestrationFunctions(
                sp.GetRequiredService<IGlauxSessionOrchestrator>(),
                Log.ForContext<GlauxOrchestrationFunctions>()));

        services.AddSingleton<IFunctionRegistry>(sp =>
        {
            var cronTaskFunctions = sp.GetRequiredService<CronTaskFunctions>();
            var knowledgeFunctions = sp.GetRequiredService<KnowledgeBaseFunctions>();
            var configFunctions = sp.GetRequiredService<ConfigurationFunctions>();
            var fileSystemFunctions = sp.GetRequiredService<FileSystemFunctions>();
            var cliFunctions = sp.GetRequiredService<CliFunctions>();
            var webSearchFunctions = sp.GetRequiredService<WebSearchFunctions>();
            var webFetchFunctions = sp.GetRequiredService<WebFetchFunctions>();
            var imageGenerationFunctions = sp.GetRequiredService<ImageGenerationFunctions>();
            var computerUseFunctions = sp.GetRequiredService<ComputerUseFunctions>();
            var subAgentFunctions = sp.GetRequiredService<SubAgentFunctions>();
            var documentParserFunctions = sp.GetRequiredService<DocumentParserFunctions>();
            var spreadsheetFunctions = sp.GetRequiredService<SpreadsheetFunctions>();
            var documentFunctions = sp.GetRequiredService<DocumentFunctions>();
            var presentationFunctions = sp.GetRequiredService<PresentationFunctions>();
            var configService = sp.GetService<IConfigService>();
            var approvalService = sp.GetService<IToolApprovalService>();
            var mcpToolHost = sp.GetService<Athena.UI.Services.Mcp.IMcpToolHost>();
            var mcpManagementFunctions = sp.GetService<Athena.UI.Services.Mcp.McpManagementFunctions>();
            var skillFunctions = sp.GetService<SkillFunctions>();
            var backgroundJobFunctions = sp.GetRequiredService<BackgroundJobFunctions>();
            var conversationHistoryFunctions = sp.GetService<ConversationHistoryFunctions>();
            var taskPlanFunctions = sp.GetRequiredService<TaskPlanFunctions>();
            var glauxAuditLedger = sp.GetRequiredService<IGlauxAuditLedger>();
            var glauxMemoryFunctions = sp.GetRequiredService<GlauxMemoryFunctions>();
            var glauxOrchestrationFunctions = sp.GetRequiredService<GlauxOrchestrationFunctions>();
            var logger = Log.ForContext<FunctionRegistry>();

            return new FunctionRegistry(cronTaskFunctions, knowledgeFunctions, configFunctions, fileSystemFunctions, cliFunctions, webSearchFunctions, webFetchFunctions, imageGenerationFunctions, computerUseFunctions, subAgentFunctions, documentParserFunctions, spreadsheetFunctions, documentFunctions, presentationFunctions, sp.GetRequiredService<PtcFunctions>(), sp.GetRequiredService<ClarificationFunctions>(), configService, logger, approvalService, mcpToolHost, mcpManagementFunctions, skillFunctions, backgroundJobFunctions, conversationHistoryFunctions, taskPlanFunctions, glauxAuditLedger, glauxMemoryFunctions, glauxOrchestrationFunctions);
        });

        // 统一 Agent Loop 编排引擎（主对话、子代理、知识库维护共用；无 UI 类型依赖）。
        services.AddSingleton<Athena.UI.Services.AgentLoop.ModelStreamExecutor>(sp =>
            new Athena.UI.Services.AgentLoop.ModelStreamExecutor(sp.GetService<IProviderErrorClassifier>()));
        services.AddSingleton<Athena.UI.Services.AgentLoop.ContextBudgetOrchestrator>(sp =>
            new Athena.UI.Services.AgentLoop.ContextBudgetOrchestrator(
                sp.GetService<ICompressionPlanner>(),
                sp.GetService<ICompressionCandidateGenerator>(),
                sp.GetService<ICompressionValidator>()));
        services.AddSingleton<Athena.UI.Services.AgentLoop.AgentLoopEngine>(sp =>
            new Athena.UI.Services.AgentLoop.AgentLoopEngine(
                sp.GetRequiredService<Athena.UI.Services.AgentLoop.ContextBudgetOrchestrator>(),
                sp.GetRequiredService<Athena.UI.Services.AgentLoop.ModelStreamExecutor>()));

        // 知识库整理 headless Agent 运行器（惰性解析 IFunctionRegistry 以断开构造环）
        services.AddSingleton<KnowledgeBaseMaintenanceRunner>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var functionRegistry = sp.GetRequiredService<IFunctionRegistry>();
            var pathService = sp.GetRequiredService<IPlatformPathService>();
            var logger = Log.ForContext<KnowledgeBaseMaintenanceRunner>();
            var localizationService = sp.GetService<ILocalizationService>();
            var loopEngine = sp.GetRequiredService<Athena.UI.Services.AgentLoop.AgentLoopEngine>();
            return new KnowledgeBaseMaintenanceRunner(configService, functionRegistry, pathService, logger, localizationService, loopEngine);
        });

        // 知识库定期整理服务（单例，后台计时器）
        services.AddSingleton<IKnowledgeBaseMaintenanceService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var knowledgeBase = sp.GetRequiredService<IKnowledgeBaseService>();
            var embeddingService = sp.GetRequiredService<IEmbeddingService>();
            var pathService = sp.GetRequiredService<IPlatformPathService>();
            var runner = sp.GetRequiredService<KnowledgeBaseMaintenanceRunner>();
            var logger = Log.ForContext<KnowledgeBaseMaintenanceService>();
            return new KnowledgeBaseMaintenanceService(configService, knowledgeBase, embeddingService, pathService, runner, logger);
        });

        // 漫游模式（Peripatos）异步对话反思运行器与后台服务
        services.AddSingleton<ConversationReflectionRunner>(sp =>
            new ConversationReflectionRunner(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IFunctionRegistry>(),
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<ConversationReflectionRunner>(),
                sp.GetService<ILocalizationService>(),
                sp.GetRequiredService<Athena.UI.Services.AgentLoop.AgentLoopEngine>()));
        services.AddSingleton<IConversationReflectionService>(sp =>
            new ConversationReflectionService(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IConversationArchiveReader>(),
                sp.GetRequiredService<IKnowledgeBaseService>(),
                sp.GetRequiredService<IUserProfileService>(),
                sp.GetRequiredService<IPlatformPathService>(),
                sp.GetRequiredService<ConversationReflectionRunner>(),
                Log.ForContext<ConversationReflectionService>()));

        // Prompt 服务（单例）
        services.AddSingleton<IPromptService, PromptService>();

        // 模型列表查询服务（无状态，按需用各字段的 BaseUrl/Key 临时构造客户端）。
        // 它要读 AppConfig.Timeout，所以显式取 IConfigService：这个类有两个构造函数，
        // 交给 DI 按参数个数自行挑选，等于把接线结果藏进容器的选择规则里。
        services.AddSingleton<IModelCatalogService>(sp =>
            new ModelCatalogService(sp.GetRequiredService<IConfigService>()));
        services.AddSingleton<ModelIdentityMatcher>();
        services.AddSingleton<ModelMetadataResolver>();
        services.AddSingleton<IModelMetadataResolver>(sp => sp.GetRequiredService<ModelMetadataResolver>());
        services.AddSingleton<IConfigSurfaceService>(sp =>
            new ConfigSurfaceService(sp.GetService<IModelMetadataCatalog>()));
        services.AddSingleton<ModelContextPolicyResolver>();
        services.AddSingleton<IModelContextPolicyResolver>(sp => sp.GetRequiredService<ModelContextPolicyResolver>());
        services.AddSingleton<IProviderErrorClassifier, ProviderErrorClassifier>();
        services.AddSingleton<IModelMetadataCatalog>(_ =>
            BundledModelMetadataAssetLoader.Load(Log.ForContext<BundledModelMetadataCatalog>()));
        services.AddSingleton<IContextPolicyProvider, ContextPolicyProvider>();
        services.AddSingleton<TokenFingerprintService>();
        services.AddSingleton<IContextRequestPreparer, ContextRequestPreparer>();
        services.AddSingleton<ICompressionPlanner, CompressionPlanner>();
        services.AddSingleton<ICompressionTextGenerator, OpenAiCompressionTextGenerator>();
        services.AddSingleton<ICompressionCandidateGenerator>(sp =>
            new CompressionCandidateGenerator(
                sp.GetRequiredService<ICompressionTextGenerator>(),
                sp.GetRequiredService<IPromptService>(),
                sp.GetRequiredService<IProviderErrorClassifier>(),
                Log.ForContext<CompressionCandidateGenerator>()));
        services.AddSingleton<ICompressionValidator, CompressionValidator>();

        services.AddSingleton<OpenAiModelRuntimeFactory>();
        services.AddSingleton<ModelRoleProbeService>();
        // AI 对话服务（单例，共享配置）
        services.AddSingleton<IChatService>(sp =>
        {
            var configService = sp.GetRequiredService<IConfigService>();
            var promptService = sp.GetRequiredService<IPromptService>();
            var locationService = sp.GetService<ILocalizationService>();
            var attachmentStoreService = sp.GetService<IAttachmentStoreService>();
            var conversationSessionAccessor = sp.GetRequiredService<IConversationSessionAccessor>();
            var workspaceService = sp.GetService<IWorkspaceService>();
            var functionRegistry = sp.GetRequiredService<IFunctionRegistry>();
            var mcpToolHost = sp.GetService<Athena.UI.Services.Mcp.IMcpToolHost>();
            var skillCatalog = sp.GetService<ISkillCatalogService>();
            var metadataCatalog = sp.GetService<IModelMetadataCatalog>();
            var metadataResolver = sp.GetService<IModelMetadataResolver>();
            var contextPolicyResolver = sp.GetService<IModelContextPolicyResolver>();
            var providerErrorClassifier = sp.GetService<IProviderErrorClassifier>();
            var requestPreparer = sp.GetService<IContextRequestPreparer>();
            var compressionPlanner = sp.GetService<ICompressionPlanner>();
            var compressionCandidateGenerator = sp.GetService<ICompressionCandidateGenerator>();
            var compressionValidator = sp.GetService<ICompressionValidator>();
            var contextPolicyProvider = sp.GetService<IContextPolicyProvider>();
            var config = configService.Load();
            var mainProvider = config.AiModels.Providers.FirstOrDefault(provider =>
                provider.Id == config.AiModels.MainConversation.ProviderId);
            Log.Information("AI service initialized, provider configuration: {ProviderId}, model: {Model}, FunctionCalling: {Enabled}",
                mainProvider?.ProviderPreset ?? "(not configured)",
                config.AiModels.MainConversation.Model,
                true);
            var service = new OpenAIChatService(
                config,
                promptService,
                locationService,
                attachmentStoreService,
                conversationSessionAccessor,
                workspaceService,
                configService,
                functionRegistry,
                mcpToolHost,
                skillCatalog,
                metadataCatalog,
                metadataResolver,
                contextPolicyResolver,
                providerErrorClassifier,
                requestPreparer,
                compressionPlanner,
                compressionCandidateGenerator,
                compressionValidator,
                contextPolicyProvider,
                sp.GetRequiredService<Athena.UI.Services.AgentLoop.AgentLoopEngine>(),
                sp.GetRequiredService<IBackgroundJobService>(),
                sp.GetRequiredService<ConversationExecutionCoordinator>(),
                sp.GetService<IUserProfileService>(),
                sp.GetService<IAgentShellSessionService>(),
                sp.GetService<ITaskPlanService>());
            return service;
        });

        services.AddSingleton<IConversationArchiveService>(sp =>
        {
            var store = sp.GetRequiredService<IConversationArchiveStore>();
            var draftStore = sp.GetRequiredService<IConversationDraftStore>();
            var titleGenerator = sp.GetRequiredService<IConversationTitleGenerator>();
            var platformPathService = sp.GetRequiredService<IPlatformPathService>();
            var logger = Log.ForContext<ConversationArchiveService>();
            var imageSessionService = sp.GetService<IImageGenerationSessionService>();
            return new ConversationArchiveService(store, draftStore, titleGenerator, platformPathService, logger, imageSessionService);
        });

        services.AddSingleton<IGlauxAgentService>(sp =>
            new Athena.UI.Services.Glaux.GlauxAgentService(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IFunctionRegistry>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxAuditLedger>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                sp.GetRequiredService<IGlauxCompactionCoordinator>(),
                sp.GetRequiredService<IGlauxMemoryIndexService>(),
                sp.GetRequiredService<Athena.UI.Services.AgentLoop.AgentLoopEngine>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxAgentService>(),
                sp.GetService<IWorkspaceService>(),
                sp.GetService<IUserProfileService>(),
                sp.GetService<ISkillCatalogService>(),
                sp.GetService<Athena.UI.Services.Mcp.IMcpToolHost>(),
                sp.GetService<IAgentShellSessionService>()));

        services.AddSingleton<IGlauxSystemObserver>(sp =>
            new Athena.UI.Services.Glaux.GlauxSystemObserver(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxSessionOrchestrator>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxSystemObserver>(),
                sp.GetService<IWorkspaceWatcherService>(),
                sp.GetService<CronExecutionWorker>()));

        services.AddSingleton<IGlauxProactiveEngine>(sp =>
            new Athena.UI.Services.Glaux.GlauxProactiveEngine(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IGlauxSystemObserver>(),
                sp.GetRequiredService<IGlauxAgentService>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxAuditLedger>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                Log.ForContext<Athena.UI.Services.Glaux.GlauxProactiveEngine>(),
                sp.GetService<ISystemNotificationService>(),
                sp.GetService<IAppForegroundProbe>()));

        services.AddSingleton<IGlauxVoiceService>(sp =>
            new Athena.UI.Services.Audio.GlauxVoiceService(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IPlatformPathService>(),
                Log.ForContext<Athena.UI.Services.Audio.GlauxVoiceService>(),
                sp.GetService<IChatService>(),
                sp.GetService<ISystemAudioService>()));

        services.AddSingleton<Athena.UI.Services.Platform.IGlauxGlobalHotkeyService>(sp =>
        {
            var svc = new Athena.UI.Services.Platform.GlauxGlobalHotkeyService(
                Log.ForContext<Athena.UI.Services.Platform.GlauxGlobalHotkeyService>());
            var g = sp.GetRequiredService<IConfigService>().Load().Glaux;
            if (g.Enabled && g.GlobalHotkeyEnabled && !string.IsNullOrWhiteSpace(g.ShortcutGesture))
            {
                svc.TryRegister(g.ShortcutGesture);
            }
            return svc;
        });

        services.AddSingleton<GlauxModalViewModel>(sp =>
        {
            var vm = new GlauxModalViewModel(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IGlauxThreadStore>(),
                sp.GetRequiredService<IGlauxAuditLedger>(),
                sp.GetRequiredService<IGlauxRecycleBin>(),
                sp.GetRequiredService<IGlauxNoteStore>(),
                sp.GetRequiredService<IGlauxMemoryIndexService>(),
                sp.GetRequiredService<IGlauxSessionOrchestrator>(),
                sp.GetRequiredService<IGlauxAgentService>(),
                Log.ForContext<GlauxModalViewModel>(),
                sp.GetService<ICronTaskReader>(),
                sp.GetService<IWorkspaceService>(),
                sp.GetService<ISkillCatalogService>(),
                sp.GetService<Athena.UI.Services.Mcp.IMcpToolHost>(),
                sp.GetService<IFunctionRegistry>(),
                sp.GetService<IGlauxVoiceService>());

            if (sp.GetService<Athena.UI.Services.Platform.IGlauxGlobalHotkeyService>() is { } hotkey)
            {
                hotkey.HotkeyPressed += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (vm.IsOpen) vm.Close();
                    else _ = vm.OpenAsync();
                });
            }
            return vm;
        });

        // ViewModels
        services.AddSingleton<MainWindowViewModel>(sp =>
        {
            var chatService = sp.GetService<IChatService>();
            var configService = sp.GetService<IConfigService>();
            var cronTaskService = sp.GetService<ICronTaskService>();
            var cronScheduleService = sp.GetService<ICronScheduleService>();
            var cronExecutionWorker = sp.GetService<CronExecutionWorker>();
            var cronSessionLauncher = sp.GetService<ICronSessionLauncher>();
            var conversationNavigator = sp.GetService<IConversationNavigator>();
            var promptService = sp.GetService<IPromptService>();
            var logService = sp.GetService<ILogService>();
            var knowledgeBaseService = sp.GetService<IKnowledgeBaseService>();
            var localizationService = sp.GetService<ILocalizationService>();
            var fileSystemService = sp.GetService<IFileSystemService>();
            var platformPathService = sp.GetRequiredService<IPlatformPathService>();
            var functionRegistry = sp.GetService<IFunctionRegistry>();
            var tokenService = sp.GetService<ITokenService>();
            var attachmentStoreService = sp.GetService<IAttachmentStoreService>();
            var systemAudioService = sp.GetService<ISystemAudioService>();
            var archiveService = sp.GetService<IConversationArchiveService>();
            var imageGenerationSessionService = sp.GetService<IImageGenerationSessionService>();
            var screenCaptureService = sp.GetService<IScreenCaptureService>();
            var subAgentOrchestrator = sp.GetService<ISubAgentOrchestrator>();
            var knowledgeMaintenanceService = sp.GetService<IKnowledgeBaseMaintenanceService>();
            var workspaceService = sp.GetService<IWorkspaceService>();
            var conversationSessionAccessor = sp.GetService<IConversationSessionAccessor>();
            var userInteractionService = sp.GetService<IUserInteractionService>();
            var executionCoordinator = sp.GetRequiredService<ConversationExecutionCoordinator>();
            var chatSessionFactory = sp.GetRequiredService<ChatSessionFactory>();
            var conversationStore = sp.GetRequiredService<IConversationArchiveStore>();
            var workbench = sp.GetRequiredService<WorkspaceWorkbenchViewModel>();
            var approvalQueue = sp.GetRequiredService<ApprovalQueueViewModel>();
            var configurationSession = sp.GetRequiredService<AppConfigurationSession>();
            var terminalPanelViewModel = sp.GetRequiredService<TerminalPanelViewModel>();
            var contextPolicyProvider = sp.GetRequiredService<IContextPolicyProvider>();
            _ = sp.GetRequiredService<AppConfigurationApplier>();
            Func<SkillsConnectorsViewModel> skillsConnectorsFactory =
                () => sp.GetRequiredService<SkillsConnectorsViewModel>();
            Func<AppSettingsViewModel> appSettingsFactory =
                () => sp.GetRequiredService<AppSettingsViewModel>();

            return new MainWindowViewModel(
                chatService,
                configService,
                promptService,
                logService,
                knowledgeBaseService,
                localizationService,
                fileSystemService,
                platformPathService,
                functionRegistry,
                tokenService,
                attachmentStoreService,
                systemAudioService,
                archiveService,
                imageGenerationSessionService,
                screenCaptureService,
                subAgentOrchestrator,
                knowledgeMaintenanceService,
                workspaceService,
                conversationSessionAccessor,
                userInteractionService,
                executionCoordinator,
                chatSessionFactory,
                conversationStore,
                workbench,
                approvalQueue,
                configurationSession,
                skillsConnectorsFactory,
                appSettingsFactory,
                terminalPanelViewModel,
                contextPolicyProvider,
                sp.GetRequiredService<IConversationTitleGenerator>(),
                cronTaskService,
                cronScheduleService,
                cronExecutionWorker,
                cronSessionLauncher,
                conversationNavigator,
                sp.GetService<ISystemNotificationService>(),
                sp.GetService<IAppForegroundProbe>(),
                sp.GetRequiredService<Athena.UI.ViewModels.GameMode.GameModeViewModel>(),
                () => sp.GetRequiredService<ProviderModelsViewModel>(),
                sp.GetRequiredService<ToolApprovalModePickerViewModel>(),
                sp.GetRequiredService<EmbeddedBrowserViewModel>(),
                sp.GetRequiredService<ClarificationQueueViewModel>(),
                sp.GetService<IAutoUpdateCheckService>(),
                sp.GetService<IUpdateService>(),
                openUpdateDialogAsync: null,
                glaux: sp.GetRequiredService<GlauxModalViewModel>(),
                glauxOrchestrator: sp.GetRequiredService<IGlauxSessionOrchestrator>(),
                glauxProactiveEngine: sp.GetRequiredService<IGlauxProactiveEngine>(),
                glauxObserver: sp.GetRequiredService<IGlauxSystemObserver>());
        });

        Log.Debug("Dependency injection services configured");
    }
}
