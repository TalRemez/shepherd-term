using System.Text;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// Manages the terminal cell grid, cursor state, scrollback buffer,
/// and scroll regions. This is the core data structure that the VT parser
/// operates on and the renderer reads from.
/// </summary>
public partial class TerminalBuffer
{
    // One array per screen row (all Cols long), so scrolling moves row references instead of
    // copying cells, and a row scrolled off the top goes to the scrollback as is.
    private TerminalCell[][] _cells;
    private readonly ScrollbackBuffer<TerminalCell[]> _scrollback;
    private readonly int _maxScrollback;

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int CursorRow { get; set; }
    public int CursorCol { get; set; }
    public bool CursorVisible { get; set; } = true;

    /// <summary>
    /// Cursor shape requested via DECSCUSR (CSI Ps SP q): 0/1 blinking block, 2 steady block,
    /// 3 blinking underline, 4 steady underline, 5 blinking bar, 6 steady bar.
    /// </summary>
    public int CursorStyle { get; set; }

    // Scroll region (inclusive, 0-based)
    public int ScrollTop { get; private set; }
    public int ScrollBottom { get; private set; }

    // Saved cursor state (DECSC / DECRC)
    private int _savedCursorRow;
    private int _savedCursorCol;
    // Must start as Default: default(TerminalAttribute) means explicit black-on-black.
    private TerminalAttribute _savedAttribute = TerminalAttribute.Default;
    private bool _savedOriginMode;
    private bool _savedG0Graphics;
    private bool _savedG1Graphics;
    private bool _savedShiftOut;

    // Current writing attribute
    public TerminalAttribute CurrentAttribute { get; set; } = TerminalAttribute.Default;

    // Mode flags
    public bool OriginMode { get; set; }
    public bool AutoWrapMode { get; set; } = true;
    public bool InsertMode { get; set; }
    public bool ApplicationCursorKeys { get; set; }
    public bool BracketedPasteMode { get; set; }
    public bool IsAlternateScreen { get; private set; }

    // Mouse tracking modes
    public bool MouseTrackingNormal { get; set; }    // Mode 1000: button events
    public bool MouseTrackingButton { get; set; }    // Mode 1002: button + motion while pressed
    public bool MouseTrackingAny { get; set; }       // Mode 1003: all motion
    public bool MouseSgrExtended { get; set; }       // Mode 1006: SGR extended coordinates
    public bool MouseEnabled => MouseTrackingNormal || MouseTrackingButton || MouseTrackingAny;

    // Character sets: G0/G1 can each be ASCII or DEC Special Graphics; SO/SI select G1/G0.
    private bool _g0Graphics;
    private bool _g1Graphics;
    private bool _shiftOut;

    private bool _wrapPending;
    private char _pendingHighSurrogate;

    // Last printed graphic character (for REP).
    private char _lastPrintedHigh;
    private char _lastPrintedLow;

    // Tab stops, one flag per column.
    private bool[] _tabStops;

    // Alternate screen buffer state
    private TerminalCell[][]? _savedMainCells;
    private List<TerminalCell[]>? _savedMainScrollbackList;
    private int _savedMainCursorRow;
    private int _savedMainCursorCol;
    private TerminalAttribute _savedMainAttribute = TerminalAttribute.Default;

    /// <summary>
    /// Lock that guards this buffer's state. <see cref="TerminalSession"/> holds it while parsing
    /// output; readers on other threads must hold it too (or use <see cref="CopyViewport"/>,
    /// <see cref="ExportPlainText"/>, <see cref="CreateSnapshot"/>, which take it themselves).
    /// Monitor locks are re-entrant, so taking it again while already held is fine.
    /// </summary>
    public object SyncRoot { get; } = new();

    // Threads blocked in LockForRead. Monitor is not fair: the output thread re-takes the lock
    // right after releasing it, so it checks this between parse slices and steps aside.
    private int _readersWaiting;

    /// <summary>True while another thread waits in <see cref="LockForRead"/>.</summary>
    internal bool HasWaitingReaders => Volatile.Read(ref _readersWaiting) > 0;

    /// <summary>
    /// Takes <see cref="SyncRoot"/> like <c>lock</c>, but tells the output-parsing thread that a
    /// reader is waiting so it yields between parse slices instead of re-taking the lock first.
    /// Use from UI-thread readers: <c>using (buffer.LockForRead()) { ... }</c>.
    /// </summary>
    public ReadLock LockForRead()
    {
        if (Monitor.TryEnter(SyncRoot))
            return new ReadLock(SyncRoot);

        Interlocked.Increment(ref _readersWaiting);
        try
        {
            Monitor.Enter(SyncRoot);
        }
        finally
        {
            Interlocked.Decrement(ref _readersWaiting);
        }
        return new ReadLock(SyncRoot);
    }

    /// <summary>Holds <see cref="SyncRoot"/> until disposed (see <see cref="LockForRead"/>).</summary>
    public readonly struct ReadLock(object syncRoot) : IDisposable
    {
        public void Dispose() => Monitor.Exit(syncRoot);
    }

    public int ScrollbackCount => _scrollback.Count;
    public int TotalLines => Rows + _scrollback.Count;

    // Main-screen lines dropped from the top of the scrollback so far (capacity trimming, ED 3,
    // clear). Absolute line numbers (see LinesEvicted) stay stable while lines scroll and age out.
    private long _linesEvicted;

    /// <summary>
    /// Absolute line number of main-screen scrollback line 0: lines are numbered once, when they
    /// first exist, and keep their number while they scroll into history (scrollback index
    /// <c>i</c> = absolute <c>LinesEvicted + i</c>, screen row <c>r</c> = <c>LinesEvicted +
    /// ScrollbackCount + r</c>). Lines below it were evicted. Only meaningful on the main screen.
    /// Read under <see cref="SyncRoot"/>.
    /// </summary>
    public long LinesEvicted => _linesEvicted;

