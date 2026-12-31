namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>A search match in a pane: absolute line (<c>LinesEvicted</c> + index into scrollback + screen), cell column, length in cells.</summary>
public readonly record struct SearchHighlight(long AbsLine, int Column, int Length);

// Search highlights (in-pane search, "search all panes" navigation) and RevealLine (port of the
// WPF TerminalControl.SearchReveal). Matches are kept in absolute lines, so they stay on their
// text while output streams and the scrollback is trimmed; they are mapped to view rows while
// BuildFrame holds the lock, and only when the view or the matches changed (the sets are reused:
// no per-frame allocation).
public sealed partial class TerminalView
{
    private readonly List<SearchHighlight> _searchHits = [];
    private int _searchCurrent = -1;
    private int _searchVersion;
    private (int Version, long Top, bool Mapped, int Hidden, int Rows, int Cols) _searchMappedFor = (-1, 0, false, 0, 0, 0);
    private readonly HashSet<(int Row, int Col)> _searchSet = [];
    private readonly HashSet<(int Row, int Col)> _currentSet = [];

    /// <summary>Highlights <paramref name="hits"/>; <paramref name="current"/> (index, or -1) gets the current-match color.</summary>
    public void SetSearchHighlights(IReadOnlyList<SearchHighlight> hits, int current)
    {
        _searchHits.Clear();
        _searchHits.AddRange(hits);
        _searchCurrent = current;
        _searchVersion++;
        RequestRender();
    }

    /// <summary>Moves the current-match color to another highlight (index into the last <see cref="SetSearchHighlights"/> list).</summary>
    public void SetCurrentSearchHighlight(int current)
    {
        if (current == _searchCurrent)
            return;
        _searchCurrent = current;
        _searchVersion++;
        RequestRender();
    }

    public void ClearSearchHighlights()
    {
        if (_searchHits.Count == 0 && _searchCurrent < 0)
            return;
        _searchHits.Clear();
        _searchCurrent = -1;
        _searchVersion++;
        RequestRender();
    }

    /// <summary>Current highlights (tests).</summary>
    public IReadOnlyList<SearchHighlight> SearchHighlights => _searchHits;
    public int CurrentSearchHighlight => _searchCurrent;

    /// <summary>
    /// Scrolls so that <paramref name="line"/> (index into scrollback + screen: scrollback line i
    /// for i &lt; ScrollbackCount, then screen rows, as in <c>TerminalBuffer.CopyText</c>) is
    /// visible about a third from the top, and highlights <paramref name="length"/> cells from
    /// <paramref name="column"/> as the current search match. Returns the view row it landed on,
    /// or -1 without a session.
    /// </summary>
    public int RevealLine(int line, int column, int length)
    {
        if (_session == null)
            return -1;
        long evicted;
        using (_session.LockForRead())
            evicted = _session.Buffer.LinesEvicted;
        int row = RevealAbsLine(evicted + line);
        SetSearchHighlights([new SearchHighlight(evicted + line, Math.Max(0, column), Math.Max(1, length))], 0);
        return row;
    }

    /// <summary>Scrolls an absolute line into view (a third from the top; screen lines show the live view). Returns its view row.</summary>
    public int RevealAbsLine(long absLine)
    {
        if (_session == null)
            return -1;
        int scrollbackCount;
        long line;
        using (_session.LockForRead())
        {
            scrollbackCount = _session.Buffer.ScrollbackCount;
            line = absLine - _session.Buffer.LinesEvicted;
        }

        int rows = Math.Max(1, _rows);
        long viewStart = line - rows / 3;
        int offset = (int)Math.Clamp(viewStart - scrollbackCount, -scrollbackCount, 0);
        // A screen row is shown from the live view; only scroll back for history lines.
        if (line >= scrollbackCount)
            offset = 0;

        _scrollOffset = offset;
        _followOutput = offset == 0;
        _lastScrollbackCount = scrollbackCount;
        RequestRender();
        return (int)(line - (scrollbackCount + offset));
    }

    /// <summary>Maps the highlights to view rows for this frame (lock held, after the viewport copy).</summary>
    private void MapSearchHighlights()
    {
        var rowAbs = _blocks.RowAbs;
        long top = rowAbs.Length > 0 ? rowAbs[0] : -1;
        var key = (_searchVersion, top, _blocks.RowMapActive, _blocks.Hidden.Count, _rows, _cols);
        if (key == _searchMappedFor)
            return;
        _searchMappedFor = key;
        _searchSet.Clear();
        _currentSet.Clear();
        if (_searchHits.Count == 0 || rowAbs.Length == 0)
            return;

        for (int i = 0; i < _searchHits.Count; i++)
        {
            var hit = _searchHits[i];
            int row = RowOfAbs(rowAbs, hit.AbsLine);
            if (row < 0)
                continue;
            var set = i == _searchCurrent ? _currentSet : _searchSet;
            int end = Math.Min(_cols, hit.Column + hit.Length);
            for (int c = Math.Max(0, hit.Column); c < end; c++)
                set.Add((row, c));
        }
    }

    private int RowOfAbs(ReadOnlySpan<long> rowAbs, long abs)
    {
        if (!_blocks.RowMapActive)
        {
            long row = abs - rowAbs[0];
            return rowAbs[0] >= 0 && row >= 0 && row < rowAbs.Length && rowAbs[(int)row] == abs ? (int)row : -1;
        }
        for (int r = 0; r < rowAbs.Length; r++)
            if (rowAbs[r] == abs && !_blocks.IsPlaceholderRow(r))
                return r;
        return -1;
    }
}
