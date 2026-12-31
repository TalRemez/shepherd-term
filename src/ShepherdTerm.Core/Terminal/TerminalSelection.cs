using System.Text;

namespace ShepherdTerm.Core.Terminal;

public struct SelectionPoint
{
    public int Row;
    public int Col;

    public SelectionPoint(int row, int col)
    {
        Row = row;
        Col = col;
    }
}

/// <summary>
/// Manages text selection in the terminal buffer.
/// Supports click-to-start, drag-to-extend, double-click word select,
/// triple-click line select, and copy-to-clipboard.
/// </summary>
public class TerminalSelection
{
    private SelectionPoint? _start;
    private SelectionPoint? _end;

    public bool HasSelection => _start.HasValue && _end.HasValue;
    public SelectionPoint? Start => _start;
    public SelectionPoint? End => _end;

    public event Action? SelectionChanged;

    public void StartSelection(int row, int col)
    {
        _start = new SelectionPoint(row, col);
        _end = new SelectionPoint(row, col);
        SelectionChanged?.Invoke();
    }

    public void ExtendSelection(int row, int col)
    {
        if (!_start.HasValue) return;
        // A drag reports every mouse move; only a new end cell changes what is drawn.
        if (_end is { } end && end.Row == row && end.Col == col) return;
        _end = new SelectionPoint(row, col);
        SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        // Called on every keystroke: with nothing selected there is nothing to redraw.
        if (!_start.HasValue && !_end.HasValue) return;
        _start = null;
        _end = null;
        SelectionChanged?.Invoke();
    }

    /// <summary>
    /// Gets the normalized selection range (start before end).
    /// </summary>
    public (SelectionPoint start, SelectionPoint end)? GetNormalizedRange()
    {
        if (!_start.HasValue || !_end.HasValue) return null;

        var s = _start.Value;
        var e = _end.Value;

        if (s.Row > e.Row || (s.Row == e.Row && s.Col > e.Col))
            (s, e) = (e, s);

        return (s, e);
    }

    /// <summary>
    /// Tests whether a cell is within the current selection.
    /// </summary>
    public bool IsSelected(int row, int col)
    {
        var range = GetNormalizedRange();
        if (!range.HasValue) return false;

        var (s, e) = range.Value;

        if (row < s.Row || row > e.Row) return false;
        if (row == s.Row && row == e.Row) return col >= s.Col && col <= e.Col;
        if (row == s.Row) return col >= s.Col;
        if (row == e.Row) return col <= e.Col;
        return true;
    }

    /// <summary>
    /// Extracts selected text from the terminal buffer.
    /// scrollOffset is negative when scrolled back into history, 0 at bottom.
    /// A selection boundary on a wide char's continuation cell includes the whole glyph.
    /// </summary>
    public string GetSelectedText(TerminalBuffer buffer, int scrollOffset = 0)
    {
        int viewStartLine = buffer.ScrollbackCount + scrollOffset;
        return GetSelectedText(buffer, visRow => viewStartLine + visRow);
    }