    /// <summary>
    /// Appends a main-screen line to the scrollback. Returns the line the full ring dropped to
    /// make room (its array can be reused for a new screen row), or null.
    /// </summary>
    private TerminalCell[]? AddScrollbackLine(TerminalCell[] line)
    {
        if (_scrollback.Count == _scrollback.Capacity)
            _linesEvicted++;
        return _scrollback.Add(line, out var dropped) ? dropped : null;
    }

    private void EvictAllScrollback()
    {
        if (!IsAlternateScreen)
            _linesEvicted += _scrollback.Count;
        _scrollback.Clear();
    }

    public event Action? ContentChanged;

    public TerminalBuffer(int cols, int rows, int maxScrollback = 10_000)
    {
        Cols = Math.Max(1, cols);
        Rows = Math.Max(1, rows);
        _maxScrollback = maxScrollback;
        _scrollback = new ScrollbackBuffer<TerminalCell[]>(maxScrollback);
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
        _cells = NewGrid(Rows, Cols);
        _tabStops = new bool[Cols];
        ResetTabStops();
        Clear();
    }

    public void Clear()
    {
        for (int r = 0; r < Rows; r++)
            Array.Fill(_cells[r], TerminalCell.Empty);
    }

    private static TerminalCell[][] NewGrid(int rows, int cols)
    {
        var grid = new TerminalCell[rows][];
        for (int r = 0; r < rows; r++)
            grid[r] = new TerminalCell[cols];
        return grid;
    }

    /// <summary>
    /// Clears the visible screen and the scrollback (UI "clear" command).
    /// </summary>
    public void ClearScreenAndScrollback()
    {
        Clear();
        EvictAllScrollback();
        RaiseContentChanged();
    }

    public ref TerminalCell CellAt(int row, int col)
    {
        row = Math.Clamp(row, 0, _cells.Length - 1);
        var line = _cells[row];
        col = Math.Clamp(col, 0, line.Length - 1);
        return ref line[col];
    }

    public TerminalCell[] GetLine(int row)
    {
        int safeRow = Math.Clamp(row, 0, _cells.Length - 1);
        return (TerminalCell[])_cells[safeRow].Clone();
    }

    public TerminalCell[]? GetScrollbackLine(int index)
    {
        if (index < 0 || index >= _scrollback.Count) return null;
        return _scrollback[index];
    }

    public void SetChar(int row, int col, char ch, TerminalAttribute attr)
    {
        if (row < 0 || row >= Rows || col < 0 || col >= Cols) return;
        _cells[row][col] = new TerminalCell
        {
            Character = ch,
            Attribute = attr,
            IsDirty = true,
            Width = 1,
        };
    }

    // ------------------------------------------------------------------------------------
    // Character sets
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Designates a character set into G0 (<paramref name="g"/> = 0) or G1 (1).
    /// '0' selects DEC Special Graphics (line drawing); anything else ('B', 'A', ...) selects ASCII.
    /// </summary>
    public void DesignateCharset(int g, char designator)
    {
        bool graphics = designator == '0';
        if (g == 0)
            _g0Graphics = graphics;
        else if (g == 1)
            _g1Graphics = graphics;
    }

    /// <summary>SO (0x0E): invoke G1 into GL.</summary>
    public void ShiftOut() => _shiftOut = true;

    /// <summary>SI (0x0F): invoke G0 into GL.</summary>
    public void ShiftIn() => _shiftOut = false;

    private static readonly string DecSpecialGraphics =
        // 0x5F .. 0x7E
        " ◆▒␉␌␍␊°±␤␋┘┐┌└┼" +
        "⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·";

    private char MapCharset(char c)
    {
        bool graphics = _shiftOut ? _g1Graphics : _g0Graphics;
        if (graphics && c >= 0x5F && c <= 0x7E)
            return DecSpecialGraphics[c - 0x5F];
        return c;
    }

    // ------------------------------------------------------------------------------------
    // Printing
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Writes a character at the current cursor position and advances the cursor.
    /// Handles auto-wrap and insert mode.
    /// </summary>
    public void WriteChar(char c)
    {
        if (c is >= ' ' and < '\u007f' && TryPrintAsciiFast(c))
            return;

        // Code points above U+FFFF arrive as a surrogate pair; hold the high half until the low half.
        if (char.IsHighSurrogate(c))
        {
            _pendingHighSurrogate = c;
            return;
        }

        char low = '\0';
        int codepoint = c;
        if (char.IsLowSurrogate(c))
        {
            if (_pendingHighSurrogate == '\0')
                return; // orphaned low surrogate
            low = c;
            c = _pendingHighSurrogate;
            codepoint = char.ConvertToUtf32(c, low);
        }
        _pendingHighSurrogate = '\0';

        if (low == '\0')
        {
            c = MapCharset(c);
            codepoint = c;
        }

        PrintCodepoint(c, low, codepoint);
    }

    /// <summary>
    /// The common case of <see cref="PrintCodepoint"/>: a printable ASCII char (width 1, no
    /// charset mapping) over a narrow cell, cursor in bounds, no pending wrap, no insert mode.
    /// Returns false to take the general path.
    /// </summary>
    private bool TryPrintAsciiFast(char c)
    {
        int row = CursorRow, col = CursorCol;
        if (_wrapPending || InsertMode || (uint)row >= (uint)_cells.Length || (uint)col >= (uint)Cols
            || (c >= 0x5F && (_shiftOut ? _g1Graphics : _g0Graphics)))
            return false;

        ref var cell = ref _cells[row][col];
        if (cell.Width != 1)
            return false; // half of a wide char: the general path blanks the other half

        _pendingHighSurrogate = '\0';
        _lastPrintedHigh = c;
        _lastPrintedLow = '\0';
        cell = new TerminalCell
        {
            Character = c,
            Attribute = CurrentAttribute,
            IsDirty = true,
            Width = 1,
        };

        if (col + 1 >= Cols)
            _wrapPending = true;
        else
            CursorCol = col + 1;
        return true;
    }

