using System.ComponentModel;
using Athena.UI.Models.Composer;
using Athena.UI.Services;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;

namespace Athena.UI.Views;

public partial class ComposerCommandOverlayView : UserControl
{
    private ComposerCommandViewModel? _vm;

    public ComposerCommandOverlayView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as ComposerCommandViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ComposerCommandViewModel.SelectedIndex) || _vm is null) return;
        var list = this.FindControl<ListBox>("SuggestionsListBox");
        if (list is not null && _vm.SelectedIndex >= 0 && _vm.SelectedIndex < _vm.Suggestions.Count)
        {
            list.ScrollIntoView(_vm.Suggestions[_vm.SelectedIndex]);
        }
    }

    private void OnSuggestionItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Control { DataContext: ComposerSuggestionItem item } && _vm is not null)
        {
            e.Handled = true;
            AsyncEventGuard.Run(() => _vm.SelectSuggestionCommand.ExecuteAsync(item), nameof(OnSuggestionItemPointerPressed));
        }
    }
}
