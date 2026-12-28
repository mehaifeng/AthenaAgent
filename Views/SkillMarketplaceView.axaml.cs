using Avalonia.Controls;
using Avalonia.Input;
using Athena.UI.ViewModels;

namespace Athena.UI.Views;

public partial class SkillMarketplaceView : UserControl
{
    public SkillMarketplaceView() => InitializeComponent();

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is SkillMarketplaceViewModel vm)
        {
            vm.SearchNowCommand.Execute(null);
            e.Handled = true;
        }
    }
}
