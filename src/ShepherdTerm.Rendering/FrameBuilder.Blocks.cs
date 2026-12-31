using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Rendering;

/// <summary>What a command-block toolbar button does.</summary>
public enum BlockAction { CopyCommand, CopyOutput, CopyBoth, ToggleCollapse, Rerun }

/// <summary>A toolbar button of the hovered block in the last frame (DIPs, pane coordinates).</summary>
public readonly record struct BlockToolbarButton(float X, float Y, float W, float H, BlockAction Action, bool Enabled, string Caption)
{
    public bool Contains(double x, double y) => x >= X && x < X + W && y >= Y && y < Y + H;
}

// Command blocks in the frame (port of the WPF TerminalControl.Blocks drawing): gutter marks and
// status bars, hover/navigation highlight, collapsed-output placeholder rows, the sticky command
// header and the hover toolbar; plus file-link underlines, link captions and toasts. Everything
// comes from the BlockLayout snapshot taken under the buffer lock; nothing here allocates once
// warm (labels are cached, widths memoised by UiText).
public sealed partial class FrameBuilder
{
    // Color-blind-safe status colors (the highlight palette's blue / orange), never the only cue:
    // success is a ✓, failure a ✗ plus the exit code.
    public static readonly uint BlockSuccessColor = Argb.FromRgb(0x60, 0xA5, 0xFA);
    public static readonly uint BlockFailureColor = Argb.FromRgb(0xFB, 0x92, 0x3C);
    public static readonly uint BlockNeutralColor = Argb.FromRgb(0x9C, 0xA3, 0xAF);
    public static readonly uint FileLinkColor = Argb.FromRgb(0x22, 0xD3, 0xEE);
    private static readonly uint HoverHighlight = Argb.FromArgb(18, 0xFF, 0xFF, 0xFF);
    private static readonly uint PlaceholderBand = Argb.WithAlpha(BlockNeutralColor, 40);
    private static readonly uint PlaceholderText = Argb.WithAlpha(BlockNeutralColor, 220);
    private static readonly uint PanelFill = Argb.FromArgb(240, 0x1A, 0x1A, 0x26);
    private static readonly uint CaptionFill = Argb.FromArgb(245, 0x14, 0x14, 0x20);
    private static readonly uint PanelBorder = Argb.FromRgb(0x3A, 0x3A, 0x4C);
    private static readonly uint ButtonHot = Argb.FromRgb(0x33, 0x33, 0x48);
    private static readonly uint TextColor = Argb.FromRgb(0xE2, 0xE2, 0xE9);
    private static readonly uint TextDisabled = Argb.FromRgb(0x6B, 0x72, 0x80);

    private readonly UiText _ui = new();
    private readonly List<BlockToolbarButton> _toolbar = [];
    private readonly Dictionary<int, string> _placeholderLabels = [];
    private (CommandBlock? Block, bool Finished, int? Exit, TimeSpan? Duration, string Label) _statusLabel;
    private readonly (string Label, BlockAction Action)[] _buttonSpecs =
    [
        ("Cmd", BlockAction.CopyCommand),
        ("Output", BlockAction.CopyOutput),
        ("Both", BlockAction.CopyBoth),
        ("Collapse", BlockAction.ToggleCollapse),
        ("Re-run", BlockAction.Rerun),
    ];
    private readonly float[] _buttonWidths = new float[5];

    /// <summary>Toolbar buttons of the hovered block in the last frame (hit-testing).</summary>
    public IReadOnlyList<BlockToolbarButton> ToolbarButtons => _toolbar;

    /// <summary>Block whose command is pinned as the sticky header in the last frame, and its rectangle (DIPs).</summary>
    public CommandBlock? StickyBlock { get; private set; }
    public (float X, float Y, float W, float H) StickyRect { get; private set; }

    /// <summary>UI-thread text measurer (same fonts the renderer draws overlays with).</summary>
    public UiText UiText => _ui;

    private PaneHeaderColors _headerColors = PaneHeaderColors.Default;

    /// <summary>
    /// Pane header colors (Settings → Appearance → Pane header) for the sticky command header.
    /// Default = derived from the terminal background as before.
    /// </summary>
    public PaneHeaderColors HeaderColors
    {
        get => _headerColors;
        set => _headerColors = value ?? PaneHeaderColors.Default;
    }

