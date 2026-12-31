using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Rendering;

/// <summary>Per-frame view state the builder needs besides the cell copy.</summary>
public struct FrameState
{
    public (SelectionPoint Start, SelectionPoint End)? Selection;
    public HashSet<(int Row, int Col)>? SearchMatches;
    public HashSet<(int Row, int Col)>? CurrentSearchMatch;
    public (int Row, int StartCol, int EndCol)? HoveredUrl;
    public bool PaneFocused;
    /// <summary>Blink phase: false hides a blinking cursor.</summary>
    public bool CursorBlinkOn;
    /// <summary>User setting ("block", "underline", "bar"), used when the app didn't request a shape.</summary>
    public string CursorStyleSetting;
    public bool CursorBlinkSetting;
    public bool BellFlash;
    public bool HasNotification;

    /// <summary>Cell metrics and pane size in DIPs (overlay layout: toolbar, captions, toasts).</summary>
    public CellMetrics? Metrics;
    public double Width, Height;
    /// <summary>Left offset of the cell grid in DIPs (command-block gutter).</summary>
    public double GridLeft;

    /// <summary>Command-block snapshot of this frame (taken with the viewport copy), or null.</summary>
    public BlockLayout? Blocks;
    public CommandBlock? HoverBlock;
    /// <summary>Block highlighted by Ctrl+Shift+Up/Down navigation.</summary>
    public CommandBlock? NavBlock;
    /// <summary>Hovered toolbar button index (-1 = none).</summary>
    public int HoverButton;
    /// <summary>The shell is at a prompt (enables Re-run).</summary>
    public bool AtPrompt;

    /// <summary>Ctrl+hovered file path (dashed when the file doesn't exist).</summary>
    public (int Row, int StartCol, int EndCol, bool Exists)? HoveredPath;
    /// <summary>Tooltip for the hovered link, anchored at a cell.</summary>
    public string? LinkCaption;
    public (int Row, int Col)? LinkCaptionAt;
    /// <summary>Small message at the bottom of the pane.</summary>
    public string? Toast;
    /// <summary>Input method composition (dead key, CJK preedit) drawn over the cursor cell, or null.</summary>
    public string? Preedit;
}

/// <summary>
/// UI-thread half of the renderer: turns the viewport copy taken under the buffer lock into a
/// <see cref="TerminalFrame"/>. Same color rules as the WPF renderer: palette indexes resolved
/// through the theme at render time, SGR 7 swaps after resolution, selection uses the theme's
/// selection colors (or inverts), highlight rules recolor default-foreground cells only, bold uses
/// the bold face (no brightening). Nothing per cell does contrast math (memoised per pair) and
/// nothing allocates per cell. Wide/surrogate/combining cells become one glyph each at their
/// grid column; continuation cells draw nothing.
/// </summary>
public sealed partial class FrameBuilder
{
    private GhosttyTheme _theme;
    private uint _themeBg, _themeFg;
    private bool _themeValid;
    private readonly ReadableArgbCache _selectionReadable = new(2.0);
    private readonly Dictionary<ushort, uint> _highlightColors = [];
    private readonly HighlightRowCache _highlight = new();
    private TerminalCell[] _rowCells = [];
    private uint[] _rowFg = [];
    private uint[] _rowBg = [];
    private bool[] _rowHasBg = [];
    private (int Offset, int Count, string Text) _indicator = (0, 0, "");

    public static readonly uint FallbackBackground = Argb.FromRgb(30, 30, 30);
    public static readonly uint FallbackForeground = Argb.FromRgb(204, 204, 204);
    private static readonly uint SearchMatchColor = Argb.FromArgb(100, 0xFB, 0xBF, 0x24);
    private static readonly uint CurrentMatchColor = Argb.FromArgb(180, 0xFB, 0x92, 0x3C);
    private static readonly uint UrlColor = Argb.FromRgb(0x81, 0x8C, 0xF8);

    public FrameBuilder(GhosttyTheme theme) => _theme = theme;

