using System;
using System.ComponentModel;
using Athena.UI.Controls;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Serilog;

namespace Athena.UI.Views;

public partial class GitBranchesWindow : Window
{
    public GitBranchesWindow() { InitializeComponent(); }

    public GitBranchesWindow(GitBranchManagerViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Opened += OnOpened;
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.Dispose();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GitBranchManagerViewModel.ComparisonText)) return;
        if (this.FindControl<TKCode.Arc.CodeEditor>("BranchComparisonEditor") is { } editor)
            CodeEditorScrollHelper.ApplyScroll(editor, 0, 0, resetCaretAndFind: true);
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        try
        {
            if (DataContext is GitBranchManagerViewModel vm) await vm.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception ex) { Log.Error(ex, "Could not open Git branches"); }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is GitBranchManagerViewModel { IsBusy: true }) e.Cancel = true;
        base.OnClosing(e);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