    private uint HeaderBackground()
    {
        if (_headerColors.Background is { } custom)
            return Argb.FromRgb(custom.R, custom.G, custom.B);
        var bg = _themeBg;
        return Argb.FromRgb((byte)Math.Min(255, Argb.R(bg) + 18), (byte)Math.Min(255, Argb.G(bg) + 18), (byte)Math.Min(255, Argb.B(bg) + 22));
    }

    /// <summary>Sticky header text: the theme foreground by default, else the header title color (contrast on the header background).</summary>
    private uint HeaderForeground(uint headerBg)
    {
        if (_headerColors.IsDefault)
            return _themeFg;
        var title = _headerColors.TitleOn(new TerminalColor(Argb.R(headerBg), Argb.G(headerBg), Argb.B(headerBg)));
        return Argb.FromRgb(title.R, title.G, title.B);
    }

    public static uint StatusColor(bool finished, int? exitCode) =>
        !finished || exitCode is null ? BlockNeutralColor : exitCode == 0 ? BlockSuccessColor : BlockFailureColor;

    private float UiFontSize => (float)Math.Max(10, Math.Min(12, _theme.FontSize * 0.8));

    private void AddBlocks(TerminalFrame frame, TerminalViewport view, int cols, int rows, BlockLayout layout, in FrameState state)
    {
        int gutter = layout.Options.GutterCells;
        var metrics = state.Metrics;

        // Collapsed-output placeholder rows: a band and the label in the terminal font.
        if (layout.RowMapActive)
        {
            for (int r = 0; r < rows; r++)
            {
                if (layout.PlaceholderAt(r) is not { } range)
                    continue;
                frame.AddBackground(r, 0, cols, PlaceholderBand);
                if (!_placeholderLabels.TryGetValue(range.Count, out var label))
                    _placeholderLabels[range.Count] = label = BlockLayout.PlaceholderLabel(range.Count);
                AddTextGlyphs(frame, r, 1, cols - 1, label, PlaceholderText, top: false);
            }
        }

        var blocks = layout.Blocks;
        var rowAbs = layout.RowAbs;
        int hoverFirstRow = -1;
        BlockSnapshot hovered = default;
        bool haveHovered = false;
        for (int i = 0; i < blocks.Count; i++)
        {
            var f = blocks[i];
            int first = -1, last = -1, promptRow = -1;
            for (int r = 0; r < rows && r < rowAbs.Length; r++)
            {
                long abs = rowAbs[r];
                if (abs < f.PromptLine || abs > f.EndLine)
                    continue;
                if (first < 0) first = r;
                last = r;
                if (abs == f.PromptLine && !layout.IsPlaceholderRow(r))
                    promptRow = r;
            }
            if (first < 0)
                continue;

            uint color = StatusColor(f.Finished, f.ExitCode);
            bool highlighted = ReferenceEquals(f.Block, state.HoverBlock) || ReferenceEquals(f.Block, state.NavBlock);
            if (highlighted)
            {
                // Subtle highlight of the whole block (render-only overlay).
                frame.AddBackground(first, 0, cols, HoverHighlight, RectKind.Cell, last - first + 1);
                if (ReferenceEquals(f.Block, state.HoverBlock))
                {
                    hovered = f;
                    haveHovered = true;
                    hoverFirstRow = first;
                }
            }

            if (gutter <= 0)
                continue;

            // Thin bar along the block, then the status mark on the prompt row (+ exit code below a ✗).
            frame.AddBackground(first, -gutter, 1, Argb.WithAlpha(color, highlighted ? (byte)230 : (byte)120), RectKind.GutterBar, last - first + 1);
            if (promptRow >= 0)
            {
                ref var g = ref frame.AddGlyph();
                g.Row = (short)promptRow;
                g.Col = (short)-gutter;
                g.Span = 2;
                g.Style = GlyphStyle.None;
                g.Argb = color;
                g.CodePoint = BlockLayout.GutterCodePoint(f.Finished, f.ExitCode);
                g.Combining = null;

                if (f.Finished && f.ExitCode is { } code && code != 0 && promptRow + 1 <= last && metrics != null)
                    AddGutterLabel(frame, metrics, promptRow + 1, BlockLayout.ExitCodeLabel(code), color, state.GridLeft);
            }
        }

        StickyBlock = null;
        StickyRect = default;
        if (layout.Options.StickyHeader && view.ScrollOffset < 0)
            AddStickyHeader(frame, cols, rows, layout, gutter, state);

        if (haveHovered && metrics != null)
            AddToolbar(frame, metrics, hovered, StickyBlock != null && hoverFirstRow == 0 ? 1 : hoverFirstRow, state);
    }

