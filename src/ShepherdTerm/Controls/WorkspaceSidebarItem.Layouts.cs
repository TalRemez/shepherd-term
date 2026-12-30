using System.Windows;
using ShepherdTerm.Views;

namespace ShepherdTerm.Controls;

// Layout preset entries of the workspace context menu.
public partial class WorkspaceSidebarItem
{
    private void SaveLayoutPreset_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main && Vm is { } ws)
            main.SaveLayoutAsPreset(ws);
    }

    private void NewFromPreset_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main)
            main.NewWorkspaceFromPreset();
    }
}
