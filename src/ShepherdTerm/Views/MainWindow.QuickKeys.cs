using ShepherdTerm.Controls;
using ShepherdTerm.Services;

namespace ShepherdTerm.Views;

// Command-palette action for the agent quick-key bar (see AgentQuickKeyBar).
public partial class MainWindow
{
    private IEnumerable<PaletteItem> QuickKeyPaletteItems()
    {
        var pane = ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId;
        var state = pane == null ? null : AgentQuickKeysHub.MenuState(pane);
        return
        [
            new()
            {
                Id = "toggle-quick-keys",
                Label = "Show quick keys (focused pane)",
                Description = state switch
                {
                    true => "On: hide the agent key bar of this pane",
                    false => "Off: show the agent key bar of this pane again",
                    _ => "No agent with quick keys runs in this pane (Settings → Agent → Agent quick keys)",
                },
                Icon = "\uE765",
                Category = "Pane",
                Execute = () =>
                {
                    if (ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId is { } focused)
                        AgentQuickKeysHub.Toggle(focused);
                },
            },
        ];
    }
}
