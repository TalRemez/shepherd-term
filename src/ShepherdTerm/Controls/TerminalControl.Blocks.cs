using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Controls;

/// <summary>Command-block and file-link options of one terminal (from settings, or pinned by tests).</summary>
internal sealed record BlockOptions(bool Enabled, bool Gutter, bool StickyHeader, bool Collapse, bool FileLinks)
{
    public static BlockOptions Off { get; } = new(false, false, false, false, false);
    public static BlockOptions AllOn { get; } = new(true, true, true, true, true);

    public static BlockOptions FromSettings(ShepherdSettings s) => new(
        s.CommandBlocksEnabled,
        s.CommandBlocksEnabled && s.CommandBlockGutter,
        s.CommandBlocksEnabled && s.CommandBlockStickyHeader,
        s.CommandBlocksEnabled && s.CommandBlockCollapse,
        s.FileLinksEnabled);
}

// Warp-style command blocks (Settings → Terminal → Command blocks): gutter marks, hover highlight
// and toolbar, render-only collapse, Ctrl+Shift+Up/Down navigation, sticky command header.
// Blocks come from TerminalSession.Blocks (recorded from OSC 133 marks under the buffer lock); the
// renderer snapshots the visible ones in PrepareViewport (lock held) and draws from the snapshot.
public partial class TerminalControl
{
    // Color-blind-safe status colors (the highlight palette's blue / orange), never the only cue:
    // success is a ✓, failure a ✗ plus the exit code.
    internal static readonly Color BlockSuccessColor = Color.FromRgb(0x60, 0xA5, 0xFA);
    internal static readonly Color BlockFailureColor = Color.FromRgb(0xFB, 0x92, 0x3C);
    private static readonly Color BlockNeutralColor = Color.FromRgb(0x9C, 0xA3, 0xAF);
    private static readonly Typeface SymbolTypeface = new(new FontFamily("Segoe UI Symbol"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiTypefaceBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private BlockOptions _blockOptions = BlockOptions.Off;
    private BlockOptions? _blockOptionsOverride;
    private double _gridLeft;

    // Frame snapshot, written in PrepareViewport (UI thread, lock held), read by drawing and input.
    private int _frameNumber;
    private bool _frameAltScreen;
    private long[] _rowAbs = [];          // absolute line shown in each view row (-1 = none)
    private int[] _rowPlaceholder = [];   // index into _frameHidden for placeholder rows, else -1
    private int[] _mapLines = [];
    private bool _rowMapActive;           // collapsed rows in view: rows are not contiguous lines
    private readonly List<HiddenRange> _frameHidden = [];
    private readonly List<HiddenRange> _scratchHidden = [];
    private readonly List<CommandBlock> _scratchBlocks = [];
    private readonly List<BlockFrame> _frameBlocks = [];

    private readonly record struct BlockFrame(
        CommandBlock Block, long PromptLine, long CommandLine, long OutputStart, long EndLine,
        bool Finished, int? ExitCode, bool Collapsed, bool CanCollapse, TimeSpan? Duration, string Command);

    private enum BlockAction { CopyCommand, CopyOutput, CopyBoth, ToggleCollapse, Rerun }

    private readonly record struct ToolbarButton(Rect Bounds, BlockAction Action, bool Enabled, string Caption);

    private CommandBlock? _hoverBlock;
    private int _hoverButton = -1;
    private CommandBlock? _navBlock;
    private readonly List<ToolbarButton> _toolbarButtons = [];
    private CommandBlock? _stickyBlock;
    private Rect _stickyRect = Rect.Empty;

    /// <summary>Options in use. Normally follows settings; setting it pins them (tests).</summary>
    internal BlockOptions BlockFeatures
    {
        get => _blockOptions;
        set
        {
            _blockOptionsOverride = value;
            ApplyBlockOptions(value);
        }
    }

    private PaneHeaderOptions _stickyHeaderColors = new();

    /// <summary>
    /// Pane header colors (Settings → Appearance → Pane header), also used by the sticky command
    /// header. Default = derived from the terminal background as before.
    /// </summary>
    internal PaneHeaderOptions StickyHeaderColors
    {
        get => _stickyHeaderColors;
        set
        {
            if (value == _stickyHeaderColors)
                return;
            _stickyHeaderColors = value;
            if (_stickyBlock != null)
                RequestRender();
        }
    }

    /// <summary>Width of the block gutter left of the cell grid (0 when off).</summary>
    internal double GridLeft => _gridLeft;

    /// <summary>Copies text to the clipboard (replaceable in tests so they never touch the user's clipboard).</summary>
    internal Action<string> ClipboardWriter { get; set; } = text =>
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard busy */ }
    };