    /// <summary>
    /// Extracts selected text when view rows are not contiguous buffer lines (collapsed command
    /// blocks): <paramref name="visualRowToLine"/> maps a view row to its virtual line (scrollback
    /// first, then the screen), or a negative value for rows that show no buffer line (placeholders).
    /// </summary>
    public string GetSelectedText(TerminalBuffer buffer, Func<int, int> visualRowToLine)
    {
        var range = GetNormalizedRange();
        if (!range.HasValue) return "";

        var (s, e) = range.Value;
        var sb = new StringBuilder();

        for (int visRow = s.Row; visRow <= e.Row; visRow++)
        {
            int virtualLine = visualRowToLine(visRow);
            if (virtualLine < 0)
                continue;

            int startCol = visRow == s.Row ? s.Col : 0;
            int endCol = visRow == e.Row ? e.Col : buffer.Cols - 1;
            startCol = Math.Max(startCol, 0);

            // Starting on the right half of a wide char selects that char.
            if (startCol > 0 && startCol < buffer.Cols && IsContinuation(buffer, virtualLine, startCol))
                startCol--;

            for (int col = startCol; col <= endCol && col < buffer.Cols; col++)
                TerminalBuffer.AppendCellText(sb, GetCell(buffer, virtualLine, col));

            // Trim trailing spaces on each line
            if (visRow < e.Row)
            {
                while (sb.Length > 0 && sb[^1] == ' ')
                    sb.Length--;
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Cell at a virtual line (scrollback lines first, then the screen).</summary>
    private static TerminalCell GetCell(TerminalBuffer buffer, int virtualLine, int col)
    {
        int scrollbackCount = buffer.ScrollbackCount;
        if (virtualLine < scrollbackCount)
        {
            var line = buffer.GetScrollbackLine(virtualLine);
            return (line != null && col >= 0 && col < line.Length) ? line[col] : TerminalCell.Empty;
        }

        int bufferRow = virtualLine - scrollbackCount;
        if (bufferRow >= 0 && bufferRow < buffer.Rows && col >= 0 && col < buffer.Cols)
            return buffer.CellAt(bufferRow, col);
        return TerminalCell.Empty;
    }

    /// <summary>True when the cell is the right half of a wide character.</summary>
    private static bool IsContinuation(TerminalBuffer buffer, int virtualLine, int col)
    {
        if (col <= 0) return false;
        var cell = GetCell(buffer, virtualLine, col);
        return cell.Width == 0 && cell.Character == '\0' && GetCell(buffer, virtualLine, col - 1).Width == 2;
    }

    private static bool IsWordCell(TerminalCell cell)
    {
        char ch = cell.Character;
        if (ch == '\0' || ch == ' ')
            return false;
        if (ch == '_' || ch == '-')
            return true;
        if (char.IsHighSurrogate(ch) && char.IsLowSurrogate(cell.LowSurrogate))
            return Rune.IsLetterOrDigit(new Rune(ch, cell.LowSurrogate));
        return char.IsLetterOrDigit(ch);
    }

    /// <summary>
    /// Selects the word at the given position (double-click behavior).
    /// row is a visual screen row; scrollOffset converts to buffer/scrollback coordinates.
    /// Wide-char continuation cells belong to the char on their left, so CJK words select whole.
    /// </summary>
    public void SelectWord(TerminalBuffer buffer, int row, int col, int scrollOffset = 0)
    {
        if (col < 0 || col >= buffer.Cols) return;

        int virtualLine = buffer.ScrollbackCount + scrollOffset + row;

        bool IsWordAt(int c) => IsContinuation(buffer, virtualLine, c)
            ? IsWordCell(GetCell(buffer, virtualLine, c - 1))
            : IsWordCell(GetCell(buffer, virtualLine, c));

        if (!IsWordAt(col))
        {
            // Still select the whole glyph when clicking either half of a wide non-word char.
            int s0 = IsContinuation(buffer, virtualLine, col) ? col - 1 : col;
            int e0 = col + 1 < buffer.Cols && IsContinuation(buffer, virtualLine, col + 1) ? col + 1 : col;
            _start = new SelectionPoint(row, s0);
            _end = new SelectionPoint(row, e0);
            SelectionChanged?.Invoke();
            return;
        }

        int startCol = col;
        int endCol = col;

        while (startCol > 0 && IsWordAt(startCol - 1))
            startCol--;

        while (endCol < buffer.Cols - 1 && IsWordAt(endCol + 1))
            endCol++;

        _start = new SelectionPoint(row, startCol);
        _end = new SelectionPoint(row, endCol);
        SelectionChanged?.Invoke();
    }

    /// <summary>
    /// Selects the entire line (triple-click behavior).
    /// </summary>
    public void SelectLine(int row, int cols)
    {
        _start = new SelectionPoint(row, 0);
        _end = new SelectionPoint(row, cols - 1);
        SelectionChanged?.Invoke();
    }

    /// <summary>
    /// Selects all content in the terminal buffer.
    /// </summary>
    public void SelectAll(int rows, int cols)
    {
        _start = new SelectionPoint(0, 0);
        _end = new SelectionPoint(rows - 1, cols - 1);
        SelectionChanged?.Invoke();
    }
}
