using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Services.Search;

namespace ShepherdTerm.Avalonia.Views;

// "Search all panes" (primary+Alt+F; port of the WPF MainWindow.SearchAll): a panel in the
// RightPanelHost over a PaneSearchController (copies each pane's text under its lock off the UI
// thread, debounces, cancels, drops stale generations) and navigation to a hit (select
// workspace/tab, focus the pane, find the line again, reveal and highlight it). Also serves
// `sterm search-all` through MainViewModel.SearchAllOpener.
public partial class MainWindow
{
    private SearchAllPanel? _searchAllPanel;
    private PaneSearchController? _searchAll;
    private TerminalView? _searchRevealTerminal;

    /// <summary>The panel (tests, diagnostics); null until first opened.</summary>
    public SearchAllPanel? SearchAllPanel => _searchAllPanel;

    private void InitSearchAll()
    {
        ViewModel.SearchAllOpener = query =>
        {
            OpenSearchAll(query);
            return true;
        };
    }

    private void ToggleSearchAll()
    {
        if (_searchAllPanel is { IsVisible: true })
            CloseSearchAll();
        else
            OpenSearchAll(null);
    }

    /// <summary>Opens the panel (with <paramref name="query"/> when given) and searches.</summary>
    public void OpenSearchAll(string? query)
    {
        EnsureSearchAllPanel();
        _searchAllPanel!.IsVisible = true;
        if (query != null)
            _searchAllPanel.QueryBox.Text = query; // sets the controller's query (debounced search)
        _searchAll!.Refresh();
        Dispatcher.UIThread.Post(_searchAllPanel.FocusQuery, DispatcherPriority.Input);
    }

    private void EnsureSearchAllPanel()
    {
        if (_searchAllPanel != null)
            return;
        _searchAll = new PaneSearchController(
            CollectSearchTargets,
            new SearchNavigator(this),
            action => Dispatcher.UIThread.Post(action));
        _searchAllPanel = new SearchAllPanel { Controller = _searchAll, IsVisible = false };
        _searchAllPanel.CloseRequested += CloseSearchAll;
        RightPanelHost.Children.Add(_searchAllPanel);
    }

    private void CloseSearchAll()
    {
        if (_searchAllPanel == null)
            return;
        _searchAllPanel.IsVisible = false;
        _searchAll?.Cancel();
        _searchRevealTerminal?.ClearSearchHighlights();
        _searchRevealTerminal = null;
        FocusedTerminal()?.Focus();
    }

    /// <summary>Every pane of every workspace and tab (UI thread; the text is copied later, under each lock).</summary>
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

        // The split host rebuilds on a posted dispatch after a workspace/tab switch.
        Dispatcher.UIThread.Post(() =>
        {
            var terminal = SplitHost.TerminalFor(hit.PaneId);
            if (terminal == null || !ReferenceEquals(terminal.Session, session))
                return;
            if (_searchRevealTerminal != null && !ReferenceEquals(_searchRevealTerminal, terminal))
                _searchRevealTerminal.ClearSearchHighlights();
            _searchRevealTerminal = terminal;

            // The pane got more output since the search: find the line again (copy + search off the UI thread).
            _ = Task.Run(() =>
            {
                int line = PaneSearchLocator.Locate(session.Buffer.CopyText(), hit);
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_searchRevealTerminal, terminal))
                        terminal.RevealLine(line, hit.Column, hit.Length);
                });
            });
        }, DispatcherPriority.Background);
    }

    private sealed class SearchNavigator(MainWindow window) : IPaneSearchNavigator
    {
        public void NavigateTo(PaneSearchHit hit) => window.NavigateToSearchHit(hit);
    }
}
