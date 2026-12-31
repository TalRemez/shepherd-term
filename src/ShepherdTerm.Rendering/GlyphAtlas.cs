using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;

namespace ShepherdTerm.Rendering;

/// <summary>Where a rasterised glyph lives in the atlas.</summary>
internal struct AtlasEntry
{
    public byte Page;
    /// <summary>Color glyph (emoji): drawn untinted; mono glyphs are white coverage tinted per instance.</summary>
    public bool IsColor;
    /// <summary>Nothing visible (blank glyph): skipped.</summary>
    public bool Empty;
    public SKRect Src;
    /// <summary>Slot origin relative to the cell's top-left, device pixels (negative: the slot's padding).</summary>
    public float OffsetX, OffsetY;
}

/// <summary>
/// Glyph cache for one font configuration and graphics context: every distinct (code point,
/// combining marks, style, span) is rasterised once with Skia into a small CPU scratch bitmap
/// (grayscale coverage, color kept for emoji), then copied into a page surface (GPU texture when
/// a GRContext is available, raster otherwise). Frames draw every glyph as a textured quad from
/// these pages. Slots have the cell's size plus padding so italic overhang, descenders and
/// combining marks aren't clipped; glyphs wider than their cells are scaled down and wide glyphs
/// centered, as in the WPF renderer. Not thread-safe: used on the render thread only.
/// </summary>
internal sealed class GlyphAtlas : IDisposable
{
    public const int PageSize = 1024;
    private const int MaxPages = 8;
    /// <summary>Cells covered by the solid white block in page 0 (rectangles are sub-rects of it).</summary>
    public const int WhiteBlockCells = 32;

    private static readonly Dictionary<(FontMetricsKey, nint), GlyphAtlas> Registry = [];

    private readonly CellMetrics _m;
    private readonly GRContext? _gr;
    private readonly List<Page> _pages = [];
    private readonly AtlasEntry?[] _ascii = new AtlasEntry?[128 * 4 * 2];
    private readonly Dictionary<long, AtlasEntry> _map = [];
    private readonly Dictionary<(long, string), AtlasEntry> _clusters = [];
    private readonly Dictionary<nint, (Face Face, HarfBuzzSharp.Font Font)> _hb = [];
    private readonly int _padX, _padY, _slotH;
    private int _shelfX, _shelfY;
    private bool _resetPending;
    private SKBitmap? _scratch;
    private SKCanvas? _scratchCanvas;
    private readonly SKPaint _glyphPaint = new() { Color = SKColors.White, IsAntialias = true };

    public SKRect WhiteBlock { get; private set; }
    public CellMetrics Metrics => _m;
    public int PageCount => _pages.Count;
    public int GlyphCount => _map.Count + _clusters.Count + _ascii.Count(e => e != null);
    /// <summary>Glyphs rasterised so far (diagnostics/perf).</summary>
    public long Rasterised { get; private set; }

    private GlyphAtlas(CellMetrics metrics, GRContext? gr)
    {
        _m = metrics;
        _gr = gr;
        _padX = (metrics.CellWidthPx + 1) / 2;
        _padY = (metrics.CellHeightPx + 3) / 4;
        _slotH = metrics.CellHeightPx + 2 * _padY;
        Reset();
    }

    public static GlyphAtlas For(CellMetrics metrics, GRContext? gr)
    {
        lock (Registry)
        {
            // A GPU atlas is shared by everything drawing with that context (one render thread). Raster
            // atlases (no GRContext: CPU fallback, headless tests) are per thread, since the atlas
            // isn't thread-safe and raster renderers can run on several threads at once.
            var key = (metrics.Key, gr?.Handle ?? -(nint)Environment.CurrentManagedThreadId);
            if (!Registry.TryGetValue(key, out var atlas))
            {
                atlas = new GlyphAtlas(metrics, gr);
                Registry[key] = atlas;
            }
            return atlas;
        }
    }

