using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Linq;

namespace Athena.UI.Views;

public partial class VirtualPetView : UserControl
{
    /// <summary>指针位移小于这个距离才算"点了一下"，否则是拖动。</summary>
    private const double ClickDistanceThreshold = 5;

    private readonly DispatcherTimer _spriteTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _motionTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly VirtualPetMotionEngine _motion = new();
    private VirtualPetViewModel? _boundPet;
    private bool _profileRequestedFromMenu;
    private Point _dragStartPointer;
    private double _dragStartX;
    private double _dragStartY;
    private Point _lastPointer;
    private long _lastPointerAt;
    private long _lastMotionAt;
    private double _dragDistance;
    private Point _targetPanelOrigin;
    private double _targetPanelWidth;
    private double _targetPanelHeight;

    /// <summary>
    /// 收起宠物（游戏模式，设计稿 12.1）：原生 WebView 永远在最上层，宠物会被它盖住。收起 = 不可见、不可点，
    /// 并且停掉两个计时器——它们挂在视觉树上就一直按 16 ms / 60 ms 跑，看不见的宠物不该继续占 UI 线程。
    /// 不碰视图自己的 IsVisible 绑定（那是"宠物开没开"）。
    /// </summary>
    public static readonly StyledProperty<bool> IsSuppressedProperty =
        AvaloniaProperty.Register<VirtualPetView, bool>(nameof(IsSuppressed));

    public bool IsSuppressed
    {
        get => GetValue(IsSuppressedProperty);
        set => SetValue(IsSuppressedProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) UpdateTimers();
        if (change.Property != IsSuppressedProperty) return;
        var suppressed = change.GetNewValue<bool>();
        Opacity = suppressed ? 0 : 1;
        IsHitTestVisible = !suppressed;
        if (!suppressed && VisualRoot != null)
        {
            UpdateMotionBounds();
            ApplyMotion();
        }
        UpdateTimers();
    }

    private void UpdateTimers()
    {
        // The shell can clear suppression before its parent grid becomes visible.
        // Its explicit suppression flag follows page activation regardless of binding order.
        if (VisualRoot != null && IsVisible && !IsSuppressed && _boundPet is { IsEnabled: true })
        {
            _lastMotionAt = Stopwatch.GetTimestamp();
            _spriteTimer.Start();
            _motionTimer.Start();
        }
        else
        {
            _spriteTimer.Stop();
            _motionTimer.Stop();
            _motion.StopAutomaticMotion();
        }
    }

    public VirtualPetView()
    {
        InitializeComponent();
        _spriteTimer.Tick += (_, _) => AdvanceSprite();
        _motionTimer.Tick += (_, _) => AdvanceMotion();

        AddHandler(PointerPressedEvent, OnPetPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPetPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPetPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnPetPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);

        // 把文件拖到宠物身上 = 让它叼进当前会话的待发送附件。
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnPetDragOver);
        AddHandler(DragDrop.DropEvent, OnPetDrop);

        DataContextChanged += (_, _) => BindPet(DataContext as VirtualPetViewModel);

