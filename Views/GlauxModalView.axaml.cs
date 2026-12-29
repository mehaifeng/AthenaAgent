using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Athena.UI.Controls;
using Athena.UI.Services;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Athena.UI.Views;

/// <summary>
/// Glaux 纯净单栏模态弹窗视图：
/// - 联动标题栏与中央 <see cref="GlauxAvatarControl"/> 播放入场、醒来与全交互/眩晕动画；
/// - 首次发送消息时编排两段式标题栏登场过渡：Glaux 标题 500ms 平滑右移让位 → 小鸮从左边缘探头并蹦跳走入目标位；
/// - 监听弹窗内指针移动以驱动当前可见猫头鹰的平滑目光跟随与围绕转圈眩晕触发；
/// - 通过 Tunnel 阶段可靠处理纯 Enter 发送、Shift+Enter 换行（兼容输入法选词组合态），点击遮罩收起。
/// </summary>
public partial class GlauxModalView : UserControl
{
    private const double HeaderTitleShiftPx = 56.0;
    private const double HeaderOwlHiddenX = -68.0;
    private const double HeaderOwlPeekX = -26.0;
    private const double TitleSlideDurationMs = 500.0;
    private const double OwlPeekDurationMs = 260.0;
    private const double OwlPeekHoldMs = 120.0;
    private const double OwlWalkDurationMs = 440.0;

    private readonly Border? _headerOwlHost;
    private readonly TextBlock? _headerTitleText;
    private readonly GlauxAvatarControl? _headerOwl;
    private readonly GlauxAvatarControl? _onboardingOwl;
    private readonly GlauxAvatarControl? _chatHeroOwl;
    private readonly ScrollViewer? _scrollViewer;
    private readonly TextBox? _inputBox;
    private readonly Border? _dialogHost;
    private readonly Border? _composerCard;

    private readonly TranslateTransform _headerTitleTranslate = new();
    private readonly TranslateTransform _headerOwlTranslate = new(HeaderOwlHiddenX, 0);
    private readonly RotateTransform _headerOwlRotate = new();

    private DispatcherTimer? _headerTransitionTimer;
    private long _headerTransitionStartTicks;
    private bool _headerTransitionActive;

    private GlauxModalViewModel? _viewModel;
    private bool _isImeComposing;
    private bool _pinToBottom;
    private bool _scrollToBottomQueued;
    private bool _applyingProgrammaticScroll;
    private double _lastScrollOffset;

    internal double HeaderTitleTranslateX => _headerTitleTranslate.X;
    internal double HeaderOwlTranslateX => _headerOwlTranslate.X;
    internal double HeaderOwlTranslateY => _headerOwlTranslate.Y;
    internal double HeaderOwlRotateAngle => _headerOwlRotate.Angle;
    internal bool HeaderOwlHostVisible => _headerOwlHost?.IsVisible == true;
    internal bool IsHeaderTransitionRunning => _headerTransitionActive;
    internal bool IsPinnedToBottomForTest => _pinToBottom;

