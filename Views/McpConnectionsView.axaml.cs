using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Athena.UI.Views;

public partial class McpConnectionsView : UserControl
{
    public McpConnectionsView()
    {
        InitializeComponent();
    }

    private void OnCodeEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TKCode.Arc.CodeEditor editor)
            _ = editor.Text;
    }
}
