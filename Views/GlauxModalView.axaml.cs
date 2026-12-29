using System;
using Athena.UI.Controls;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace Athena.UI.Views;

/// <summary>
/// Glaux「A·静」单栏模态弹窗视图：
/// - 联动头部与中央 <see cref="GlauxAvatarControl"/> 播放入场、醒来与鼠标互动动画；
/// - 监听弹窗内指针移动以驱动常驻猫头鹰平滑目光跟随；
/// - 支持 Enter 发送、Shift+Enter 换行、点击遮罩收起。
/// </summary>
public partial class GlauxModalView : UserControl
{
    private readonly GlauxAvatarControl? _headerOwl;
    private readonly GlauxAvatarControl? _onboardingOwl;
    private readonly GlauxAvatarControl? _chatHeroOwl;
    private readonly ScrollViewer? _scrollViewer;
    private readonly TextBox? _inputBox;
    private readonly Border? _dialogHost;

    private GlauxModalViewModel? _viewModel;

    public GlauxModalView()
    {
        InitializeComponent();
        _headerOwl = this.FindControl<GlauxAvatarControl>("HeaderOwl");
        _onboardingOwl = this.FindControl<GlauxAvatarControl>("OnboardingOwl");
        _chatHeroOwl = this.FindControl<GlauxAvatarControl>("ChatHeroOwl");
        _scrollViewer = this.FindControl<ScrollViewer>("MessageScrollViewer");
        _inputBox = this.FindControl<TextBox>("GlauxInputBox");
        _dialogHost = this.FindControl<Border>("GlauxDialogHost");

        if (_onboardingOwl != null)
            _onboardingOwl.AnimationCompleted += OnAvatarAnimationCompleted;
        if (_chatHeroOwl != null)
            _chatHeroOwl.AnimationCompleted += OnAvatarAnimationCompleted;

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

    private void OnViewDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.AvatarSequenceRequested -= OnAvatarSequenceRequested;
            _viewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
        }

        _viewModel = DataContext as GlauxModalViewModel;
        if (_viewModel != null)
        {
            _viewModel.AvatarSequenceRequested += OnAvatarSequenceRequested;
            _viewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
        }
    }

    private void OnAvatarSequenceRequested(object? sender, string sequence)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (sequence)
            {
                case "land":
                    _onboardingOwl?.PlayEntrance();
                    break;
                case "wake":
                    _chatHeroOwl?.PlayWakeUp();
                    break;
                default:
                    FocusInputOrDialog();
                    break;
            }
        }, DispatcherPriority.Render);
    }

    private void OnAvatarAnimationCompleted(object? sender, string sequenceKey)
    {
        _viewModel?.OnAvatarSequenceCompleted(sequenceKey);
        if (string.Equals(sequenceKey, "wake", StringComparison.Ordinal))
        {
            FocusInputOrDialog();
        }
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _scrollViewer?.ScrollToEnd();
        }, DispatcherPriority.Render);
    }

    private void OnModalPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        _headerOwl?.UpdatePointerFromWindow(this, pos);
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

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (_viewModel?.SendCommand.CanExecute(null) == true)
            {
                _viewModel.SendCommand.Execute(null);
            }
        }
    }
}