    private void Reset()
    {
        foreach (var p in _pages) p.Dispose();
        _pages.Clear();
        Array.Clear(_ascii);
        _map.Clear();
        _clusters.Clear();
        _resetPending = false;
        AddPage();
        // Solid white block at the top of page 0: every rectangle (backgrounds, selection,
        // underlines, cursor) is a sub-rect of it, so rectangles batch with the same atlas draw.
        int w = Math.Min(PageSize, WhiteBlockCells * _m.CellWidthPx), h = _m.CellHeightPx;
        using (var white = new SKPaint { Color = SKColors.White, IsAntialias = false })
            _pages[0].Canvas.DrawRect(0, 0, w, h, white);
        _pages[0].Dirty = true;
        WhiteBlock = new SKRect(0, 0, w, h);
        _shelfX = 0;
        _shelfY = h + 1;
    }

    /// <summary>Called at frame start: applies a reset requested when the atlas filled up.</summary>
    public void BeginFrame()
    {
        if (_resetPending)
            Reset();
    }

    public SKImage PageImage(int page) => _pages[page].Snapshot();

    /// <summary>CPU pixels of a page (raster atlases only; null for GPU pages).</summary>
    public SKPixmap? PagePixmap(int page) => _pages[page].Surface.PeekPixels();

    private void AddPage()
    {
        var info = new SKImageInfo(PageSize, PageSize, SKColorType.Rgba8888, SKAlphaType.Premul);
        var surface = (_gr != null ? SKSurface.Create(_gr, false, info) : null) ?? SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        _pages.Add(new Page(surface));
    }

    /// <summary>Atlas entry for a glyph, rasterising it on first use. Null when the atlas is full this frame.</summary>
    public AtlasEntry? Get(int codePoint, string? combining, GlyphStyle style, int span)
    {
        span = span == 2 ? 2 : 1;
        if (combining == null && codePoint < 128)
        {
            int idx = ((codePoint * 4) + (int)style) * 2 + (span - 1);
            return _ascii[idx] ??= Rasterise(codePoint, null, style, span);
        }

        long key = ((long)codePoint << 8) | ((long)style << 2) | (long)span;
        if (combining == null)
        {
            if (_map.TryGetValue(key, out var e)) return e;
            var made = Rasterise(codePoint, null, style, span);
            if (made is { } m) _map[key] = m;
            return made;
        }

        if (_clusters.TryGetValue((key, combining), out var c)) return c;
        var cluster = Rasterise(codePoint, combining, style, span);
        if (cluster is { } cm) _clusters[(key, combining)] = cm;
        return cluster;
    }

    private AtlasEntry? Rasterise(int codePoint, string? combining, GlyphStyle style, int span)
    {
        int cellsW = span * _m.CellWidthPx;
        int slotW = cellsW + 2 * _padX;

        // 1. Rasterise into the scratch slot (cell + padding).
        Rasterised++;
        var (scratch, canvas) = Scratch(slotW);
        canvas.Clear(SKColors.Transparent);

        var face = _m.Fonts.ForCodePoint(codePoint, style);
        using var font = new SKFont(face, _m.PixelSize)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = false,
            Hinting = SKFontHinting.Normal,
            // Synthesise bold/italic when the family has no such face.
            Embolden = style.HasFlag(GlyphStyle.Bold) && face.FontWeight < 600,
            SkewX = style.HasFlag(GlyphStyle.Italic) && face.FontSlant == SKFontStyleSlant.Upright ? -0.2f : 0f,
        };

