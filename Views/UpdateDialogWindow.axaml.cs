using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace Athena.UI.Views;

public partial class UpdateDialogWindow : Window
{
    private static UpdateDialogWindow? _activeDialog;

    public UpdateDialogWindow()
    {
        InitializeComponent();
    }

    public UpdateDialogWindow(UpdateDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.RequestClose = Close;
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeDialog, this))
            {
                _activeDialog = null;
            }
            viewModel.Dispose();
        };
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is UpdateDialogViewModel vm)
        {
            if (vm.IsLaunchingUpdater)
            {
                e.Cancel = true;
                return;
            }

            if (vm.IsApplying)
            {
                vm.CancelOngoingApply();
            }

            vm.RequestClose = null;
        }

        base.OnClosing(e);
    }

    public static async Task ShowModalAsync(
        UpdateCheckResult checkResult,
        IUpdateService updateService,
        ILocalizationService? localizationService = null,
        Window? owner = null)
    {
        if (_activeDialog is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var vm = new UpdateDialogViewModel(checkResult, updateService, localizationService);
        var dialog = new UpdateDialogWindow(vm);
        _activeDialog = dialog;

        var resolvedOwner = owner
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        if (resolvedOwner is { IsVisible: true })
        {
            await dialog.ShowDialog(resolvedOwner);
        }
        else
        {
            dialog.Show();
        }
    }
}
