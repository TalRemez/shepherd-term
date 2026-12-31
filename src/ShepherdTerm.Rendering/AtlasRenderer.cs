using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace ShepherdTerm.Rendering;

/// <summary>
/// Render-thread half of the renderer: draws a <see cref="TerminalFrame"/> onto a Skia canvas
/// (GPU-backed under Avalonia's ANGLE/Metal/OpenGL backends, raster in tests) as instanced quads:
/// layer by layer, one <c>drawAtlas</c> call per atlas page — cell backgrounds and every other
/// rectangle are sub-rects of the atlas's white block, glyphs are their atlas slots tinted with
/// the per-instance color. A typical full frame is 3–5 draw calls regardless of cell count.
/// Everything is drawn in device pixels on whole-pixel positions (nearest sampling, no seams).
/// </summary>
public sealed class AtlasRenderer : IDisposable
{
    private readonly QuadBatch _rects = new() { Solid = true };
    private readonly QuadBatch[] _glyphs = Enumerable.Range(0, 8).Select(_ => new QuadBatch()).ToArray();
    private readonly QuadBatch _cursorGlyph = new();
    private readonly QuadBatch[] _topGlyphs = Enumerable.Range(0, 8).Select(_ => new QuadBatch()).ToArray();
    private readonly UiText _ui = new();
    private readonly SKPaint _shapePaint = new() { IsAntialias = true };
    private readonly QuadBatch _deco = new() { Solid = true };
    private readonly SKPaint _atlasPaint = new() { IsAntialias = false, Color = SKColors.Black };
    private readonly SKPaint _overlay = new() { IsAntialias = true };
    private SKFont? _indicatorFont;

    /// <summary>Time spent in the last <see cref="Render"/> (encode, not GPU execution), ms.</summary>
    public double LastRenderMs { get; private set; }
    /// <summary>Glyph quads drawn last frame.</summary>
    public int LastGlyphCount { get; private set; }
    /// <summary>drawAtlas calls issued last frame.</summary>
    public int LastDrawCalls { get; private set; }

