using Athena.UI.Services;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.ViewModels;
using Athena.UI.ViewModels.GameMode;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Linq;
using System.Threading.Tasks;

using System.Windows.Input;
namespace Athena.UI.Views;

public partial class MainConversationView : UserControl
{
    private void OnSwitchBranchClicked(object? sender, RoutedEventArgs e) => AsyncEventGuard.Run(() => OpenBranchesAsync(GitBranchDialogMode.Switch), nameof(OnSwitchBranchClicked));
    private void OnCreateBranchClicked(object? sender, RoutedEventArgs e) => AsyncEventGuard.Run(() => OpenBranchesAsync(GitBranchDialogMode.Create), nameof(OnCreateBranchClicked));
    private void OnManageBranchesClicked(object? sender, RoutedEventArgs e) => AsyncEventGuard.Run(() => OpenBranchesAsync(GitBranchDialogMode.Manage), nameof(OnManageBranchesClicked));

    private async Task OpenBranchesAsync(GitBranchDialogMode mode)
    {
        try
        {
            if (Workbench?.HasGitRepository != true || TopLevel.GetTopLevel(this) is not Window owner) return;
            var vm = Workbench.CreateBranchManager(mode);
            var window = new GitBranchesWindow(vm);
            try { await window.ShowDialog(owner); }
            catch { vm.Dispose(); throw; }
        }
        catch (Exception ex) { Serilog.Log.Error(ex, "Could not show Git branches"); }
    }
    private void OnExecutionTimelineClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { DataContext: ChatMessage message } || _viewModel is null) return;
#pragma warning disable CA2000 // A shown Window owns its lifetime; Closed calls Dispose. A failed Show disposes it below.
            var window = new ExecutionTimelineWindow(_viewModel.ExecutionTimelines, message.Id, _viewModel.TimelineLocalization);
