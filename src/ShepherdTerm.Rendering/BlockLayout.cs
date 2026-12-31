using System.Globalization;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Rendering;

/// <summary>Command-block and file-link options of one terminal (from settings, or pinned by tests).</summary>
public sealed record BlockOptions(bool Enabled, bool Gutter, bool StickyHeader, bool Collapse, bool FileLinks)
{
    public static BlockOptions Off { get; } = new(false, false, false, false, false);
    public static BlockOptions AllOn { get; } = new(true, true, true, true, true);

    public static BlockOptions FromSettings(ShepherdSettings s) => new(
        s.CommandBlocksEnabled,
        s.CommandBlocksEnabled && s.CommandBlockGutter,
        s.CommandBlocksEnabled && s.CommandBlockStickyHeader,
        s.CommandBlocksEnabled && s.CommandBlockCollapse,
        s.FileLinksEnabled);

    /// <summary>Cells the gutter takes left of the grid (0 when off).</summary>
    public int GutterCells => Enabled && Gutter ? BlockLayout.GutterCells : 0;
}

/// <summary>A visible block as of the last frame (copied under the buffer lock).</summary>
public readonly record struct BlockSnapshot(
    CommandBlock Block, long PromptLine, long CommandLine, long OutputStart, long EndLine,
    bool Finished, int? ExitCode, bool Collapsed, bool CanCollapse, TimeSpan? Duration, string Command);

/// <summary>
/// Per-pane command-block view state (UI thread): the rows of the last frame mapped to absolute
/// buffer lines, collapsed ranges and the visible blocks, all taken in <see cref="Prepare"/> while
/// the caller holds the buffer lock for the viewport copy (port of the WPF PrepareViewport). The
/// frame builder draws from this snapshot; input code (hover, clicks, selection copy, wheel)
/// maps view rows through it. Collapse never remaps the live screen: only output entirely in the
/// scrollback can be hidden, so at the live view rows are always 1:1.
/// </summary>
public sealed class BlockLayout
{
    /// <summary>Gutter width in cells (status mark centered in it).</summary>
    public const int GutterCells = 2;

    private long[] _rowAbs = [];
    private int[] _rowPlaceholder = [];
    private int[] _mapLines = [];
    private readonly List<HiddenRange> _hidden = [];
    private readonly List<HiddenRange> _scratchHidden = [];
    private readonly List<CommandBlock> _scratchBlocks = [];
    private readonly List<BlockSnapshot> _blocks = [];

    public BlockOptions Options { get; set; } = BlockOptions.Off;

    /// <summary>Incremented per prepared frame (hover caches key on it).</summary>
    public int FrameNumber { get; private set; }
    public bool AltScreen { get; private set; }
    public int Rows { get; private set; }
    /// <summary>Collapsed rows are in view: view rows are not contiguous lines.</summary>
    public bool RowMapActive { get; private set; }
    /// <summary><see cref="TerminalBuffer.LinesEvicted"/> when the frame was prepared.</summary>
    public long LinesEvicted { get; private set; }

    /// <summary>Absolute line shown in each view row (-1 = none).</summary>
    public ReadOnlySpan<long> RowAbs => _rowAbs.AsSpan(0, Rows);
    public IReadOnlyList<HiddenRange> Hidden => _hidden;
    public IReadOnlyList<BlockSnapshot> Blocks => _blocks;

    /// <summary>Blocks are drawn for the last frame (enabled and on the main screen).</summary>
    public bool Active => Options.Enabled && !AltScreen;

    public bool IsPlaceholderRow(int row) => row >= 0 && row < Rows && _rowPlaceholder[row] >= 0;

    /// <summary>The hidden range a placeholder row stands for.</summary>
    public HiddenRange? PlaceholderAt(int row) => IsPlaceholderRow(row) ? _hidden[_rowPlaceholder[row]] : null;

    private void EnsureRowArrays(int rows)
    {
        if (_rowAbs.Length >= rows)
            return;
        _rowAbs = new long[rows];
        _rowPlaceholder = new int[rows];
        _mapLines = new int[rows];
    }