    public GhosttyTheme Theme
    {
        get => _theme;
        set
        {
            _theme = value;
            InvalidateCaches();
        }
    }

    public HighlightRuleSet Highlighting
    {
        get => _highlight.Rules;
        set
        {
            if (ReferenceEquals(_highlight.Rules, value)) return;
            _highlight.Rules = value;
            _highlightColors.Clear();
        }
    }

    /// <summary>Highlight row cache (diagnostics, tests).</summary>
    public HighlightRowCache HighlightCache => _highlight;

    public void InvalidateCaches()
    {
        _themeValid = false;
        _selectionReadable.Clear();
        _highlightColors.Clear();
    }

    public uint EffectiveBackground { get { EnsureTheme(); return _themeBg; } }
    public uint EffectiveForeground { get { EnsureTheme(); return _themeFg; } }

    private void EnsureTheme()
    {
        if (_themeValid) return;
        var bg = _theme.Background;
        _themeBg = bg.IsDefault ? FallbackBackground : Argb.FromRgb(bg.R, bg.G, bg.B);
        var fg = _theme.Foreground;
        var fgc = fg.IsDefault ? FallbackForeground : Argb.FromRgb(fg.R, fg.G, fg.B);
        _themeFg = ArgbContrast.Readable(fgc, _themeBg, 1.5);
        _themeValid = true;
    }

    /// <summary>Theme/palette color as ARGB (palette indexes resolved through the active theme).</summary>
    public uint ToArgb(TerminalColor c)
    {
        var rgb = c.Resolve(_theme.Palette);
        return Argb.FromRgb(rgb.R, rgb.G, rgb.B);
    }

    /// <summary>A cell's final colors; <c>hasBg</c> false means "theme background" (nothing to paint).</summary>
    public (uint Fg, uint Bg, bool HasBg) ResolveCellColors(in TerminalAttribute attr, bool isSelected)
    {
        EnsureTheme();
        uint fg = attr.Foreground.IsDefault ? _themeFg : ToArgb(attr.Foreground);
        bool hasBg = !attr.Background.IsDefault;
        uint bg = hasBg ? ToArgb(attr.Background) : 0;

        if ((attr.Flags & CellFlags.Inverse) != 0)
        {
            uint swapped = hasBg ? bg : _themeBg;
            bg = fg;
            hasBg = true;
            fg = swapped;
        }

        if (isSelected)
        {
            if (_theme.SelectionBackground is { IsDefault: false } selBg)
            {
                bg = ToArgb(selBg);
                hasBg = true;
                fg = _theme.SelectionForeground is { IsDefault: false } selFg ? ToArgb(selFg) : _selectionReadable.Get(fg, bg);
            }
            else
            {
                uint swapped = hasBg ? bg : _themeBg;
                bg = fg;
                hasBg = true;
                fg = swapped;
            }
        }
        return (fg, bg, hasBg);
    }

    private static bool SameColors(in TerminalAttribute a, in TerminalAttribute b) =>
        ((a.Flags ^ b.Flags) & CellFlags.Inverse) == 0 && a.Foreground.Equals(b.Foreground) && a.Background.Equals(b.Background);

    /// <summary>Inclusive selected column range of a row (same rule as TerminalSelection.IsSelected).</summary>
    public static (int From, int To) SelectedColumns((SelectionPoint Start, SelectionPoint End)? range, int row)
    {
        if (range is not { } r || row < r.Start.Row || row > r.End.Row)
            return (int.MaxValue, int.MinValue);
        int from = row == r.Start.Row ? r.Start.Col : int.MinValue;
        int to = row == r.End.Row ? r.End.Col : int.MaxValue;
        return (from, to);
    }