#pragma warning restore CA2000
            try
            {
                if (TopLevel.GetTopLevel(this) is Window owner) window.Show(owner);
                else window.Show();
            }
            catch { window.Dispose(); throw; }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open the execution timeline window");
        }
    }
    public static readonly StyledProperty<WorkspaceWorkbenchViewModel?> WorkbenchProperty =
        AvaloniaProperty.Register<MainConversationView, WorkspaceWorkbenchViewModel?>(nameof(Workbench));

    public WorkspaceWorkbenchViewModel? Workbench
    {
        get => GetValue(WorkbenchProperty);
        set => SetValue(WorkbenchProperty, value);
    }

    public static readonly StyledProperty<ApprovalQueueViewModel?> ApprovalQueueProperty =
        AvaloniaProperty.Register<MainConversationView, ApprovalQueueViewModel?>(nameof(ApprovalQueue));

    public ApprovalQueueViewModel? ApprovalQueue
    {
        get => GetValue(ApprovalQueueProperty);
        set => SetValue(ApprovalQueueProperty, value);
    }

    public static readonly StyledProperty<ClarificationQueueViewModel?> ClarificationQueueProperty =
        AvaloniaProperty.Register<MainConversationView, ClarificationQueueViewModel?>(nameof(ClarificationQueue));

    public ClarificationQueueViewModel? ClarificationQueue
    {
        get => GetValue(ClarificationQueueProperty);
        set => SetValue(ClarificationQueueProperty, value);
    }

    public static readonly StyledProperty<ToolApprovalModePickerViewModel?> ApprovalModePickerProperty =
        AvaloniaProperty.Register<MainConversationView, ToolApprovalModePickerViewModel?>(nameof(ApprovalModePicker));

    public ToolApprovalModePickerViewModel? ApprovalModePicker
    {
        get => GetValue(ApprovalModePickerProperty);
        set => SetValue(ApprovalModePickerProperty, value);
    }

    /// <summary>
    /// 会话切换幕布的开关，由外壳（MainWindow）驱动。
    ///
    /// 幕布之所以住在这个视图里而不是外壳里，是为了让骨架屏能**精确套用消息列表自己的几何**：
    /// 它就挂在 ScrollViewer 同一个 Grid.Row 上，宽高、12px 外边距、ContentMaxWidth 上限
    /// 全部与真实气泡同源，不需要在外壳里复刻一份「标题栏 40px、输入区多高」的魔法数字。
    /// 走 StyledProperty 而不是向上绑 MainWindowViewModel：与 <see cref="Workbench"/> 同一形状，
    /// 视图层不因此认识外壳的 VM。
    /// </summary>
    public static readonly StyledProperty<bool> IsSwitchingProperty =
        AvaloniaProperty.Register<MainConversationView, bool>(nameof(IsSwitching));

    public bool IsSwitching
    {
        get => GetValue(IsSwitchingProperty);
        set => SetValue(IsSwitchingProperty, value);
    }

    public static readonly StyledProperty<double> TitleBarHeightProperty =
        AvaloniaProperty.Register<MainConversationView, double>(nameof(TitleBarHeight), AppTitleBar.StandardHeight);

    public double TitleBarHeight
    {
        get => GetValue(TitleBarHeightProperty);
        set => SetValue(TitleBarHeightProperty, value);
    }

    public static readonly StyledProperty<string?> ConversationTitleProperty =
        AvaloniaProperty.Register<MainConversationView, string?>(nameof(ConversationTitle), "AthenaAgent");

    public string? ConversationTitle
    {
        get => GetValue(ConversationTitleProperty);
        set => SetValue(ConversationTitleProperty, value);
    }

    public static readonly StyledProperty<bool> IsRenamingConversationProperty =
        AvaloniaProperty.Register<MainConversationView, bool>(nameof(IsRenamingConversation));

    public bool IsRenamingConversation
    {
        get => GetValue(IsRenamingConversationProperty);
        set => SetValue(IsRenamingConversationProperty, value);
    }

    public static readonly StyledProperty<string?> ConversationRenameTextProperty =
        AvaloniaProperty.Register<MainConversationView, string?>(
            nameof(ConversationRenameText),
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public string? ConversationRenameText
    {
        get => GetValue(ConversationRenameTextProperty);
        set => SetValue(ConversationRenameTextProperty, value);
    }

    public static readonly StyledProperty<ICommand?> BeginRenameConversationCommandProperty =
        AvaloniaProperty.Register<MainConversationView, ICommand?>(nameof(BeginRenameConversationCommand));

    public ICommand? BeginRenameConversationCommand
    {
        get => GetValue(BeginRenameConversationCommandProperty);
        set => SetValue(BeginRenameConversationCommandProperty, value);
    }

    public static readonly StyledProperty<ICommand?> CommitRenameConversationCommandProperty =
        AvaloniaProperty.Register<MainConversationView, ICommand?>(nameof(CommitRenameConversationCommand));

    public ICommand? CommitRenameConversationCommand
    {
        get => GetValue(CommitRenameConversationCommandProperty);
        set => SetValue(CommitRenameConversationCommandProperty, value);
    }

    public static readonly StyledProperty<ICommand?> CancelRenameConversationCommandProperty =
        AvaloniaProperty.Register<MainConversationView, ICommand?>(nameof(CancelRenameConversationCommand));

    public ICommand? CancelRenameConversationCommand
    {
        get => GetValue(CancelRenameConversationCommandProperty);
        set => SetValue(CancelRenameConversationCommandProperty, value);
    }

    public static readonly StyledProperty<bool> ShowCollapsedLeftBrandProperty =
        AvaloniaProperty.Register<MainConversationView, bool>(nameof(ShowCollapsedLeftBrand));

    public bool ShowCollapsedLeftBrand
    {
        get => GetValue(ShowCollapsedLeftBrandProperty);
        set => SetValue(ShowCollapsedLeftBrandProperty, value);
    }

    public static readonly StyledProperty<Thickness> LeftBrandMacPaddingProperty =
        AvaloniaProperty.Register<MainConversationView, Thickness>(nameof(LeftBrandMacPadding));

    public Thickness LeftBrandMacPadding
    {
        get => GetValue(LeftBrandMacPaddingProperty);
        set => SetValue(LeftBrandMacPaddingProperty, value);
    }

    public static readonly StyledProperty<ICommand?> ToggleLeftPanelCommandProperty =
        AvaloniaProperty.Register<MainConversationView, ICommand?>(nameof(ToggleLeftPanelCommand));

    public ICommand? ToggleLeftPanelCommand
    {
        get => GetValue(ToggleLeftPanelCommandProperty);
        set => SetValue(ToggleLeftPanelCommandProperty, value);
    }

    public static readonly StyledProperty<string?> LeftPanelToggleTipProperty =
        AvaloniaProperty.Register<MainConversationView, string?>(nameof(LeftPanelToggleTip));

    public string? LeftPanelToggleTip
    {
        get => GetValue(LeftPanelToggleTipProperty);
        set => SetValue(LeftPanelToggleTipProperty, value);
    }

    public static readonly StyledProperty<Thickness> CenterHeaderRightMarginProperty =
        AvaloniaProperty.Register<MainConversationView, Thickness>(nameof(CenterHeaderRightMargin));

    public Thickness CenterHeaderRightMargin
    {
        get => GetValue(CenterHeaderRightMarginProperty);
        set => SetValue(CenterHeaderRightMarginProperty, value);
    }

    private WindowTitleBarDragHelper? _centerTitleBarDragHelper;

    internal void RefreshTitleBarNativeDragSurface() => _centerTitleBarDragHelper?.RefreshNativeDragSurface();

    /// <summary>
    /// 游戏模式（中间区域的另一种呈现），由外壳注入；与 <see cref="Workbench"/> 同一形状。为空时（设计器、单独挂载的
    /// 测试窗口）标题栏不出现切换按钮。
    /// </summary>
    public static readonly StyledProperty<GameModeViewModel?> GameModeProperty =
        AvaloniaProperty.Register<MainConversationView, GameModeViewModel?>(nameof(GameMode));

    public GameModeViewModel? GameMode
    {
        get => GetValue(GameModeProperty);
        set => SetValue(GameModeProperty, value);
    }

    /// <summary>中间区域此刻是不是游戏（外壳绑到 <see cref="GameModeViewModel.IsGameMode"/>）。</summary>
    public static readonly StyledProperty<bool> IsGameModeActiveProperty =
        AvaloniaProperty.Register<MainConversationView, bool>(nameof(IsGameModeActive));

    public bool IsGameModeActive
    {
        get => GetValue(IsGameModeActiveProperty);
        set => SetValue(IsGameModeActiveProperty, value);
    }

    /// <summary>
    /// 幕布此刻是否可见：会话切换中（游戏模式里不需要——气泡树根本不建），或者从游戏切回对话、正在重建气泡树。
    /// </summary>
    public static readonly StyledProperty<bool> IsVeilVisibleProperty =
        AvaloniaProperty.Register<MainConversationView, bool>(nameof(IsVeilVisible));

    public bool IsVeilVisible
    {
        get => GetValue(IsVeilVisibleProperty);
        private set => SetValue(IsVeilVisibleProperty, value);
    }

    /// <summary>游戏模式里、以及切回对话后幕布还没画出来之前：不给气泡树数据源（不建树）。</summary>
    private bool _bubblesWithheld;

    /// <summary>从游戏切回对话、重建气泡树期间：幕布升着，等它画出一帧再付布局的账。</summary>
    private bool _restoringBubbles;
    private DispatcherTimer? _restoreTimer;

    /// <summary>幕布升起之后等多久再重建气泡树：够提交一帧幕布（同一个 dispatcher turn 里重建，幕布一个像素都画不出来）。</summary>
    internal static readonly TimeSpan BubbleRestoreDelay = TimeSpan.FromMilliseconds(60);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsGameModeActiveProperty)
        {
            var active = change.GetNewValue<bool>();
            if (_viewModel is not null) _viewModel.IsGameModeActive = active;
            OnGameModeActiveChanged(active);
            UpdateVeil();
            return;
        }
        if (change.Property == IsRenamingConversationProperty)
        {
            if (change.GetNewValue<bool>())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var renameBox = this.FindControl<TextBox>("ConversationTitleRenameBox");
                    if (renameBox is { IsVisible: true })
                    {
                        renameBox.Focus();
                        renameBox.SelectAll();
                    }
                }, DispatcherPriority.Input);
            }
            return;
        }
        if (change.Property == IsSwitchingProperty)
        {
            UpdateVeil();
            return;
        }
        if (change.Property != IsVeilVisibleProperty) return;
        if (change.GetNewValue<bool>()) StartVeilAnimations();
        else StopVeilAnimations();
    }

    private void UpdateVeil() => IsVeilVisible = (IsSwitching && !IsGameModeActive) || _restoringBubbles;

    /// <summary>暂停隐藏消息列表的数据源与预览，恢复对话时重新定位到末尾。</summary>
    private void OnGameModeActiveChanged(bool active)
    {
        _restoreTimer?.Stop();
        _bubblesWithheld = true;
        if (active)
        {
            _restoringBubbles = false;
            UpdateMessagesSource();
            // 对话模式的细节在游戏里不出现：开着的检查器与猫头鹰村弹层收起来
            if (_viewModel?.IsContextInspectorOpen == true) _viewModel.CloseContextInspectorCommand.Execute(null);
            if (_viewModel?.IsSubAgentPopupOpen == true) _viewModel.IsSubAgentPopupOpen = false;
            return;
        }
        _restoringBubbles = true;
        _restoreTimer ??= new DispatcherTimer(BubbleRestoreDelay, DispatcherPriority.Background, (_, _) => RestoreBubbles());
        _restoreTimer.Start();
    }

    /// <summary>
    /// 气泡树的数据源：对话模式下是当前会话的消息；游戏模式下、以及切回对话后幕布还没画出来之前，没有。
    /// 不用 XAML 绑定，是因为 DataContext 换绑时绑定会重新产出值，盖掉这里给的 null。
    /// </summary>
    private void UpdateMessagesSource()
    {
        var messages = this.FindControl<ItemsControl>("MessagesItemsControl");
        if (messages == null) return;
        foreach (var message in _observedMessages) message.PropertyChanged -= OnMessageVisibilityChanged;
        _observedMessages.Clear();
        if (_bubblesWithheld || _viewModel == null)
        {
            messages.ItemsSource = null;
            _bubbleMessages.Clear();
            return;
        }
        // Protocol-only carriers have zero height and must not distort the scroll extent.
        foreach (var message in _viewModel.Messages) ObserveMessage(message);
        _bubbleMessages.ReplaceAll(_viewModel.Messages.Where(IsBubbleCandidate));
        messages.ItemsSource = _bubbleMessages;
    }

    private void RestoreBubbles()
    {
        _restoreTimer?.Stop();
        if (IsGameModeActive) return;
        _bubblesWithheld = false;
        UpdateMessagesSource();
        // ContextIdle 低于布局与滚到底：落幕排在新内容排好之后
        Dispatcher.UIThread.Post(() =>
        {
            ScrollToBottomIfHasMessages();
            _restoringBubbles = false;
            UpdateVeil();
        }, DispatcherPriority.ContextIdle);
    }

    /// <summary>幕布出现时在合成器上启动动效，隐藏时停止。</summary>
    private void StartVeilAnimations()
    {
        // 幕布刚被设为可见，这一帧还没布局，合成视觉可能尚未建立；退一拍再试一次。
        // Render(7) 高于我们自己的一切后续调度，且换绑要等 RowSelectionSettle（380ms），时间绰绰有余。
        if (!TryStartVeilAnimations())
            Dispatcher.UIThread.Post(() => { if (IsVeilVisible) TryStartVeilAnimations(); }, DispatcherPriority.Loaded);
    }

    internal bool TryStartVeilAnimations()
    {
        var logo = this.FindControl<Image>("ConversationSwitchVeilLogo");
        if (logo == null || ElementComposition.GetElementVisual(logo) is not { } logoVisual) return false;
        var compositor = logoVisual.Compositor;

        // 呼吸：缩放中心必须显式给到控件中点，否则围绕左上角缩放，读起来是"在抖"而不是"在呼吸"。
        logoVisual.CenterPoint = new Vector3((float)logo.Width / 2f, (float)logo.Height / 2f, 0f);
        var breath = compositor.CreateVector3KeyFrameAnimation();
        breath.InsertKeyFrame(0f, new Vector3(1f, 1f, 1f));
        breath.InsertKeyFrame(0.5f, new Vector3(VeilLogoBreathScale, VeilLogoBreathScale, 1f));
        breath.InsertKeyFrame(1f, new Vector3(1f, 1f, 1f));
        breath.Duration = VeilLogoBreathDuration;
        breath.IterationBehavior = AnimationIterationBehavior.Forever;
        logoVisual.StartAnimation("Scale", breath);

        for (var index = 0; index < VeilDotCount; index++)
        {
            var dot = this.FindControl<Border>("ConversationSwitchVeilDot" + index.ToString(CultureInfo.InvariantCulture));
            if (dot == null) continue;
            var dotVisual = ElementComposition.GetElementVisual(dot);
            if (dotVisual == null) continue;
            // 首帧是**最亮**的一端，不是最暗的。动画万一没跑起来（拿不到合成视觉、某个平台
            // 把合成器放在 UI 线程上），停在首帧的点就是"完全可见"而不是"几乎看不见"——
            // 与工作区窗格进场那条同一个道理：静态回退必须是可见态，坏掉只该丢动效、不该丢元素。
            var pulse = compositor.CreateScalarKeyFrameAnimation();
            pulse.InsertKeyFrame(0f, 1f);
            pulse.InsertKeyFrame(0.5f, VeilDotMinOpacity);
            pulse.InsertKeyFrame(1f, 1f);
            pulse.Duration = VeilDotPulseDuration;
            // 三点错开三分之一个周期，读起来是"一道光在走"，同相位就成了整排一起闪。
            pulse.DelayTime = VeilDotPulseDuration / VeilDotCount * index;
            // 延迟期间必须先把首帧（最亮）写进去。默认行为是延迟结束才写初值，在那之前
            // 合成属性停在 0——实测截帧里后两个点整个不见，只剩第一个亮着。
            pulse.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            pulse.IterationBehavior = AnimationIterationBehavior.Forever;
            dotVisual.StartAnimation("Opacity", pulse);
        }
        return true;
    }

    private void StopVeilAnimations()
    {
        var logo = this.FindControl<Image>("ConversationSwitchVeilLogo");
        if (logo != null && ElementComposition.GetElementVisual(logo) is { } logoVisual)
        {
            logoVisual.StopAnimation("Scale");
            logoVisual.Scale = new Vector3(1f, 1f, 1f);
        }
        for (var index = 0; index < VeilDotCount; index++)
        {
            var dot = this.FindControl<Border>("ConversationSwitchVeilDot" + index.ToString(CultureInfo.InvariantCulture));
            if (dot != null && ElementComposition.GetElementVisual(dot) is { } dotVisual)
            {
                dotVisual.StopAnimation("Opacity");
                dotVisual.Opacity = 1f;
            }
        }
    }

    internal const int VeilDotCount = 3;
    internal const float VeilLogoBreathScale = 1.07f;
    internal const float VeilDotMinOpacity = 0.2f;
    internal static readonly TimeSpan VeilLogoBreathDuration = TimeSpan.FromMilliseconds(2200);
    internal static readonly TimeSpan VeilDotPulseDuration = TimeSpan.FromMilliseconds(1050);

    private ScrollViewer? _chatScrollViewer;
    private TextBox? _messageInputTextBox;
    private MainConversationViewModel? _viewModel;
    private readonly BulkObservableCollection<ChatMessage> _bubbleMessages = new();
    private readonly HashSet<ChatMessage> _observedMessages = new();
    private readonly Dictionary<Control, IDisposable> _visiblePreviews = new();
    private OwlVillageView? _owlVillage;
    private bool _scrollToBottomQueued;
    private bool _isUserScrolling;
    private double _lastScrollOffset;
    private bool _isImeComposing;
    private bool _suppressComposerRequery;

    // ===== 子代理派生动效 =====
    private INotifyCollectionChanged? _subAgentsCollection;
    // 在途猫头鹰数：既作编队序号（错开每只的轨迹），也用于最后一只落地时才触发按钮脉冲。
    private int _activeOwlFlights;
    private static readonly Random _flightRng = new();


    public MainConversationView()
    {
        InitializeComponent();
        if (this.FindControl<Border>("CenterTitleBar") is { } centerTitleBar)
        {
            _centerTitleBarDragHelper = WindowTitleBarDragHelper.Attach(
                centerTitleBar,
                this.FindControl<Border>("CenterTitleBarDragArea"));
        }
        var messages = this.FindControl<ItemsControl>("MessagesItemsControl")!;
        messages.ContainerPrepared += (_, e) => AcquirePreviews(e.Container, messages.ItemsView[e.Index]);
        messages.ContainerClearing += (_, e) =>
        {
            if (_visiblePreviews.Remove(e.Container, out var previews)) previews.Dispose();
        };
        AddHandler(KeyDownEvent, OnContextInspectorKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnConversationKeyUpTunnel, RoutingStrategies.Tunnel);
        AddHandler(LiveMarkdown.Avalonia.MarkdownTextBlock.LinkPointerOverChangedEvent, OnMarkdownLinkHoverChanged);
        AddHandler(PointerMovedEvent, TrackLinkPointer, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnViewPointerPressedTunnel, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    private void OnViewPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        CloseLinkPreview();
        if (_viewModel?.ComposerCommands.IsPopupOpen != true) return;
        var sourceVisual = e.Source as Visual;
        var overlay = this.FindControl<Control>("ComposerCommandOverlay");
        var composerHost = this.FindControl<Control>("ComposerHost");
        var insideOverlay = overlay is not null && sourceVisual is not null && IsVisualDescendantOrSelf(sourceVisual, overlay);
        var insideComposer = composerHost is not null && sourceVisual is not null && IsVisualDescendantOrSelf(sourceVisual, composerHost);
        if (!insideOverlay && !insideComposer)
        {
            _viewModel.ComposerCommands.DismissPopup();
        }
    }

    private static bool IsVisualDescendantOrSelf(Visual visual, Visual ancestor)
    {
        for (Visual? current = visual; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private void AcquirePreviews(Control container, object? item)
    {
        if (this.IsAttachedToVisualTree() && !_visiblePreviews.ContainsKey(container) && item is ChatMessage message
            && _viewModel?.LoadVisiblePreviews(message) is { } previews)
            _visiblePreviews.Add(container, previews);
    }

    private void OnConversationKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _viewModel?.HandleEscapeStopKeyUp();
        }
    }

    private void OnContextInspectorKeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleMessageInputKeyDownTunnel(e)) return;
        if (_viewModel is null) return;
        if (e.Key != Key.Escape)
        {
            if (!IsModifierOnlyKey(e.Key))
            {
                _viewModel.DisarmStopEscape();
            }
            return;
        }
        if (IsRenamingConversation)
        {
            _viewModel.DisarmStopEscape();
            CancelRenameConversationCommand?.Execute(null);
            e.Handled = true;
            return;
        }
        if (_viewModel.ComposerCommands.IsPopupOpen)
        {
            _viewModel.DisarmStopEscape();
            _viewModel.ComposerCommands.DismissPopup();
            e.Handled = true;
            return;
        }
        if (_viewModel.ComposerCommands.IsPromptFormOpen)
        {
            _viewModel.DisarmStopEscape();
            _viewModel.ComposerCommands.CancelPromptFormCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (_viewModel.IsContextInspectorOpen)
        {
            _viewModel.DisarmStopEscape();
            _viewModel.CloseContextInspectorCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None && !_isImeComposing && _viewModel.IsSending)
        {
            if (_viewModel.HandleEscapeStopKeyDown())
            {
                e.Handled = true;
            }
        }
    }

    private void OnConversationTitleRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRenameConversationCommand?.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelRenameConversationCommand?.Execute(null);
            e.Handled = true;
        }
    }

    private void OnConversationTitleRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (IsRenamingConversation)
            CommitRenameConversationCommand?.Execute(null);
    }

    private static bool IsModifierOnlyKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.ImeProcessed or Key.DeadCharProcessed;

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        CloseLinkPreview();
        if (_viewModel != null)
        {
            _viewModel.DisarmStopEscape();
            _viewModel.Messages.CollectionChanged -= OnMessagesCollectionChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.InputFocusRequested -= OnInputFocusRequested;
            _viewModel.InputEditRequested -= OnInputEditRequested;
            _viewModel.CompressionBoundaryChanging -= OnCompressionBoundaryChanging;
            _viewModel.CompressionBoundaryChanged -= OnCompressionBoundaryChanged;
        }
        if (_subAgentsCollection != null)
        {
            _subAgentsCollection.CollectionChanged -= OnActiveSubAgentsChanged;
            _subAgentsCollection = null;
        }

        if (DataContext is MainConversationViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel.IsGameModeActive = IsGameModeActive;
            viewModel.Messages.CollectionChanged += OnMessagesCollectionChanged;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            viewModel.InputFocusRequested += OnInputFocusRequested;
            viewModel.InputEditRequested += OnInputEditRequested;
            viewModel.CompressionBoundaryChanging += OnCompressionBoundaryChanging;
            viewModel.CompressionBoundaryChanged += OnCompressionBoundaryChanged;

            _subAgentsCollection = viewModel.Orchestrator?.ActiveAgents;
            if (_subAgentsCollection != null)
            {
                _subAgentsCollection.CollectionChanged += OnActiveSubAgentsChanged;
            }

            UpdateMessagesSource();
            EnsureContextInspector();
            UpdateOwlVillage();
            // 换会话就回到底部。换 DataContext 时 ItemsSource 是整体替换，不产生 Add 事件，
            // OnAttachedToVisualTree 也早就跑过了——两条既有的滚动触发路径一条都不会命中，
            // ScrollViewer 只会把旧 offset 夹到新内容的范围内。结果是切到更长的会话时
            // 停在中间某处，而这恰好被切换幕布盖着，看不出是怎么来的。
            ScrollToBottomIfHasMessages();
        }
        else
        {
            _viewModel = null;
            UpdateMessagesSource();
            UpdateOwlVillage();
        }
    }

    private void OnInputFocusRequested(object? sender, System.EventArgs e)
    {
        // 游戏模式下输入框收起了：预填的字由城里的对话栏展开接住（GameModeViewModel.OnChatInputFocusRequested）
        if (_messageInputTextBox == null || IsGameModeActive) return;
        _messageInputTextBox.Focus();
        _messageInputTextBox.CaretIndex = _messageInputTextBox.Text?.Length ?? 0;
    }

    private void OnInputEditRequested(object? sender, ComposerTextEditRequestedEventArgs e)
    {
        if (_messageInputTextBox == null || IsGameModeActive) return;
        _suppressComposerRequery = true;
        try
        {
            _messageInputTextBox.Focus();
            var len = _messageInputTextBox.Text?.Length ?? 0;
            _messageInputTextBox.CaretIndex = Math.Clamp(e.CaretIndex, 0, len);
        }
        finally
        {
            _suppressComposerRequery = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainConversationViewModel.IsContextInspectorOpen))
            EnsureContextInspector();
        if (e.PropertyName == nameof(MainConversationViewModel.IsSubAgentPopupOpen))
            UpdateOwlVillage();
        if (e.PropertyName == nameof(MainConversationViewModel.IsSending))
        {
            if (_viewModel?.IsSending == true) _isUserScrolling = false;
        }
    }

    private bool _suppressRawContextBringIntoView;
    private Control? _boundaryScrollAnchor;
    private double _boundaryScrollAnchorBeforeY;

    private void EnsureContextInspector()
    {
        if (_viewModel?.IsContextInspectorOpen != true) return;
        var drawer = this.FindControl<Border>("ContextInspectorDrawer");
        if (drawer is { Child: null } && drawer.Resources["ContextInspectorBody"] is IDataTemplate body)
        {
            var content = body.Build(_viewModel);
            if (content != null)
            {
                content.AddHandler(Control.RequestBringIntoViewEvent, OnRawContextRequestBringIntoView, RoutingStrategies.Bubble);
            }
            drawer.Child = content;
        }
    }

    private void OnRawContextRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        if (_suppressRawContextBringIntoView)
        {
            e.Handled = true;
        }
    }

    private void OnRawContextEntryToggled(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle) return;
        var scrollViewer = toggle.FindAncestorOfType<ScrollViewer>();
        if (scrollViewer == null) return;

        var beforeTop = toggle.TranslatePoint(default, scrollViewer)?.Y;
        var beforeOffsetY = scrollViewer.Offset.Y;
        var isExpanding = toggle.IsChecked == true;
        _suppressRawContextBringIntoView = true;

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (beforeTop is double expectedY
                    && toggle.TranslatePoint(default, scrollViewer) is Point afterPoint)
                {
                    var drift = afterPoint.Y - expectedY;
                    if (Math.Abs(drift) > 0.5)
                    {
                        var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                        var correctedY = Math.Clamp(scrollViewer.Offset.Y + drift, 0, maxY);
                        scrollViewer.Offset = new Avalonia.Vector(scrollViewer.Offset.X, correctedY);
                    }
                    else if (isExpanding)
                    {
                        // 若被展开条目靠近视口最底边，温和下滚少量像素让展开正文首段立刻露出来，同时确保标题行留在视口内。
                        var headerBottom = afterPoint.Y + toggle.Bounds.Height;
                        var spaceBelow = scrollViewer.Viewport.Height - headerBottom;
                        const double minPreviewBelow = 64;
                        if (spaceBelow < minPreviewBelow && afterPoint.Y > 12)
                        {
                            var maxSafeNudge = Math.Max(0, afterPoint.Y - 12);
                            var nudge = Math.Min(minPreviewBelow - spaceBelow, maxSafeNudge);
                            if (nudge > 1)
                            {
                                var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                                scrollViewer.Offset = new Avalonia.Vector(
                                    scrollViewer.Offset.X,
                                    Math.Clamp(scrollViewer.Offset.Y + nudge, 0, maxY));
                            }
                        }
                    }
                }
                else if (isExpanding && scrollViewer.Offset.Y < beforeOffsetY - 1)
                {
                    var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    scrollViewer.Offset = new Avalonia.Vector(scrollViewer.Offset.X, Math.Clamp(beforeOffsetY, 0, maxY));
                }
            }
            finally
            {
                _suppressRawContextBringIntoView = false;
            }
        }, DispatcherPriority.Render);
    }

    private void OnCompressionBoundaryChanging(object? sender, EventArgs e)
    {
        _boundaryScrollAnchor = null;
        var itemsControl = this.FindControl<ItemsControl>("MessagesItemsControl");
        if (!_isUserScrolling || _chatScrollViewer == null || itemsControl == null) return;

        foreach (var child in itemsControl.GetVisualDescendants())
        {
            if (child is Grid grid && grid.Classes.Contains("message-row") && grid.IsVisible)
            {
                var pt = grid.TranslatePoint(default, _chatScrollViewer);
                if (pt is Point p && p.Y + grid.Bounds.Height > 4)
                {
                    _boundaryScrollAnchor = grid;
                    _boundaryScrollAnchorBeforeY = p.Y;
                    break;
                }
            }
        }
    }

    private void OnCompressionBoundaryChanged(object? sender, EventArgs e)
    {
        var anchor = _boundaryScrollAnchor;
        var beforeY = _boundaryScrollAnchorBeforeY;
        _boundaryScrollAnchor = null;
        if (anchor == null || !_isUserScrolling || _chatScrollViewer == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isUserScrolling || _chatScrollViewer == null || !anchor.IsAttachedToVisualTree()) return;
            var afterPoint = anchor.TranslatePoint(default, _chatScrollViewer);
            if (afterPoint is not Point p) return;
            var drift = p.Y - beforeY;
            if (Math.Abs(drift) > 0.5)
            {
                var maxY = Math.Max(0, _chatScrollViewer.Extent.Height - _chatScrollViewer.Viewport.Height);
                _chatScrollViewer.Offset = new Avalonia.Vector(
                    _chatScrollViewer.Offset.X,
                    Math.Clamp(_chatScrollViewer.Offset.Y + drift, 0, maxY));
                _lastScrollOffset = _chatScrollViewer.Offset.Y;
            }
        }, DispatcherPriority.Render);
    }

    private void UpdateOwlVillage()
    {
        if (this.FindControl<Border>("OwlVillageHost") is { } host)
            host.Child = _viewModel?.IsSubAgentPopupOpen == true ? _owlVillage ??= new OwlVillageView() : null;
    }

    private void ObserveMessage(ChatMessage message)
    {
        if (_observedMessages.Add(message)) message.PropertyChanged += OnMessageVisibilityChanged;
    }

    private void OnMessageVisibilityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatMessage.IsHidden) or nameof(ChatMessage.Role) && _viewModel != null)
            _bubbleMessages.ReplaceAll(_viewModel.Messages.Where(IsBubbleCandidate));
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel == null || _bubblesWithheld) return;
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
        {
            foreach (ChatMessage message in e.NewItems)
            {
                ObserveMessage(message);
                if (!IsBubbleCandidate(message)) continue;
                if (e.NewStartingIndex + e.NewItems.Count == _viewModel.Messages.Count)
                    _bubbleMessages.Add(message);
                else
                {
                    UpdateMessagesSource();
                    break;
                }
            }
            if (!_isUserScrolling) ScrollToBottom();
        }
        else
            UpdateMessagesSource();
    }

    private static bool IsBubbleCandidate(ChatMessage message) => message.IsVisibleToUser && !message.IsHidden;

    public void ScrollToBottomIfHasMessages()
    {
        if (_viewModel?.Messages.Count > 0)
        {
            _isUserScrolling = false;
            ScrollToBottom();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var messages = this.FindControl<ItemsControl>("MessagesItemsControl")!;
        foreach (var container in messages.GetRealizedContainers())
            AcquirePreviews(container, messages.ItemFromContainer(container));
        _chatScrollViewer = this.FindControl<ScrollViewer>("ChatScrollViewer");
        if (_chatScrollViewer != null)
        {
            _chatScrollViewer.ScrollChanged += OnScrollChanged;
            _chatScrollViewer.PointerPressed += OnPointerPressed;
            _chatScrollViewer.PointerReleased += OnPointerReleased;
            _chatScrollViewer.AddHandler(PointerWheelChangedEvent, OnPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        _messageInputTextBox = this.FindControl<TextBox>("MessageInputTextBox");
        if (_messageInputTextBox != null)
        {
            _messageInputTextBox.PastingFromClipboard += OnMessageInputPastingFromClipboard;
            _messageInputTextBox.AddHandler(TextInputEvent, OnMessageInputTextInput, RoutingStrategies.Tunnel);
            _messageInputTextBox.TextChanged += OnMessageInputTextChanged;
            _messageInputTextBox.PropertyChanged += OnMessageInputPropertyChanged;
        }

        ScrollToBottomIfHasMessages();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseLinkPreview();
        foreach (var previews in _visiblePreviews.Values) previews.Dispose();
        _visiblePreviews.Clear();
        if (_chatScrollViewer != null)
        {
            _chatScrollViewer.ScrollChanged -= OnScrollChanged;
            _chatScrollViewer.PointerPressed -= OnPointerPressed;
            _chatScrollViewer.PointerReleased -= OnPointerReleased;
            _chatScrollViewer.RemoveHandler(PointerWheelChangedEvent, OnPointerWheelChanged);
        }
        _chatScrollViewer = null;
        if (_messageInputTextBox != null)
        {
            _messageInputTextBox.PastingFromClipboard -= OnMessageInputPastingFromClipboard;
            _messageInputTextBox.RemoveHandler(TextInputEvent, OnMessageInputTextInput);
            _messageInputTextBox.TextChanged -= OnMessageInputTextChanged;
            _messageInputTextBox.PropertyChanged -= OnMessageInputPropertyChanged;
        }
        _messageInputTextBox = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMessageInputTextInput(object? sender, TextInputEventArgs e)
    {
        // 真实字符提交落地，清除 IME 组合中标记。
        _isImeComposing = false;
    }

    private bool HandleMessageInputKeyDownTunnel(KeyEventArgs e)
    {
        if (_viewModel is null || _messageInputTextBox is null) return false;
        if (!_messageInputTextBox.IsFocused
            && (e.Source is not Visual sourceVisual || !IsVisualDescendantOrSelf(sourceVisual, _messageInputTextBox)))
        {
            return false;
        }

        // 跳过 IME 拼音/日文组合输入态：防止选词回车误吞或误触发命令补全。
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            _isImeComposing = true;
            return false;
        }
        _isImeComposing = false;

        var commands = _viewModel.ComposerCommands;
        if (commands.IsPopupOpen)
        {
            if (e.Key == Key.Up)
            {
                commands.MoveSelection(-1);
                e.Handled = true;
                return true;
            }
            if (e.Key == Key.Down)
            {
                commands.MoveSelection(1);
                e.Handled = true;
                return true;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None))
                && commands.Suggestions.Count > 0)
            {
                e.Handled = true;
                AsyncEventGuard.Run(commands.AcceptSelectedSuggestionAsync, nameof(HandleMessageInputKeyDownTunnel));
                return true;
            }
            if (e.Key == Key.Escape)
            {
                _viewModel.DisarmStopEscape();
                commands.DismissPopup();
                e.Handled = true;
                return true;
            }
        }

        if (e.Key != Key.Escape && !IsModifierOnlyKey(e.Key))
        {
            _viewModel.DisarmStopEscape();
        }

        // 浮层未打开时：
        // - 空闲态纯 Enter 触发发送；
        // - 回复进行中纯 Enter 默认加入待发队列（若为 AllowWhileSending 本地命令则立即执行）；
        // - 回复进行中 Ctrl+Enter（macOS 同时支持 Cmd+Enter）触发立即引导（Steer）。
        // Shift+Enter 继续交给 AcceptsReturn="True" 换行。
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            if (_viewModel.IsSending)
            {
                if (_viewModel.QueueCurrentInputCommand.CanExecute(null))
                {
                    _viewModel.QueueCurrentInputCommand.Execute(null);
                }
            }
            else if (_viewModel.SendMessageCommand.CanExecute(null))
            {
                _viewModel.SendMessageCommand.Execute(null);
            }
            return true;
        }

        var isSteerChord = e.Key == Key.Enter && (e.KeyModifiers == KeyModifiers.Control
            || (OperatingSystem.IsMacOS() && e.KeyModifiers == KeyModifiers.Meta));
        if (isSteerChord && _viewModel.IsSending)
        {
            e.Handled = true;
            if (_viewModel.SteerCurrentInputCommand.CanExecute(null))
            {
                _viewModel.SteerCurrentInputCommand.Execute(null);
            }
            return true;
        }

        // 输入框完全为空且光标在最开头时按 ↑，快捷撤回最后一条待发消息进行编辑。
        if (e.Key == Key.Up
            && e.KeyModifiers == KeyModifiers.None
            && string.IsNullOrEmpty(_messageInputTextBox.Text)
            && !commands.HasAnyChips
            && _viewModel.PendingAttachments.Count == 0
            && _messageInputTextBox.CaretIndex == 0
            && _viewModel.PromptQueue.HasItems
            && _viewModel.TryRecallQueuedPromptToComposer(null))
        {
            e.Handled = true;
            return true;
        }

        // 光标在最开头且无选区时按退格，快捷移除最后一枚已挂芯片。
        if (e.Key == Key.Back
            && e.KeyModifiers == KeyModifiers.None
            && _messageInputTextBox.CaretIndex == 0
            && _messageInputTextBox.SelectionStart == _messageInputTextBox.SelectionEnd
            && commands.TryRemoveLastChipOnBackspace())
        {
            e.Handled = true;
            return true;
        }

        return false;
    }

    private void OnMessageInputTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressComposerRequery || _isImeComposing || _viewModel is null || _messageInputTextBox is null) return;
        if (_viewModel.ComposerCommands.CommandFeedbackIsError)
        {
            _viewModel.ComposerCommands.ClearFeedback();
        }
        _viewModel.ComposerCommands.UpdateFromInput(_messageInputTextBox.Text, _messageInputTextBox.CaretIndex);
    }

    private void OnMessageInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.CaretIndexProperty) return;
        if (_suppressComposerRequery || _isImeComposing || _viewModel is null || _messageInputTextBox is null) return;
        _viewModel.ComposerCommands.UpdateFromInput(_messageInputTextBox.Text, _messageInputTextBox.CaretIndex);
    }

    private void OnMessageInputPastingFromClipboard(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(() => OnMessageInputPastingFromClipboardAsync(sender, e), nameof(OnMessageInputPastingFromClipboard));

    private async Task OnMessageInputPastingFromClipboardAsync(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;

        var textBox = sender as TextBox;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;
        e.Handled = true;

        var bitmap = await clipboard.TryGetBitmapAsync();
        if (bitmap != null)
        {
            e.Handled = true;
            await _viewModel.AddClipboardBitmapAsync(bitmap);
            return;
        }

        var files = await clipboard.TryGetFilesAsync();
        var imageFiles = files?
            .OfType<IStorageFile>()
            .Where(file => IsSupportedImageName(file.Name))
            .ToList();

        if (imageFiles?.Count > 0)
        {
            await _viewModel.AddStorageFilesAsync(imageFiles);
            return;
        }

        var text = await clipboard.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text) && textBox != null)
        {
            InsertText(textBox, text);
        }
    }

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        var items = e.DataTransfer.TryGetFiles()?.ToList();
        var hasFiles = items?.OfType<IStorageFile>().Any() == true;
        var hasFolders = items?.OfType<IStorageFolder>().Any() == true;
        var canAccept = _viewModel != null
            && ((hasFiles && _viewModel.CanAcceptAttachments) || (hasFolders && !_viewModel.IsResetting));
        e.DragEffects = canAccept
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFilesDrop(object? sender, DragEventArgs e)
        => AsyncEventGuard.Run(() => OnFilesDropAsync(sender, e), nameof(OnFilesDrop));

    private async Task OnFilesDropAsync(object? sender, DragEventArgs e)
    {
        if (_viewModel == null || _viewModel.IsResetting)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var items = e.DataTransfer.TryGetFiles()?.ToList();
        var folders = items?.OfType<IStorageFolder>().ToList();
        var files = items?.OfType<IStorageFile>().ToList();
        var handled = false;

        if (folders?.Count > 0)
        {
            _viewModel.MountDroppedFolders(folders);
            handled = true;
        }

        if (files?.Count > 0 && _viewModel.CanAcceptAttachments)
        {
            await _viewModel.AddStorageFilesAsync(files);
            handled = true;
        }

        e.DragEffects = handled ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_chatScrollViewer == null || !ReferenceEquals(e.Source, _chatScrollViewer)) return;
        if (e.OffsetDelta != default) CloseLinkPreview();
        var currentOffset = _chatScrollViewer.Offset.Y;
        var maxOffset = _chatScrollViewer.Extent.Height - _chatScrollViewer.Viewport.Height;
        if (currentOffset >= maxOffset - 1) _isUserScrolling = false;
        else if (currentOffset < _lastScrollOffset - 5) _isUserScrolling = true;
        else if (!_isUserScrolling && e.ExtentDelta.Y != 0) ScrollToBottom();
        _lastScrollOffset = currentOffset;
    }

    // 子代理弹窗遮罩：点击关闭。用 Border（无悬停态）避免遮罩随光标变色。
    private void OnSubAgentScrimPressed(object? sender, PointerPressedEventArgs e)
        => _viewModel?.CloseSubAgentPopupCommand.Execute(null);

    // ===== 猫头鹰派生飞行动画 =====
    // 编排器每派生一只猫头鹰就往 ActiveAgents 加一项（已在 UI 线程），
    // 正好一一对应"从助手气泡飞出一只猫头鹰"的时机。同批多只同时起飞、轨迹互相错开。
    private void OnActiveSubAgentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems == null) return;
        if (!IsEffectivelyVisible) return;

        for (var i = 0; i < e.NewItems.Count; i++)
        {
            _ = SpawnOwlFlightAsync();
        }
    }

    /// <summary>
    /// 从最后一条助手气泡处淡入一只猫头鹰，沿专属二次贝塞尔弧线飞向 Sub-Agents 按钮后淡出。
    /// 手动逐帧驱动（约 60fps），不依赖框架动画管线；同批编队按序号错开弧顶高度与横向偏移。
    /// </summary>
    private async Task SpawnOwlFlightAsync()
    {
        var overlay = this.FindControl<Canvas>("OwlFlightOverlay");
        var button = this.FindControl<Button>("SubAgentsButton");
        if (overlay == null || button == null) return;

        var variant = _activeOwlFlights++;
        Image? owl = null;
        try
        {
            // 同批编队几乎同时起飞，仅加一点随机差让振翅更自然。
            await Task.Delay(_flightRng.Next(0, 130));

            var end = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), overlay);
            if (end == null) return;
            var start = GetOwlFlightStartPoint(overlay)
                        ?? new Point(overlay.Bounds.Width / 2, overlay.Bounds.Height / 2);

            const double size = 26;
            var translate = new TranslateTransform(start.X - size / 2, start.Y - size / 2);
            var facesLeft = end.Value.X < start.X;
            owl = new Image
            {
                Source = OwlFrameLibrary.Get(OwlAction.Fly, 0),
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = new TransformGroup
                {
                    Children =
                    {
                        new ScaleTransform(facesLeft ? -1 : 1, 1),
                        translate
                    }
                }
            };
            overlay.Children.Add(owl);

            // 每只一条专属弧线：弧顶高度与横向偏移随编队序号左右错开，避免轨迹重叠。
            var lift = 50 + variant * 32 + _flightRng.Next(0, 14);
            var side = (variant % 2 == 0 ? 1 : -1) * (16 + variant * 15);
            var control = new Point(
                (start.X + end.Value.X) / 2 + side,
                Math.Max(10, Math.Min(start.Y, end.Value.Y) - lift));

            var durationMs = 1600.0 + variant * 120;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                var p = EaseInOutCubic(t);
                var inv = 1 - p;
                var x = inv * inv * start.X + 2 * inv * p * control.X + p * p * end.Value.X;
                var y = inv * inv * start.Y + 2 * inv * p * control.Y + p * p * end.Value.Y;
                translate.X = x - size / 2;
                translate.Y = y - size / 2;
                owl.Source = OwlFrameLibrary.Get(OwlAction.Fly, OwlAnimationClips.Get(OwlAction.Fly).FrameAt(sw.Elapsed.TotalMilliseconds));
                // 前 15% 淡入、末 18% 淡出。
                owl.Opacity = t < 0.15 ? t / 0.15 : t > 0.82 ? Math.Max(0, (1 - t) / 0.18) : 1.0;

                if (t >= 1) break;
                await Task.Delay(15);
            }
        }
        catch (Exception ex)
        {
            // 纯装饰性动画，任何布局竞态导致的异常都不应影响对话流程。
            Serilog.Log.Debug(ex, "Owl flight animation failed");
        }
        finally
        {
            if (owl != null) overlay.Children.Remove(owl);
            // 最后一只落地才弹跳一次，避免多只连续触发过于跳脱。
            if (--_activeOwlFlights == 0) _ = PulseSubAgentsEntryAsync();
        }
    }

    private static double EaseInOutCubic(double t)
        => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    /// <summary>起点：最后一条助手气泡内靠左下（流式输出/工具调用的视觉位置附近）。</summary>
    private Point? GetOwlFlightStartPoint(Canvas overlay)
    {
        var itemsControl = this.FindControl<ItemsControl>("MessagesItemsControl");
        if (_viewModel == null || itemsControl == null) return null;

        var message = _viewModel.Messages.LastOrDefault(m => !m.IsUser);
        if (message == null) return null;

        var container = itemsControl.ContainerFromItem(message);
        var bubble = container?.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("assistant-bubble"));
        if (bubble == null || bubble.Bounds.Width <= 0) return null;

        var local = new Point(
            Math.Min(bubble.Bounds.Width * 0.5, 140),
            bubble.Bounds.Height - Math.Min(26, bubble.Bounds.Height / 2));
        return bubble.TranslatePoint(local, overlay);
    }

    /// <summary>猫头鹰落地反馈：Sub-Agents 入口（按钮 + 角标）整体轻弹一下（手动逐帧，正弦单峰）。</summary>
    private async Task PulseSubAgentsEntryAsync()
    {
        var entry = this.FindControl<Panel>("SubAgentsEntry");
        if (entry?.RenderTransform is not ScaleTransform scale) return;

        try
        {
            const double durationMs = 280;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                var s = 1 + 0.12 * Math.Sin(Math.PI * t);
                scale.ScaleX = s;
                scale.ScaleY = s;
                if (t >= 1) break;
                await Task.Delay(15);
            }
        }
        finally
        {
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e) => _isUserScrolling = true;
    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e) => CheckIfAtBottom();
    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0 && e.KeyModifiers == KeyModifiers.None
            && e.Source is Visual source && source.FindAncestorOfType<LiveMarkdown.Avalonia.PanAndZoom>(includeSelf: true) != null
            && _chatScrollViewer?.Presenter is { } presenter && TopLevel.GetTopLevel(presenter) is { } root)
        {
            // An inline diagram consumes every wheel delta, even at its zoom limit.
            // Forward plain scrolling through the chat's own input path. Modified wheel
            // events, dragging and touch gestures still reach the diagram.
            var point = e.GetCurrentPoint(root);
            e.Handled = true;
            presenter.RaiseEvent(new PointerWheelEventArgs(presenter, e.Pointer, root, point.Position,
                e.Timestamp, point.Properties, e.KeyModifiers, e.Delta));
            return;
        }
        if (e.Delta.Y != 0 && e.KeyModifiers == KeyModifiers.None
            && e.Source is Visual reasoningSource
            && reasoningSource.FindAncestorOfType<ReasoningRowView>(includeSelf: true) is { } reasoningRow
            && reasoningRow.CanConsumeWheelDelta(e.Delta.Y))
        {
            return;
        }
        if (e.Delta.Y > 0) _isUserScrolling = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(CheckIfAtBottom, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void CheckIfAtBottom()
    {
        if (_chatScrollViewer == null) return;
        if (_chatScrollViewer.Offset.Y >= (_chatScrollViewer.Extent.Height - _chatScrollViewer.Viewport.Height) - 5) _isUserScrolling = false;
    }

    private void ScrollToBottom()
    {
        var scrollViewer = _chatScrollViewer;
        if (scrollViewer == null || _scrollToBottomQueued) return;
        _scrollToBottomQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollToBottomQueued = false;
            if (_isUserScrolling || !ReferenceEquals(scrollViewer, _chatScrollViewer)) return;
            scrollViewer.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private static bool IsSupportedImageName(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private static void InsertText(TextBox textBox, string text)
    {
        var current = textBox.Text ?? string.Empty;
        var start = Math.Min(textBox.SelectionStart, textBox.SelectionEnd);
        var end = Math.Max(textBox.SelectionStart, textBox.SelectionEnd);
        textBox.Text = current.Remove(start, end - start).Insert(start, text);
        textBox.CaretIndex = start + text.Length;
        textBox.SelectionStart = textBox.CaretIndex;
        textBox.SelectionEnd = textBox.CaretIndex;
    }
}