    /// <summary>
    /// Copies the visible rows into <paramref name="view"/>: with collapsed blocks in view the rows
    /// are remapped (one placeholder row per hidden range), else it is the plain
    /// <see cref="TerminalBuffer.CopyViewport"/>. Snapshots the visible blocks. The caller holds
    /// the buffer lock. Returns the scroll offset actually shown (hidden lines can pull the view up).
    /// </summary>
    public int Prepare(TerminalSession session, TerminalViewport view, int scrollOffset, int rows, int cols)
    {
        var buffer = session.Buffer;
        FrameNumber++;
        AltScreen = buffer.IsAlternateScreen;
        LinesEvicted = buffer.LinesEvicted;
        int scrollback = buffer.ScrollbackCount;
        rows = Math.Max(0, rows);
        Rows = rows;
        EnsureRowArrays(rows);
        _hidden.Clear();
        _blocks.Clear();
        RowMapActive = false;

        bool blocks = Options.Enabled && !AltScreen;
        if (blocks)
        {
            session.Blocks.Prune();
            CollectHiddenRanges(session, _hidden);
        }

        int offset = Math.Clamp(scrollOffset, -scrollback, 0);
        int start = scrollback + offset;
        if (_hidden.Count > 0 && offset < 0)
        {
            int total = scrollback + buffer.Rows;
            int filled = BlockViewMap.Build(start, rows, total, _hidden, _mapLines.AsSpan(0, rows), _rowPlaceholder.AsSpan(0, rows));
            if (filled < rows && start > 0)
            {
                // Hidden lines pulled the bottom of the buffer into view: start higher so the view stays full.
                start = BlockViewMap.Step(start, filled - rows, scrollback, _hidden);
                offset = start - scrollback;
                BlockViewMap.Build(start, rows, total, _hidden, _mapLines.AsSpan(0, rows), _rowPlaceholder.AsSpan(0, rows));
            }
            for (int r = 0; r < rows && !RowMapActive; r++)
                RowMapActive = _rowPlaceholder[r] >= 0;
        }

        buffer.CopyViewport(view, offset, rows, cols);

        if (RowMapActive)
        {
            for (int r = 0; r < rows; r++)
            {
                int line = _mapLines[r];
                CopyLineInto(buffer, _rowPlaceholder[r] >= 0 ? BlockViewMap.NoLine : line, view.Lines[r], cols);
                _rowAbs[r] = line >= 0 ? LinesEvicted + line : -1;
            }
        }
        else
        {
            int first = scrollback + view.ScrollOffset;
            int total = scrollback + buffer.Rows;
            for (int r = 0; r < rows; r++)
            {
                _rowAbs[r] = first + r < total ? LinesEvicted + first + r : -1;
                _rowPlaceholder[r] = -1;
            }
        }

        if (!blocks || rows <= 0 || session.Blocks.Blocks.Count == 0)
            return offset;

        long minAbs = long.MaxValue, maxAbs = -1;
        for (int r = 0; r < rows; r++)
        {
            if (_rowAbs[r] < 0) continue;
            minAbs = Math.Min(minAbs, _rowAbs[r]);
            maxAbs = Math.Max(maxAbs, _rowAbs[r]);
        }
        if (maxAbs < 0)
            return offset;

        var tracker = session.Blocks;
        _scratchBlocks.Clear();
        tracker.CopyOverlapping(minAbs, maxAbs, _scratchBlocks);
        foreach (var b in _scratchBlocks)
        {
            _blocks.Add(new BlockSnapshot(b, b.PromptLine, b.CommandLine, b.OutputStartLine, tracker.EndLine(b),
                b.IsFinished, b.ExitCode, b.IsCollapsed, Options.Collapse && tracker.CanCollapse(b), b.Duration, b.Command));
        }
        return offset;
    }

    private static void CopyLineInto(TerminalBuffer buffer, int line, TerminalCell[] dest, int cols)
    {
        int copied = 0;
        int scrollback = buffer.ScrollbackCount;
        if (line >= 0 && line < scrollback)
        {
            var src = buffer.GetScrollbackLine(line);
            if (src != null)
            {
                copied = Math.Min(Math.Min(cols, src.Length), dest.Length);
                Array.Copy(src, dest, copied);
            }
        }
        else if (line >= scrollback && line - scrollback < buffer.Rows)
        {
            int row = line - scrollback;
            copied = Math.Min(Math.Min(cols, buffer.Cols), dest.Length);
            for (int c = 0; c < copied; c++)
                dest[c] = buffer.CellAt(row, c);
        }
        for (int c = copied; c < cols && c < dest.Length; c++)
            dest[c] = TerminalCell.Empty;
    }