    private void AddGutterLabel(TerminalFrame frame, CellMetrics m, int row, string label, uint color, double gridLeft)
    {
        float size = (float)Math.Max(8, _theme.FontSize * 0.7);
        float w = _ui.Measure(label, size, bold: true);
        float lh = _ui.LineHeight(size, bold: true);
        ref var s = ref frame.AddShape();
        s.Kind = ShapeKind.Text;
        s.Text = label;
        s.FontSize = size;
        s.Bold = true;
        s.Fill = color;
        s.X = (float)(2 + Math.Max(0, (gridLeft - 2 - w) / 2));
        s.Y = (float)(row * m.CellHeight + Math.Max(0, (m.CellHeight - lh) / 2));
    }

    private void AddStickyHeader(TerminalFrame frame, int cols, int rows, BlockLayout layout, int gutter, in FrameState state)
    {
        var rowAbs = layout.RowAbs;
        if (rows < 3 || rowAbs.Length == 0 || rowAbs[0] < 0)
            return;
        long top = rowAbs[0];
        var blocks = layout.Blocks;
        for (int i = 0; i < blocks.Count; i++)
        {
            var f = blocks[i];
            if (f.OutputStart < 0 || top < f.OutputStart || top > f.EndLine || f.CommandLine >= top)
                continue;

            uint color = StatusColor(f.Finished, f.ExitCode);
            StickyBlock = f.Block;
            if (state.Metrics is { } m)
                StickyRect = ((float)state.GridLeft, 0, (float)(cols * m.CellWidth), (float)m.CellHeight);
            // Over the row-0 glyphs: decorations draw after them, the header text in the top layer.
            uint headerBg = HeaderBackground();
            uint headerFg = HeaderForeground(headerBg);
            frame.AddDecoration(0, -gutter, cols + gutter, headerBg, RectKind.Cell);
            frame.AddDecoration(0, 0, cols, Argb.WithAlpha(color, 200), RectKind.Underline);
            if (gutter > 0)
            {
                ref var g = ref frame.AddTopGlyph();
                g.Row = 0;
                g.Col = (short)-gutter;
                g.Span = 2;
                g.Argb = color;
                g.CodePoint = BlockLayout.GutterCodePoint(f.Finished, f.ExitCode);
                g.Combining = null;
            }
            int col = AddTextGlyphs(frame, 0, 0, cols, "❯ ", headerFg, top: true);
            AddTextGlyphs(frame, 0, col, cols - col, f.Command, headerFg, top: true);
            return;
        }
    }

    /// <summary>
    /// Lays text out on the grid (one glyph per character, wide characters span two cells),
    /// ending with "…" when it doesn't fit. Returns the column after the text. No allocation.
    /// </summary>
    private static int AddTextGlyphs(TerminalFrame frame, int row, int col, int maxCols, string text, uint argb, bool top)
    {
        int end = col + Math.Max(0, maxCols);
        for (int i = 0; i < text.Length && col < end; i++)
        {
            int cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                cp = char.ConvertToUtf32(text[i], text[++i]);
            if (cp < 0x20 || cp == 0x7F)
                continue;
            int width = CharWidth.Of(cp);
            if (width <= 0)
                continue;
            bool last = col + width >= end && i < text.Length - 1;
            if (col + width > end || last)
            {
                cp = '…';
                width = 1;
            }
            if (cp != ' ')
            {
                ref var g = ref top ? ref frame.AddTopGlyph() : ref frame.AddGlyph();
                g.Row = (short)row;
                g.Col = (short)col;
                g.Span = (byte)width;
                g.Style = GlyphStyle.None;
                g.Argb = argb;
                g.CodePoint = cp;
                g.Combining = null;
            }
            col += width;
            if (cp == '…')
                break;
        }
        return col;
    }

