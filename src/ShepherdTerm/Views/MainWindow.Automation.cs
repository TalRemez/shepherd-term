using System.Windows;
using System.Windows.Threading;

namespace ShepherdTerm.Views;

// Hooks for the automation CLI commands (sterm palette list|run, sterm search-all).
public partial class MainWindow
{
    private void WireAutomation()
    {
        ViewModel.PaletteItemsProvider = BuildPaletteItems;
        ViewModel.SearchAllOpener = OpenSearchAllWithQuery;
    }

    /// <summary>Shows the Search-all panel (if hidden) with <paramref name="query"/> in its query box.</summary>
    private bool OpenSearchAllWithQuery(string query)
    {
        EnsureSearchAllPanel();
        if (_searchAllPanel == null || _searchAll == null)
            return false;
        if (_searchAllPanel.Visibility != Visibility.Visible)
        {
            _searchAllPanel.Visibility = Visibility.Visible;
            _searchAll.Refresh();
        }
        // The query box feeds the controller (debounced search), like typing would.
        _searchAllPanel.QueryBox.Text = query;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _searchAllPanel.FocusQuery());
        return true;
    }
}