    public GlauxModalView()
    {
        InitializeComponent();
        _headerOwlHost = this.FindControl<Border>("HeaderOwlHost");
        _headerTitleText = this.FindControl<TextBlock>("HeaderTitleText");
        _headerOwl = this.FindControl<GlauxAvatarControl>("HeaderOwl");
        _onboardingOwl = this.FindControl<GlauxAvatarControl>("OnboardingOwl");
        _chatHeroOwl = this.FindControl<GlauxAvatarControl>("ChatHeroOwl");
        _scrollViewer = this.FindControl<ScrollViewer>("MessageScrollViewer");
        _inputBox = this.FindControl<TextBox>("GlauxInputBox");
        _dialogHost = this.FindControl<Border>("GlauxDialogHost");
        _composerCard = this.FindControl<Border>("GlauxComposerCard");

        if (_headerTitleText != null)
        {
            _headerTitleText.RenderTransform = _headerTitleTranslate;
        }
        if (_headerOwlHost != null)
        {
            var group = new TransformGroup();
            group.Children.Add(_headerOwlRotate);
            group.Children.Add(_headerOwlTranslate);
            _headerOwlHost.RenderTransform = group;
        }

        if (_onboardingOwl != null)
            _onboardingOwl.AnimationCompleted += OnAvatarAnimationCompleted;
        if (_chatHeroOwl != null)
            _chatHeroOwl.AnimationCompleted += OnAvatarAnimationCompleted;

        if (_scrollViewer != null)
        {
            _scrollViewer.ScrollChanged += OnMessageScrollChanged;
            _scrollViewer.PropertyChanged += OnMessageScrollViewerPropertyChanged;
            _scrollViewer.AddHandler(PointerWheelChangedEvent, OnMessageScrollViewerPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        if (_inputBox != null)
        {
            // AcceptsReturn="True" 会在 Bubble 阶段消费 Enter；必须在 Tunnel 阶段拦截纯 Enter 发送，放行 Shift+Enter 换行。
            _inputBox.AddHandler(KeyDownEvent, OnInputKeyDownTunnel, RoutingStrategies.Tunnel);
            _inputBox.AddHandler(TextInputEvent, OnInputTextInputTunnel, RoutingStrategies.Tunnel);
            _inputBox.PastingFromClipboard += OnInputPastingFromClipboard;
            _inputBox.LostFocus += (_, _) => _isImeComposing = false;
        }

        if (_dialogHost != null)
        {
            _dialogHost.AddHandler(DragDrop.DragOverEvent, OnFilesDragOver);
            _dialogHost.AddHandler(DragDrop.DragLeaveEvent, OnFilesDragLeave);
            _dialogHost.AddHandler(DragDrop.DropEvent, OnFilesDrop);
        }

        DataContextChanged += OnViewDataContextChanged;
        PointerMoved += OnModalPointerMoved;
    }

    public void SyncThemeColors(bool isLight, Color surface, Color raised, Color text, Color accent)
    {
        _headerOwl?.SyncThemeColors(isLight, surface, raised, text, accent);
        _onboardingOwl?.SyncThemeColors(isLight, surface, raised, text, accent);
        _chatHeroOwl?.SyncThemeColors(isLight, surface, raised, text, accent);
    }

    public void FocusInputOrDialog()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.ShowChatFlow == true && _inputBox is { IsEffectivelyVisible: true })
            {
                _inputBox.Focus();
            }
            else if (_dialogHost is { IsEffectivelyVisible: true })
            {
                _dialogHost.Focus();
            }
        }, DispatcherPriority.Input);
    }

    /// <summary>供无头测试按精确毫秒采样验证两段式标题栏过渡动画各关键帧位置。</summary>
    internal void AdvanceHeaderTransitionForTest(double elapsedMs)
    {
        if (!_headerTransitionActive) return;
        ApplyHeaderTransitionFrame(elapsedMs);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopHeaderTransitionTimer();
        _scrollToBottomQueued = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>() && _pinToBottom)
        {
            QueueScrollToBottom();
        }
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.AvatarSequenceRequested -= OnAvatarSequenceRequested;
            _viewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _viewModel.OlderHistoryPrepending -= OnOlderHistoryPrepending;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as GlauxModalViewModel;
        if (_viewModel != null)
        {
            _viewModel.AvatarSequenceRequested += OnAvatarSequenceRequested;
            _viewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
            _viewModel.OlderHistoryPrepending += OnOlderHistoryPrepending;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            SnapHeaderLayoutToState(_viewModel.ShowHeaderOwl);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null) return;
        if (e.PropertyName is nameof(GlauxModalViewModel.IsOpen) && !_viewModel.IsOpen)
        {
            _chatHeroOwl?.ResetToLiveSilent();
            _onboardingOwl?.ResetToLiveSilent();
            _scrollToBottomQueued = false;
        }

        if (e.PropertyName is nameof(GlauxModalViewModel.ShowHeaderOwl) or nameof(GlauxModalViewModel.IsOpen))
        {
            if (!_viewModel.IsOpen || !_viewModel.ShowHeaderOwl)
            {
                SnapHeaderLayoutToState(shown: false);
            }
            else if (!_headerTransitionActive)
            {
                SnapHeaderLayoutToState(shown: true);
            }
        }
    }

    private void OnAvatarSequenceRequested(object? sender, string sequence)
    {
        if (string.Equals(sequence, "header-entrance", StringComparison.Ordinal))
        {
            // 同步起播，杜绝在 ShowHeaderOwl 切换时出现 1 帧闪跳
            if (Dispatcher.UIThread.CheckAccess())
                StartHeaderOwlEntranceTransition();
            else
                Dispatcher.UIThread.Post(StartHeaderOwlEntranceTransition, DispatcherPriority.Render);
            return;
        }

        if (string.Equals(sequence, "hero-land", StringComparison.Ordinal))
        {
            // 同步切到飞行落地第 0 帧，避免首次打开主视图时先闪出一帧静止站立的大 Glaux
            if (Dispatcher.UIThread.CheckAccess())
                _chatHeroOwl?.PlayEntrance();
            else
                Dispatcher.UIThread.Post(() => _chatHeroOwl?.PlayEntrance(), DispatcherPriority.Render);
            return;
        }

        if (string.Equals(sequence, "land", StringComparison.Ordinal))
        {
            if (Dispatcher.UIThread.CheckAccess())
                _onboardingOwl?.PlayEntrance();
            else
                Dispatcher.UIThread.Post(() => _onboardingOwl?.PlayEntrance(), DispatcherPriority.Render);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            switch (sequence)
            {
                case "wake":
                    _chatHeroOwl?.PlayWakeUp();
                    break;
                default:
                    FocusInputOrDialog();
                    break;
            }
        }, DispatcherPriority.Render);
    }

    private void StartHeaderOwlEntranceTransition()
    {
        StopHeaderTransitionTimer();
        if (_headerOwl?.ReducedMotion == true)
        {
            SnapHeaderLayoutToState(shown: true);
            return;
        }

        _headerTransitionActive = true;
        _headerTransitionStartTicks = Stopwatch.GetTimestamp();
        ApplyHeaderTransitionFrame(0.0);

        _headerTransitionTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _headerTransitionTimer.Tick += (_, _) =>
        {
            var elapsedMs = (Stopwatch.GetTimestamp() - _headerTransitionStartTicks) * 1000.0 / Stopwatch.Frequency;
            ApplyHeaderTransitionFrame(elapsedMs);
        };
        _headerTransitionTimer.Start();
    }

    private void ApplyHeaderTransitionFrame(double elapsedMs)
    {
        if (elapsedMs < TitleSlideDurationMs)
        {
            // 阶段一（0..500ms）：Glaux 标题平滑向右移动 56px，为小鸮让出位置
            var t = Math.Clamp(elapsedMs / TitleSlideDurationMs, 0.0, 1.0);
            _headerTitleTranslate.X = HeaderTitleShiftPx * CubicEaseInOut(t);
            if (_headerOwlHost != null)
            {
                _headerOwlHost.IsVisible = false;
                _headerOwlHost.Opacity = 0.0;
            }
            _headerOwlTranslate.X = HeaderOwlHiddenX;
            _headerOwlTranslate.Y = 0.0;
            _headerOwlRotate.Angle = 0.0;
            return;
        }

        // 标题已到位，开始阶段二：小鸮从标题栏左边缘探头并走到让出的位置
        _headerTitleTranslate.X = HeaderTitleShiftPx;
        if (_headerOwlHost != null)
        {
            _headerOwlHost.IsVisible = true;
        }

        var phase2Ms = elapsedMs - TitleSlideDurationMs;
        if (phase2Ms < OwlPeekDurationMs)
        {
            // 2A（500..760ms）：从标题栏左边缘探出半身，带着好奇向右微微倾头
            var tp = Math.Clamp(phase2Ms / OwlPeekDurationMs, 0.0, 1.0);
            var ep = CubicEaseOut(tp);
            if (_headerOwlHost != null)
            {
                _headerOwlHost.Opacity = Math.Clamp(tp / 0.35, 0.0, 1.0);
            }
            _headerOwlTranslate.X = Lerp(HeaderOwlHiddenX, HeaderOwlPeekX, ep);
            _headerOwlTranslate.Y = -Math.Sin(tp * Math.PI) * 1.6;
            _headerOwlRotate.Angle = Lerp(17.0, 13.0, ep);
            return;
        }

        var holdMs = phase2Ms - OwlPeekDurationMs;
        if (holdMs < OwlPeekHoldMs)
        {
            // 2B（760..880ms）：探头短暂停顿观察一眼
            var th = Math.Clamp(holdMs / OwlPeekHoldMs, 0.0, 1.0);
            if (_headerOwlHost != null) _headerOwlHost.Opacity = 1.0;
            _headerOwlTranslate.X = HeaderOwlPeekX;
            _headerOwlTranslate.Y = 0.0;
            _headerOwlRotate.Angle = Lerp(13.0, 10.5, th);
            return;
        }

        var walkMs = holdMs - OwlPeekHoldMs;
        if (walkMs < OwlWalkDurationMs)
        {
            // 2C（880..1320ms）：迈出 3 个轻快的小碎步蹦跳走到 Glaux 标题让出的位置
            var tw = Math.Clamp(walkMs / OwlWalkDurationMs, 0.0, 1.0);
            var ew = CubicEaseOut(tw);
            if (_headerOwlHost != null) _headerOwlHost.Opacity = 1.0;
            _headerOwlTranslate.X = Lerp(HeaderOwlPeekX, 0.0, ew);
            var hop = Math.Abs(Math.Sin(tw * 3.0 * Math.PI));
            _headerOwlTranslate.Y = -hop * 4.5 * (1.0 - tw * 0.5);
            _headerOwlRotate.Angle = Math.Sin(tw * 3.0 * Math.PI) * 9.5 * (1.0 - tw * 0.85);
            return;
        }

        // 过渡完成：稳稳站定在最终位置
        SnapHeaderLayoutToState(shown: true);
    }

    private void SnapHeaderLayoutToState(bool shown)
    {
        StopHeaderTransitionTimer();
        _headerTransitionActive = false;
        if (shown)
        {
            _headerTitleTranslate.X = HeaderTitleShiftPx;
            if (_headerOwlHost != null)
            {
                _headerOwlHost.IsVisible = true;
                _headerOwlHost.Opacity = 1.0;
            }
            _headerOwlTranslate.X = 0.0;
            _headerOwlTranslate.Y = 0.0;
            _headerOwlRotate.Angle = 0.0;
        }
        else
        {
            _headerTitleTranslate.X = 0.0;
            if (_headerOwlHost != null)
            {
                _headerOwlHost.IsVisible = false;
                _headerOwlHost.Opacity = 0.0;
            }
            _headerOwlTranslate.X = HeaderOwlHiddenX;
            _headerOwlTranslate.Y = 0.0;
            _headerOwlRotate.Angle = 0.0;
        }
    }

    private void StopHeaderTransitionTimer()
    {
        _headerTransitionTimer?.Stop();
        _headerTransitionTimer = null;
    }

    private static double CubicEaseInOut(double t)
        => t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;

    private static double CubicEaseOut(double t)
        => 1.0 - Math.Pow(1.0 - t, 3.0);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private void OnAvatarAnimationCompleted(object? sender, string sequenceKey)
    {
        _viewModel?.OnAvatarSequenceCompleted(sequenceKey);
        if ((string.Equals(sequenceKey, "wake", StringComparison.Ordinal)
             || string.Equals(sequenceKey, "land", StringComparison.Ordinal))
            && _viewModel?.ShowChatFlow == true)
        {
            FocusInputOrDialog();
        }
    }

    private void OnOlderHistoryPrepending(object? sender, EventArgs e)
        => _pinToBottom = false;

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        var forcePin = e is not GlauxScrollRequestEventArgs req || req.ForcePin;
        if (forcePin)
        {
            _pinToBottom = true;
            if (_scrollViewer != null)
            {
                _lastScrollOffset = _scrollViewer.Offset.Y;
            }
        }

        if (_pinToBottom)
        {
            QueueScrollToBottom();
        }
    }

    private void OnMessageScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && e.GetNewValue<bool>() && _pinToBottom)
        {
            if (_scrollViewer != null)
            {
                _lastScrollOffset = _scrollViewer.Offset.Y;
            }
            QueueScrollToBottom();
        }
    }

    private void OnMessageScrollViewerPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y > 0
            && _scrollViewer != null
            && _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height > 1.0)
        {
            _pinToBottom = false;
        }
    }

    private void OnMessageScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var scrollViewer = _scrollViewer;
        if (scrollViewer == null || !ReferenceEquals(e.Source, scrollViewer)) return;

        var currentOffset = scrollViewer.Offset.Y;
        var maxOffset = Math.Max(0.0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);

        if (_applyingProgrammaticScroll)
        {
            _lastScrollOffset = currentOffset;
            return;
        }

        if (maxOffset <= 1.0)
        {
            _lastScrollOffset = currentOffset;
            return;
        }

        if (currentOffset >= maxOffset - 2.0)
        {
            _pinToBottom = true;
            _lastScrollOffset = currentOffset;
            return;
        }

        if (e.OffsetDelta.Y < -1.0 || currentOffset < _lastScrollOffset - 5.0)
        {
            _pinToBottom = false;
            _lastScrollOffset = currentOffset;
            return;
        }

        if (_pinToBottom && (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5))
        {
            _lastScrollOffset = currentOffset;
            QueueScrollToBottom();
            return;
        }

        _lastScrollOffset = currentOffset;
    }

    private void QueueScrollToBottom()
    {
        var scrollViewer = _scrollViewer;
        if (scrollViewer == null || _scrollToBottomQueued) return;
        _scrollToBottomQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollToBottomQueued = false;
            if (!_pinToBottom || !ReferenceEquals(scrollViewer, _scrollViewer)) return;
            if (!scrollViewer.IsEffectivelyVisible) return;
            ApplyScrollToBottom(scrollViewer);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyScrollToBottom(ScrollViewer scrollViewer)
    {
        _applyingProgrammaticScroll = true;
        try
        {
            scrollViewer.ScrollToEnd();
            _lastScrollOffset = scrollViewer.Offset.Y;
        }
        finally
        {
            _applyingProgrammaticScroll = false;
        }
    }

    private void OnModalPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (_headerOwl is { IsEffectivelyVisible: true })
            _headerOwl.UpdatePointerFromWindow(this, pos);
        if (_onboardingOwl is { IsEffectivelyVisible: true })
            _onboardingOwl.UpdatePointerFromWindow(this, pos);
        if (_chatHeroOwl is { IsEffectivelyVisible: true })
            _chatHeroOwl.UpdatePointerFromWindow(this, pos);
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _viewModel?.Close();
    }

    private void OnScrimPointerWheelChanged(object? sender, PointerWheelEventArgs e)
        => e.Handled = true;

    private void OnInputTextInputTunnel(object? sender, TextInputEventArgs e)
    {
        _isImeComposing = false;
    }

    private void OnInputKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isImeComposing = true;
            return;
        }

        if (_isImeComposing)
        {
            if (e.Key is Key.Enter or Key.Escape)
            {
                _isImeComposing = false;
            }
            return;
        }

        // 纯 Enter 直接发送；Shift+Enter 交由 AcceptsReturn="True" 原生换行
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            if (_viewModel?.SendCommand.CanExecute(null) == true)
            {
                _viewModel.SendCommand.Execute(null);
            }
        }
    }

    private void OnAttachFileClicked(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(AttachFileAsync, nameof(OnAttachFileClicked));

    private async Task AttachFileAsync()
    {
        if (_viewModel == null || !_viewModel.CanAcceptAttachments) return;

        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider == null)
        {
            _viewModel.StatusNotice = "文件选择器当前不可用。";
            return;
        }

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择文件",
            AllowMultiple = true
        });
        if (files.Count > 0)
        {
            await _viewModel.AddStorageFilesAsync(files);
        }
    }

    private void OnInputPastingFromClipboard(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(() => OnInputPastingFromClipboardAsync(sender, e), nameof(OnInputPastingFromClipboard));

    private async Task OnInputPastingFromClipboardAsync(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        var textBox = sender as TextBox;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;
        e.Handled = true;

        if (_viewModel.CanAcceptAttachments)
        {
            var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap != null)
            {
                await _viewModel.AddClipboardBitmapAsync(bitmap);
                return;
            }

            var files = (await clipboard.TryGetFilesAsync())?.OfType<IStorageFile>().ToList();
            if (files is { Count: > 0 })
            {
                await _viewModel.AddStorageFilesAsync(files);
                return;
            }
        }

        var text = await clipboard.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text) && textBox != null)
        {
            InsertText(textBox, text);
        }
    }

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        var hasFiles = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Any() == true;
        var canAccept = _viewModel is { ShowChatFlow: true, CanAcceptAttachments: true } && hasFiles;
        e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
        _composerCard?.Classes.Set("drag-over", canAccept);
        e.Handled = true;
    }

    private void OnFilesDragLeave(object? sender, DragEventArgs e)
        => _composerCard?.Classes.Set("drag-over", false);

    private void OnFilesDrop(object? sender, DragEventArgs e)
        => AsyncEventGuard.Run(() => OnFilesDropAsync(e), nameof(OnFilesDrop));

    private async Task OnFilesDropAsync(DragEventArgs e)
    {
        _composerCard?.Classes.Set("drag-over", false);
        if (_viewModel is not { ShowChatFlow: true, CanAcceptAttachments: true })
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToList();
        if (files is { Count: > 0 })
        {
            await _viewModel.AddStorageFilesAsync(files);
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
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
