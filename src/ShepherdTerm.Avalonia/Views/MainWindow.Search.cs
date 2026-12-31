using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Services.Search;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// In-pane search on a copy: the pane's text is copied under its lock
/// (<see cref="TerminalBuffer.CopyText"/>, one char per cell, with <see cref="TerminalBuffer.LinesEvicted"/>
/// read in the same lock) and searched without it, with a regex timeout. Call off the UI thread.
/// Matches are absolute lines, so they stay on their text while output streams.
/// </summary>
public static class PaneFind
{
    public const int MaxHits = 5000;
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    public sealed record Result(IReadOnlyList<SearchHighlight> Hits, bool Truncated, bool TimedOut, string? Error);

    public static Result Search(TerminalSession session, PaneSearchOptions options, CancellationToken ct = default)
    {
        var regex = PaneTextSearcher.BuildRegex(options, RegexTimeout, out var error);
        if (regex == null)
            return new Result([], false, false, error);

        BufferTextCopy copy;
        long evicted;
        var buffer = session.Buffer;
        using (buffer.LockForRead())
        {
            evicted = buffer.LinesEvicted;
            copy = buffer.CopyText(); // re-enters the same lock: the copy matches `evicted`
        }
        ct.ThrowIfCancellationRequested();

        var target = new PaneSearchTarget { CopyText = () => copy };
        var result = PaneTextSearcher.Search(target, copy, regex, MaxHits, ct);
        var hits = new List<SearchHighlight>(result.Hits.Count);
        foreach (var hit in result.Hits)
            hits.Add(new SearchHighlight(evicted + hit.Line, hit.Column, hit.Length));
        return new Result(hits, result.Truncated, result.TimedOut, null);
    }
}

// In-pane search (primary+Shift+F, or "Search" in the terminal context menu): a bar in the
// OverlayHost; the focused pane is searched off the UI thread on a copy (PaneFind), debounced,
// newer queries cancel older ones (generation check), and the current match is revealed in the
// terminal (RevealAbsLine) and drawn with the current-match color.
public partial class MainWindow
{
    private SearchBar? _searchBar;
    private TerminalView? _searchTerminal;
    private IReadOnlyList<SearchHighlight> _searchMatches = [];
    private int _searchIndex = -1;
    private int _searchGeneration;
    private CancellationTokenSource? _searchCts;
    private DispatcherTimer? _searchDebounce;

    /// <summary>Wiring for in-pane search and search-all (call from InitializeFeatures).</summary>
    private void InitSearch()
    {
        SplitHost.SearchRequested += OpenSearch;
        InitSearchAll();
    }

    /// <summary>primary+Shift+F: search in pane; primary+Alt+F: search all panes.</summary>
    private bool SearchShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (!primary || key != Key.F)
            return false;
        if (shift && !alt)
        {
            ToggleSearch();
            return true;
        }
        if (alt && !shift)
        {
            ToggleSearchAll();
            return true;
        }
        return false;
    }

    /// <summary>Command palette entries for search (the palette owner adds them to its list).</summary>
    private IEnumerable<PaletteEntry> SearchPaletteEntries() =>
    [
        new PaletteEntry("Search in Pane", "View", Shortcuts.Label("F", shift: true), OpenSearch),
        new PaletteEntry("Search All Panes", "View", Shortcuts.Label("F", alt: true), () => OpenSearchAll(null)),
    ];

    private TerminalView? FocusedTerminal() =>
        CurrentSurface?.FocusedPaneId is { } paneId ? SplitHost.TerminalFor(paneId) : null;

    private SearchBar EnsureSearchBar()
    {
        if (_searchBar != null)
            return _searchBar;
        _searchBar = new SearchBar();
        _searchBar.QueryChanged += ScheduleSearch;
        _searchBar.PreviousRequested += () => StepSearch(-1);
        _searchBar.NextRequested += () => StepSearch(1);
        _searchBar.CloseRequested += CloseSearch;
        OverlayHost.Children.Add(_searchBar);
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            RunSearch();
        };
        return _searchBar;
    }

    private void ToggleSearch()
    {
        if (_searchBar is { IsVisible: true } bar && bar.QueryBox.IsFocused)
            CloseSearch();
        else
            OpenSearch();
    }

    private void OpenSearch()
    {
        var bar = EnsureSearchBar();
        bar.IsVisible = true;
        Dispatcher.UIThread.Post(bar.FocusQuery, DispatcherPriority.Input);
        if (bar.Query.Length > 0)
            RunSearch();
    }

    private void CloseSearch()
    {
        if (_searchBar == null)
            return;
        _searchBar.IsVisible = false;
        _searchDebounce?.Stop();
        _searchCts?.Cancel();
        _searchGeneration++;
        _searchTerminal?.ClearSearchHighlights();
        _searchTerminal = null;
        _searchMatches = [];
        _searchIndex = -1;
        FocusedTerminal()?.Focus();
    }

    private void ScheduleSearch()
    {
        if (_searchDebounce == null)
            return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    /// <summary>Searches the focused pane on a background thread; stale results are dropped.</summary>
    private void RunSearch()
    {
        if (_searchBar == null)
            return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        int generation = ++_searchGeneration;

        var terminal = FocusedTerminal();
        if (_searchTerminal != null && !ReferenceEquals(_searchTerminal, terminal))
            _searchTerminal.ClearSearchHighlights();
        _searchTerminal = terminal;
        var session = terminal?.Session;
        var options = new PaneSearchOptions(_searchBar.Query, _searchBar.CaseSensitive, _searchBar.UseRegex);
        if (session == null || options.Query.Length == 0)
        {
            ApplySearch(generation, new PaneFind.Result([], false, false, null));
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var result = PaneFind.Search(session, options, cts.Token);
                Dispatcher.UIThread.Post(() => ApplySearch(generation, result));
            }
            catch (OperationCanceledException)
            {
                // A newer query replaced this one.
            }
        });
    }

    private void ApplySearch(int generation, PaneFind.Result result)
    {
        if (generation != _searchGeneration || _searchBar == null)
            return;
        _searchMatches = result.Hits;
        // Start at the newest match (closest to the prompt), like a terminal's reverse search.
        _searchIndex = result.Hits.Count - 1;
        if (_searchTerminal is { } terminal)
        {
            terminal.SetSearchHighlights(result.Hits, _searchIndex);
            if (_searchIndex >= 0)
                terminal.RevealAbsLine(result.Hits[_searchIndex].AbsLine);
        }
        UpdateSearchStatus(result);
    }

    private void UpdateSearchStatus(PaneFind.Result? result = null)
    {
        if (_searchBar == null)
            return;
        if (result?.Error is { } error)
        {
            _searchBar.SetStatus("Invalid regex");
            ToolTip.SetTip(_searchBar, error);
            return;
        }
        int count = _searchMatches.Count;
        string text = _searchBar.Query.Length == 0 ? ""
            : count == 0 ? "No results"
            : $"{_searchIndex + 1}/{count}{(result is { Truncated: true } ? "+" : "")}";
        if (result is { TimedOut: true })
            text += " (timeout)";
        _searchBar.SetStatus(text);
    }

    /// <summary>-1 = older match (up), +1 = newer (down); wraps around.</summary>
    private void StepSearch(int direction)
    {
        if (_searchMatches.Count == 0 || _searchTerminal == null)
            return;
        _searchIndex = (_searchIndex + direction + _searchMatches.Count) % _searchMatches.Count;
        _searchTerminal.SetCurrentSearchHighlight(_searchIndex);
        _searchTerminal.RevealAbsLine(_searchMatches[_searchIndex].AbsLine);
        UpdateSearchStatus();
    }
}
