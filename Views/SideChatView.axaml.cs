using System;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Athena.UI.Views;

public sealed partial class SideChatView : UserControl
{
    private SideChatViewModel? _viewModel;
    private ScrollViewer? _scrollViewer;
    private TextBox? _inputTextBox;
    private bool _isImeComposing;
    private bool _scrollQueued;
    private bool _userScrolledUp;

    public SideChatView()
    {
        InitializeComponent();
        _scrollViewer = this.FindControl<ScrollViewer>("SideChatScrollViewer");
        _inputTextBox = this.FindControl<TextBox>("SideChatInputTextBox");

        if (_scrollViewer != null)
        {
            _scrollViewer.ScrollChanged += OnScrollChanged;
        }
        if (_inputTextBox != null)
        {
            _inputTextBox.AddHandler(KeyDownEvent, OnInputKeyDownTunnel, RoutingStrategies.Tunnel);
            _inputTextBox.AddHandler(TextInputEvent, OnInputTextInput, RoutingStrategies.Tunnel);
        }

        AddHandler(KeyDownEvent, OnViewKeyDownTunnel, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachViewModel();
        _viewModel = DataContext as SideChatViewModel;
        if (_viewModel != null)
        {
            _viewModel.FocusInputRequested += OnFocusInputRequested;
            _viewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
        }
    }

    private void OnDetachedFromVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        _scrollQueued = false;
    }

    private void DetachViewModel()
    {
        if (_viewModel == null) return;
        _viewModel.FocusInputRequested -= OnFocusInputRequested;
        _viewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
        _viewModel = null;
    }

    private void OnFocusInputRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => _inputTextBox?.Focus(), DispatcherPriority.Input);
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        if (_userScrolledUp || _scrollQueued || _scrollViewer == null) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (!_userScrolledUp)
                _scrollViewer?.ScrollToEnd();
        }, DispatcherPriority.Render);
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scrollViewer == null || !ReferenceEquals(e.Source, _scrollViewer)) return;
        var maxOffset = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        _userScrolledUp = maxOffset - _scrollViewer.Offset.Y > 36;
    }

    private void OnInputTextInput(object? sender, TextInputEventArgs e)
    {
        _isImeComposing = false;
    }

    private void OnInputKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            _isImeComposing = true;
            return;
        }

        var wasComposing = _isImeComposing;
        _isImeComposing = false;

        if (wasComposing) return;

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            if (_viewModel != null && _viewModel.CanSend)
            {
                _userScrolledUp = false;
                _ = _viewModel.SendCommand.ExecuteAsync(null);
                e.Handled = true;
            }
            else if (_viewModel?.IsSending == true)
            {
                // 生成中忽略回车换行，避免误插空行。
                e.Handled = true;
            }
        }
    }

    private void OnViewKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && !_isImeComposing)
        {
            if (_viewModel?.IsSending == true)
            {
                _viewModel.StopCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
