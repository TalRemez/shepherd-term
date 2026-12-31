namespace ShepherdTerm.Rendering;

/// <summary>What a <see cref="FrameRect"/> covers inside its cells (sizes are resolved in device pixels by the renderer).</summary>
public enum RectKind : byte
{
    /// <summary>Whole cells (backgrounds, selection, search matches, block cursor).</summary>
    Cell,
    /// <summary>A line at the cell bottom (underline, URL hover).</summary>
    Underline,
    /// <summary>A line through the middle of the cell.</summary>
    Strike,
    /// <summary>Bar cursor at the left edge.</summary>
    CursorBar,
    /// <summary>Underline cursor (thicker than <see cref="Underline"/>).</summary>
    CursorUnderline,
    /// <summary>Hollow 1 px outline (unfocused pane cursor).</summary>
    Outline,
    /// <summary>Dashed line at the cell bottom (file link that doesn't exist).</summary>
    DashedUnderline,
    /// <summary>Thin vertical status bar at the left edge of the command-block gutter (Col ignored).</summary>
    GutterBar,
}

/// <summary>A colored rectangle aligned to the cell grid.</summary>
public struct FrameRect
{
    public short Row;
    public short Col;
    public short Span;
    /// <summary>Rows covered (0 or 1 = one row).</summary>
    public short RowSpan;
    public RectKind Kind;
    public uint Argb;
}

[Flags]
public enum GlyphStyle : byte
{
    None = 0,
    Bold = 1,
    Italic = 2,
}

/// <summary>One glyph placed at a grid cell. Identity in the atlas = (code point, combining text, style, span).</summary>
public struct FrameGlyph
{
    public short Row;
    public short Col;
    /// <summary>Cells the glyph spans (2 for wide characters).</summary>
    public byte Span;
    public GlyphStyle Style;
    public uint Argb;
    /// <summary>Unicode scalar value of the cell (surrogate pairs combined).</summary>
    public int CodePoint;
    /// <summary>Zero-width marks attached to the cell (combining, ZWJ, VS16), or null.</summary>
    public string? Combining;
}

/// <summary>
/// One immutable-once-sent frame: everything the render thread needs, with colors resolved and
/// cells reduced to rectangles and glyph instances. Built on the UI thread by
/// <see cref="FrameBuilder"/> (no buffer access afterwards) and recycled through a small pool.
/// </summary>
public sealed class TerminalFrame
{
    public int Cols;
    public int Rows;
    /// <summary>Font, size and device scale the frame was laid out with (cell size: <see cref="CellMetrics.For"/>).</summary>
    public FontMetricsKey Font;
    /// <summary>Left offset of the cell grid in DIPs (command-block gutter).</summary>
    public double GridLeft;
    public double Width;
    public double Height;
    public uint Background;

    /// <summary>Layer 1: cell backgrounds, selection, search matches (in that order).</summary>
    public FrameRect[] Backgrounds = new FrameRect[256];
    public int BackgroundCount;

    /// <summary>Layer 2: glyphs.</summary>
    public FrameGlyph[] Glyphs = new FrameGlyph[1024];
    public int GlyphCount;

    /// <summary>Layer 3: underline/strikethrough/URL lines and the cursor shape.</summary>
    public FrameRect[] Decorations = new FrameRect[64];
    public int DecorationCount;

    /// <summary>Layer 4: glyph redrawn on top of a block cursor (Span == 0 when none).</summary>
    public FrameGlyph CursorGlyph;

    /// <summary>Layer 5: glyphs over the decorations (sticky command header). Columns may be negative (gutter).</summary>
    public FrameGlyph[] TopGlyphs = new FrameGlyph[64];
    public int TopGlyphCount;

    /// <summary>Layer 6 (rare): UI shapes and text over everything (block toolbar, exit codes, captions, toasts), in DIPs.</summary>
    public FrameShape[] Shapes = new FrameShape[16];
    public int ShapeCount;

    // Overlays (rare; drawn with plain Skia calls).
    public string? ScrollIndicator;
    public bool BellFlash;
    public bool NotificationRing;
    public bool FocusRing;

    /// <summary>Monotonic id (diagnostics and latency probes).</summary>
    public long Sequence;
    /// <summary>Stopwatch timestamp of the oldest change this frame shows (latency probes; 0 = unknown).</summary>
    public long ChangeTimestamp;
    /// <summary>Stopwatch timestamp when the UI thread finished building the frame (latency tracing).</summary>
    public long BuiltTimestamp;

    public void Reset()
    {
        BackgroundCount = 0;
        GlyphCount = 0;
        DecorationCount = 0;
        CursorGlyph = default;
        TopGlyphCount = 0;
        ShapeCount = 0;
        GridLeft = 0;
        ScrollIndicator = null;
        BellFlash = NotificationRing = FocusRing = false;
        ChangeTimestamp = 0;
        BuiltTimestamp = 0;
    }

    public void AddBackground(int row, int col, int span, uint argb, RectKind kind = RectKind.Cell, int rowSpan = 1)
    {
        if (BackgroundCount == Backgrounds.Length)
            Array.Resize(ref Backgrounds, Backgrounds.Length * 2);
        Backgrounds[BackgroundCount++] = new FrameRect { Row = (short)row, Col = (short)col, Span = (short)span, RowSpan = (short)rowSpan, Kind = kind, Argb = argb };
    }

    public void AddDecoration(int row, int col, int span, uint argb, RectKind kind, int rowSpan = 1)
    {
        if (DecorationCount == Decorations.Length)
            Array.Resize(ref Decorations, Decorations.Length * 2);
        Decorations[DecorationCount++] = new FrameRect { Row = (short)row, Col = (short)col, Span = (short)span, RowSpan = (short)rowSpan, Kind = kind, Argb = argb };
    }

    public ref FrameGlyph AddTopGlyph()
    {
        if (TopGlyphCount == TopGlyphs.Length)
            Array.Resize(ref TopGlyphs, TopGlyphs.Length * 2);
        return ref TopGlyphs[TopGlyphCount++];
    }

    public ref FrameShape AddShape()
    {
        if (ShapeCount == Shapes.Length)
            Array.Resize(ref Shapes, Shapes.Length * 2);
        ref var s = ref Shapes[ShapeCount++];
        s = default;
        return ref s;
    }

    public ref FrameGlyph AddGlyph()
    {
        if (GlyphCount == Glyphs.Length)
            Array.Resize(ref Glyphs, Glyphs.Length * 2);
        return ref Glyphs[GlyphCount++];
    }
}

public enum ShapeKind : byte
{
    /// <summary>Filled rounded rectangle with an optional 1 px border.</summary>
    Panel,
    /// <summary>One line of UI text (top-left at X/Y), clipped to W when W &gt; 0.</summary>
    Text,
}

/// <summary>
/// An overlay element in DIPs (pane coordinates). Strings come from caches (labels, captions)
/// so building a frame doesn't allocate.
/// </summary>
public struct FrameShape
{
    public ShapeKind Kind;
    public float X, Y, W, H;
    public uint Fill;
    public uint Stroke;
    public float Radius;
    public string? Text;
    public float FontSize;
    public bool Bold;
}

/// <summary>Font configuration a frame was laid out with (font size in DIPs, device pixels per DIP); the atlas is keyed on it.</summary>
public readonly record struct FontMetricsKey(string Family, double Size, double Scale);
