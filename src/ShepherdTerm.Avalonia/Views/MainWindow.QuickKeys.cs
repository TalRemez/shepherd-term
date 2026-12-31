using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

// Command-palette action for the agent quick-key bar (see Controls/AgentQuickKeyBar).
public partial class MainWindow
{
    /// <summary>
    /// "Show quick keys (focused pane)": hides/shows the focused pane's key bar (same title as the
    /// WPF palette, so <c>sterm palette run</c> matches it on both apps).
    /// </summary>
    internal IEnumerable<PaletteEntry> QuickKeyPaletteItems() =>
    [
        new("Show quick keys (focused pane)", "Pane", null, () =>
        {
            if (ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId is { } focused)
                AgentQuickKeysHub.Toggle(focused);
        }),
    ];
}