        AttachedToVisualTree += (_, _) =>
        {
            _lastMotionAt = Stopwatch.GetTimestamp();
            BindPet(DataContext as VirtualPetViewModel);
            AdvanceSprite();
            UpdateMotionBounds();
            ApplyMotion();
            UpdateTimers();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _spriteTimer.Stop();
            _motionTimer.Stop();
            if (DataContext is VirtualPetViewModel pet) pet.SetMotion(VirtualPetMotionState.None);
            BindPet(null);
        };
    }

    /// <summary>
    /// 运动引擎住在视图里，而"陪它玩"是 ViewModel 上的一条命令，
    /// 所以冲刺请求靠一个事件跨过来。挂/摘成对，否则换会话会留下悬挂订阅。
    /// </summary>
    private void BindPet(VirtualPetViewModel? pet)
    {
        if (ReferenceEquals(_boundPet, pet)) return;
        if (_boundPet != null) _boundPet.PlayBurstRequested -= OnPlayBurstRequested;
        _boundPet = pet;
        if (_boundPet != null) _boundPet.PlayBurstRequested += OnPlayBurstRequested;
        UpdateTimers();
    }

    /// <summary>右键菜单里点了"档案"。只记下来，真正打开推迟到菜单关完——原因见 OnPetMenuClosed。</summary>
    private void OnPetProfileMenuItemClick(object? sender, RoutedEventArgs e) => _profileRequestedFromMenu = true;

    /// <summary>
    /// 一个窗口只有一层 LightDismissOverlayLayer，右键菜单和档案面板共用它：谁打开谁把它点亮，
    /// 谁关闭谁把它熄灭——不管当时是不是还有别的 Popup 开着。而 MenuItem 是先 RaiseClick
    /// 再关菜单的，所以在 Click 里直接开面板，等于让紧随其后的菜单关闭把面板刚点亮的遮罩关掉：
    /// 面板照常显示，"点面板外部关闭"却彻底失效（实测：点侧栏按钮会正常触发那个按钮，面板不关；
    /// 只有别的窗口抢走焦点，Popup 才会因为宿主窗口失活而关）。
    /// 所以等菜单真的关完再开面板，这时遮罩由面板自己点亮，并且没人再来熄灭它。
    /// </summary>
    private void OnPetMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (!_profileRequestedFromMenu) return;
        _profileRequestedFromMenu = false;
        (DataContext as VirtualPetViewModel)?.ToggleProfileCommand.Execute(null);
    }

    private void OnPlayBurstRequested(object? sender, EventArgs e)
    {
        if (DataContext is not VirtualPetViewModel pet || !pet.IsEnabled || pet.ReducedMotion) return;
        UpdateMotionBounds();
        _motion.TriggerPlayBurst(pet.GravityEnabled);
    }

    private void AdvanceSprite()
    {
        if (DataContext is VirtualPetViewModel pet && pet.IsEnabled)
            pet.Advance(DateTime.UtcNow);
    }

    private void AdvanceMotion()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastMotionAt, now).TotalSeconds;
        _lastMotionAt = now;
        if (DataContext is not VirtualPetViewModel pet || !pet.IsEnabled)
        {
            _motion.StopAutomaticMotion();
            return;
        }

        UpdateMotionBounds();
        _motion.Tick(
            elapsed,
            pet.RoamingEnabled,
            pet.GravityEnabled,
            pet.CanAutoRoam);
        ApplyMotion();
        UpdateMotionAnimation(pet);
    }

    private void UpdateMotionBounds()
    {
        if (DataContext is not VirtualPetViewModel pet || Parent is not Grid shellGrid) return;
        var targetPanel = ResolveTargetPanel(shellGrid, pet.RoamArea);
        var targetOrigin = targetPanel?.TranslatePoint(new Point(0, 0), shellGrid);
        if (targetPanel is null || targetOrigin is null) return;

        _targetPanelOrigin = targetOrigin.Value;
        _targetPanelWidth = targetPanel.Bounds.Width;
        _targetPanelHeight = targetPanel.Bounds.Height;
        if (targetPanel is MainConversationView chat)
        {
            var inlineHost = chat.FindControl<StackPanel>("InlineInteractionHost");
            Control? actionArea = inlineHost?.Children.FirstOrDefault(child => child.IsEffectivelyVisible)
                ?? chat.FindControl<Border>("ComposerHost");
            if (actionArea is { IsEffectivelyVisible: true }
                && actionArea.TranslatePoint(default, chat) is { Y: > 0 } actionTop)
            {
                // Keep the composer and any visible inline dock cards (approval, clarification, MCP form, queued prompts, Esc stop hint) outside the pet's hit area.
                _targetPanelHeight = Math.Clamp(actionTop.Y - pet.GroundOffset - 4, 0, _targetPanelHeight);
            }
        }

        _motion.SetBounds(_targetPanelWidth, _targetPanelHeight, pet.ViewWidth, pet.ViewHeight, pet.RoamArea);
    }

    private static Control? ResolveTargetPanel(Grid shellGrid, VirtualPetRoamArea roamArea)
    {
        var conversation = shellGrid.FindControl<MainConversationView>("MainConversationView");
        Control? target = roamArea switch
        {
            VirtualPetRoamArea.SessionListBottom => shellGrid.FindControl<Border>("LeftPanel"),
            VirtualPetRoamArea.LogTerminalBottom => ResolveRightRoamPanel(shellGrid),
            _ => conversation
        };
        // 对应面板收起或不可见时：宠物回落到对话面板，而不是挤在一个看不见的角落里。
        return target is { IsEffectivelyVisible: true } ? target : conversation;
    }

    private static Control? ResolveRightRoamPanel(Grid shellGrid)
    {
        var rightGrid = shellGrid.FindControl<Grid>("RightPanelGrid");
        if (rightGrid is not { IsEffectivelyVisible: true }) return null;
        if (shellGrid.DataContext is MainWindowViewModel vm
            && (vm.RightPane.ShowBrowserContent || vm.RightPane.IsOfficePreviewActive))
        {
            // 原生 CEF / Office 子窗口会盖住宠物，此时回落到中间对话区。
            return null;
        }
        return rightGrid;
    }

    private void ApplyMotion()
    {
        if (RenderTransform is not TranslateTransform transform) return;
        if (DataContext is not VirtualPetViewModel pet) return;
        var groundOffset = pet.GroundOffset;
        var petWidth = pet.ViewWidth;
        var petHeight = pet.ViewHeight;
        // Position the pet at the target panel's bottom-right corner, plus motion offsets.
        transform.X = Math.Round(_targetPanelOrigin.X + _targetPanelWidth - petWidth + _motion.X);
        transform.Y = Math.Round(_targetPanelOrigin.Y + _targetPanelHeight - petHeight + _motion.Y + groundOffset);
    }

    private void UpdateMotionAnimation(VirtualPetViewModel pet)
    {
        var motion = _motion.IsDragging
            ? VirtualPetMotionState.Dragging
            : pet.GravityEnabled && _motion.Y < -0.5
                ? VirtualPetMotionState.Falling
                : _motion.HorizontalVelocity < -8
                    ? VirtualPetMotionState.MovingLeft
                    : _motion.HorizontalVelocity > 8
                        ? VirtualPetMotionState.MovingRight
                        : VirtualPetMotionState.None;
        pet.SetMotion(motion);
    }

    private void OnPetPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not VirtualPetViewModel pet || !pet.IsEnabled) return;
        var point = e.GetCurrentPoint(this);
        // 右键留给上下文菜单：这里一旦 Handled，菜单就再也弹不出来了。
        if (!point.Properties.IsLeftButtonPressed || Parent is not Control host) return;

        UpdateMotionBounds();
        _motion.BeginDrag();
        _dragStartPointer = e.GetPosition(host);
        _lastPointer = _dragStartPointer;
        _dragStartX = _motion.X;
        _dragStartY = _motion.Y;
        _dragDistance = 0;
        _lastPointerAt = Stopwatch.GetTimestamp();
        e.Pointer.Capture(this);
        pet.SetMotion(VirtualPetMotionState.Dragging);
        e.Handled = true;
    }

    private void OnPetPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_motion.IsDragging || Parent is not Control host) return;
        var position = e.GetPosition(host);
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastPointerAt, now).TotalSeconds;
        _lastPointerAt = now;
        _dragDistance += Math.Sqrt(
            Math.Pow(position.X - _lastPointer.X, 2)
            + Math.Pow(position.Y - _lastPointer.Y, 2));
        _lastPointer = position;
        _motion.DragTo(
            _dragStartX + position.X - _dragStartPointer.X,
            _dragStartY + position.Y - _dragStartPointer.Y,
            elapsed);
        ApplyMotion();
        e.Handled = true;
    }

    private void OnPetPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_motion.IsDragging) return;
        var pet = DataContext as VirtualPetViewModel;
        _motion.EndDrag(pet?.GravityEnabled == true);
        e.Pointer.Capture(null);
        // 几乎没动过 = 点了一下。有需求时这一下就是回应需求，否则是摸摸头。
        if (_dragDistance < ClickDistanceThreshold) pet?.PokeCommand.Execute(null);
        if (pet is not null) UpdateMotionAnimation(pet);
        e.Handled = true;
    }

    private void OnPetPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_motion.IsDragging) return;
        var pet = DataContext as VirtualPetViewModel;
        _motion.EndDrag(pet?.GravityEnabled == true);
        if (pet is not null) UpdateMotionAnimation(pet);
    }

    private void OnPetDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = CanCatchFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPetDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not VirtualPetViewModel pet || !CanCatchFiles(e))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToList() ?? [];
        if (files.Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        pet.AcceptDroppedFiles(files);
    }

    private bool CanCatchFiles(DragEventArgs e)
        => DataContext is VirtualPetViewModel { CanCatchFiles: true }
           && e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Any() == true;
}
