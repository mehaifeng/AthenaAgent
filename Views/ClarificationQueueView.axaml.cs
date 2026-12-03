using System;
using System.ComponentModel;
using System.Linq;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Athena.UI.Views;

public partial class ClarificationQueueView : UserControl
{
    private ClarificationQueueViewModel? _queue;
    private ClarificationSessionViewModel? _attachedSession;

    public ClarificationQueueView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnViewKeyDown;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_queue != null)
        {
            _queue.PropertyChanged -= OnQueuePropertyChanged;
        }
        AttachSession(null);

        _queue = DataContext as ClarificationQueueViewModel;
        if (_queue != null)
        {
            _queue.PropertyChanged += OnQueuePropertyChanged;
            AttachSession(_queue.ActiveSession);
        }
    }

    private void OnQueuePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ClarificationQueueViewModel.ActiveSession))
        {
            AttachSession(_queue?.ActiveSession);
        }
    }

    private void AttachSession(ClarificationSessionViewModel? session)
    {
        if (ReferenceEquals(_attachedSession, session)) return;
        if (_attachedSession != null)
        {
            _attachedSession.CustomInputFocusRequested -= OnCustomInputFocusRequested;
        }
        _attachedSession = session;
        if (_attachedSession != null)
        {
            _attachedSession.CustomInputFocusRequested += OnCustomInputFocusRequested;
        }
    }

    private void OnCustomInputFocusRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var box = this.GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(tb => tb.Name == "SingleCustomInputBox" && tb.IsEffectivelyVisible);
            box?.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        var session = _queue?.ActiveSession;
        if (session == null) return;

        var inTextBox = e.Source is TextBox;
        if (e.Key == Key.Enter)
        {
            if (inTextBox && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            if (session.TryAdvanceOrSubmit())
            {
                e.Handled = true;
            }
            return;
        }

        if (inTextBox || e.KeyModifiers != KeyModifiers.None) return;

        var number = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 1,
            Key.D2 or Key.NumPad2 => 2,
            Key.D3 or Key.NumPad3 => 3,
            Key.D4 or Key.NumPad4 => 4,
            Key.D5 or Key.NumPad5 => 5,
            _ => 0
        };
        if (number > 0 && session.TrySelectOptionByShortcut(number))
        {
            e.Handled = true;
        }
    }
}