    private void PrintCodepoint(char c, char low, int codepoint)
    {
        int width = CharWidth.Of(codepoint);
        if (width == 0)
        {
            // Combining marks, ZWJ and variation selectors attach to the preceding cell.
            AttachCombining(c, low);
            return;
        }

        if (!ClampCursorToBounds())
            return;

        _lastPrintedHigh = c;
        _lastPrintedLow = low;

        if (_wrapPending && AutoWrapMode)
        {
            CarriageReturn();
            LineFeed();
            _wrapPending = false;
        }

        // A wide char that doesn't fit at the end of the line wraps to the next line.
        if (width == 2 && CursorCol == Cols - 1)
        {
            if (Cols < 2)
            {
                width = 1;
            }
            else
            {
                ClearWideCharAt(CursorRow, CursorCol);
                _cells[CursorRow][CursorCol] = BlankCell();
                if (AutoWrapMode)
                {
                    CarriageReturn();
                    LineFeed();
                }
                else
                {
                    width = 1;
                }
            }
        }

        if (InsertMode)
            InsertBlanks(CursorRow, CursorCol, width);

        ClearWideCharAt(CursorRow, CursorCol);
        if (width == 2)
            ClearWideCharAt(CursorRow, CursorCol + 1);

        _cells[CursorRow][CursorCol] = new TerminalCell
        {
            Character = c,
            LowSurrogate = low,
            Attribute = CurrentAttribute,
            IsDirty = true,
            Width = width,
        };

        if (width == 2)
        {
            // Continuation cell: occupied by the wide char to its left.
            _cells[CursorRow][CursorCol + 1] = new TerminalCell
            {
                Character = '\0',
                Attribute = CurrentAttribute,
                IsDirty = true,
                Width = 0,
            };
        }

        if (CursorCol + width >= Cols)
        {
            CursorCol = Cols - 1;
            _wrapPending = true;
        }
        else
        {
            CursorCol += width;
        }
    }

    private void AttachCombining(char c, char low)
    {
        if (Rows <= 0 || Cols <= 0)
            return;

        int row = Math.Clamp(CursorRow, 0, Rows - 1);
        int col = _wrapPending ? Math.Clamp(CursorCol, 0, Cols - 1) : CursorCol - 1;
        if (col < 0 || col >= Cols)
            return;
        if (_cells[row][col].Width == 0 && col > 0 && _cells[row][col - 1].Width == 2)
            col--;

        ref var cell = ref _cells[row][col];
        if (cell.Width == 0)
            return;

        string extra = low == '\0' ? c.ToString() : new string([c, low]);
        cell.Combining = cell.Combining == null ? extra : cell.Combining + extra;
        cell.IsDirty = true;
    }

    /// <summary>
    /// REP (CSI Ps b): repeats the last printed graphic character.
    /// </summary>
    public void RepeatLastChar(int count)
    {
        if (_lastPrintedHigh == '\0')
            return;
        count = Math.Clamp(count, 0, Rows * Cols);
        int codepoint = _lastPrintedLow != '\0'
            ? char.ConvertToUtf32(_lastPrintedHigh, _lastPrintedLow)
            : _lastPrintedHigh;
        char hi = _lastPrintedHigh, lo = _lastPrintedLow;
        for (int i = 0; i < count; i++)
            PrintCodepoint(hi, lo, codepoint);
    }

    /// <summary>
    /// A blank cell for erase/insert/scroll operations: uses the current background (and
    /// foreground) color like xterm/Windows Terminal (background color erase), but no flags.
    /// </summary>
    private TerminalCell BlankCell() => new()
    {
        Character = ' ',
        Attribute = new TerminalAttribute
        {
            Flags = CellFlags.None,
            Foreground = CurrentAttribute.Foreground,
            Background = CurrentAttribute.Background,
        },
        IsDirty = true,
        Width = 1,
    };

    /// <summary>
    /// If the cell at (row, col) is half of a wide character, blanks the other half so a
    /// partially overwritten wide char doesn't leave a dangling glyph behind.
    /// </summary>
    private void ClearWideCharAt(int row, int col)
    {
        if (col < 0 || col >= Cols)
            return;

        var cell = _cells[row][col];
        if (cell.Width == 0 && col > 0 && _cells[row][col - 1].Width == 2)
            _cells[row][col - 1] = BlankCell();
        else if (cell.Width == 2 && col + 1 < Cols)
            _cells[row][col + 1] = BlankCell();
    }

    /// <summary>
    /// Blanks the half-cells of any wide char straddling the boundaries of [start, endExclusive),
    /// then fills the range with blanks.
    /// </summary>
    private void EraseRange(int row, int start, int endExclusive)
    {
        start = Math.Max(0, start);
        endExclusive = Math.Min(Cols, endExclusive);
        if (start >= endExclusive)
            return;

        ClearWideCharAt(row, start);
        ClearWideCharAt(row, endExclusive - 1);
        var blank = BlankCell();
        for (int c = start; c < endExclusive; c++)
            _cells[row][c] = blank;
    }

    private void FillRow(int row) => Array.Fill(_cells[row], BlankCell());