    /// <summary>Hidden ranges (collapsed outputs fully in the scrollback), in virtual lines, sorted. Lock held.</summary>
    public void CollectHiddenRanges(TerminalSession session, List<HiddenRange> into)
    {
        if (!Options.Enabled || !Options.Collapse)
            return;
        var buffer = session.Buffer;
        if (buffer.IsAlternateScreen)
            return;
        long evicted = buffer.LinesEvicted;
        int scrollback = buffer.ScrollbackCount;
        var all = session.Blocks.Blocks;
        for (int i = 0; i < all.Count; i++) // indexer: no enumerator allocation per frame
        {
            var b = all[i];
            if (!b.IsCollapsed || !b.HasOutput)
                continue;
            long start = Math.Max(b.OutputStartLine, evicted) - evicted;
            long end = b.OutputEndLine - evicted;
            // Only output that is entirely in the scrollback: the live screen is never remapped.
            if (end < start || end >= scrollback)
                continue;
            into.Add(new HiddenRange((int)start, (int)end, b));
        }
    }

    /// <summary>
    /// The scroll offset after scrolling <paramref name="lines"/> view rows (negative = up; a
    /// placeholder counts as one row). Lock held.
    /// </summary>
    public int ScrollBy(TerminalSession session, int scrollOffset, int lines)
    {
        int scrollback = session.Buffer.ScrollbackCount;
        _scratchHidden.Clear();
        CollectHiddenRanges(session, _scratchHidden);
        return _scratchHidden.Count > 0
            ? BlockViewMap.Step(scrollback + Math.Clamp(scrollOffset, -scrollback, 0), lines, scrollback, _scratchHidden) - scrollback
            : Math.Clamp(scrollOffset + lines, -scrollback, 0);
    }

    /// <summary>Virtual line (scrollback first) shown in a view row, -1 for placeholders/no line. Lock held.</summary>
    public int MappedLine(int visRow, long linesEvictedNow)
    {
        if (visRow < 0 || visRow >= Rows || _rowPlaceholder[visRow] >= 0 || _rowAbs[visRow] < 0)
            return -1;
        long line = _rowAbs[visRow] - linesEvictedNow;
        return line < 0 ? -1 : (int)line;
    }

    /// <summary>The block containing the line shown in a view row (prompt through output), or null.</summary>
    public CommandBlock? BlockAtRow(int row)
    {
        if (!Active || row < 0 || row >= Rows || _rowAbs[row] < 0)
            return null;
        long abs = _rowAbs[row];
        foreach (var f in _blocks)
            if (abs >= f.PromptLine && abs <= f.EndLine)
                return f.Block;
        return null;
    }

    /// <summary>The snapshot of a block in the last frame.</summary>
    public BlockSnapshot? SnapshotOf(CommandBlock? block)
    {
        if (block == null) return null;
        foreach (var f in _blocks)
            if (ReferenceEquals(f.Block, block))
                return f;
        return null;
    }

    // --- Labels (shared by the frame builder, the toolbar and tests) ---

    /// <summary>✓ success, ✗ failure, ⋯ running, • finished without an exit code.</summary>
    public static string GutterGlyph(bool finished, int? exitCode) =>
        !finished ? "⋯" : exitCode is null ? "•" : exitCode == 0 ? "✓" : "✗";

    public static string GutterGlyph(CommandBlock block) => GutterGlyph(block.IsFinished, block.ExitCode);

    internal static int GutterCodePoint(bool finished, int? exitCode) =>
        !finished ? '⋯' : exitCode is null ? '•' : exitCode == 0 ? '✓' : '✗';

    private static readonly string[] ExitLabels = Enumerable.Range(0, 1000).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Exit code under a ✗ (up to 3 digits, else "!"). Cached strings: no allocation per frame.</summary>
    public static string ExitCodeLabel(int code) => code >= 0 && code < ExitLabels.Length ? ExitLabels[code] : "!";

    public static string PlaceholderLabel(HiddenRange range) => PlaceholderLabel(range.Count);

    public static string PlaceholderLabel(int count) =>
        $"▸ {count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? "line" : "lines")} hidden · click to expand";

    public static string StatusLabel(bool finished, int? exitCode, TimeSpan? duration)
    {
        var d = duration is { } x ? " · " + FormatDuration(x) : "";
        if (!finished)
            return "⋯ running";
        if (exitCode is not { } code)
            return "•" + d;
        return code == 0 ? "✓" + d : $"✗ exit {code.ToString(CultureInfo.InvariantCulture)}{d}";
    }

    public static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 1 ? $"{Math.Max(0, (int)d.TotalMilliseconds)} ms"
        : d.TotalMinutes < 1 ? d.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m {d.Seconds}s"
        : $"{(int)d.TotalHours}h {d.Minutes}m";
}