        string text = combining == null ? char.ConvertFromUtf32(codePoint) : char.ConvertFromUtf32(codePoint) + combining;
        using var blob = Shape(text, font, face, combining != null, out float advance);
        if (blob != null)
        {
            float x = _padX, baseline = _padY + _m.BaselinePx;
            canvas.Save();
            if (advance > cellsW + 0.5f)
            {
                // Fallback icons/emoji wider than their cells: scale down around the cell's vertical middle.
                float s = cellsW / advance;
                canvas.Translate(x, _padY + _m.CellHeightPx / 2f);
                canvas.Scale(s, s);
                canvas.Translate(-x, -(_padY + _m.CellHeightPx / 2f));
            }
            else if (span == 2)
            {
                x += Math.Max(0, (cellsW - advance) / 2);
            }
            canvas.DrawText(blob, x, baseline, _glyphPaint);
            canvas.Restore();
        }

        // 2. Keep only the ink: tight bounds mean less to draw per glyph (GPU fill, CPU blit) and
        //    denser pages.
        var ink = InkBounds(scratch, slotW, _slotH);
        if (ink.IsEmpty)
            return new AtlasEntry { Empty = true };
        bool isColor = HasColorPixels(scratch, ink);

        // 3. Place it on the current shelf (fixed-height rows, variable widths).
        int w = ink.Width, h = ink.Height;
        if (_shelfX + w > PageSize)
        {
            _shelfX = 0;
            _shelfY += _slotH + 1;
        }
        if (_shelfY + _slotH > PageSize)
        {
            if (_pages.Count >= MaxPages)
            {
                _resetPending = true;
                return null;
            }
            AddPage();
            _shelfX = 0;
            _shelfY = 0;
        }

        var page = _pages[^1];
        var src = SKRect.Create(_shelfX, _shelfY, w, h);
        page.Canvas.DrawBitmap(scratch, SKRect.Create(ink.Left, ink.Top, w, h), src);
        page.Dirty = true;
        _shelfX += w + 1;

