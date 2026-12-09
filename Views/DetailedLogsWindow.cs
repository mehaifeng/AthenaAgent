using Athena.UI.Controls;
using Athena.UI.Markup;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Platform;
using Athena.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Athena.UI.Views;

public sealed class DetailedLogsWindow : Window
{
    public DetailedLogsWindow(LogsViewModel viewModel, ILocalizationService? localization = null)
    {
        Width = 1080;
        Height = 720;
        MinWidth = 800;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = AppTitleBar.StandardHeight;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None];
        Background = Brushes.Transparent;
        this.Bind(PaddingProperty, new Binding(nameof(OffScreenMargin)) { Source = this });

        var layout = new Grid
        {
            RowDefinitions = RowDefinitions.Parse("Auto,*")
        };
        var titleBar = new AppTitleBar();
        var logsView = new LogsView { DataContext = viewModel };
        Grid.SetRow(titleBar, 0);
        Grid.SetRow(logsView, 1);
        layout.Children.Add(titleBar);
        layout.Children.Add(logsView);

        var frameBorder = new Border
        {
            Name = "WindowFrameBorder",
            CornerRadius = WindowCornerRounding.NormalCornerRadius,
            ClipToBounds = true,
            Child = layout
        };
        frameBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("SemiColorBackground0");
        Content = frameBorder;
        WindowCornerRounding.Attach(this, frameBorder);

        const string title = "Detailed logs";
        Title = title;
        if (localization != null)
        {
            var binding = this.Bind(TitleProperty, LocExtension.CreateBinding(localization, "Window.DetailedLogs.Title", title));
            Closed += (_, _) => binding.Dispose();
        }
    }
}
