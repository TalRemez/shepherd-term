using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services.Search;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Views;

// "Search all panes" (Ctrl+Alt+F): overlay panel + navigation to a result.
public partial class MainWindow
{
    private SearchAllPanel? _searchAllPanel;
    private PaneSearchController? _searchAll;
    private TerminalControl? _searchRevealTerminal;

    private void ToggleSearchAll()
    {
        if (_searchAllPanel is { Visibility: Visibility.Visible })
        {
            CloseSearchAll();
            return;
        }

        EnsureSearchAllPanel();
        _searchAllPanel!.Visibility = Visibility.Visible;
        _searchAll!.Refresh();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _searchAllPanel.FocusQuery());
    }

    private void EnsureSearchAllPanel()
    {
        if (_searchAllPanel != null)
            return;

        _searchAll = new PaneSearchController(
            CollectSearchTargets,
            new SearchNavigator(this),
            action => Dispatcher.BeginInvoke(action));
        _searchAllPanel = new SearchAllPanel { Controller = _searchAll, Visibility = Visibility.Collapsed };
        _searchAllPanel.CloseRequested += CloseSearchAll;

        // Same cell as the command palette overlay (over the terminal area).
        if (CommandPaletteControl.Parent is Panel host)
        {
            Grid.SetRow(_searchAllPanel, Grid.GetRow(CommandPaletteControl));
            Grid.SetColumn(_searchAllPanel, Grid.GetColumn(CommandPaletteControl));
            Grid.SetRowSpan(_searchAllPanel, Math.Max(1, Grid.GetRowSpan(CommandPaletteControl)));
            Panel.SetZIndex(_searchAllPanel, 50);
            host.Children.Add(_searchAllPanel);
        }
    }

    private void CloseSearchAll()
    {
        if (_searchAllPanel == null)
            return;
        _searchAllPanel.Visibility = Visibility.Collapsed;
        _searchRevealTerminal?.ClearSearchHighlights();
        _searchRevealTerminal = null;
        FocusTerminal();
    }

    /// <summary>Every pane of every workspace and surface (UI thread; the text is copied later, under each SyncRoot).</summary>
    private IReadOnlyList<PaneSearchTarget> CollectSearchTargets()
    {
        var targets = new List<PaneSearchTarget>();
        foreach (var workspace in ViewModel.Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                foreach (var paneId in surface.PaneIds)
                {
                    var session = surface.GetSession(paneId);
                    if (session == null)
                        continue;
                    targets.Add(PaneSearchTarget.ForBuffer(
                        session.Buffer,
                        workspace.Workspace.Id, workspace.Name,
                        surface.Surface.Id, surface.Name,
                        paneId, surface.GetPaneTitle(paneId, session.Title)));
                }
            }
        }
        return targets;
    }

    private void NavigateToSearchHit(PaneSearchHit hit)
    {
        var workspace = ViewModel.Workspaces.FirstOrDefault(w => w.Workspace.Id == hit.WorkspaceId);
        var surface = workspace?.Surfaces.FirstOrDefault(s => s.Surface.Id == hit.SurfaceId);
        var session = surface?.GetSession(hit.PaneId);
        if (workspace == null || surface == null || session == null)
            return;

        ViewModel.SelectedWorkspace = workspace;
        workspace.SelectedSurface = surface;
        surface.FocusPane(hit.PaneId);

        // The pane container rebuilds asynchronously after a workspace/surface switch.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var terminal = FindVisualChild<TerminalControl>(ContentArea, t => ReferenceEquals(t.Session, session));
            if (terminal == null)
                return;
            if (_searchRevealTerminal != null && !ReferenceEquals(_searchRevealTerminal, terminal))
                _searchRevealTerminal.ClearSearchHighlights();
            _searchRevealTerminal = terminal;

            // The pane got more output since the search: find the line again.
            int line = PaneSearchLocator.Locate(session.Buffer.CopyText(), hit);
            terminal.RevealLine(line, hit.Column, hit.Length);
        });
    }

    private sealed class SearchNavigator(MainWindow window) : IPaneSearchNavigator
    {
        public void NavigateTo(PaneSearchHit hit) => window.NavigateToSearchHit(hit);
    }
}
