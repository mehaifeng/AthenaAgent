using System;
using System.Linq;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;

namespace Athena.UI.Views;

public partial class TerminalMonitorView : UserControl
{
    private TerminalMonitorViewModel? _viewModel;
    private CodeEditor? _editor;
    private TextBox? _filterBox;
    private ScrollBar? _verticalScrollBar;
    private bool _programmaticScroll;

    public TerminalMonitorView()
    {
        InitializeComponent();
        _editor = this.FindControl<CodeEditor>("MonitorOutputEditor");
        _filterBox = this.FindControl<TextBox>("MonitorFilterTextBox");
        DataContextChanged += OnMonitorDataContextChanged;
        KeyDown += OnMonitorKeyDown;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindClipboardHandler();
        Dispatcher.UIThread.Post(AttachVerticalScrollBar, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachVerticalScrollBar();
    }

    private void OnMonitorDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _viewModel.SetClipboardHandler(null);
        }

        _viewModel = DataContext as TerminalMonitorViewModel;
        if (_viewModel != null)
        {
            _viewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
            BindClipboardHandler();
            if (_viewModel.FollowTail)
                ScheduleScrollToBottom();
        }
    }

    private void BindClipboardHandler()
    {
        if (_viewModel == null) return;
        _viewModel.SetClipboardHandler(async text =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
                await clipboard.SetTextAsync(text);
        });
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        ScheduleScrollToBottom();
    }

    private void ScheduleScrollToBottom()
    {
        Dispatcher.UIThread.Post(() =>
        {
            AttachVerticalScrollBar();
            if (_verticalScrollBar == null) return;
            _programmaticScroll = true;
            try
            {
                _verticalScrollBar.Value = _verticalScrollBar.Maximum;
            }
            finally
            {
                _programmaticScroll = false;
            }
        }, DispatcherPriority.Loaded);
    }

    private void AttachVerticalScrollBar()
    {
        if (_editor == null) return;
        var found = _editor.GetVisualDescendants()
            .OfType<ScrollBar>()
            .FirstOrDefault(sb => sb.Orientation == Orientation.Vertical);
        if (ReferenceEquals(found, _verticalScrollBar)) return;

        DetachVerticalScrollBar();
        _verticalScrollBar = found;
        if (_verticalScrollBar != null)
            _verticalScrollBar.PropertyChanged += OnVerticalScrollBarPropertyChanged;
    }

    private void DetachVerticalScrollBar()
    {
        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.PropertyChanged -= OnVerticalScrollBarPropertyChanged;
            _verticalScrollBar = null;
        }
    }

    private void OnVerticalScrollBarPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_programmaticScroll || _viewModel == null || _verticalScrollBar == null) return;
        if (e.Property != RangeBase.ValueProperty) return;

        var max = _verticalScrollBar.Maximum;
        if (max <= 1) return;
        var distanceFromBottom = max - _verticalScrollBar.Value;
        if (distanceFromBottom > 24 && _viewModel.FollowTail)
        {
            _viewModel.FollowTail = false;
        }
        else if (distanceFromBottom <= 6 && !_viewModel.FollowTail)
        {
            _viewModel.FollowTail = true;
        }
    }

    private void OnMonitorKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null) return;
        var primaryMod = OperatingSystem.IsMacOS()
            ? e.KeyModifiers.HasFlag(KeyModifiers.Meta)
            : e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (primaryMod && e.Key == Key.F)
        {
            if (!_viewModel.IsSearchVisible)
                _viewModel.ToggleSearchCommand.Execute(null);
            Dispatcher.UIThread.Post(() => _filterBox?.Focus(), DispatcherPriority.Input);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel.IsSearchVisible)
        {
            _viewModel.ToggleSearchCommand.Execute(null);
            e.Handled = true;
        }
    }
}
