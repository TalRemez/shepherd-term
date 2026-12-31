namespace ShepherdTerm.Controls;

// "Search all panes" navigation: scroll a line into view and highlight the match with the
// in-pane search highlight.
public partial class TerminalControl
{
    /// <summary>
    /// Scrolls so that <paramref name="line"/> (index into scrollback + screen: scrollback line i
    /// for i &lt; ScrollbackCount, then screen rows) is visible about a third from the top, and
    /// highlights <paramref name="length"/> cells from <paramref name="column"/> as the current
    /// search match. Returns the view row it landed on, or -1 without a session.
    /// </summary>
    public int RevealLine(int line, int column, int length)
    {
        if (_session == null)
            return -1;

        int scrollbackCount;
        using (_session.LockForRead())
            scrollbackCount = _session.Buffer.ScrollbackCount;

        int rows = Math.Max(1, _rows);
        int viewStart = line - rows / 3;
        int offset = Math.Clamp(viewStart - scrollbackCount, -scrollbackCount, 0);
        // A screen row is shown from the live view; only scroll back for history lines.
        if (line >= scrollbackCount)
            offset = 0;

        _scrollOffset = offset;
        _followOutput = offset == 0;
        _lastScrollbackCount = scrollbackCount;

        int visRow = line - (scrollbackCount + offset);
        SetSearchHighlights([(visRow, Math.Max(0, column), Math.Max(1, length))], 0);
        return visRow;
    }

    /// <summary>Current scroll offset (0 = live, negative = lines into history). For tests.</summary>
    internal int ScrollOffsetForTests => _scrollOffset;
}