    /// <summary>
    /// Shifts cells right from <paramref name="col"/> by <paramref name="count"/>, filling with blanks
    /// and fixing up wide chars split at the insertion point or pushed off the right edge.
    /// </summary>
    private void InsertBlanks(int row, int col, int count)
    {
        count = Math.Clamp(count, 0, Cols - col);
        if (count == 0)
            return;

        // Inserting in the middle of a wide char splits it: blank both halves.
        if (_cells[row][col].Width == 0 && col > 0 && _cells[row][col - 1].Width == 2)
        {
            _cells[row][col - 1] = BlankCell();
            _cells[row][col] = BlankCell();
        }

        var line = _cells[row];
        Array.Copy(line, col, line, col + count, Cols - col - count);
        Array.Fill(line, BlankCell(), col, count);

        // A wide char whose continuation was pushed off the edge.
        if (_cells[row][Cols - 1].Width == 2)
            _cells[row][Cols - 1] = BlankCell();
    }

    /// <summary>
    /// Returns the visible text of a screen row, with wide chars and surrogate pairs intact.
    /// </summary>
    public string GetLineText(int row)
    {
        if (row < 0 || row >= Rows)
            return string.Empty;

        var sb = new StringBuilder(Cols);
        for (int col = 0; col < Cols; col++)
            AppendCellText(sb, _cells[row][col]);
        return sb.ToString();
    }

    /// <summary>
    /// Appends a cell's text: nothing for wide-char continuation cells, the full
    /// surrogate pair for supplementary characters, any combining marks, and a space for empty cells.
    /// </summary>
    public static void AppendCellText(StringBuilder sb, TerminalCell cell)
    {
        if (cell.Width == 0 && cell.Character == '\0')
            return;

        sb.Append(cell.Character == '\0' ? ' ' : cell.Character);
        if (cell.LowSurrogate != '\0')
            sb.Append(cell.LowSurrogate);
        if (cell.Combining != null)
            sb.Append(cell.Combining);
    }

    public void WriteString(string text)
    {
        foreach (var c in text)
            WriteChar(c);
    }

    // ------------------------------------------------------------------------------------
    // Line feed / scrolling
    // ------------------------------------------------------------------------------------

    public void CarriageReturn()
    {
        CursorCol = 0;
        _wrapPending = false;
    }

