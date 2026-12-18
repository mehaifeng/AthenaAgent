using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Athena.UI.Controls;
using Athena.UI.Services;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Athena.UI.Views;

public partial class KnowledgeBaseView : UserControl
{
    private KnowledgeBaseViewModel? _viewModel;
    private bool _pendingScrollReset;

    public KnowledgeBaseView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => AttachViewModel(null);
        AttachViewModel(DataContext as KnowledgeBaseViewModel);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
        => AttachViewModel(DataContext as KnowledgeBaseViewModel);

    private void AttachViewModel(KnowledgeBaseViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = viewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KnowledgeBaseViewModel.SelectedFile))
        {
            _pendingScrollReset = true;
            ResetScrollToTop();
        }
        else if (_pendingScrollReset && e.PropertyName is nameof(KnowledgeBaseViewModel.EditingFileContent)
                 or nameof(KnowledgeBaseViewModel.IsEditingFile))
        {
            _pendingScrollReset = false;
            ResetScrollToTop();
        }
    }

    private void ResetScrollToTop()
    {
        var selected = _viewModel?.SelectedFile;
        if (this.FindControl<TKCode.Arc.CodeEditor>("KnowledgeBaseCodeEditor") is { } editor)
        {
            CodeEditorScrollHelper.ApplyScroll(
                editor, 0, 0, resetCaretAndFind: true,
                isStillCurrent: () => ReferenceEquals(_viewModel?.SelectedFile, selected));
        }
        if (this.FindControl<ScrollViewer>("KnowledgeBasePreviewScrollViewer") is { } preview)
        {
            CodeEditorScrollHelper.ApplyScroll(
                preview, 0,
                isStillCurrent: () => ReferenceEquals(_viewModel?.SelectedFile, selected));
        }
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(() => OnLoadedAsync(sender, e), nameof(OnLoaded));

    private async Task OnLoadedAsync(object? sender, RoutedEventArgs e)
    {
        if (DataContext is KnowledgeBaseViewModel vm)
        {
            await vm.InitializeAsync();
        }
    }

    private void OnCodeEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TKCode.Arc.CodeEditor editor)
            _ = editor.Text;
    }
}
