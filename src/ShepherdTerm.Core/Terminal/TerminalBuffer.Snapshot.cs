using System.Text;

namespace ShepherdTerm.Core.Terminal;

// Snapshots (restore across restarts / reattach) and text copies for search.
public partial class TerminalBuffer
{
    /// <summary>
    /// Creates a snapshot of scrollback and visible rows: text plus compact style runs
    /// (see <see cref="SnapshotStyleCodec"/>). Used for restoring terminal context across app
    /// restarts and daemon reattach.
    /// </summary>
    public TerminalBufferSnapshot CreateSnapshot(int maxScrollbackLines = 3000)
    {
        lock (SyncRoot)
            return CreateSnapshotCore(maxScrollbackLines);
    }

    private TerminalBufferSnapshot CreateSnapshotCore(int maxScrollbackLines)
    {
        var snapshot = new TerminalBufferSnapshot
        {
            Cols = Cols,
            Rows = Rows,
            CursorRow = CursorRow,
            CursorCol = CursorCol,
        };

        var encoder = new SnapshotStyleCodec.Encoder();
        var scrollbackStyles = new List<string>();
        var screenStyles = new List<string>(Rows);

        int scrollbackStart = Math.Max(0, _scrollback.Count - Math.Max(0, maxScrollbackLines));
        for (int i = scrollbackStart; i < _scrollback.Count; i++)
        {
            var line = _scrollback[i];
            snapshot.ScrollbackLines.Add(LineToText(line));
            scrollbackStyles.Add(encoder.EncodeLine(line));
        }

        var row = new TerminalCell[Cols];
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
                row[c] = _cells[r, c];
            snapshot.ScreenLines.Add(LineToText(row));
            screenStyles.Add(encoder.EncodeLine(row));
        }

        if (encoder.Any)
        {
            snapshot.StyleTable = encoder.Table;
            snapshot.ScrollbackStyles = scrollbackStyles;
            snapshot.ScreenStyles = screenStyles;
        }

