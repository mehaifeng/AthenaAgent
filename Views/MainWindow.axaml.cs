using Athena.UI.Controls;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Platform;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.Views;

public partial class MainWindow : Window
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "The shown window is owned by the desktop lifetime and disposes itself when closed.")]
    private void OnOpenComputerUse(object? sender, RoutedEventArgs e)
    {
        if (OwnedWindows.OfType<ComputerUseWindow>().FirstOrDefault(window => window.IsVisible) is { } active)
        {
            active.Activate();
            return;
        }

        var services = App.Services!;
        var window = new ComputerUseWindow(services.GetRequiredService<ComputerUseService>(),
            services.GetRequiredService<ILocalizationService>());
        try
        {
            window.Show(this);
        }
        catch
        {
            window.Dispose();
            throw;
        }
    }

    private const double WindowBaseMinWidth = 1180;
    private const double LeftPanelMinWidth = 260;
    private const double RightPanelMinWidth = 360;
    private const double ConversationMinWidth = 540;
    private const double ShellSplitterWidth = 1;
    private const double MacTrafficLightClearance = 78;
    private const double InactiveTitleBarOpacity = 0.65;
    internal const double FullViewSplitterOverscrollThreshold = 200;

    public static readonly DirectProperty<MainWindow, double> TitleBarHeightProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, double>(nameof(TitleBarHeight), o => o.TitleBarHeight);

    public static readonly DirectProperty<MainWindow, Thickness> LeftBrandMacPaddingProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(LeftBrandMacPadding), o => o.LeftBrandMacPadding);

    public static readonly DirectProperty<MainWindow, Thickness> RightCollapsedBrandMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(RightCollapsedBrandMargin), o => o.RightCollapsedBrandMargin);

    public static readonly DirectProperty<MainWindow, Thickness> ModalTitleBarBrandMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(ModalTitleBarBrandMargin), o => o.ModalTitleBarBrandMargin);

    public static readonly DirectProperty<MainWindow, Thickness> RightHeaderReservedMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(RightHeaderReservedMargin), o => o.RightHeaderReservedMargin);

    public static readonly DirectProperty<MainWindow, Thickness> CenterHeaderReservedMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(CenterHeaderReservedMargin), o => o.CenterHeaderReservedMargin);

    public static readonly DirectProperty<MainWindow, WorkspaceWorkbenchSection> ActiveWorkbenchSectionProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, WorkspaceWorkbenchSection>(nameof(ActiveWorkbenchSection), o => o.ActiveWorkbenchSection);

    public static readonly DirectProperty<MainWindow, Thickness> UpdatePromptCardMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(nameof(UpdatePromptCardMargin), o => o.UpdatePromptCardMargin);

    private double _titleBarHeight = AppTitleBar.StandardHeight;
    private Thickness _leftBrandMacPadding;
    private Thickness _rightCollapsedBrandMargin = new(10, 0, 4, 0);
    private Thickness _modalTitleBarBrandMargin = new(12, 0, 120, 0);
    private Thickness _rightHeaderReservedMargin;
    private Thickness _centerHeaderReservedMargin;
    private WorkspaceWorkbenchSection _activeWorkbenchSection = WorkspaceWorkbenchSection.Files;
    private Thickness _updatePromptCardMargin = new(0, 0, 18, 18);
    private bool? _isMacOSLayoutOverride;
    private bool _syncingTitleBarChrome;

    private Border? _windowFrameBorder;
    private Grid? _windowRootGrid;
    private Panel? _backdropLayer;
    private Border? _mainPageHost;
    private readonly BlurEffect _modalBackdropBlur = new() { Radius = ShellMaterial.ModalBackdropBlurRadius };
    private Image? _baseBackgroundImage;
    private Image? _themeTransitionImage;
    private Image? _glassBackdropImage;
    private Grid? _mainShellGrid;
    private ColumnDefinition? _leftShellColumn;
    private ColumnDefinition? _rightShellColumn;
    private ColumnDefinition? _leftSplitterColumn;
    private ColumnDefinition? _rightSplitterColumn;
    private GridSplitter? _rightSideSplitter;
    private Border? _leftPanel;
    private Grid? _rightPanelGrid;
    private Border? _leftTitleBar;
    private Border? _rightTitleBar;
    private Border? _modalTitleBarShield;
    private GlauxCornerEntryView? _glauxCornerEntry;
    private GlauxModalView? _glauxModal;
    private StackPanel? _topRightChromeCluster;
    private StackPanel? _titleBarCaptionButtons;
    private Border? _captionButtonsDivider;
    private PathIcon? _titleBarMaximizeIcon;
    private PathIcon? _titleBarRestoreIcon;
    private Button? _titleBarMinimizeButton;
    private Button? _titleBarMaximizeButton;
    private MainWindowViewModel? _viewModel;
    private readonly List<Border> _shellPanels = new();
    private readonly List<WindowTitleBarDragHelper> _dragHelpers = new();
    private bool _rightSplitterDragActive;
    private bool _rightSplitterTriggeredFullView;

    public double TitleBarHeight
    {
        get => _titleBarHeight;
        private set => SetAndRaise(TitleBarHeightProperty, ref _titleBarHeight, value);
    }

    public Thickness LeftBrandMacPadding
    {
        get => _leftBrandMacPadding;
        private set => SetAndRaise(LeftBrandMacPaddingProperty, ref _leftBrandMacPadding, value);
    }

    public Thickness RightCollapsedBrandMargin
    {
        get => _rightCollapsedBrandMargin;
        private set => SetAndRaise(RightCollapsedBrandMarginProperty, ref _rightCollapsedBrandMargin, value);
    }

    public Thickness ModalTitleBarBrandMargin
    {
        get => _modalTitleBarBrandMargin;
        private set => SetAndRaise(ModalTitleBarBrandMarginProperty, ref _modalTitleBarBrandMargin, value);
    }

    public Thickness RightHeaderReservedMargin
    {
        get => _rightHeaderReservedMargin;
        private set => SetAndRaise(RightHeaderReservedMarginProperty, ref _rightHeaderReservedMargin, value);
    }

    public Thickness CenterHeaderReservedMargin
    {
        get => _centerHeaderReservedMargin;
        private set => SetAndRaise(CenterHeaderReservedMarginProperty, ref _centerHeaderReservedMargin, value);
    }

    public WorkspaceWorkbenchSection ActiveWorkbenchSection
    {
        get => _activeWorkbenchSection;
        private set => SetAndRaise(ActiveWorkbenchSectionProperty, ref _activeWorkbenchSection, value);
    }

    public Thickness UpdatePromptCardMargin
    {
        get => _updatePromptCardMargin;
        private set => SetAndRaise(UpdatePromptCardMarginProperty, ref _updatePromptCardMargin, value);
    }

    internal bool IsMacOSLayout => _isMacOSLayoutOverride ?? OperatingSystem.IsMacOS();

    internal bool? IsMacOSLayoutOverride
    {
        get => _isMacOSLayoutOverride;
        set
        {
            if (_isMacOSLayoutOverride == value) return;
            _isMacOSLayoutOverride = value;
            SyncTitleBarChromeState();
        }
    }

    internal void RefreshTitleBarNativeDragSurfaces()
    {
        foreach (var helper in _dragHelpers)
            helper.RefreshNativeDragSurface();
        this.FindControl<MainConversationView>("MainConversationView")?.RefreshTitleBarNativeDragSurface();
        this.FindControl<Athena.UI.Views.GameMode.PolisView>("PolisView")?.RefreshTitleBarNativeDragSurface();
    }

    public MainWindow()
    {
        InitializeComponent();
        _windowFrameBorder = this.FindControl<Border>("WindowFrameBorder");
        _windowRootGrid = this.FindControl<Grid>("WindowRootGrid");
        _backdropLayer = this.FindControl<Panel>("MainWindowBackdropLayer");
        _mainPageHost = this.FindControl<Border>("MainPageHost");
        _baseBackgroundImage = this.FindControl<Image>("BaseBackgroundImage");
        _themeTransitionImage = this.FindControl<Image>("ThemeTransitionImage");
        _glassBackdropImage = this.FindControl<Image>("GlassBackdropImage");
        _mainShellGrid = this.FindControl<Grid>("MainShellGrid");
        _leftShellColumn = _mainShellGrid?.ColumnDefinitions[0];
        _leftSplitterColumn = _mainShellGrid?.ColumnDefinitions[1];
        _rightSplitterColumn = _mainShellGrid?.ColumnDefinitions[3];
        _rightShellColumn = _mainShellGrid?.ColumnDefinitions[4];
        _leftPanel = this.FindControl<Border>("LeftPanel");
        _rightPanelGrid = this.FindControl<Grid>("RightPanelGrid");
        _leftTitleBar = this.FindControl<Border>("LeftTitleBar");
        _rightTitleBar = this.FindControl<Border>("RightTitleBar");
        _modalTitleBarShield = this.FindControl<Border>("ModalTitleBarShield");
        _glauxCornerEntry = this.FindControl<GlauxCornerEntryView>("GlauxCornerEntry");
        _glauxModal = this.FindControl<GlauxModalView>("GlauxModal");
        _topRightChromeCluster = this.FindControl<StackPanel>("TopRightChromeCluster");
        _titleBarCaptionButtons = this.FindControl<StackPanel>("TitleBarCaptionButtons");
        _captionButtonsDivider = this.FindControl<Border>("CaptionButtonsDivider");
        _titleBarMaximizeIcon = this.FindControl<PathIcon>("TitleBarMaximizeIcon");
        _titleBarRestoreIcon = this.FindControl<PathIcon>("TitleBarRestoreIcon");
        _titleBarMinimizeButton = this.FindControl<Button>("TitleBarMinimizeButton");
        _titleBarMaximizeButton = this.FindControl<Button>("TitleBarMaximizeButton");
        _rightSideSplitter = this.FindControl<GridSplitter>("RightSideSplitter");

        if (_leftTitleBar != null)
            _dragHelpers.Add(WindowTitleBarDragHelper.Attach(_leftTitleBar, this.FindControl<Border>("LeftTitleBarDragArea")));
        if (_rightTitleBar != null)
            _dragHelpers.Add(WindowTitleBarDragHelper.Attach(_rightTitleBar, this.FindControl<Border>("RightTitleBarDragArea")));
        if (_modalTitleBarShield != null)
            _dragHelpers.Add(WindowTitleBarDragHelper.Attach(_modalTitleBarShield, _modalTitleBarShield));

        if (_topRightChromeCluster != null)
            _topRightChromeCluster.SizeChanged += (_, _) => UpdateHeaderReservedMargins();
        if (_rightPanelGrid != null)
            _rightPanelGrid.SizeChanged += (_, _) => UpdatePromptCardPosition();

        if (_rightSideSplitter != null)
        {
            _rightSideSplitter.AddHandler(PointerMovedEvent, OnRightSideSplitterPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            _rightSideSplitter.AddHandler(PointerReleasedEvent, OnRightSideSplitterPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            _rightSideSplitter.AddHandler(PointerCaptureLostEvent, OnRightSideSplitterCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        }

        _shellPanels.AddRange(_mainShellGrid?.Children.OfType<Border>()
            .Where(b => b.Classes.Contains("shell-panel")) ?? Array.Empty<Border>());

        if (Application.Current is INotifyPropertyChanged appNotify)
            appNotify.PropertyChanged += OnApplicationPropertyChanged;
        ActualThemeVariantChanged += (_, _) => ApplyShellPanelMaterial();
        App.ColorSchemeChanged += OnColorSchemeChanged;

        WindowCornerRounding.Attach(this, _windowFrameBorder);
        SyncTitleBarChromeState();
        ApplyShellPanelMaterial();
        DataContextChanged += OnMainDataContextChanged;
        SizeChanged += (_, _) => ApplySavedLayout();
        Activated += (_, _) =>
        {
            _viewModel?.ApprovalQueue?.WithdrawApprovalNotification();
            _viewModel?.ClarificationQueue?.WithdrawClarificationNotification();
            _viewModel?.WithdrawUpdateNotification();
            _viewModel?.WithdrawGlauxNotification();
        };
        Deactivated += (_, _) => _viewModel?.MainConversationViewModel?.DisarmStopEscape();
        AddHandler(KeyDownEvent, OnWindowKeyDownBubble, RoutingStrategies.Bubble, handledEventsToo: false);
        AddHandler(KeyUpEvent, OnWindowKeyUpBubble, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnWindowPointerMovedForGlaux, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => _glauxCornerEntry?.ClearWindowPointer();
    }

    private void SyncTitleBarChromeState()
    {
        if (_syncingTitleBarChrome) return;
        _syncingTitleBarChrome = true;
        try
        {
            var mac = IsMacOSLayout;
            AppTitleBar.ConfigureWindowDecorations(this, mac);

            var macNativeTop = mac && OperatingSystem.IsMacOS()
                ? MacWindowTitleBar.ConfigureUnifiedCompactTitleBar(this)
                : null;
            var height = MacWindowTitleBar.ResolveMainWindowHeight(
                mac,
                WindowState,
                macNativeTop ?? WindowDecorationMargin.Top);
            TitleBarHeight = height;
            if (_windowRootGrid is { RowDefinitions.Count: > 0 })
                _windowRootGrid.RowDefinitions[0].Height = new GridLength(height);

            var isMaximized = WindowState == WindowState.Maximized;
            var isFullScreen = WindowState == WindowState.FullScreen;
            var macLeftPad = mac && !isFullScreen ? MacTrafficLightClearance : 0;
            LeftBrandMacPadding = new Thickness(macLeftPad, 0, 0, 0);
            RightCollapsedBrandMargin = new Thickness(macLeftPad + 10, 0, 4, 0);
            ModalTitleBarBrandMargin = new Thickness(macLeftPad + 12, 0, mac ? 16 : 120, 0);

            if (_titleBarCaptionButtons != null)
                _titleBarCaptionButtons.IsVisible = !mac;
            if (_captionButtonsDivider != null)
                _captionButtonsDivider.IsVisible = !mac && _viewModel?.IsConversationPageActive != false;
            if (_titleBarMaximizeIcon != null)
                _titleBarMaximizeIcon.IsVisible = !isMaximized;
            if (_titleBarRestoreIcon != null)
                _titleBarRestoreIcon.IsVisible = isMaximized;
            if (_titleBarMinimizeButton != null)
                _titleBarMinimizeButton.IsVisible = CanMinimize;
            if (_titleBarMaximizeButton != null)
                _titleBarMaximizeButton.IsVisible = CanMaximize && CanResize;

            var activeOpacity = IsActive ? 1.0 : InactiveTitleBarOpacity;
            if (_topRightChromeCluster != null)
                _topRightChromeCluster.Opacity = activeOpacity;

            UpdateHeaderReservedMargins();
        }
        finally
        {
            _syncingTitleBarChrome = false;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SyncTitleBarChromeState();
    }

    private void UpdateHeaderReservedMargins()
    {
        var clusterWidth = _topRightChromeCluster?.Bounds.Width ?? 0;
        if (clusterWidth <= 0)
        {
            // 首帧布局尚未测量完毕时按实际可见按钮数估算预留宽度，避免首帧重叠。
            var mac = IsMacOSLayout;
            var rightExpandedControls = _viewModel?.IsRightPanelCollapsed == true ? 34 : 64;
            clusterWidth = mac ? rightExpandedControls : rightExpandedControls + 114;
        }
        else
        {
            clusterWidth += 10;
        }

        var rightCollapsed = _viewModel?.IsRightPanelCollapsed == true;
        RightHeaderReservedMargin = new Thickness(0, 0, clusterWidth, 0);
        CenterHeaderReservedMargin = rightCollapsed ? new Thickness(0, 0, clusterWidth, 0) : default;
    }

    private void SyncActiveWorkbenchSection()
    {
        var kind = _viewModel?.RightPane.ActiveTab?.Kind;
        ActiveWorkbenchSection = kind switch
        {
            RightPaneTabKind.Review => WorkspaceWorkbenchSection.Review,
            RightPaneTabKind.FileEditor => WorkspaceWorkbenchSection.Editor,
            _ => WorkspaceWorkbenchSection.Files
        };
    }

    private void UpdatePromptCardPosition()
    {
        const double edgeMargin = 18;
        if (_viewModel?.IsRightPaneNativeOccludingBottomRight == true
            && _rightPanelGrid is { IsVisible: true, Bounds.Width: > 0 } rightGrid)
        {
            UpdatePromptCardMargin = new Thickness(0, 0, rightGrid.Bounds.Width + edgeMargin, edgeMargin);
            return;
        }

        UpdatePromptCardMargin = new Thickness(0, 0, edgeMargin, edgeMargin);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (!CanMinimize) return;
        WindowState = WindowState.Minimized;
        e.Handled = true;
    }

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (WindowTitleBarDragHelper.ToggleMaximizeRestore(this))
            e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
        e.Handled = true;
    }

    private void OnOpenModePortalClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        Point? origin = null;
        if (sender is Control button && Bounds.Width > 1 && Bounds.Height > 1)
        {
            var center = button.TranslatePoint(new Point(button.Bounds.Width * 0.5, button.Bounds.Height * 0.5), this);
            if (center is { } pt)
            {
                origin = new Point(Math.Clamp(pt.X / Bounds.Width, 0.0, 1.0), Math.Clamp(pt.Y / Bounds.Height, 0.0, 1.0));
            }
        }
        _viewModel.OpenModePortalFromShell(origin);
        e.Handled = true;
    }

    private void OnWindowPointerMovedForGlaux(object? sender, PointerEventArgs e)
    {
        if (_glauxCornerEntry == null) return;
        var suppress = _viewModel == null || !_viewModel.ShowGlauxCornerEntry;
        _glauxCornerEntry.UpdateWindowPointer(this, e.GetPosition(this), Bounds.Height, suppress);
    }

    private void OnWindowKeyDownBubble(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.NotifyGlauxUserActivity();

        // Glaux 快捷键：解析 GlauxConfig.ShortcutGesture（默认 Primary+Shift+G）
        var gesture = _viewModel.Config?.Glaux.ShortcutGesture ?? "Primary+Shift+G";
        if (Athena.UI.Services.Platform.GlauxShortcutSpec.TryParse(gesture, out var shortcutSpec)
            && shortcutSpec.MatchesAvalonia(e.Key, e.KeyModifiers, OperatingSystem.IsMacOS())
            && _viewModel.Glaux is { IsGlauxEntryEnabled: true } glauxShortcut)
        {
            if (glauxShortcut.IsOpen)
                glauxShortcut.Close();
            else
                _ = glauxShortcut.OpenAsync();
            e.Handled = true;
            return;
        }

        // Glaux 弹窗开启时按 Esc 直接关闭弹窗
        if (_viewModel.IsGlauxOpen)
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                _viewModel.Glaux?.Close();
                e.Handled = true;
            }
            return;
        }

        if (!_viewModel.IsConversationPageActive) return;

        // 右侧工作区快捷键：Ctrl/Cmd + T 打开「+」功能页，Ctrl/Cmd + W 关闭当前右侧标签
        var primaryMod = OperatingSystem.IsMacOS()
            ? e.KeyModifiers == KeyModifiers.Meta
            : e.KeyModifiers == KeyModifiers.Control;
        if (primaryMod && e.Source is Visual keySource && keySource.FindAncestorOfType<Grid>(includeSelf: true) is { } && IsInsideRightPanel(keySource))
        {
            if (e.Key == Key.T)
            {
                _viewModel.RightPane.OpenLauncherCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.W && !_viewModel.RightPane.ShowLauncherContent && _viewModel.RightPane.ActiveTab is { } activeTab)
            {
                _ = _viewModel.RightPane.CloseTabAsync(activeTab);
                e.Handled = true;
                return;
            }
        }

        var chat = _viewModel.MainConversationViewModel;
        if (_viewModel.IsModePortalVisible)
        {
            if (e.Key == Key.Escape && _viewModel.ModePortal.CanDismiss && !_viewModel.ModePortal.IsTransitioning)
            {
                this.FindControl<ModePortalOverlayView>("ModePortalOverlay")?.RequestAnimatedDismiss();
                e.Handled = true;
            }
            return;
        }
        if (chat is null) return;

        if (e.Key != Key.Escape)
        {
            if (e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
                or Key.ImeProcessed or Key.DeadCharProcessed))
            {
                chat.DisarmStopEscape();
            }
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None || !chat.IsSending) return;
        if (e.Source is Visual sourceVisual)
        {
            if (sourceVisual.FindAncestorOfType<WorkspaceWorkbenchView>(includeSelf: true) is not null
                || sourceVisual.FindAncestorOfType<EmbeddedBrowserView>(includeSelf: true) is not null
                || sourceVisual.FindAncestorOfType<RightPaneLauncherView>(includeSelf: true) is not null
                || sourceVisual.FindAncestorOfType<SideChatView>(includeSelf: true) is not null)
            {
                chat.DisarmStopEscape();
                return;
            }
            if (sourceVisual.FindAncestorOfType<MainConversationView>(includeSelf: true) is null
                && (sourceVisual.FindAncestorOfType<TextBox>(includeSelf: true) is { IsReadOnly: false }
                    || sourceVisual.FindAncestorOfType<TKCode.Arc.CodeEditor>(includeSelf: true) is { IsReadOnly: false }))
            {
                chat.DisarmStopEscape();
                return;
            }
        }

        if (chat.HandleEscapeStopKeyDown())
        {
            e.Handled = true;
        }
    }

    private bool IsInsideRightPanel(Visual visual)
    {
        var rightGrid = this.FindControl<Grid>("RightPanelGrid");
        return rightGrid != null && (ReferenceEquals(visual, rightGrid) || rightGrid.IsVisualAncestorOf(visual));
    }

    private void OnWindowKeyUpBubble(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            _viewModel?.MainConversationViewModel?.HandleEscapeStopKeyUp();
    }

    private void OnMainDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
            _viewModel.ShellLayoutRestoreRequested -= OnShellLayoutRestoreRequested;
            _viewModel.RightPane.PropertyChanged -= OnRightPanePropertyChanged;
        }
        _viewModel = DataContext as MainWindowViewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
            _viewModel.ShellLayoutRestoreRequested += OnShellLayoutRestoreRequested;
            _viewModel.RightPane.PropertyChanged += OnRightPanePropertyChanged;
            SyncActiveWorkbenchSection();
            SyncTitleBarChromeState();
            ApplySavedLayout();
            ApplyShellPanelMaterial();
            UpdateGameRenderVisibility();
            UpdateModalBackdropState();
            UpdatePromptCardPosition();
        }
        else
        {
            UpdateModalBackdropState();
            UpdatePromptCardPosition();
        }
    }

    private void OnRightPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RightPaneViewModel.ActiveTab)
            or nameof(RightPaneViewModel.IsLauncherActive))
        {
            SyncActiveWorkbenchSection();
            UpdatePromptCardPosition();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !change.GetNewValue<bool>())
            CancelOnboardingEntrance();
        if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty)
            UpdateGameRenderVisibility();
        if (change.Property == WindowStateProperty
            || change.Property == WindowDecorationMarginProperty
            || change.Property == CanMinimizeProperty
            || change.Property == CanMaximizeProperty
            || change.Property == CanResizeProperty
            || change.Property == IsActiveProperty)
        {
            SyncTitleBarChromeState();
            if (change.Property == WindowDecorationMarginProperty || change.Property == WindowStateProperty)
                ApplySavedLayout();
        }
    }

    private void UpdateGameRenderVisibility()
        => _viewModel?.GameMode?.SetWindowVisible(
            IsVisible
            && WindowState != WindowState.Minimized
            && _viewModel.IsConversationPageActive
            && !_viewModel.IsModePortalVisible
            && !_viewModel.IsGlauxOpen);

    private void UpdateModalBackdropState()
    {
        var modalOpen = _viewModel is { IsAnyModalOverlayOpen: true };
        if (_backdropLayer != null)
            _backdropLayer.Effect = modalOpen ? _modalBackdropBlur : null;
        if (_captionButtonsDivider != null)
            _captionButtonsDivider.IsVisible = !IsMacOSLayout && !modalOpen && _viewModel?.IsModePortalVisible != true;
        UpdateHeaderReservedMargins();

        if (_viewModel is { IsGlauxOpen: true })
        {
            _glauxCornerEntry?.SetNearImmediate(false);
            _glauxModal?.FocusInputOrDialog();
            return;
        }

        if (!modalOpen || _mainPageHost == null) return;
        var focused = FocusManager?.GetFocusedElement() as Visual;
        if (focused == null || (_mainShellGrid != null && _mainShellGrid.IsVisualAncestorOf(focused)))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel is { IsConversationPageActive: false } && _mainPageHost is { IsEffectivelyVisible: true })
                    _mainPageHost.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private void OnModalBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
        => e.Handled = true;

    private void OnModalBackdropPointerWheelChanged(object? sender, PointerWheelEventArgs e)
        => e.Handled = true;

    private void OnShellLayoutRestoreRequested(object? sender, EventArgs e)
    {
        ApplySavedLayout();
        UpdateHeaderReservedMargins();
        UpdatePromptCardPosition();
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsLeftPanelCollapsed)
            or nameof(MainWindowViewModel.IsRightPanelCollapsed)
            or nameof(MainWindowViewModel.IsRightPanelExpanded)
            or nameof(MainWindowViewModel.ActiveAppMode))
        {
            ApplySavedLayout();
            UpdateHeaderReservedMargins();
            UpdatePromptCardPosition();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.IsRightPaneNativeOccludingBottomRight)
                 or nameof(MainWindowViewModel.ShowUpdatePromptCard))
        {
            UpdatePromptCardPosition();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ShellPanelOpacity)
                 or nameof(MainWindowViewModel.PanelGlassEnabled))
        {
            ApplyShellPanelMaterial();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.IsConversationPageActive)
                 or nameof(MainWindowViewModel.IsModePortalVisible)
                 or nameof(MainWindowViewModel.IsGlauxOpen)
                 or nameof(MainWindowViewModel.IsAnyModalOverlayOpen))
        {
            UpdateGameRenderVisibility();
            UpdateModalBackdropState();
        }
    }

    private void OnApplicationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Application.RequestedThemeVariant))
            ApplyShellPanelMaterial();
    }

    private void OnColorSchemeChanged(string _) => ApplyShellPanelMaterial();

    private ThemeVariant ResolveEffectiveThemeVariant()
    {
        var requested = Application.Current?.RequestedThemeVariant;
        if (requested == ThemeVariant.Light || requested == ThemeVariant.Dark)
            return requested;
        var actual = ActualThemeVariant;
        if (actual == ThemeVariant.Light || actual == ThemeVariant.Dark)
            return actual;
        return ThemeVariant.Light;
    }

    private void ApplyShellPanelMaterial()
    {
        var glass = _viewModel?.PanelGlassEnabled == true;
        var effectiveTheme = ResolveEffectiveThemeVariant();
        var isLight = effectiveTheme == ThemeVariant.Light;
        var opacity = ShellMaterial.ResolveTintOpacity(_viewModel?.ShellPanelOpacity ?? 1.0, glass, isLight);
        var canvasColor = ResolveThemedColor("SemiColorBackground0", isLight ? "#FFFFFF" : "#08080A", effectiveTheme);
        var sidebarColor = ResolveThemedColor("App.SurfaceBackground", isLight ? "#F8F8F8" : "#121214", effectiveTheme);
        var raisedColor = ResolveThemedColor("App.RaisedBackground", isLight ? "#EFEFEF" : "#1C1C1F", effectiveTheme);
        var textColor = ResolveThemedColor("App.TextPrimary", isLight ? "#181818" : "#F2F2F2", effectiveTheme);
        var accentColor = ResolveThemedColor("App.EmphasisForeground", isLight ? "#262626" : "#E0E0E0", effectiveTheme);
        var canvasBrush = new SolidColorBrush(canvasColor, opacity);
        var sidebarBrush = new SolidColorBrush(sidebarColor, opacity);

        foreach (var panel in _shellPanels)
        {
            if (panel == null) continue;
            panel.Background = panel.Classes.Contains("sidebar-panel") ? sidebarBrush : canvasBrush;
        }

        Resources["App.PanelBackgroundBrush"] = canvasBrush;
        Resources["App.PanelVeilBrush"] = new SolidColorBrush(canvasColor, ShellMaterial.VeilTintOpacity);
        Resources["Chat.UserBubbleBg"] = RebuildBrushWithOpacity("Chat.UserBubbleBg", opacity, effectiveTheme);
        Resources["Chat.AssistantBubbleBg"] = RebuildBrushWithOpacity("Chat.AssistantBubbleBg", opacity, effectiveTheme);
        Resources["App.SelectedBackgroundFaded"] = RebuildBrushWithOpacity("App.SelectedBackground", 0.0, effectiveTheme);
        Resources["App.PanelBorderBrush"] = ResolvePanelBorderBrush(glass, effectiveTheme);
        Resources["App.PanelShadow"] = glass ? GlassPanelShadow : default(BoxShadows);

        ApplyGlassBackdrop(glass, isLight);
        _viewModel?.SyncModePortalTheme(
            liveShellIsLight: isLight,
            canvasColorOverride: canvasColor,
            surfaceColorOverride: sidebarColor,
            accentColorOverride: accentColor);
        _glauxCornerEntry?.SyncThemeColors(isLight, sidebarColor, raisedColor, textColor, accentColor);
        _glauxModal?.SyncThemeColors(isLight, sidebarColor, raisedColor, textColor, accentColor);
    }

    private static readonly BoxShadows GlassPanelShadow = BoxShadows.Parse("0 6 22 0 #26000000");

    private IBrush ResolvePanelBorderBrush(bool glass, ThemeVariant variant)
    {
        if (glass)
        {
            var alpha = variant == ThemeVariant.Light
                ? ShellMaterial.GlassBorderAlphaLight
                : ShellMaterial.GlassBorderAlphaDark;
            return new SolidColorBrush(Colors.White, alpha);
        }

        if (this.TryFindResource("SemiGreyLowBrush", variant, out var value) && value is IBrush themed)
            return themed;
        return new SolidColorBrush(Color.Parse("#3A3A3A"));
    }

    private void ApplyGlassBackdrop(bool glass, bool isLight)
    {
        if (_glassBackdropImage == null || _baseBackgroundImage == null) return;

        var backdrop = glass ? LoadGlassBackdropBitmap(isLight) : null;
        if (glass && backdrop == null)
        {
            _glassBackdropImage.Opacity = 0;
            _baseBackgroundImage.Opacity = ShellMaterial.BaseImageOpacity;
            return;
        }

        if (backdrop != null) _glassBackdropImage.Source = backdrop;
        _glassBackdropImage.Opacity = glass ? ShellMaterial.GlassBackdropOpacity : 0d;
        _baseBackgroundImage.Opacity = glass ? ShellMaterial.GlassBaseImageOpacity : ShellMaterial.BaseImageOpacity;
    }

    private static readonly ConcurrentDictionary<string, Bitmap> _glassBackdropCache = new();

    private static Bitmap? LoadGlassBackdropBitmap(bool isLight)
    {
        var key = isLight ? "Light" : "Dark";
        try
        {
            return _glassBackdropCache.GetOrAdd(key, static k =>
            {
                using var stream = AssetLoader.Open(new Uri($"avares://Athena.Assets/Assets/{k}.webp"));
                return Bitmap.DecodeToWidth(stream, ShellMaterial.GlassBackdropDecodeWidth);
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Glass backdrop bitmap decode failed; panels fall back to tint-only glass");
            return null;
        }
    }

    private SolidColorBrush RebuildBrushWithOpacity(string resourceKey, double opacity, ThemeVariant variant)
    {
        if (Application.Current?.TryFindResource(resourceKey, variant, out var value) == true
            && value is ISolidColorBrush solid)
        {
            return new SolidColorBrush(solid.Color, opacity);
        }
        return new SolidColorBrush(variant == ThemeVariant.Light ? Color.Parse("#F4F5F7") : Color.Parse("#2E2E30"), opacity);
    }

    private Color ResolveThemedColor(string resourceKey, string fallbackHex, ThemeVariant variant)
    {
        if (this.TryFindResource(resourceKey, variant, out var value)
            && value is ISolidColorBrush solid)
        {
            return solid.Color;
        }
        return Color.Parse(fallbackHex);
    }

    private void OnOverflowMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.ContextFlyout is FlyoutBase flyout)
        {
            flyout.ShowAt(control);
            e.Handled = true;
        }
    }

    private void ApplySavedLayout()
    {
        var layout = _viewModel?.Config?.MainLayout;
        if (layout == null
            || _leftShellColumn == null || _rightShellColumn == null
            || _leftSplitterColumn == null || _rightSplitterColumn == null) return;

        var leftCollapsed = _viewModel!.IsLeftPanelCollapsed;
        var rightCollapsed = _viewModel.IsRightPanelCollapsed;
        var rightExpanded = _viewModel.IsRightPanelExpanded;
        var hideRightColumn = rightCollapsed || rightExpanded;

        var leftMinWidth = leftCollapsed ? 0 : LeftPanelMinWidth;
        var leftSplitterWidth = leftCollapsed ? 0 : ShellSplitterWidth;
        var rightMinWidth = hideRightColumn ? 0 : RightPanelMinWidth;
        var rightSplitterWidth = hideRightColumn ? 0 : ShellSplitterWidth;

        var contentMinWidth = leftMinWidth + leftSplitterWidth + ConversationMinWidth + rightSplitterWidth + rightMinWidth;
        if (!leftCollapsed && !hideRightColumn)
            contentMinWidth = Math.Max(WindowBaseMinWidth, contentMinWidth);

        var horizontalChromeInset = WindowDecorationMargin.Left + WindowDecorationMargin.Right;
        if (horizontalChromeInset <= 0 && OperatingSystem.IsLinux() && ExtendClientAreaToDecorationsHint)
            horizontalChromeInset = 2;
        MinWidth = contentMinWidth + horizontalChromeInset;

        if (WindowState == WindowState.Normal
            && ClientSize.Width > 0
            && ClientSize.Width + 0.01 < contentMinWidth)
        {
            Width = contentMinWidth;
        }

        var leftWidth = leftCollapsed ? 0 : Math.Max(LeftPanelMinWidth, _viewModel.GetActiveLeftWidth());
        var rightWidth = hideRightColumn ? 0 : Math.Max(RightPanelMinWidth, _viewModel.GetActiveRightWidth());

        ConstrainSideWidths(
            ref leftWidth,
            ref rightWidth,
            leftMinWidth,
            rightMinWidth,
            leftSplitterWidth,
            rightSplitterWidth);

        _leftShellColumn.MinWidth = leftMinWidth;
        _leftShellColumn.Width = new GridLength(leftWidth);
        _leftSplitterColumn.MinWidth = leftSplitterWidth;
        _leftSplitterColumn.Width = new GridLength(leftSplitterWidth);

        _rightSplitterColumn.MinWidth = rightSplitterWidth;
        _rightSplitterColumn.Width = new GridLength(rightSplitterWidth);
        _rightShellColumn.MinWidth = rightMinWidth;
        _rightShellColumn.Width = new GridLength(rightWidth);
    }

    private void ConstrainSideWidths(
        ref double leftWidth,
        ref double rightWidth,
        double leftMinWidth,
        double rightMinWidth,
        double leftSplitterWidth,
        double rightSplitterWidth)
    {
        var shellWidth = _mainShellGrid?.Bounds.Width ?? 0;
        if (shellWidth <= 0) shellWidth = Math.Max(0, ClientSize.Width);
        if (shellWidth <= 0) return;

        var sideBudget = Math.Max(
            leftMinWidth + rightMinWidth,
            shellWidth - ConversationMinWidth - leftSplitterWidth - rightSplitterWidth);
        var requestedWidth = leftWidth + rightWidth;
        if (requestedWidth <= sideBudget) return;

        var availableExtra = Math.Max(0, sideBudget - leftMinWidth - rightMinWidth);
        var leftExtra = Math.Max(0, leftWidth - leftMinWidth);
        var rightExtra = Math.Max(0, rightWidth - rightMinWidth);
        var requestedExtra = leftExtra + rightExtra;
        if (requestedExtra <= 0)
        {
            leftWidth = leftMinWidth;
            rightWidth = rightMinWidth;
            return;
        }

        var scale = availableExtra / requestedExtra;
        leftWidth = leftMinWidth + (leftExtra * scale);
        rightWidth = rightMinWidth + (rightExtra * scale);
    }

    private void OnRightSideSplitterDragStarted(object? sender, VectorEventArgs e)
    {
        _rightSplitterDragActive = true;
        _rightSplitterTriggeredFullView = false;
    }

    private void OnRightSideSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_rightSplitterDragActive || _rightSplitterTriggeredFullView
            || _mainShellGrid == null || _leftShellColumn == null
            || _viewModel is not { IsRightPanelCollapsed: false, IsRightPanelExpanded: false })
            return;
        if (!e.GetCurrentPoint(_mainShellGrid).Properties.IsLeftButtonPressed)
            return;

        var pointerX = e.GetPosition(_mainShellGrid).X;
        var leftOccupied = _viewModel.IsLeftPanelCollapsed ? 0 : _leftShellColumn.ActualWidth + ShellSplitterWidth;
        var minSplitterLeft = leftOccupied + ConversationMinWidth;
        var overscroll = minSplitterLeft - pointerX;

        if (overscroll >= FullViewSplitterOverscrollThreshold)
        {
            _rightSplitterTriggeredFullView = true;
            _rightSplitterDragActive = false;
            e.Pointer.Capture(null);
            _viewModel.EnterRightPanelExpanded();
        }
    }

    private void OnRightSideSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _rightSplitterDragActive = false;
    }

    private void OnRightSideSplitterCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _rightSplitterDragActive = false;
    }

    private void OnSideSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
        => AsyncEventGuard.Run(() => OnSideSplitterDragCompletedAsync(sender, e), nameof(OnSideSplitterDragCompleted));

    private async Task OnSideSplitterDragCompletedAsync(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        var isRightSplitter = ReferenceEquals(sender, _rightSideSplitter);
        var triggeredExpand = isRightSplitter && _rightSplitterTriggeredFullView;
        if (isRightSplitter)
        {
            _rightSplitterDragActive = false;
            _rightSplitterTriggeredFullView = false;
        }

        var layout = _viewModel?.Config?.MainLayout;
        if (layout == null || _viewModel == null || _leftShellColumn == null || _rightShellColumn == null) return;
        if (!_viewModel.IsLeftPanelCollapsed)
            _viewModel.SetActiveLeftWidth(_leftShellColumn.ActualWidth);
        if (!_viewModel.IsRightPanelCollapsed && !_viewModel.IsRightPanelExpanded && !triggeredExpand)
            _viewModel.SetActiveRightWidth(_rightShellColumn.ActualWidth);
        await _viewModel.SaveConfigurationNowAsync();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _viewModel?.PersistActiveConversationUiState(synchronous: true);
        if (Application.Current is App app && !app.IsQuitting)
        {
            e.Cancel = true;
            this.Hide();
        }
        base.OnClosing(e);
    }

    public async Task TransitionThemeAsync(string theme)
    {
        var isTargetDark = !string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        var isCurrentDark = Application.Current?.RequestedThemeVariant == ThemeVariant.Dark;
        if (isTargetDark != isCurrentDark)
            await RunFocusTransitionAsync(isTargetDark);
    }

    private const int FocusTransitionMs = 1200;
    private const int StartupFocusEntranceMs = 700;
    private const double FocusBlurRadius = 26d;
    private const double FocusSettleScale = 1.06;
    private bool _focusTransitionRunning;

    private async Task RunFocusTransitionAsync(bool isTargetDark)
    {
        if (Application.Current == null) return;
        var targetVariant = isTargetDark ? ThemeVariant.Dark : ThemeVariant.Light;

        if (_themeTransitionImage == null || _baseBackgroundImage == null || !IsLoaded || _focusTransitionRunning)
        {
            Application.Current.RequestedThemeVariant = targetVariant;
            return;
        }

        _focusTransitionRunning = true;
        try
        {
            _themeTransitionImage.Effect = null;
            _themeTransitionImage.Source = LoadSplashBitmap(isTargetDark ? "Light" : "Dark");
            _themeTransitionImage.Opacity = 1;
            Application.Current.RequestedThemeVariant = targetVariant;

            var blur = new BlurEffect { Radius = FocusBlurRadius };
            var settle = new ScaleTransform(1.0, 1.0);
            _themeTransitionImage.Opacity = 0;
            _themeTransitionImage.Effect = blur;
            _baseBackgroundImage.RenderTransform = settle;

            var fadeOut = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(FocusTransitionMs),
                Easing = new LinearEasing(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
                    new KeyFrame { Cue = new Cue(0.35), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
                    new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(Visual.OpacityProperty, 0d) } }
                }
            };

            await Task.WhenAll(
                fadeOut.RunAsync(_themeTransitionImage),
                AnimateAsync(blur, BlurEffect.RadiusProperty, 0d, FocusBlurRadius, FocusTransitionMs, new CubicEaseOut()),
                AnimateAsync(settle, ScaleTransform.ScaleXProperty, FocusSettleScale, 1.0, FocusTransitionMs, new CubicEaseOut()),
                AnimateAsync(settle, ScaleTransform.ScaleYProperty, FocusSettleScale, 1.0, FocusTransitionMs, new CubicEaseOut()));
        }
        catch (Exception)
        {
        }
        finally
        {
            _themeTransitionImage.Opacity = 0;
            _themeTransitionImage.Effect = null;
            _themeTransitionImage.Source = null;
            _baseBackgroundImage.RenderTransform = null;
            _focusTransitionRunning = false;
        }
    }

    public async Task PlayStartupFocusEntranceAsync()
    {
        if (_baseBackgroundImage == null || !IsLoaded || _focusTransitionRunning) return;

        _focusTransitionRunning = true;
        try
        {
            var blur = new BlurEffect { Radius = FocusBlurRadius };
            var settle = new ScaleTransform(1.0, 1.0);
            _baseBackgroundImage.Effect = blur;
            _baseBackgroundImage.RenderTransform = settle;

            await Task.WhenAll(
                AnimateAsync(blur, BlurEffect.RadiusProperty, FocusBlurRadius, 0d, StartupFocusEntranceMs, new CubicEaseOut()),
                AnimateAsync(settle, ScaleTransform.ScaleXProperty, FocusSettleScale, 1.0, StartupFocusEntranceMs, new CubicEaseOut()),
                AnimateAsync(settle, ScaleTransform.ScaleYProperty, FocusSettleScale, 1.0, StartupFocusEntranceMs, new CubicEaseOut()));
        }
        catch (Exception)
        {
        }
        finally
        {
            _baseBackgroundImage.Effect = null;
            _baseBackgroundImage.RenderTransform = null;
            _focusTransitionRunning = false;
        }
    }

    private static readonly ConcurrentDictionary<string, Bitmap> _splashBitmapCache = new();
    private const int SplashDecodeWidth = 1600;

    private static Bitmap LoadSplashBitmap(string? theme)
    {
        var key = theme == "Light" ? "Light" : "Dark";
        return _splashBitmapCache.GetOrAdd(key, static k =>
        {
            var assetPath = $"avares://Athena.Assets/Assets/{k}.webp";
            using var stream = AssetLoader.Open(new Uri(assetPath));
            return Bitmap.DecodeToWidth(stream, SplashDecodeWidth);
        });
    }

    private static async Task AnimateAsync(Animatable target, AvaloniaProperty property, object from, object to, int durationMs, Easing? easing = null)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Easing = easing ?? new LinearEasing(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters = { new Setter(property, from) }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters = { new Setter(property, to) }
                }
            }
        };

        await animation.RunAsync(target);
        target.SetValue(property, to);
    }
}