    /// <summary>Fills <paramref name="frame"/> from <paramref name="view"/> (a copy; the buffer lock is not held).</summary>
    public void Build(TerminalFrame frame, TerminalViewport view, int cols, int rows, in FrameState state)
    {
        frame.Reset();
        EnsureTheme();
        frame.Cols = cols;
        frame.Rows = rows;
        frame.Background = _themeBg;
        frame.GridLeft = state.GridLeft;

        if (_rowCells.Length < cols)
        {
            _rowCells = new TerminalCell[cols];
            _rowFg = new uint[cols];
            _rowBg = new uint[cols];
            _rowHasBg = new bool[cols];
        }

        var search = state.SearchMatches is { Count: > 0 } s ? s : null;
        var current = state.CurrentSearchMatch is { Count: > 0 } c0 ? c0 : null;
        bool highlightOn = !_highlight.Rules.IsEmpty;

        for (int row = 0; row < rows; row++)
        {
            var (selFrom, selTo) = SelectedColumns(state.Selection, row);
            bool haveMemo = false;
            TerminalAttribute memoAttr = default;
            bool memoSelected = false;
            uint memoFg = 0, memoBg = 0;
            bool memoHasBg = false;

            // Pass 1: colors per cell (memoised per attribute run) and merged background runs.
            int runStart = -1;
            uint runColor = 0;
            // The viewport is already a private copy: read it in place unless highlight rules
            // will edit cell flags (then work on a scratch copy of the row).
            TerminalCell[] line;
            if (!highlightOn && row < view.ViewRows && view.ViewCols >= cols)
            {
                line = view.Lines[row];
            }
            else
            {
                for (int col = 0; col < cols; col++)
                    _rowCells[col] = view.CellAt(row, col);
                line = _rowCells;
            }

            for (int col = 0; col < cols; col++)
            {
                ref readonly var cell = ref line[col];
                bool selected = col >= selFrom && col <= selTo;
                if (!haveMemo || selected != memoSelected || !SameColors(cell.Attribute, memoAttr))
                {
                    (memoFg, memoBg, memoHasBg) = ResolveCellColors(cell.Attribute, selected);
                    memoAttr = cell.Attribute;
                    memoSelected = selected;
                    haveMemo = true;
                }
                _rowFg[col] = memoFg;
                _rowBg[col] = memoBg;
                _rowHasBg[col] = memoHasBg;

                if (memoHasBg)
                {
                    if (runStart >= 0 && runColor != memoBg)
                    {
                        frame.AddBackground(row, runStart, col - runStart, runColor);
                        runStart = -1;
                    }
                    if (runStart < 0)
                    {
                        runStart = col;
                        runColor = memoBg;
                    }
                }
                else if (runStart >= 0)
                {
                    frame.AddBackground(row, runStart, col - runStart, runColor);
                    runStart = -1;
                }
            }
            if (runStart >= 0)
                frame.AddBackground(row, runStart, cols - runStart, runColor);

            if (highlightOn)
                ApplyRowHighlights(row, cols, selFrom, selTo);

            if (search != null || current != null)
            {
                for (int col = 0; col < cols; col++)
                {
                    if (current != null && current.Contains((row, col)))
                        frame.AddBackground(row, col, 1, CurrentMatchColor);
                    else if (search != null && search.Contains((row, col)))
                        frame.AddBackground(row, col, 1, SearchMatchColor);
                }
            }

            if (state.HoveredUrl is { } url && url.Row == row)
                frame.AddDecoration(row, url.StartCol, url.EndCol - url.StartCol + 1, UrlColor, RectKind.Underline);
            if (state.HoveredPath is { } path && path.Row == row)
                frame.AddDecoration(row, path.StartCol, path.EndCol - path.StartCol + 1,
                    path.Exists ? FileLinkColor : BlockNeutralColor, path.Exists ? RectKind.Underline : RectKind.DashedUnderline);

            // Pass 2: one glyph per drawn cell; decorations as runs.
            int decoStart = -1;
            uint decoColor = 0;
            CellFlags decoFlags = 0;
            for (int col = 0; col < cols; col++)
            {
                ref readonly var cell = ref line[col];
                var flags = cell.Attribute.Flags;
                var lineFlags = flags & (CellFlags.Underline | CellFlags.Strikethrough);
                uint fg = _rowFg[col];
                if ((flags & CellFlags.Dim) != 0)
                    fg = Argb.WithAlpha(fg, 128);

                // Underline/strike runs (spaces included, as WPF draws them across the run).
                if (decoStart >= 0 && (lineFlags != decoFlags || fg != decoColor))
                {
                    EmitDecorations(frame, row, decoStart, col - decoStart, decoColor, decoFlags);
                    decoStart = -1;
                }
                if (lineFlags != 0 && decoStart < 0)
                {
                    decoStart = col;
                    decoColor = fg;
                    decoFlags = lineFlags;
                }

                if (cell.Character == '\0' || cell.Character == ' ' || (flags & CellFlags.Hidden) != 0)
                    continue;

                ref var g = ref frame.AddGlyph();
                g.Row = (short)row;
                g.Col = (short)col;
                g.Span = (byte)(cell.Width == 2 ? 2 : 1);
                g.Style = StyleOf(flags);
                g.Argb = fg;
                g.CodePoint = CodePointOf(cell);
                g.Combining = cell.Combining;
            }
            if (decoStart >= 0)
                EmitDecorations(frame, row, decoStart, cols - decoStart, decoColor, decoFlags);
        }

        if (state.Blocks is { Active: true } layout)
        {
            AddBlocks(frame, view, cols, rows, layout, state);
        }
        else
        {
            _toolbar.Clear();
            StickyBlock = null;
        }

        bool scrolledBack = view.ScrollOffset < 0;
        if (!scrolledBack && view.CursorVisible)
            AddCursor(frame, view, cols, rows, state);
        if (!scrolledBack && state.Preedit != null)
            AddPreedit(frame, view, cols, rows, state);

        if (scrolledBack)
        {
            // Cached: a frame while scrolled back (block hover, blink) doesn't allocate.
            if (_indicator.Offset != view.ScrollOffset || _indicator.Count != view.ScrollbackCount)
                _indicator = (view.ScrollOffset, view.ScrollbackCount, $"[{-view.ScrollOffset}/{view.ScrollbackCount}]");
            frame.ScrollIndicator = _indicator.Text;
        }
        frame.BellFlash = state.BellFlash;
        frame.NotificationRing = state.HasNotification;
        frame.FocusRing = state.PaneFocused;
        AddCaptions(frame, rows, state);
    }