    private void RefreshBlockOptions()
    {
        if (_blockOptionsOverride == null)
            ApplyBlockOptions(BlockOptions.FromSettings(SettingsService.Current));
    }

    private void ApplyBlockOptions(BlockOptions options)
    {
        if (options == _blockOptions)
            return;
        _blockOptions = options;
        _hoverBlock = null;
        _hoverButton = -1;
        _hoveredPath = null;
        CalculateTerminalSize();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    private void UpdateGridLeft() =>
        _gridLeft = _blockOptions.Enabled && _blockOptions.Gutter ? Math.Ceiling(_cellWidth * 2) : 0;

    // --- Frame preparation (lock held) ---

    private void EnsureRowArrays(int rows)
    {
        if (_rowAbs.Length >= rows)
            return;
        _rowAbs = new long[rows];
        _rowPlaceholder = new int[rows];
        _mapLines = new int[rows];
    }

    /// <summary>
    /// Copies the visible rows into <paramref name="view"/>. With collapsed blocks in view the rows
    /// are remapped (one placeholder row per hidden range); otherwise this is the plain
    /// <see cref="TerminalBuffer.CopyViewport"/>. Also snapshots the visible blocks. Lock held.
    /// </summary>
    private void PrepareViewport(TerminalViewport view)
    {
        var buffer = _session!.Buffer;
        _frameNumber++;
        _frameAltScreen = buffer.IsAlternateScreen;
        long evicted = buffer.LinesEvicted;
        int scrollback = buffer.ScrollbackCount;
        EnsureRowArrays(_rows);
        _frameHidden.Clear();
        _frameBlocks.Clear();
        _rowMapActive = false;

        bool blocks = _blockOptions.Enabled && !_frameAltScreen;
        if (blocks)
        {
            _session.Blocks.Prune();
            CollectHiddenRanges(_frameHidden);
        }

        int offset = Math.Clamp(_scrollOffset, -scrollback, 0);
        int start = scrollback + offset;
        if (_frameHidden.Count > 0 && offset < 0)
        {
            int total = scrollback + buffer.Rows;
            int filled = BlockViewMap.Build(start, _rows, total, _frameHidden, _mapLines, _rowPlaceholder);
            if (filled < _rows && start > 0)
            {
                // Hidden lines pulled the bottom of the buffer into view: start higher so the view stays full.
                start = BlockViewMap.Step(start, filled - _rows, scrollback, _frameHidden);
                _scrollOffset = offset = start - scrollback;
                BlockViewMap.Build(start, _rows, total, _frameHidden, _mapLines, _rowPlaceholder);
            }
            for (int r = 0; r < _rows && !_rowMapActive; r++)
                _rowMapActive = _rowPlaceholder[r] >= 0;
        }

        buffer.CopyViewport(view, offset, _rows, _cols);

        if (_rowMapActive)
        {
            for (int r = 0; r < _rows; r++)
            {
                int line = _mapLines[r];
                CopyLineInto(buffer, _rowPlaceholder[r] >= 0 ? BlockViewMap.NoLine : line, view.Lines[r]);
                _rowAbs[r] = line >= 0 ? evicted + line : -1;
            }
        }
        else
        {
            int first = scrollback + view.ScrollOffset;
            int total = scrollback + buffer.Rows;
            for (int r = 0; r < _rows; r++)
            {
                _rowAbs[r] = first + r < total ? evicted + first + r : -1;
                _rowPlaceholder[r] = -1;
            }
        }

        if (!blocks || _rows <= 0 || _session.Blocks.Blocks.Count == 0)
            return;

        long minAbs = long.MaxValue, maxAbs = -1;
        for (int r = 0; r < _rows; r++)
        {
            if (_rowAbs[r] < 0) continue;
            minAbs = Math.Min(minAbs, _rowAbs[r]);
            maxAbs = Math.Max(maxAbs, _rowAbs[r]);
        }
        if (maxAbs < 0)
            return;

        var tracker = _session.Blocks;
        _scratchBlocks.Clear();
        tracker.CopyOverlapping(minAbs, maxAbs, _scratchBlocks);
        foreach (var b in _scratchBlocks)
        {
            _frameBlocks.Add(new BlockFrame(b, b.PromptLine, b.CommandLine, b.OutputStartLine, tracker.EndLine(b),
                b.IsFinished, b.ExitCode, b.IsCollapsed, _blockOptions.Collapse && tracker.CanCollapse(b), b.Duration, b.Command));
        }
    }

    private void CopyLineInto(TerminalBuffer buffer, int line, TerminalCell[] dest)
    {
        int copied = 0;
        int scrollback = buffer.ScrollbackCount;
        if (line >= 0 && line < scrollback)
        {
            var src = buffer.GetScrollbackLine(line);
            if (src != null)
            {
                copied = Math.Min(_cols, src.Length);
                Array.Copy(src, dest, copied);
            }
        }
        else if (line >= scrollback && line - scrollback < buffer.Rows)
        {
            int row = line - scrollback;
            copied = Math.Min(_cols, buffer.Cols);
            for (int c = 0; c < copied; c++)
                dest[c] = buffer.CellAt(row, c);
        }
        for (int c = copied; c < _cols && c < dest.Length; c++)
            dest[c] = TerminalCell.Empty;
    }

    /// <summary>Hidden ranges (collapsed outputs fully in the scrollback), in virtual lines, sorted. Lock held.</summary>
    private void CollectHiddenRanges(List<HiddenRange> into)
    {
        if (_session == null || !_blockOptions.Enabled || !_blockOptions.Collapse)
            return;
        var buffer = _session.Buffer;
        if (buffer.IsAlternateScreen)
            return;
        long evicted = buffer.LinesEvicted;
        int scrollback = buffer.ScrollbackCount;
        foreach (var b in _session.Blocks.Blocks)
        {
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

    // --- Rows, selection ---

    /// <summary>Virtual line (scrollback first) shown in a view row, -1 for placeholders/no line. Lock held.</summary>
    private int MappedLine(int visRow)
    {
        if (visRow < 0 || visRow >= _rows || visRow >= _rowAbs.Length || _rowPlaceholder[visRow] >= 0 || _rowAbs[visRow] < 0)
            return -1;
        long line = _rowAbs[visRow] - _session!.Buffer.LinesEvicted;
        return line < 0 ? -1 : (int)line;
    }

    /// <summary>The scroll offset that makes <see cref="TerminalSelection"/> read the line shown in <paramref name="row"/>. Lock held.</summary>
    private int ScrollOffsetForRow(int row)
    {
        if (!_rowMapActive)
            return _scrollOffset;
        int line = MappedLine(row);
        return line < 0 ? _scrollOffset : line - _session!.Buffer.ScrollbackCount - row;
    }

    private string GetSelectedTextLocked()
    {
        if (_session == null)
            return "";
        using (_session.LockForRead())
        {
            return _rowMapActive
                ? _selection.GetSelectedText(_session.Buffer, MappedLine)
                : _selection.GetSelectedText(_session.Buffer, _scrollOffset);
        }
    }

    // --- Test/diagnostic accessors ---

    internal bool IsPlaceholderRow(int visRow) => visRow >= 0 && visRow < _rows && visRow < _rowPlaceholder.Length && _rowPlaceholder[visRow] >= 0;

    internal string? PlaceholderText(int visRow) =>
        IsPlaceholderRow(visRow) ? PlaceholderLabel(_frameHidden[_rowPlaceholder[visRow]]) : null;

    internal CommandBlock? HoveredBlock => _hoverBlock;

    internal CommandBlock? StickyHeaderBlock => _stickyBlock;

    internal int ScrollOffset => _scrollOffset;

    /// <summary>Selected text as Copy would put it on the clipboard.</summary>
    internal string SelectedText => GetSelectedTextLocked();

    /// <summary>Toolbar buttons of the hovered block from the last render (control coordinates).</summary>
    internal IReadOnlyList<(Rect Bounds, string Caption, bool Enabled)> ToolbarButtons =>
        _toolbarButtons.Select(b => (b.Bounds, b.Caption, b.Enabled)).ToList();

    /// <summary>✓ success, ✗ failure, ⋯ running, • finished without an exit code.</summary>
    internal static string GutterGlyph(CommandBlock block) => GutterGlyph(block.IsFinished, block.ExitCode);

    private static string GutterGlyph(bool finished, int? exitCode) =>
        !finished ? "⋯" : exitCode is null ? "•" : exitCode == 0 ? "✓" : "✗";

    private static Color StatusColor(bool finished, int? exitCode) =>
        !finished || exitCode is null ? BlockNeutralColor : exitCode == 0 ? BlockSuccessColor : BlockFailureColor;

    private static string PlaceholderLabel(HiddenRange range) =>
        $"▸ {range.Count.ToString("N0", CultureInfo.InvariantCulture)} {(range.Count == 1 ? "line" : "lines")} hidden · click to expand";

    // --- Input ---

    private CommandBlock? BlockAtRow(int row)
    {
        if (row < 0 || row >= _rows || row >= _rowAbs.Length || _rowAbs[row] < 0)
            return null;
        long abs = _rowAbs[row];
        foreach (var f in _frameBlocks)
            if (abs >= f.PromptLine && abs <= f.EndLine)
                return f.Block;
        return null;
    }

    private void UpdateBlockHover(Point pos, int row)
    {
        if (!_blockOptions.Enabled || _frameAltScreen)
        {
            ClearBlockHover();
            return;
        }

        int button = -1;
        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            if (_toolbarButtons[i].Bounds.Contains(pos))
            {
                button = i;
                break;
            }
        }

        var block = button >= 0 ? _hoverBlock : BlockAtRow(row);
        if (block != _hoverBlock || button != _hoverButton || _navBlock != null)
        {
            _hoverBlock = block;
            _hoverButton = button;
            _navBlock = null;
            RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        }
    }

    internal void ClearBlockHover()
    {
        if (_hoverBlock == null && _hoverButton < 0)
            return;
        _hoverBlock = null;
        _hoverButton = -1;
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    /// <summary>Toolbar buttons, placeholder rows (expand) and the sticky header (jump). True when handled.</summary>
    private bool TryHandleBlockClick(Point pos, int row)
    {
        if (!_blockOptions.Enabled || _frameAltScreen || _session == null)
            return false;

        foreach (var button in _toolbarButtons)
        {
            if (!button.Bounds.Contains(pos))
                continue;
            if (button.Enabled && _hoverBlock != null)
                RunBlockAction(_hoverBlock, button.Action);
            return true;
        }

        if (_stickyBlock != null && _stickyRect.Contains(pos))
        {
            ScrollToBlock(_stickyBlock);
            return true;
        }

        if (pos.X >= _gridLeft && IsPlaceholderRow(row) && _frameHidden[_rowPlaceholder[row]].Block is { } collapsed)
        {
            SetBlockCollapsed(collapsed, false);
            return true;
        }

        return false;
    }

    private void RunBlockAction(CommandBlock block, BlockAction action)
    {
        if (_session == null)
            return;
        switch (action)
        {
            case BlockAction.CopyCommand:
                CopyBlockText(block.Command, "Copied command");
                break;
            case BlockAction.CopyOutput:
                CopyBlockText(_session.Blocks.GetOutputText(block), "Copied output");
                break;
            case BlockAction.CopyBoth:
                CopyBlockText(_session.Blocks.GetCommandAndOutputText(block), "Copied command and output");
                break;
            case BlockAction.ToggleCollapse:
                SetBlockCollapsed(block, !block.IsCollapsed);
                break;
            case BlockAction.Rerun:
                RerunBlock(block);
                break;
        }
    }

    private void CopyBlockText(string? text, string what)
    {
        if (string.IsNullOrEmpty(text))
        {
            ShowToast("Nothing to copy");
            return;
        }
        ClipboardWriter(text);
        int lines = text.Count(c => c == '\n') + 1;
        ShowToast(lines > 1 ? $"{what} ({lines.ToString("N0", CultureInfo.InvariantCulture)} lines)" : what);
    }

    /// <summary>Collapses/expands a block's output (render-only).</summary>
    internal bool SetBlockCollapsed(CommandBlock block, bool collapsed)
    {
        if (_session == null)
            return false;
        if (collapsed && !_blockOptions.Collapse)
            return false;
        if (!_session.Blocks.SetCollapsed(block, collapsed))
        {
            ShowToast("Collapse works once the output has scrolled into history");
            return false;
        }
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        return true;
    }

    /// <summary>Types the block's command at the prompt, without Enter.</summary>
    internal bool RerunBlock(CommandBlock block)
    {
        if (_session == null)
            return false;
        var text = CommandBlockTracker.SanitizeForRetype(block.Command);
        if (text.Length == 0)
            return false;
        if (!_session.Blocks.IsAtPrompt)
        {
            ShowToast("Re-run: the shell is still busy");
            return false;
        }
        EnsureLiveView();
        TrackInputText(text);
        WriteUserInput(text);
        Focus();
        return true;
    }

    /// <summary>Ctrl+Shift+Up / Down: scrolls to the previous / next block's prompt. False when there are no blocks.</summary>
    internal bool NavigateBlocks(int direction)
    {
        if (_session == null || !_blockOptions.Enabled)
            return false;

        using (_session.LockForRead())
        {
            var buffer = _session.Buffer;
            var tracker = _session.Blocks;
            if (buffer.IsAlternateScreen || tracker.Blocks.Count == 0)
                return false;

            int scrollback = buffer.ScrollbackCount;
            long top = buffer.LinesEvicted + scrollback + Math.Clamp(_scrollOffset, -scrollback, 0);
            if (_rowMapActive && _rowAbs.Length > 0 && _rowAbs[0] >= 0)
                top = _rowAbs[0];

            var target = direction < 0 ? tracker.PreviousBefore(top) : tracker.NextAfter(top);
            if (target != null)
                ScrollToLineLocked(target.PromptLine);
            else if (direction > 0)
                ScrollToLineLocked(long.MaxValue);
            _navBlock = target;
        }

        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        return true;
    }

    private void ScrollToBlock(CommandBlock block)
    {
        if (_session == null)
            return;
        using (_session.LockForRead())
            ScrollToLineLocked(block.PromptLine);
        _navBlock = block;
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    /// <summary>Puts an absolute line at the top of the view (or the live view when it is on the screen). Lock held.</summary>
    private void ScrollToLineLocked(long absLine)
    {
        var buffer = _session!.Buffer;
        int scrollback = buffer.ScrollbackCount;
        long line = absLine == long.MaxValue ? long.MaxValue : absLine - buffer.LinesEvicted;
        _scrollOffset = (int)Math.Clamp(line - scrollback, -scrollback, 0);
        _followOutput = _scrollOffset == 0;
        _lastScrollbackCount = scrollback;
    }

    // --- Drawing ---

    private void DrawPlaceholderRows(DrawingContext dc, double dpi)
    {
        if (!_rowMapActive)
            return;
        var band = GetCachedBrush(Color.FromArgb(40, BlockNeutralColor.R, BlockNeutralColor.G, BlockNeutralColor.B));
        var textBrush = GetCachedBrush(Color.FromArgb(220, BlockNeutralColor.R, BlockNeutralColor.G, BlockNeutralColor.B));
        for (int r = 0; r < _rows; r++)
        {
            if (_rowPlaceholder[r] < 0)
                continue;
            double y = r * _cellHeight;
            dc.DrawRectangle(band, null, new Rect(0, y, _cols * _cellWidth, _cellHeight));
            var text = new FormattedText(PlaceholderLabel(_frameHidden[_rowPlaceholder[r]]), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, _typeface, _fontSize, textBrush, dpi)
            {
                MaxTextWidth = Math.Max(1, _cols * _cellWidth - _cellWidth),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(text, new Point(_cellWidth * 0.5, y));
        }
    }

    private void DrawBlockDecorations(DrawingContext dc, double dpi, bool isScrolledBack)
    {
        _toolbarButtons.Clear();
        _stickyBlock = null;
        _stickyRect = Rect.Empty;
        if (!_blockOptions.Enabled || _frameAltScreen || _frameBlocks.Count == 0 || _rows <= 0)
            return;

        double gridWidth = _cols * _cellWidth;
        BlockFrame? hovered = null;
        int hoveredFirstRow = -1;

        foreach (var f in _frameBlocks)
        {
            int first = -1, last = -1, promptRow = -1;
            for (int r = 0; r < _rows; r++)
            {
                long abs = _rowAbs[r];
                if (abs < f.PromptLine || abs > f.EndLine)
                    continue;
                if (first < 0) first = r;
                last = r;
                if (abs == f.PromptLine && _rowPlaceholder[r] < 0)
                    promptRow = r;
            }
            if (first < 0)
                continue;

            var color = StatusColor(f.Finished, f.ExitCode);
            bool highlighted = f.Block == _hoverBlock || f.Block == _navBlock;
            if (highlighted)
            {
                // Subtle highlight of the whole block (render-only overlay).
                dc.DrawRectangle(GetCachedBrush(Color.FromArgb(18, 0xFF, 0xFF, 0xFF)), null,
                    new Rect(_gridLeft, first * _cellHeight, gridWidth, (last - first + 1) * _cellHeight));
                if (f.Block == _hoverBlock)
                {
                    hovered = f;
                    hoveredFirstRow = first;
                }
            }

            if (_gridLeft <= 0)
                continue;

            // Thin bar along the block, then the status glyph on the prompt row (+ exit code below a ✗).
            byte barAlpha = highlighted ? (byte)230 : (byte)120;
            dc.DrawRectangle(GetCachedBrush(Color.FromArgb(barAlpha, color.R, color.G, color.B)), null,
                new Rect(1, first * _cellHeight + 1, 2, Math.Max(1, (last - first + 1) * _cellHeight - 2)));

            if (promptRow >= 0)
            {
                DrawGutterGlyph(dc, dpi, promptRow, GutterGlyph(f.Finished, f.ExitCode), color);
                if (f.Finished && f.ExitCode is { } code && code != 0 && promptRow + 1 <= last)
                    DrawGutterText(dc, dpi, promptRow + 1, ExitCodeLabel(code), color);
            }
        }

        if (_blockOptions.StickyHeader && isScrolledBack)
            DrawStickyHeader(dc, dpi, gridWidth);

        if (hovered is { } h)
            DrawBlockToolbar(dc, dpi, h, _stickyBlock != null && hoveredFirstRow == 0 ? 1 : hoveredFirstRow);
    }

    private static string ExitCodeLabel(int code)
    {
        var text = code.ToString(CultureInfo.InvariantCulture);
        return text.Length <= 3 ? text : "!";
    }

    private void DrawGutterGlyph(DrawingContext dc, double dpi, int row, string glyph, Color color)
    {
        double size = Math.Max(8, Math.Min(_fontSize, _cellHeight * 0.8));
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            SymbolTypeface, size, GetCachedBrush(color), dpi);
        double x = 3 + Math.Max(0, (_gridLeft - 3 - text.WidthIncludingTrailingWhitespace) / 2);
        double y = row * _cellHeight + Math.Max(0, (_cellHeight - text.Height) / 2);
        dc.DrawText(text, new Point(x, y));
    }

    private void DrawGutterText(DrawingContext dc, double dpi, int row, string label, Color color)
    {
        double size = Math.Max(8, _fontSize * 0.7);
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            UiTypefaceBold, size, GetCachedBrush(color), dpi);
        double x = 3 + Math.Max(0, (_gridLeft - 3 - text.WidthIncludingTrailingWhitespace) / 2);
        dc.DrawText(text, new Point(x, row * _cellHeight + Math.Max(0, (_cellHeight - text.Height) / 2)));
    }

    private void DrawStickyHeader(DrawingContext dc, double dpi, double gridWidth)
    {
        if (_rows < 3 || _rowAbs[0] < 0)
            return;
        long top = _rowAbs[0];
        foreach (var f in _frameBlocks)
        {
            if (f.OutputStart < 0 || top < f.OutputStart || top > f.EndLine || f.CommandLine >= top)
                continue;

            var bg = EffectiveBackground;
            var headerBg = _stickyHeaderColors.Background
                ?? Color.FromRgb((byte)Math.Min(255, bg.R + 18), (byte)Math.Min(255, bg.G + 18), (byte)Math.Min(255, bg.B + 22));
            var headerFg = _stickyHeaderColors.IsDefault ? EffectiveForeground : _stickyHeaderColors.TitleOn(headerBg);
            var color = StatusColor(f.Finished, f.ExitCode);
            _stickyRect = new Rect(_gridLeft, 0, gridWidth, _cellHeight);
            _stickyBlock = f.Block;
            dc.DrawRectangle(GetCachedBrush(headerBg), null, _stickyRect);
            dc.DrawRectangle(GetCachedBrush(Color.FromArgb(200, color.R, color.G, color.B)), null,
                new Rect(_gridLeft, _cellHeight - 1, gridWidth, 1));
            if (_gridLeft > 0)
            {
                dc.DrawRectangle(GetCachedBrush(headerBg), null, new Rect(0, 0, _gridLeft, _cellHeight));
                DrawGutterGlyph(dc, dpi, 0, GutterGlyph(f.Finished, f.ExitCode), color);
            }

            var text = new FormattedText("❯ " + f.Command, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                _typeface, _fontSize, GetCachedBrush(headerFg), dpi)
            {
                MaxTextWidth = Math.Max(1, gridWidth - _cellWidth),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(text, new Point(_gridLeft + _cellWidth * 0.5, 0));
            return;
        }
    }

    private void DrawBlockToolbar(DrawingContext dc, double dpi, BlockFrame f, int row)
    {
        if (row < 0 || row >= _rows)
            return;

        bool atPrompt = _session?.Blocks.IsAtPrompt == true;
        (string Label, string Caption, BlockAction Action, bool Enabled)[] buttons =
        [
            ("Cmd", "Copy command", BlockAction.CopyCommand, f.Command.Length > 0),
            ("Output", "Copy output", BlockAction.CopyOutput, f.OutputStart >= 0),
            ("Both", "Copy command and output", BlockAction.CopyBoth, f.Command.Length > 0),
            f.Collapsed
                ? ("Expand", "Expand output", BlockAction.ToggleCollapse, true)
                : ("Collapse", f.CanCollapse ? "Collapse output" : "Collapse: only for output already scrolled into history", BlockAction.ToggleCollapse, f.CanCollapse),
            ("Re-run", atPrompt ? "Type the command at the prompt (no Enter)" : "Re-run: the shell is busy", BlockAction.Rerun, atPrompt && f.Command.Length > 0),
        ];

        double fontSize = Math.Max(10, Math.Min(12, _fontSize * 0.8));
        double height = Math.Max(16, Math.Min(_cellHeight - 2, 22));
        double y = row * _cellHeight + Math.Max(0, (_cellHeight - height) / 2);
        double right = ActualWidth - 6;
        double x = right;
        var texts = new FormattedText[buttons.Length];
        var rects = new Rect[buttons.Length];
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            var color = buttons[i].Enabled ? Color.FromRgb(0xE2, 0xE2, 0xE9) : Color.FromRgb(0x6B, 0x72, 0x80);
            texts[i] = new FormattedText(buttons[i].Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, fontSize, GetCachedBrush(color), dpi);
            double w = texts[i].WidthIncludingTrailingWhitespace + 12;
            x -= w;
            rects[i] = new Rect(x, y, w, height);
            x -= 2;
        }

        var statusColor = StatusColor(f.Finished, f.ExitCode);
        var status = new FormattedText(StatusLabel(f), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypefaceBold, fontSize, GetCachedBrush(statusColor), dpi);
        double statusWidth = status.WidthIncludingTrailingWhitespace + 12;
        x -= statusWidth;

        var panel = new Rect(Math.Max(_gridLeft, x - 2), y - 1, right - x + 4, height + 2);
        var border = new Pen(GetCachedBrush(Color.FromRgb(0x3A, 0x3A, 0x4C)), 1);
        border.Freeze();
        dc.DrawRoundedRectangle(GetCachedBrush(Color.FromArgb(240, 0x1A, 0x1A, 0x26)), border, panel, 4, 4);
        dc.DrawText(status, new Point(x + 6, y + (height - status.Height) / 2));

        for (int i = 0; i < buttons.Length; i++)
        {
            bool hot = i == _hoverButton;
            if (hot && buttons[i].Enabled)
                dc.DrawRoundedRectangle(GetCachedBrush(Color.FromRgb(0x33, 0x33, 0x48)), null, rects[i], 3, 3);
            dc.DrawText(texts[i], new Point(rects[i].X + 6, y + (height - texts[i].Height) / 2));
            _toolbarButtons.Add(new ToolbarButton(rects[i], buttons[i].Action, buttons[i].Enabled, buttons[i].Caption));
        }

        // Caption for the hovered button (the toolbar is drawn, so it has no WPF tooltips).
        if (_hoverButton >= 0 && _hoverButton < _toolbarButtons.Count)
            DrawCaption(dc, dpi, _toolbarButtons[_hoverButton].Caption, new Point(right, y + height + 3), alignRight: true);
    }

    private static string StatusLabel(BlockFrame f)
    {
        var duration = f.Duration is { } d ? " · " + FormatDuration(d) : "";
        if (!f.Finished)
            return "⋯ running";
        if (f.ExitCode is not { } code)
            return "•" + duration;
        return code == 0 ? "✓" + duration : $"✗ exit {code.ToString(CultureInfo.InvariantCulture)}{duration}";
    }

    private static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 1 ? $"{Math.Max(0, (int)d.TotalMilliseconds)} ms"
        : d.TotalMinutes < 1 ? d.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m {d.Seconds}s"
        : $"{(int)d.TotalHours}h {d.Minutes}m";

    /// <summary>A small dark label (button captions, file-link tooltips, toasts), kept inside the control.</summary>
    private void DrawCaption(DrawingContext dc, double dpi, string caption, Point anchor, bool alignRight = false, bool above = false, bool centered = false)
    {
        var text = new FormattedText(caption, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypeface, Math.Max(10, Math.Min(12, _fontSize * 0.8)), GetCachedBrush(Color.FromRgb(0xE2, 0xE2, 0xE9)), dpi)
        {
            MaxTextWidth = Math.Max(40, ActualWidth - 16),
            MaxLineCount = 2,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        double w = text.WidthIncludingTrailingWhitespace + 12;
        double h = text.Height + 6;
        double x = centered ? anchor.X - w / 2 : alignRight ? anchor.X - w : anchor.X;
        double y = above ? anchor.Y - h : anchor.Y;
        x = Math.Clamp(x, 2, Math.Max(2, ActualWidth - w - 2));
        y = Math.Clamp(y, 2, Math.Max(2, ActualHeight - h - 2));
        var border = new Pen(GetCachedBrush(Color.FromRgb(0x3A, 0x3A, 0x4C)), 1);
        border.Freeze();
        dc.DrawRoundedRectangle(GetCachedBrush(Color.FromArgb(245, 0x14, 0x14, 0x20)), border, new Rect(x, y, w, h), 4, 4);
        dc.DrawText(text, new Point(x + 6, y + 3));
    }
}