    /// <summary>
    /// Draws the frame. <paramref name="gr"/> is the canvas's GPU context (null for raster
    /// canvases). The canvas's current matrix must map DIPs to device pixels (scale = frame scale).
    /// <paramref name="surface"/> (the canvas's surface) enables the CPU blitter on raster canvases.
    /// </summary>
    public void Render(SKCanvas canvas, GRContext? gr, TerminalFrame frame, SKSurface? surface = null)
    {
        long t0 = Stopwatch.GetTimestamp();
        var m = CellMetrics.For(frame.Font);
        var atlas = GlyphAtlas.For(m, gr);
        atlas.BeginFrame();

        int cw = m.CellWidthPx, ch = m.CellHeightPx;
        double scale = frame.Font.Scale;
        var total = canvas.TotalMatrix;
        int widthPx = (int)Math.Ceiling(frame.Width * scale), heightPx = (int)Math.Ceiling(frame.Height * scale);
        int gridLeft = (int)Math.Round(frame.GridLeft * scale);

        canvas.Save();
        // Device space, origin snapped to a whole pixel.
        canvas.SetMatrix(SKMatrix.CreateTranslation(MathF.Round(total.TransX), MathF.Round(total.TransY)));
        canvas.ClipRect(new SKRect(0, 0, widthPx, heightPx));

        _rects.Clear();
        foreach (var b in _glyphs) b.Clear();
        _cursorGlyph.Clear();
        foreach (var b in _topGlyphs) b.Clear();
        var white = atlas.WhiteBlock;

        // Pane background (opaque).
        AddRect(_rects, white, 0, 0, widthPx, heightPx, frame.Background);

        // Layer 1: cell backgrounds, selection, search matches.
        for (int i = 0; i < frame.BackgroundCount; i++)
        {
            ref var r = ref frame.Backgrounds[i];
            AddCellRect(_rects, white, r, gridLeft, cw, ch, m.LinePx);
        }
        int bgQuads = _rects.Count;

        // Layer 2: glyphs.
        int glyphs = 0;
        for (int i = 0; i < frame.GlyphCount; i++)
        {
            ref var g = ref frame.Glyphs[i];
            if (atlas.Get(g.CodePoint, g.Combining, g.Style, g.Span) is not { Empty: false } e)
                continue;
            float x = gridLeft + g.Col * cw + e.OffsetX, y = g.Row * ch + e.OffsetY;
            _glyphs[e.Page].Add(e.Src, x, y, e.IsColor ? Argb.WithAlpha(0xFFFFFFFF, Argb.A(g.Argb)) : g.Argb);
            glyphs++;
        }

        // Layer 3: decorations and the cursor shape go after glyphs (same white block, new batch).
        var deco = _deco;
        deco.Clear();
        for (int i = 0; i < frame.DecorationCount; i++)
        {
            ref var r = ref frame.Decorations[i];
            AddCellRect(deco, white, r, gridLeft, cw, ch, m.LinePx);
        }

        // Layer 4: glyph on top of a block cursor.
        if (frame.CursorGlyph.Span > 0)
        {
            ref var g = ref frame.CursorGlyph;
            if (atlas.Get(g.CodePoint, g.Combining, g.Style, g.Span) is { Empty: false } e)
            {
                _cursorGlyph.Page = e.Page;
                _cursorGlyph.Add(e.Src, gridLeft + g.Col * cw + e.OffsetX, g.Row * ch + e.OffsetY, e.IsColor ? 0xFFFFFFFF : g.Argb);
            }
        }

        // Layer 5: glyphs over the decorations (sticky command header; rare).
        for (int i = 0; i < frame.TopGlyphCount; i++)
        {
            ref var g = ref frame.TopGlyphs[i];
            if (atlas.Get(g.CodePoint, g.Combining, g.Style, g.Span) is not { Empty: false } e)
                continue;
            _topGlyphs[e.Page].Add(e.Src, gridLeft + g.Col * cw + e.OffsetX, g.Row * ch + e.OffsetY, e.IsColor ? Argb.WithAlpha(0xFFFFFFFF, Argb.A(g.Argb)) : g.Argb);
        }

        int calls = 0;
        // Raster canvas (software rendering, tests): Skia's CPU drawAtlas with per-sprite colors
        // is a slow general path (~100 ms for a full screen), so blit the same batches directly.
        using var pixmap = gr == null ? (surface ?? canvas.Surface)?.PeekPixels() : null;
        if (pixmap != null && SoftwareBlitter.Supports(pixmap))
        {
            var clip = canvas.DeviceClipBounds;
            SoftwareBlitter.Blit(pixmap, clip, atlas.PagePixmap(0), _rects);
            for (int p = 0; p < atlas.PageCount && p < _glyphs.Length; p++)
                SoftwareBlitter.Blit(pixmap, clip, atlas.PagePixmap(p), _glyphs[p]);
            SoftwareBlitter.Blit(pixmap, clip, atlas.PagePixmap(0), deco);
            if (_cursorGlyph.Count > 0)
                SoftwareBlitter.Blit(pixmap, clip, atlas.PagePixmap(_cursorGlyph.Page), _cursorGlyph);
            for (int p = 0; p < atlas.PageCount && p < _topGlyphs.Length; p++)
                SoftwareBlitter.Blit(pixmap, clip, atlas.PagePixmap(p), _topGlyphs[p]);
        }
        else
        {
            calls += Draw(canvas, atlas.PageImage(0), _rects);
            for (int p = 0; p < atlas.PageCount && p < _glyphs.Length; p++)
                calls += Draw(canvas, atlas.PageImage(p), _glyphs[p]);
            calls += Draw(canvas, atlas.PageImage(0), deco);
            if (_cursorGlyph.Count > 0)
                calls += Draw(canvas, atlas.PageImage(_cursorGlyph.Page), _cursorGlyph);
            for (int p = 0; p < atlas.PageCount && p < _topGlyphs.Length; p++)
                calls += Draw(canvas, atlas.PageImage(p), _topGlyphs[p]);
        }

        DrawOverlays(canvas, frame, widthPx, heightPx, scale);
        canvas.Restore();

        LastGlyphCount = glyphs;
        LastDrawCalls = calls;
        _ = bgQuads;
        LastRenderMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private void DrawOverlays(SKCanvas canvas, TerminalFrame frame, int w, int h, double scale)
    {
        float s = (float)scale;
        if (frame.BellFlash)
        {
            _overlay.Style = SKPaintStyle.Fill;
            _overlay.Color = new SKColor(255, 255, 255, 25);
            canvas.DrawRect(0, 0, w, h, _overlay);
        }
        if (frame.NotificationRing)
        {
            _overlay.Style = SKPaintStyle.Stroke;
            _overlay.StrokeWidth = 2 * s;
            _overlay.Color = new SKColor(0x63, 0x66, 0xF1, 180);
            canvas.DrawRoundRect(SKRect.Create(s, s, Math.Max(0, w - 2 * s), Math.Max(0, h - 2 * s)), 4 * s, 4 * s, _overlay);
        }
        if (frame.FocusRing)
        {
            _overlay.Style = SKPaintStyle.Stroke;
            _overlay.StrokeWidth = s;
            _overlay.Color = new SKColor(0x81, 0x8C, 0xF8, 50);
            canvas.DrawRect(SKRect.Create(s / 2, s / 2, w - s, h - s), _overlay);
        }
        if (frame.ScrollIndicator is { } text)
        {
            var m = CellMetrics.For(frame.Font);
            _indicatorFont ??= new SKFont(m.Fonts.Primary(GlyphStyle.None), 10 * s);
            _indicatorFont.Size = 10 * s;
            float tw = _indicatorFont.MeasureText(text) + 12 * s, th = _indicatorFont.Spacing + 4 * s;
            float x = w - tw - 8 * s;
            _overlay.Style = SKPaintStyle.Fill;
            _overlay.Color = new SKColor(0x14, 0x14, 0x14, 200);
            canvas.DrawRoundRect(SKRect.Create(x, 6 * s, tw, th), 4 * s, 4 * s, _overlay);
            _overlay.Color = new SKColor(0x81, 0x8C, 0xF8, 160);
            canvas.DrawText(text, x + 6 * s, 8 * s - _indicatorFont.Metrics.Ascent, SKTextAlign.Left, _indicatorFont, _overlay);
        }
        if (frame.ShapeCount > 0)
            DrawShapes(canvas, frame, s);
    }

    /// <summary>Toolbar, exit codes, captions and toasts (DIPs → device pixels). Only while one is shown.</summary>
    private void DrawShapes(SKCanvas canvas, TerminalFrame frame, float s)
    {
        for (int i = 0; i < frame.ShapeCount; i++)
        {
            ref var shape = ref frame.Shapes[i];
            var rect = SKRect.Create(shape.X * s, shape.Y * s, shape.W * s, shape.H * s);
            switch (shape.Kind)
            {
                case ShapeKind.Panel:
                    _shapePaint.Style = SKPaintStyle.Fill;
                    _shapePaint.Color = new SKColor(shape.Fill);
                    canvas.DrawRoundRect(rect, shape.Radius * s, shape.Radius * s, _shapePaint);
                    if (Argb.A(shape.Stroke) != 0)
                    {
                        _shapePaint.Style = SKPaintStyle.Stroke;
                        _shapePaint.StrokeWidth = s;
                        _shapePaint.Color = new SKColor(shape.Stroke);
                        rect.Inflate(-s / 2, -s / 2);
                        canvas.DrawRoundRect(rect, shape.Radius * s, shape.Radius * s, _shapePaint);
                    }
                    break;
                case ShapeKind.Text when shape.Text != null:
                    _shapePaint.Style = SKPaintStyle.Fill;
                    _shapePaint.Color = new SKColor(shape.Fill);
                    if (shape.W > 0)
                    {
                        canvas.Save();
                        canvas.ClipRect(SKRect.Create(shape.X * s, shape.Y * s - s, shape.W * s, 1000 * s));
                    }
                    _ui.Draw(canvas, shape.Text, shape.X * s, shape.Y * s, shape.FontSize * s, shape.Bold, _shapePaint);
                    if (shape.W > 0)
                        canvas.Restore();
                    break;
            }
        }
    }

    private static void AddCellRect(QuadBatch batch, SKRect white, in FrameRect r, int gridLeft, int cw, int ch, int line)
    {
        int x = gridLeft + r.Col * cw, y = r.Row * ch, w = r.Span * cw;
        int rowsH = Math.Max(1, (int)r.RowSpan) * ch;
        switch (r.Kind)
        {
            case RectKind.Cell:
                AddRect(batch, white, x, y, w, rowsH, r.Argb);
                break;
            case RectKind.DashedUnderline:
                for (int c = 0; c < r.Span; c++)
                    AddRect(batch, white, x + c * cw, y + ch - line, Math.Max(1, (cw + 1) / 2), line, r.Argb);
                break;
            case RectKind.GutterBar:
                // Left edge of the gutter, inset by a line at the block's top and bottom.
                AddRect(batch, white, line, y + line, 2 * line, Math.Max(1, rowsH - 2 * line), r.Argb);
                break;
            case RectKind.Underline:
                AddRect(batch, white, x, y + ch - line, w, line, r.Argb);
                break;
            case RectKind.Strike:
                AddRect(batch, white, x, y + ch / 2, w, line, r.Argb);
                break;
            case RectKind.CursorBar:
                AddRect(batch, white, x, y, 2 * line, ch, r.Argb);
                break;
            case RectKind.CursorUnderline:
                AddRect(batch, white, x, y + ch - 2 * line, w, 2 * line, r.Argb);
                break;
            case RectKind.Outline:
                AddRect(batch, white, x, y, w, line, r.Argb);
                AddRect(batch, white, x, y + ch - line, w, line, r.Argb);
                AddRect(batch, white, x, y + line, line, ch - 2 * line, r.Argb);
                AddRect(batch, white, x + w - line, y + line, line, ch - 2 * line, r.Argb);
                break;
        }
    }

    /// <summary>A solid rectangle as quads cut from the white block (tiled when larger than it).</summary>
    private static void AddRect(QuadBatch batch, SKRect white, int x, int y, int w, int h, uint argb)
    {
        int bw = (int)white.Width, bh = (int)white.Height;
        for (int yy = 0; yy < h; yy += bh)
        {
            int hh = Math.Min(bh, h - yy);
            for (int xx = 0; xx < w; xx += bw)
            {
                int ww = Math.Min(bw, w - xx);
                batch.Add(new SKRect(white.Left, white.Top, white.Left + ww, white.Top + hh), x + xx, y + yy, argb);
            }
        }
    }

    private unsafe int Draw(SKCanvas canvas, SKImage image, QuadBatch batch)
    {
        if (batch.Count == 0)
            return 0;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
        fixed (SKRotationScaleMatrix* xf = batch.Xforms)
        fixed (SKRect* tex = batch.Tex)
        fixed (uint* colors = batch.Colors)
        {
            SkiaNative.sk_canvas_draw_atlas(canvas.Handle, image.Handle, xf, tex, colors, batch.Count,
                SKBlendMode.Modulate, &sampling, null, _atlasPaint.Handle);
        }
        return 1;
    }

    public void Dispose()
    {
        _atlasPaint.Dispose();
        _overlay.Dispose();
        _shapePaint.Dispose();
        _ui.Dispose();
        _indicatorFont?.Dispose();
    }

    /// <summary>Growable quad arrays (never shrink, never allocate per frame once warm).</summary>
    internal sealed class QuadBatch
    {
        public SKRotationScaleMatrix[] Xforms = new SKRotationScaleMatrix[256];
        public SKRect[] Tex = new SKRect[256];
        public uint[] Colors = new uint[256];
        public int Count;
        public byte Page;
        /// <summary>Every quad samples the solid white block (rectangles): the CPU path fills instead of blending texels.</summary>
        public bool Solid;

        public void Clear() => Count = 0;

        public void Add(SKRect src, float x, float y, uint argb)
        {
            if (Count == Tex.Length)
            {
                Array.Resize(ref Xforms, Count * 2);
                Array.Resize(ref Tex, Count * 2);
                Array.Resize(ref Colors, Count * 2);
            }
            Xforms[Count] = new SKRotationScaleMatrix(1, 0, x, y);
            Tex[Count] = src;
            Colors[Count] = argb;
            Count++;
        }
    }
}

internal static unsafe class SkiaNative
{
    // SkiaSharp's own DrawAtlas wrappers take exact-length arrays (a fresh allocation per frame);
    // the native entry point takes a count, so the batches above are reused frame after frame.
    [DllImport("libSkiaSharp", CallingConvention = CallingConvention.Cdecl)]
    public static extern void sk_canvas_draw_atlas(nint canvas, nint atlas, SKRotationScaleMatrix* xform, SKRect* tex,
        uint* colors, int count, SKBlendMode mode, SKSamplingOptions* sampling, SKRect* cullRect, nint paint);
}
