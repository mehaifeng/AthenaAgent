using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using System;

namespace Athena.UI.Views;

public sealed partial class RightPaneLauncherView : UserControl
{
    private RightPaneViewModel? _model;

    public RightPaneLauncherView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnbindModel();
        base.OnDetachedFromVisualTree(e);
    }

    private void BindModel()
    {
        UnbindModel();
        _model = DataContext as RightPaneViewModel;
        if (_model != null)
            _model.LauncherFocusRequested += OnLauncherFocusRequested;
    }

    private void UnbindModel()
    {
        if (_model != null)
        {
            _model.LauncherFocusRequested -= OnLauncherFocusRequested;
            _model = null;
        }
    }

    private void OnLauncherFocusRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible)
                LauncherSearchBox.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model == null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _model.SubmitLauncherSearchCommand.Execute(null);
        }
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(_model.LauncherSearchText))
        {
            e.Handled = true;
            _model.LauncherSearchText = string.Empty;
        }
    }
}