        return snapshot;
    }

    /// <summary>
    /// Restores a previously captured snapshot: the text, and colors/attributes when the snapshot
    /// has them (older snapshots restore as plain text).
    /// </summary>
    public void RestoreSnapshot(TerminalBufferSnapshot snapshot)
    {
        if (snapshot == null) return;

        var table = snapshot.HasStyles ? SnapshotStyleCodec.ParseTable(snapshot.StyleTable) : null;

        _scrollback.Clear();
        for (int i = 0; i < snapshot.ScrollbackLines.Count; i++)
            _scrollback.Add(TextToLine(snapshot.ScrollbackLines[i], Cols, StyleAt(snapshot.ScrollbackStyles, i), table));

        Clear();

        int rowCount = Math.Min(Rows, snapshot.ScreenLines.Count);
        for (int row = 0; row < rowCount; row++)
        {
            var line = TextToLine(snapshot.ScreenLines[row], Cols, StyleAt(snapshot.ScreenStyles, row), table);
            for (int col = 0; col < Cols; col++)
                _cells[row, col] = line[col];
        }

        CursorRow = Math.Clamp(snapshot.CursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(snapshot.CursorCol, 0, Cols - 1);
        _wrapPending = false;
        ResetScrollRegion();
        MarkAllDirty();
        RaiseContentChanged();
    }

    private static string? StyleAt(List<string>? styles, int index) =>
        styles != null && index < styles.Count ? styles[index] : null;

    private static string LineToText(TerminalCell[] line)
    {
        var sb = new StringBuilder(line.Length);
        foreach (var cell in line)
            AppendCellText(sb, cell);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Lays out text into a row of cells, re-measuring code point widths so wide chars take
    /// two cells (unless the style string overrides a width), surrogate pairs stay together and
    /// combining marks attach to their base, then applies the style runs per column.
    /// </summary>
    private static TerminalCell[] TextToLine(string? text, int cols, string? styleText = null, TerminalAttribute[]? table = null)
    {
        var line = new TerminalCell[cols];
        for (int i = 0; i < cols; i++)
            line[i] = TerminalCell.Empty;

        var decoded = table != null
            ? SnapshotStyleCodec.DecodeLine(styleText, cols, table.Length)
            : default;

        if (!string.IsNullOrEmpty(text))
            LayOutText(text, line, decoded.WidthOverrides);

        if (decoded.StyleIndexes is { } styles)
        {
            for (int c = 0; c < cols; c++)
            {
                if (styles[c] != 0)
                    line[c].Attribute = table![styles[c]];
            }
        }

        return line;
    }

    private static void LayOutText(string text, TerminalCell[] line, Dictionary<int, int>? widthOverrides)
    {
        int cols = line.Length;
        int col = 0;
        int lastCol = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char hi = text[i];
            char lo = '\0';
            int cp = hi;
            if (char.IsHighSurrogate(hi) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                lo = text[++i];
                cp = char.ConvertToUtf32(hi, lo);
            }
            else if (char.IsSurrogate(hi))
            {
                continue;
            }

            int width = CharWidth.Of(cp);
            if (width == 0)
            {
                if (lastCol >= 0)
                {
                    string extra = lo == '\0' ? hi.ToString() : new string([hi, lo]);
                    line[lastCol].Combining = line[lastCol].Combining == null ? extra : line[lastCol].Combining + extra;
                }
                continue;
            }

            if (widthOverrides != null && widthOverrides.TryGetValue(col, out int forced))
                width = forced;

            if (col + width > cols)
                break;

            line[col] = new TerminalCell
            {
                Character = hi,
                LowSurrogate = lo,
                Attribute = TerminalAttribute.Default,
                IsDirty = true,
                Width = width,
            };
            if (width == 2)
            {
                line[col + 1] = new TerminalCell
                {
                    Character = '\0',
                    Attribute = TerminalAttribute.Default,
                    IsDirty = true,
                    Width = 0,
                };
            }

            lastCol = col;
            col += width;
        }
    }

    /// <summary>
    /// Copies the text of every scrollback line and screen row, one char per cell (same scheme as
    /// <see cref="UrlDetector.GetRowText"/>, so string index == column), trailing blanks trimmed.
    /// Takes <see cref="SyncRoot"/> only for the copy: callers search the result without the lock.
    /// Line i is scrollback line i for i &lt; ScrollbackCount, then screen row i - ScrollbackCount.
    /// </summary>
    public BufferTextCopy CopyText()
    {
        lock (SyncRoot)
        {
            int sbCount = _scrollback.Count;
            int rows = _cells.GetLength(0);
            int cols = _cells.GetLength(1);
            var lines = new string[sbCount + rows];
            var chars = new char[Math.Max(cols, 1)];

            for (int i = 0; i < sbCount; i++)
            {
                var line = _scrollback[i];
                if (chars.Length < line.Length)
                    chars = new char[line.Length];
                lines[i] = RowText(line, chars);
            }

            var row = new TerminalCell[cols];
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                    row[c] = _cells[r, c];
                lines[sbCount + r] = RowText(row, chars);
            }

            return new BufferTextCopy(lines, sbCount);
        }
    }

    private static string RowText(TerminalCell[] cells, char[] chars)
    {
        int len = 0;
        for (int c = 0; c < cells.Length; c++)
        {
            ref readonly var cell = ref cells[c];
            char ch = cell.Character;
            if (ch == '\0')
            {
                ch = ' ';
                if (cell.Width == 0 && c > 0)
                {
                    ref readonly var prev = ref cells[c - 1];
                    if (prev.Width == 2 && prev.Character != '\0')
                        ch = prev.LowSurrogate != '\0' ? prev.LowSurrogate : UrlDetector.WideContinuation;
                }
            }
            chars[c] = ch;
            if (ch != ' ')
                len = c + 1;
        }
        return len == 0 ? "" : new string(chars, 0, len);
    }
}

/// <summary>
/// Text of a buffer copied under its lock by <see cref="TerminalBuffer.CopyText"/>: one string
/// per line (one char per cell), scrollback first.
/// </summary>
public sealed record BufferTextCopy(string[] Lines, int ScrollbackCount);