    private void AddToolbar(TerminalFrame frame, CellMetrics m, in BlockSnapshot f, int row, in FrameState state)
    {
        _toolbar.Clear();
        if (row < 0 || row >= frame.Rows)
            return;

        float fontSize = UiFontSize;
        float cellH = (float)m.CellHeight;
        float height = Math.Max(16, Math.Min(cellH - 2, 22));
        float y = row * cellH + Math.Max(0, (cellH - height) / 2);
        float right = (float)state.Width - 6;
        float x = right;
        float lineH = _ui.LineHeight(fontSize);

        bool hasCommand = f.Command.Length > 0;
        for (int i = _buttonSpecs.Length - 1; i >= 0; i--)
        {
            var label = i == 3 && f.Collapsed ? "Expand" : _buttonSpecs[i].Label;
            float w = _ui.Measure(label, fontSize) + 12;
            _buttonWidths[i] = w;
            x -= w + 2;
        }
        x += 2;

        if (_statusLabel.Block != f.Block || _statusLabel.Finished != f.Finished || _statusLabel.Exit != f.ExitCode || _statusLabel.Duration != f.Duration)
            _statusLabel = (f.Block, f.Finished, f.ExitCode, f.Duration, BlockLayout.StatusLabel(f.Finished, f.ExitCode, f.Duration));
        string status = _statusLabel.Label;
        float statusWidth = _ui.Measure(status, fontSize, bold: true) + 12;
        float statusX = x - statusWidth;

        float panelX = Math.Max((float)state.GridLeft, statusX - 2);
        ref var panel = ref frame.AddShape();
        panel.Kind = ShapeKind.Panel;
        panel.X = panelX;
        panel.Y = y - 1;
        panel.W = right + 2 - panelX;
        panel.H = height + 2;
        panel.Fill = PanelFill;
        panel.Stroke = PanelBorder;
        panel.Radius = 4;

        ref var st = ref frame.AddShape();
        st.Kind = ShapeKind.Text;
        st.Text = status;
        st.FontSize = fontSize;
        st.Bold = true;
        st.Fill = StatusColor(f.Finished, f.ExitCode);
        st.X = statusX + 6;
        st.Y = y + (height - _ui.LineHeight(fontSize, bold: true)) / 2;

        float bx = x;
        for (int i = 0; i < _buttonSpecs.Length; i++)
        {
            var (label, action) = _buttonSpecs[i];
            bool enabled;
            string caption;
            switch (action)
            {
                case BlockAction.CopyCommand:
                    enabled = hasCommand;
                    caption = "Copy command";
                    break;
                case BlockAction.CopyOutput:
                    enabled = f.OutputStart >= 0;
                    caption = "Copy output";
                    break;
                case BlockAction.CopyBoth:
                    enabled = hasCommand;
                    caption = "Copy command and output";
                    break;
                case BlockAction.ToggleCollapse:
                    if (f.Collapsed)
                    {
                        label = "Expand";
                        enabled = true;
                        caption = "Expand output";
                    }
                    else
                    {
                        enabled = f.CanCollapse;
                        caption = f.CanCollapse ? "Collapse output" : "Collapse: only for output already scrolled into history";
                    }
                    break;
                default:
                    enabled = state.AtPrompt && hasCommand;
                    caption = state.AtPrompt ? "Type the command at the prompt (no Enter)" : "Re-run: the shell is busy";
                    break;
            }
            float w = _buttonWidths[i];
            var button = new BlockToolbarButton(bx, y, w, height, action, enabled, caption);
            _toolbar.Add(button);
            if (i == state.HoverButton && enabled)
            {
                ref var hot = ref frame.AddShape();
                hot.Kind = ShapeKind.Panel;
                hot.X = bx;
                hot.Y = y;
                hot.W = w;
                hot.H = height;
                hot.Fill = ButtonHot;
                hot.Radius = 3;
            }
            ref var t = ref frame.AddShape();
            t.Kind = ShapeKind.Text;
            t.Text = label;
            t.FontSize = fontSize;
            t.Fill = enabled ? TextColor : TextDisabled;
            t.X = bx + 6;
            t.Y = y + (height - lineH) / 2;
            bx += w + 2;
        }

        // Caption for the hovered button (the toolbar is drawn, so it has no native tooltips).
        if (state.HoverButton >= 0 && state.HoverButton < _toolbar.Count)
            AddCaption(frame, _toolbar[state.HoverButton].Caption, right, y + height + 3, alignRight: true, above: false, centered: false, state);
    }