    private static void EmitDecorations(TerminalFrame frame, int row, int col, int span, uint argb, CellFlags flags)
    {
        if ((flags & CellFlags.Underline) != 0)
            frame.AddDecoration(row, col, span, argb, RectKind.Underline);
        if ((flags & CellFlags.Strikethrough) != 0)
            frame.AddDecoration(row, col, span, argb, RectKind.Strike);
    }

    public static GlyphStyle StyleOf(CellFlags flags) =>
        ((flags & CellFlags.Bold) != 0 ? GlyphStyle.Bold : 0) | ((flags & CellFlags.Italic) != 0 ? GlyphStyle.Italic : 0);

    public static int CodePointOf(in TerminalCell cell) =>
        cell.LowSurrogate != '\0' && char.IsHighSurrogate(cell.Character)
            ? char.ConvertToUtf32(cell.Character, cell.LowSurrogate)
            : cell.Character;

    private void ApplyRowHighlights(int row, int cols, int selFrom, int selTo)
    {
        var rules = _highlight.Rules;
        var styles = _highlight.GetRowStyles(_rowCells.AsSpan(0, cols));
        if (styles.IsEmpty)
            return;
        int n = Math.Min(styles.Length, cols);
        for (int c = 0; c < n; c++)
        {
            var index = styles[c];
            if (index == 0)
                continue;
            ref var cell = ref _rowCells[c];
            if (!HighlightRuleSet.IsEligible(cell) || (c >= selFrom && c <= selTo))
                continue;
            var style = rules.StyleAt(index);
            _rowFg[c] = HighlightColor(index, style);
            if (style.Bold) cell.Attribute.Flags |= CellFlags.Bold;
            if (style.Italic) cell.Attribute.Flags |= CellFlags.Italic;
            if (style.Underline) cell.Attribute.Flags |= CellFlags.Underline;
        }
    }