    public void LineFeed()
    {
        _wrapPending = false;
        if (CursorRow == ScrollBottom)
        {
            ScrollUp(1);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
    }

    public void ReverseLineFeed()
    {
        _wrapPending = false;
        if (CursorRow == ScrollTop)
        {
            ScrollDown(1);
        }
        else if (CursorRow > 0)
        {
            CursorRow--;
        }
    }

    public void NewLine()
    {
        CarriageReturn();
        LineFeed();
    }

    /// <summary>
    /// Scrolls the scroll region up by the given number of lines.
    /// Lines scrolled out of the top go to scrollback if the region starts at the top of
    /// the main screen (the alternate screen has no scrollback).
    /// </summary>
    public void ScrollUp(int lines = 1)
    {
        int height = ScrollBottom - ScrollTop + 1;
        lines = Math.Clamp(lines, 0, height);
        if (ScrollTop == 0 && !IsAlternateScreen)
        {
            // Each line leaves through the scrollback: the row array itself moves there, and the
            // line the full scrollback drops (if any) is reused as the new bottom row.
            for (int n = 0; n < lines; n++)
            {
                var top = _cells[0];
                Array.Copy(_cells, 1, _cells, 0, ScrollBottom);
                var recycled = AddScrollbackLine(top);
                _cells[ScrollBottom] = recycled != null && recycled.Length == Cols ? recycled : new TerminalCell[Cols];
                FillRow(ScrollBottom);
            }
        }
        else
        {
            RotateRowsUp(ScrollTop, ScrollBottom, lines);
        }

        RaiseContentChanged();
    }

    /// <summary>
    /// Scrolls the scroll region down by the given number of lines.
    /// </summary>
    public void ScrollDown(int lines = 1)
    {
        int height = ScrollBottom - ScrollTop + 1;
        lines = Math.Clamp(lines, 0, height);
        RotateRowsDown(ScrollTop, ScrollBottom, lines);
        RaiseContentChanged();
    }

    /// <summary>
    /// Moves rows [top + count, bottom] up to <paramref name="top"/> and blanks the
    /// <paramref name="count"/> rows freed at the bottom, reusing the arrays of the rows that
    /// dropped out (nothing goes to the scrollback).
    /// </summary>
    private void RotateRowsUp(int top, int bottom, int count)
    {
        if (count <= 0)
            return;
        RotateLeft(_cells, top, bottom - top + 1, count);
        for (int r = bottom - count + 1; r <= bottom; r++)
            FillRow(r);
    }

    /// <summary>Moves rows [top, bottom - count] down by <paramref name="count"/> and blanks the rows freed at the top.</summary>
    private void RotateRowsDown(int top, int bottom, int count)
    {
        if (count <= 0)
            return;
        int length = bottom - top + 1;
        RotateLeft(_cells, top, length, length - count);
        for (int r = top; r < top + count; r++)
            FillRow(r);
    }

    // Rotates rows [start, start + length) left by k in place (three reversals, no allocation).
    private static void RotateLeft(TerminalCell[][] rows, int start, int length, int k)
    {
        k %= length;
        if (k == 0)
            return;
        Array.Reverse(rows, start, k);
        Array.Reverse(rows, start + k, length - k);
        Array.Reverse(rows, start, length);
    }

    // ------------------------------------------------------------------------------------
    // Erase / insert / delete
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Erases parts of the display.
    /// 0 = cursor to end, 1 = start to cursor, 2 = all, 3 = scrollback only
    /// </summary>
    public void EraseInDisplay(int mode)
    {
        if (!ClampCursorToBounds())
            return;

        switch (mode)
        {
            case 0: // Cursor to end
                EraseRange(CursorRow, CursorCol, Cols);
                for (int r = CursorRow + 1; r < Rows; r++)
                    FillRow(r);
                break;
            case 1: // Start to cursor
                for (int r = 0; r < CursorRow; r++)
                    FillRow(r);
                EraseRange(CursorRow, 0, CursorCol + 1);
                break;
            case 2: // All
                for (int r = 0; r < Rows; r++)
                    FillRow(r);
                break;
            case 3: // Scrollback only (xterm)
                EvictAllScrollback();
                break;
        }

        RaiseContentChanged();
    }

    /// <summary>
    /// Erases parts of the current line.
    /// 0 = cursor to end, 1 = start to cursor, 2 = entire line
    /// </summary>
    public void EraseInLine(int mode)
    {
        if (!ClampCursorToBounds())
            return;

        switch (mode)
        {
            case 0:
                EraseRange(CursorRow, CursorCol, Cols);
                break;
            case 1:
                EraseRange(CursorRow, 0, CursorCol + 1);
                break;
            case 2:
                FillRow(CursorRow);
                break;
        }

        RaiseContentChanged();
    }

    public void EraseChars(int count)
    {
        if (!ClampCursorToBounds())
            return;

        count = Math.Clamp(count, 1, Cols);
        EraseRange(CursorRow, CursorCol, CursorCol + count);
        RaiseContentChanged();
    }

    private bool CursorInScrollRegion => CursorRow >= ScrollTop && CursorRow <= ScrollBottom;

    public void InsertLines(int count)
    {
        if (!ClampCursorToBounds() || !CursorInScrollRegion)
            return;

        count = Math.Clamp(count, 0, ScrollBottom - CursorRow + 1);
        RotateRowsDown(CursorRow, ScrollBottom, count);

        CursorCol = 0;
        _wrapPending = false;
        RaiseContentChanged();
    }

    public void DeleteLines(int count)
    {
        if (!ClampCursorToBounds() || !CursorInScrollRegion)
            return;

        count = Math.Clamp(count, 0, ScrollBottom - CursorRow + 1);
        RotateRowsUp(CursorRow, ScrollBottom, count);

        CursorCol = 0;
        _wrapPending = false;
        RaiseContentChanged();
    }

    public void InsertChars(int count)
    {
        if (!ClampCursorToBounds())
            return;

        InsertBlanks(CursorRow, CursorCol, Math.Max(0, count));
        _wrapPending = false;
        RaiseContentChanged();
    }

    public void DeleteChars(int count)
    {
        if (!ClampCursorToBounds())
            return;

        int row = CursorRow, col = CursorCol;
        count = Math.Clamp(count, 0, Cols - col);
        if (count == 0)
            return;

        // Deleting from the middle of a wide char: blank both halves.
        if (_cells[row][col].Width == 0 && col > 0 && _cells[row][col - 1].Width == 2)
        {
            _cells[row][col - 1] = BlankCell();
            _cells[row][col] = BlankCell();
        }

        // A continuation cell whose lead gets deleted would shift in orphaned.
        if (col + count < Cols && _cells[row][col + count].Width == 0)
            _cells[row][col + count] = BlankCell();

        var line = _cells[row];
        Array.Copy(line, col + count, line, col, Cols - col - count);
        Array.Fill(line, BlankCell(), Cols - count, count);

        _wrapPending = false;
        RaiseContentChanged();
    }

    /// <summary>
    /// DECALN: fills the screen with 'E', resets the margins and homes the cursor.
    /// </summary>
    public void ScreenAlignmentTest()
    {
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
                _cells[r][c] = new TerminalCell
                {
                    Character = 'E',
                    Attribute = TerminalAttribute.Default,
                    IsDirty = true,
                    Width = 1,
                };
        ResetScrollRegion();
        OriginMode = false;
        MoveCursorTo(0, 0);
        RaiseContentChanged();
    }

    // ------------------------------------------------------------------------------------
    // Margins and cursor
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Sets the scroll region (0-based, inclusive). Values are clamped to the screen;
    /// a region with top &gt;= bottom is ignored (xterm). Does not move the cursor.
    /// </summary>
    public bool SetScrollRegion(int top, int bottom)
    {
        top = Math.Max(0, top);
        bottom = Math.Min(bottom, Rows - 1);
        if (top >= bottom)
            return false;

        ScrollTop = top;
        ScrollBottom = bottom;
        return true;
    }

    /// <summary>
    /// DECSTBM: sets the margins and homes the cursor (to the region origin in origin mode).
    /// Invalid regions are ignored.
    /// </summary>
    public void SetMargins(int top, int bottom)
    {
        if (!SetScrollRegion(top, bottom))
            return;
        HomeCursor();
    }

    public void ResetScrollRegion()
    {
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
    }

    private void HomeCursor()
    {
        CursorRow = OriginMode ? ScrollTop : 0;
        CursorCol = 0;
        _wrapPending = false;
    }

    /// <summary>Sets DECOM; setting or resetting it homes the cursor.</summary>
    public void SetOriginMode(bool enabled)
    {
        OriginMode = enabled;
        HomeCursor();
    }

    public void SaveCursor()
    {
        _savedCursorRow = CursorRow;
        _savedCursorCol = CursorCol;
        _savedAttribute = CurrentAttribute;
        _savedOriginMode = OriginMode;
        _savedG0Graphics = _g0Graphics;
        _savedG1Graphics = _g1Graphics;
        _savedShiftOut = _shiftOut;
    }

    public void RestoreCursor()
    {
        CursorRow = Math.Clamp(_savedCursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_savedCursorCol, 0, Cols - 1);
        CurrentAttribute = _savedAttribute;
        OriginMode = _savedOriginMode;
        _g0Graphics = _savedG0Graphics;
        _g1Graphics = _savedG1Graphics;
        _shiftOut = _savedShiftOut;
        _wrapPending = false;
    }

    private void ResetSavedCursor()
    {
        _savedCursorRow = 0;
        _savedCursorCol = 0;
        _savedAttribute = TerminalAttribute.Default;
        _savedOriginMode = false;
        _savedG0Graphics = false;
        _savedG1Graphics = false;
        _savedShiftOut = false;
    }

    /// <summary>
    /// DECSTR soft reset: modes, margins, SGR, charsets and saved cursor go back to defaults.
    /// Screen content and cursor position are kept.
    /// </summary>
    public void SoftReset()
    {
        CursorVisible = true;
        InsertMode = false;
        OriginMode = false;
        AutoWrapMode = true;
        ApplicationCursorKeys = false;
        ResetScrollRegion();
        CurrentAttribute = TerminalAttribute.Default;
        _g0Graphics = _g1Graphics = _shiftOut = false;
        _wrapPending = false;
        ResetSavedCursor();
    }

    /// <summary>
    /// RIS full reset: leaves the alternate screen, clears the screen, and resets all modes,
    /// tab stops, charsets and the cursor.
    /// </summary>
    public void Reset()
    {
        if (IsAlternateScreen)
            SwitchToMainScreen();

        SoftReset();
        BracketedPasteMode = false;
        MouseTrackingNormal = false;
        MouseTrackingButton = false;
        MouseTrackingAny = false;
        MouseSgrExtended = false;
        CursorStyle = 0;
        ResetTabStops();
        _pendingHighSurrogate = '\0';
        _lastPrintedHigh = _lastPrintedLow = '\0';
        Clear();
        MoveCursorTo(0, 0);
        RaiseContentChanged();
    }

    /// <summary>
    /// Switches to the alternate screen buffer (DECSET 1049).
    /// Saves main screen cells, scrollback, cursor, and attribute.
    /// </summary>
    public void SwitchToAlternateScreen()
    {
        if (IsAlternateScreen) return;

        // Save main screen state
        _savedMainCells = _cells;
        _savedMainScrollbackList = _scrollback.ToList();
        _savedMainCursorRow = CursorRow;
        _savedMainCursorCol = CursorCol;
        _savedMainAttribute = CurrentAttribute;

        // Create a fresh screen
        _cells = NewGrid(Rows, Cols);
        Clear();
        _scrollback.Clear();

        CursorRow = 0;
        CursorCol = 0;
        _wrapPending = false;
        CurrentAttribute = TerminalAttribute.Default;
        ResetScrollRegion();
        IsAlternateScreen = true;
    }

    /// <summary>
    /// Switches back to the main screen buffer (DECRST 1049).
    /// Restores saved main screen state.
    /// </summary>
    public void SwitchToMainScreen()
    {
        if (!IsAlternateScreen) return;

        // Restore main screen state
        if (_savedMainCells != null)
        {
            // Resize() keeps the saved grid in sync, but be defensive.
            _cells = _savedMainCells.Length == Rows && _savedMainCells[0].Length == Cols
                ? _savedMainCells
                : ResizeGrid(_savedMainCells, Cols, Rows, 0);
            _savedMainCells = null;
        }

        _scrollback.Clear();
        if (_savedMainScrollbackList != null)
        {
            _scrollback.AddRange(_savedMainScrollbackList);
            _savedMainScrollbackList = null;
        }

        CursorRow = Math.Clamp(_savedMainCursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_savedMainCursorCol, 0, Cols - 1);
        CurrentAttribute = _savedMainAttribute;
        _wrapPending = false;
        ResetScrollRegion();
        IsAlternateScreen = false;

        RaiseContentChanged();
    }

    /// <summary>Moves the cursor to an absolute screen position (ignores origin mode).</summary>
    public void MoveCursorTo(int row, int col)
    {
        CursorRow = Math.Clamp(row, 0, Rows - 1);
        CursorCol = Math.Clamp(col, 0, Cols - 1);
        _wrapPending = false;
    }

    /// <summary>
    /// CUP/HVP: moves the cursor to a 0-based position; in origin mode the row is relative
    /// to the top margin and clamped to the scroll region.
    /// </summary>
    public void SetCursorPosition(int row, int col)
    {
        CursorRow = OriginMode
            ? Math.Clamp(row + ScrollTop, ScrollTop, ScrollBottom)
            : Math.Clamp(row, 0, Rows - 1);
        CursorCol = Math.Clamp(col, 0, Cols - 1);
        _wrapPending = false;
    }

    /// <summary>VPA: moves to a 0-based row (origin-mode aware), keeping the column.</summary>
    public void SetCursorRow(int row) => SetCursorPosition(row, CursorCol);

    /// <summary>CHA/HPA: moves to a 0-based column, keeping the row.</summary>
    public void SetCursorColumn(int col)
    {
        CursorCol = Math.Clamp(col, 0, Cols - 1);
        _wrapPending = false;
    }

    /// <summary>Cursor row as reported by CPR (relative to the top margin in origin mode).</summary>
    public int ReportedCursorRow => OriginMode ? CursorRow - ScrollTop : CursorRow;

    public void MoveCursorUp(int count = 1)
    {
        int min = CursorRow >= ScrollTop ? ScrollTop : 0;
        CursorRow = Math.Max(min, CursorRow - Math.Max(0, count));
        _wrapPending = false;
    }

    public void MoveCursorDown(int count = 1)
    {
        int max = CursorRow <= ScrollBottom ? ScrollBottom : Rows - 1;
        CursorRow = (int)Math.Min(max, (long)CursorRow + Math.Max(0, count));
        _wrapPending = false;
    }

    public void MoveCursorForward(int count = 1)
    {
        CursorCol = (int)Math.Min(Cols - 1, (long)CursorCol + Math.Max(0, count));
        _wrapPending = false;
    }

    public void MoveCursorBackward(int count = 1)
    {
        CursorCol = Math.Max(0, CursorCol - Math.Max(0, count));
        _wrapPending = false;
    }

    // ------------------------------------------------------------------------------------
    // Tab stops
    // ------------------------------------------------------------------------------------

    private void ResetTabStops()
    {
        for (int c = 0; c < _tabStops.Length; c++)
            _tabStops[c] = c > 0 && c % 8 == 0;
    }

    /// <summary>HT / CHT: moves to the next tab stop (or the last column).</summary>
    public void Tab(int count = 1)
    {
        count = Math.Clamp(count, 1, Cols);
        int col = Math.Clamp(CursorCol, 0, Cols - 1);
        for (int n = 0; n < count && col < Cols - 1; n++)
        {
            col++;
            while (col < Cols - 1 && !_tabStops[col])
                col++;
        }
        CursorCol = col;
    }

    /// <summary>CBT: moves back to the previous tab stop (or column 0).</summary>
    public void BackTab(int count = 1)
    {
        count = Math.Clamp(count, 1, Cols);
        int col = Math.Clamp(CursorCol, 0, Cols - 1);
        for (int n = 0; n < count && col > 0; n++)
        {
            col--;
            while (col > 0 && !_tabStops[col])
                col--;
        }
        CursorCol = col;
        _wrapPending = false;
    }

    /// <summary>HTS: sets a tab stop at the cursor column.</summary>
    public void SetTabStop()
    {
        if (CursorCol >= 0 && CursorCol < _tabStops.Length)
            _tabStops[CursorCol] = true;
    }

    /// <summary>TBC: 0 clears the stop at the cursor column, 3 clears all stops.</summary>
    public void ClearTabStop(int mode)
    {
        if (mode == 0)
        {
            if (CursorCol >= 0 && CursorCol < _tabStops.Length)
                _tabStops[CursorCol] = false;
        }
        else if (mode == 3)
        {
            Array.Clear(_tabStops);
        }
    }

    public void Backspace()
    {
        if (CursorCol > 0)
            CursorCol--;
        _wrapPending = false;
    }

    // ------------------------------------------------------------------------------------
    // Resize
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Resizes the buffer, preserving content as much as possible. When rows shrink, lines
    /// above the cursor are pushed into scrollback so the cursor line stays visible.
    /// </summary>
    public void Resize(int newCols, int newRows)
    {
        newCols = Math.Max(1, newCols);
        newRows = Math.Max(1, newRows);

        int shift = Math.Max(0, CursorRow - (newRows - 1));
        if (!IsAlternateScreen)
            PushRowsToScrollback(_cells, shift, line => AddScrollbackLine(line));
        _cells = ResizeGrid(_cells, newCols, newRows, shift);
        CursorRow -= shift;

        if (IsAlternateScreen && _savedMainCells != null)
        {
            int mainShift = Math.Max(0, _savedMainCursorRow - (newRows - 1));
            var list = _savedMainScrollbackList ??= [];
            PushRowsToScrollback(_savedMainCells, mainShift, list.Add);
            if (list.Count > _maxScrollback)
            {
                _linesEvicted += list.Count - _maxScrollback;
                list.RemoveRange(0, list.Count - _maxScrollback);
            }
            _savedMainCells = ResizeGrid(_savedMainCells, newCols, newRows, mainShift);
            _savedMainCursorRow -= mainShift;
        }

        _savedCursorRow = Math.Max(0, _savedCursorRow - shift);

        var newTabs = new bool[newCols];
        for (int c = 0; c < newCols; c++)
            newTabs[c] = c < _tabStops.Length ? _tabStops[c] : c > 0 && c % 8 == 0;
        _tabStops = newTabs;

        _wrapPending = false;
        Cols = newCols;
        Rows = newRows;
        ScrollTop = 0;
        ScrollBottom = newRows - 1;
        CursorRow = Math.Clamp(CursorRow, 0, newRows - 1);
        CursorCol = Math.Clamp(CursorCol, 0, newCols - 1);

        RaiseContentChanged();
    }

    // ResizeGrid drops rows [0, count) from the grid, so their arrays go to the scrollback as is.
    private static void PushRowsToScrollback(TerminalCell[][] cells, int count, Action<TerminalCell[]> add)
    {
        for (int r = 0; r < count && r < cells.Length; r++)
            add(cells[r]);
    }

    private static TerminalCell[][] ResizeGrid(TerminalCell[][] cells, int newCols, int newRows, int skipTopRows)
    {
        var newCells = NewGrid(newRows, newCols);
        for (int r = 0; r < newRows; r++)
            Array.Fill(newCells[r], TerminalCell.Empty);

        int copyRows = Math.Min(cells.Length - skipTopRows, newRows);
        int copyCols = Math.Min(cells[0].Length, newCols);
        for (int r = 0; r < copyRows; r++)
        {
            Array.Copy(cells[r + skipTopRows], newCells[r], copyCols);

            // A wide char cut in half at the new right edge.
            if (newCells[r][copyCols - 1].Width == 2 && copyCols == newCols)
                newCells[r][copyCols - 1] = TerminalCell.Empty;
        }

        return newCells;
    }

    // ------------------------------------------------------------------------------------
    // Export / snapshots
    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Copies the rows visible at <paramref name="scrollOffset"/> (0 = live screen, negative =
    /// lines scrolled back into history) into <paramref name="target"/>, together with cursor
    /// and size state, all under <see cref="SyncRoot"/> so the copy is consistent even while
    /// another thread is parsing output. The offset is clamped to the available scrollback.
    /// Each copied row has exactly <paramref name="viewCols"/> cells (padded with blanks).
    /// </summary>
    public void CopyViewport(TerminalViewport target, int scrollOffset, int viewRows, int viewCols)
    {
        ArgumentNullException.ThrowIfNull(target);
        viewRows = Math.Max(0, viewRows);
        viewCols = Math.Max(0, viewCols);

        using (LockForRead())
        {
            target.EnsureCapacity(viewRows, viewCols);

            int scrollbackCount = _scrollback.Count;
            scrollOffset = Math.Clamp(scrollOffset, -scrollbackCount, 0);
            int viewStartLine = scrollbackCount + scrollOffset;
            int gridRows = _cells.Length;
            int gridCols = _cells[0].Length;

            for (int visRow = 0; visRow < viewRows; visRow++)
            {
                var dest = target.Lines[visRow];
                int virtualLine = viewStartLine + visRow;
                int copied = 0;

                if (virtualLine < scrollbackCount)
                {
                    var line = _scrollback[virtualLine];
                    copied = Math.Min(viewCols, line.Length);
                    Array.Copy(line, dest, copied);
                }
                else
                {
                    int bufferRow = virtualLine - scrollbackCount;
                    if (bufferRow < gridRows)
                    {
                        copied = Math.Min(viewCols, gridCols);
                        Array.Copy(_cells[bufferRow], dest, copied);
                    }
                }

                for (int c = copied; c < viewCols; c++)
                    dest[c] = TerminalCell.Empty;
            }

            target.ViewRows = viewRows;
            target.ViewCols = viewCols;
            target.ScrollOffset = scrollOffset;
            target.ScrollbackCount = scrollbackCount;
            target.BufferRows = gridRows;
            target.BufferCols = gridCols;
            target.CursorRow = Math.Clamp(CursorRow, 0, gridRows - 1);
            target.CursorCol = Math.Clamp(CursorCol, 0, gridCols - 1);
            target.CursorVisible = CursorVisible;
            target.CursorStyle = CursorStyle;
        }
    }

    public string ExportPlainText(int maxScrollbackLines = 20000)
    {
        using (LockForRead())
            return ExportPlainTextCore(maxScrollbackLines);
    }

    private string ExportPlainTextCore(int maxScrollbackLines)
    {
        var lines = new List<string>();

        int scrollbackStart = Math.Max(0, _scrollback.Count - Math.Max(0, maxScrollbackLines));
        for (int i = scrollbackStart; i < _scrollback.Count; i++)
            lines.Add(LineToText(_scrollback[i]));

        for (int row = 0; row < Rows; row++)
            lines.Add(LineToText(_cells[row]));

        int lastNonEmpty = lines.FindLastIndex(line => !string.IsNullOrWhiteSpace(line));
        if (lastNonEmpty < 0)
            return string.Empty;

        return string.Join(Environment.NewLine, lines.Take(lastNonEmpty + 1));
    }

    private bool ClampCursorToBounds()
    {
        if (Rows <= 0 || Cols <= 0)
            return false;

        CursorRow = Math.Clamp(CursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(CursorCol, 0, Cols - 1);
        return true;
    }

    /// <summary>
    /// Marks all cells as dirty (for full repaint).
    /// </summary>
    public void MarkAllDirty()
    {
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
                _cells[r][c].IsDirty = true;
    }

    /// <summary>
    /// Clears dirty flags on all cells.
    /// </summary>
    public void ClearDirty()
    {
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
                _cells[r][c].IsDirty = false;
    }

    private void RaiseContentChanged() => ContentChanged?.Invoke();
}

/// <summary>
/// A reusable copy of the visible terminal rows and cursor state, filled by
/// <see cref="TerminalBuffer.CopyViewport"/> under the buffer lock so the renderer can draw
/// from it without holding the lock (and without racing the output-parsing thread).
/// </summary>
public sealed class TerminalViewport
{
    /// <summary>Row arrays; only the first <see cref="ViewRows"/> rows / <see cref="ViewCols"/> cells are valid.</summary>
    public TerminalCell[][] Lines { get; private set; } = [];
    public int ViewRows { get; internal set; }
    public int ViewCols { get; internal set; }
    /// <summary>Effective (clamped) scroll offset used for the copy: 0 = live, negative = history.</summary>
    public int ScrollOffset { get; internal set; }
    public int ScrollbackCount { get; internal set; }
    public int BufferRows { get; internal set; }
    public int BufferCols { get; internal set; }
    public int CursorRow { get; internal set; }
    public int CursorCol { get; internal set; }
    public bool CursorVisible { get; internal set; }
    public int CursorStyle { get; internal set; }

    /// <summary>Cell at a view position, or a blank cell outside the copied area.</summary>
    public TerminalCell CellAt(int visRow, int col) =>
        visRow >= 0 && visRow < ViewRows && col >= 0 && col < ViewCols ? Lines[visRow][col] : TerminalCell.Empty;

    internal void EnsureCapacity(int rows, int cols)
    {
        if (Lines.Length < rows || (Lines.Length > 0 && Lines[0].Length < cols))
        {
            int newRows = Math.Max(rows, Lines.Length);
            int newCols = Math.Max(cols, Lines.Length > 0 ? Lines[0].Length : 0);
            var lines = new TerminalCell[newRows][];
            for (int r = 0; r < newRows; r++)
                lines[r] = new TerminalCell[newCols];
            Lines = lines;
        }
    }
}