    /// <summary>A small dark label (button captions, link tooltips, toasts), kept inside the pane.</summary>
    private void AddCaption(TerminalFrame frame, string caption, float ax, float ay, bool alignRight, bool above, bool centered, in FrameState state)
    {
        float size = UiFontSize;
        float maxW = Math.Max(40, (float)state.Width - 28);
        float w = Math.Min(_ui.Measure(caption, size), maxW) + 12;
        float h = _ui.LineHeight(size) + 6;
        float x = centered ? ax - w / 2 : alignRight ? ax - w : ax;
        float y = above ? ay - h : ay;
        x = Math.Clamp(x, 2, Math.Max(2, (float)state.Width - w - 2));
        y = Math.Clamp(y, 2, Math.Max(2, (float)state.Height - h - 2));

        ref var p = ref frame.AddShape();
        p.Kind = ShapeKind.Panel;
        p.X = x;
        p.Y = y;
        p.W = w;
        p.H = h;
        p.Fill = CaptionFill;
        p.Stroke = PanelBorder;
        p.Radius = 4;

        ref var t = ref frame.AddShape();
        t.Kind = ShapeKind.Text;
        t.Text = caption;
        t.FontSize = size;
        t.Fill = TextColor;
        t.X = x + 6;
        t.Y = y + 3;
        t.W = w - 12;
    }

    /// <summary>Link tooltip under (or above) the hovered URL/path, then the toast at the bottom.</summary>
    private void AddCaptions(TerminalFrame frame, int rows, in FrameState state)
    {
        if (state.Metrics is not { } m)
            return;
        if (state.LinkCaption is { } caption && state.LinkCaptionAt is { } at && at.Row < rows)
        {
            float x = (float)(state.GridLeft + at.Col * m.CellWidth);
            bool below = (at.Row + 2) * m.CellHeight < state.Height;
            float y = (float)(below ? (at.Row + 1) * m.CellHeight + 2 : at.Row * m.CellHeight - 2);
            AddCaption(frame, caption, x, y, alignRight: false, above: !below, centered: false, state);
        }
        if (state.Toast is { } toast)
            AddCaption(frame, toast, (float)state.Width / 2, (float)state.Height - 8, alignRight: false, above: true, centered: true, state);
    }

    /// <summary>
    /// The input method's uncommitted text at the cursor cell (terminal colours, underlined, as
    /// other terminals show it); the shell sees nothing until the input method commits.
    /// </summary>
    private void AddPreedit(TerminalFrame frame, TerminalViewport view, int cols, int rows, in FrameState state)
    {
        if (state.Preedit is not { Length: > 0 } text || state.Metrics is not { } m)
            return;
        int row = Math.Clamp(view.CursorRow, 0, Math.Max(0, rows - 1));
        int col = Math.Clamp(view.CursorCol, 0, Math.Max(0, cols - 1));
        float size = (float)m.Key.Size;
        float x = (float)(state.GridLeft + col * m.CellWidth), y = (float)(row * m.CellHeight);
        float w = Math.Min(_ui.Measure(text, size) + 2, Math.Max((float)m.CellWidth, (float)state.Width - x));
        float h = (float)m.CellHeight;

        ref var p = ref frame.AddShape();
        p.Kind = ShapeKind.Panel;
        p.X = x;
        p.Y = y;
        p.W = w;
        p.H = h;
        p.Fill = _themeBg;

        ref var t = ref frame.AddShape();
        t.Kind = ShapeKind.Text;
        t.Text = text;
        t.FontSize = size;
        t.Fill = _themeFg;
        t.X = x + 1;
        t.Y = y + Math.Max(0, (h - _ui.LineHeight(size)) / 2);
        t.W = w;

        ref var u = ref frame.AddShape();
        u.Kind = ShapeKind.Panel;
        u.X = x;
        u.Y = y + h - 2;
        u.W = w;
        u.H = 1;
        u.Fill = _themeFg;
    }
}