    /// <summary>Rule color nudged toward black/white until readable on the theme background (as WPF).</summary>
    private uint HighlightColor(ushort index, HighlightStyle style)
    {
        if (_highlightColors.TryGetValue(index, out var cached))
            return cached;
        var bg = _themeBg;
        var fg = style.Foreground;
        uint color = Argb.FromRgb(fg.R, fg.G, fg.B);
        uint target = ArgbContrast.ContrastingColor(bg);
        for (int i = 0; i < 6 && ArgbContrast.ContrastRatio(color, bg) < 3.0; i++)
        {
            color = Argb.FromRgb(
                (byte)((Argb.R(color) + Argb.R(target)) / 2),
                (byte)((Argb.G(color) + Argb.G(target)) / 2),
                (byte)((Argb.B(color) + Argb.B(target)) / 2));
        }
        _highlightColors[index] = color;
        return color;
    }

    /// <summary>Effective cursor shape: an app's DECSCUSR request wins over the user setting.</summary>
    public static (string Shape, bool Blink) CursorShape(int cursorStyle, string? setting, bool settingBlink) => cursorStyle switch
    {
        1 => ("block", true),
        2 => ("block", false),
        3 => ("underline", true),
        4 => ("underline", false),
        5 => ("bar", true),
        6 => ("bar", false),
        _ => ((setting ?? "bar").ToLowerInvariant(), settingBlink),
    };

    private void AddCursor(TerminalFrame frame, TerminalViewport view, int cols, int rows, in FrameState state)
    {
        if (view.BufferRows <= 0 || view.BufferCols <= 0)
            return;
        int row = view.CursorRow, col = view.CursorCol;
        if (row < 0 || row >= rows || col < 0 || col >= cols)
            return;

        // On a wide glyph's continuation cell, step back onto the glyph.
        var cell = view.CellAt(row, col);
        if (cell.Width == 0 && cell.Character == '\0' && col > 0 && view.CellAt(row, col - 1).Width == 2)
        {
            col--;
            cell = view.CellAt(row, col);
        }
        int span = cell.Width == 2 && col + 1 < view.BufferCols ? 2 : 1;
        uint cursorColor = _theme.CursorColor is { IsDefault: false } cc ? ToArgb(cc) : _themeFg;

        if (!state.PaneFocused)
        {
            frame.AddDecoration(row, col, span, Argb.WithAlpha(cursorColor, 160), RectKind.Outline);
            return;
        }

        var (shape, blink) = CursorShape(view.CursorStyle, state.CursorStyleSetting, state.CursorBlinkSetting);
        if (blink && !state.CursorBlinkOn)
            return;

        switch (shape)
        {
            case "block":
                frame.AddDecoration(row, col, span, cursorColor, RectKind.Cell);
                if (cell.Character != '\0' && cell.Character != ' ' && (cell.Attribute.Flags & CellFlags.Hidden) == 0)
                {
                    var (_, cellBg, hasBg) = ResolveCellColors(cell.Attribute, isSelected: false);
                    uint text = hasBg ? cellBg : _themeBg;
                    if (ArgbContrast.ContrastRatio(text, cursorColor) < 1.5)
                        text = ArgbContrast.ContrastingColor(cursorColor);
                    frame.CursorGlyph = new FrameGlyph
                    {
                        Row = (short)row,
                        Col = (short)col,
                        Span = (byte)span,
                        Style = StyleOf(cell.Attribute.Flags),
                        Argb = text,
                        CodePoint = CodePointOf(cell),
                        Combining = cell.Combining,
                    };
                }
                break;
            case "underline":
                frame.AddDecoration(row, col, span, cursorColor, RectKind.CursorUnderline);
                break;
            default:
                frame.AddDecoration(row, col, span, cursorColor, RectKind.CursorBar);
                break;
        }
    }
}