        return new AtlasEntry
        {
            Page = (byte)(_pages.Count - 1),
            IsColor = isColor,
            Src = src,
            OffsetX = ink.Left - _padX,
            OffsetY = ink.Top - _padY,
        };
    }

    /// <summary>Bounding box of non-transparent pixels in the scratch slot.</summary>
    private static unsafe SKRectI InkBounds(SKBitmap bmp, int w, int h)
    {
        byte* p = (byte*)bmp.GetPixels();
        int stride = bmp.RowBytes;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            byte* row = p + y * stride;
            for (int x = 0; x < w; x++)
            {
                if (row[x * 4 + 3] == 0) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                maxY = y;
            }
        }
        return maxX < 0 ? SKRectI.Empty : new SKRectI(minX, minY, maxX + 1, maxY + 1);
    }

    private (SKBitmap, SKCanvas) Scratch(int width)
    {
        if (_scratch == null || _scratch.Width < width)
        {
            _scratchCanvas?.Dispose();
            _scratch?.Dispose();
            _scratch = new SKBitmap(new SKImageInfo(Math.Max(width, 4 * _m.CellWidthPx + 2 * _padX), _slotH, SKColorType.Rgba8888, SKAlphaType.Premul));
            _scratchCanvas = new SKCanvas(_scratch);
        }
        return (_scratch, _scratchCanvas!);
    }

    /// <summary>Glyphs are drawn white: any pixel whose channels differ comes from a color font (emoji).</summary>
    private static unsafe bool HasColorPixels(SKBitmap bmp, SKRectI r)
    {
        byte* p = (byte*)bmp.GetPixels();
        int stride = bmp.RowBytes;
        for (int y = r.Top; y < r.Bottom; y++)
        {
            byte* row = p + y * stride;
            for (int x = r.Left; x < r.Right; x++)
            {
                byte red = row[x * 4], g = row[x * 4 + 1], b = row[x * 4 + 2];
                if (Math.Abs(red - g) > 8 || Math.Abs(g - b) > 8)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Positioned glyphs for the cell text. Plain code points map 1:1 to glyphs; clusters with
    /// combining marks, ZWJ or variation selectors are shaped with HarfBuzz so marks attach and
    /// emoji sequences form ligatures. Null when nothing is drawn (blank glyphs).
    /// </summary>
    private SKTextBlob? Shape(string text, SKFont font, SKTypeface face, bool cluster, out float advance)
    {
        if (!cluster)
        {
            var glyphs = font.GetGlyphs(text);
            advance = font.MeasureText(glyphs);
            if (glyphs.Length == 0)
                return null;
            using var builder = new SKTextBlobBuilder();
            var run = builder.AllocateRun(font, glyphs.Length, 0, 0, null);
            glyphs.CopyTo(run.Glyphs);
            return builder.Build();
        }

        var (_, hbFont) = HarfBuzzFor(face);
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties();
        hbFont.Shape(buffer);
        var infos = buffer.GetGlyphInfoSpan();
        var positions = buffer.GetGlyphPositionSpan();
        if (infos.Length == 0)
        {
            advance = 0;
            return null;
        }
        // HarfBuzz font scale is 64 * units-per-em at size 1, so positions are in units of 1/64 em.
        float scale = font.Size / (face.UnitsPerEm * 64f);
        using var b = new SKTextBlobBuilder();
        var pr = b.AllocatePositionedRun(font, infos.Length, null);
        var glyphSpan = pr.Glyphs;
        var posSpan = pr.Positions;
        float pen = 0;
        for (int i = 0; i < infos.Length; i++)
        {
            glyphSpan[i] = (ushort)infos[i].Codepoint;
            posSpan[i] = new SKPoint(pen + positions[i].XOffset * scale, -positions[i].YOffset * scale);
            pen += positions[i].XAdvance * scale;
        }
        advance = pen;
        return b.Build();
    }

    private (Face, HarfBuzzSharp.Font) HarfBuzzFor(SKTypeface face)
    {
        if (_hb.TryGetValue(face.Handle, out var hb))
            return hb;
        var stream = face.OpenStream(out int index);
        Blob blob;
        if (stream.GetMemoryBase() is var mapped and not 0 && stream.HasLength)
        {
            // The font file is already in memory (DirectWrite and CoreText map it): share it instead of
            // copying the whole file into a pinned managed array (Segoe UI Emoji alone is 13 MB).
            blob = new Blob(mapped, stream.Length, MemoryMode.ReadOnly, stream.Dispose);
        }
        else
        {
            var data = new byte[stream.Length];
            stream.Read(data, data.Length);
            stream.Dispose();
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            blob = new Blob(handle.AddrOfPinnedObject(), data.Length, MemoryMode.ReadOnly, () => handle.Free());
        }
        var hbFace = new Face(blob, index) { UnitsPerEm = face.UnitsPerEm };
        blob.Dispose();
        var hbFont = new HarfBuzzSharp.Font(hbFace);
        hbFont.SetScale(face.UnitsPerEm * 64, face.UnitsPerEm * 64);
        hbFont.SetFunctionsOpenType();
        hb = (hbFace, hbFont);
        _hb[face.Handle] = hb;
        return hb;
    }

    public void Dispose()
    {
        foreach (var p in _pages) p.Dispose();
        _pages.Clear();
        foreach (var (f, font) in _hb.Values)
        {
            font.Dispose();
            f.Dispose();
        }
        _hb.Clear();
        _scratchCanvas?.Dispose();
        _scratch?.Dispose();
        _glyphPaint.Dispose();
    }

    private sealed class Page(SKSurface surface) : IDisposable
    {
        public SKSurface Surface { get; } = surface;
        public SKCanvas Canvas => Surface.Canvas;
        public bool Dirty;
        private SKImage? _image;

        /// <summary>Immutable view of the page; re-snapshotted only after glyphs were added (copy-on-write on the GPU).</summary>
        public SKImage Snapshot()
        {
            if (_image == null || Dirty)
            {
                _image?.Dispose();
                _image = Surface.Snapshot();
                Dirty = false;
            }
            return _image;
        }

        public void Dispose()
        {
            _image?.Dispose();
            Surface.Dispose();
        }
    }
}
