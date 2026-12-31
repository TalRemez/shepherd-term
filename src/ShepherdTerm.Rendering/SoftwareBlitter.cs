using SkiaSharp;

namespace ShepherdTerm.Rendering;

/// <summary>
/// CPU fallback for raster canvases (Avalonia software rendering, tests): draws the renderer's
/// quad batches straight into the destination pixels with the same math as the GPU path's
/// <c>drawAtlas(..., Modulate)</c> + src-over: the instance color is premultiplied, multiplied
/// into the premultiplied atlas texel, and blended over the destination. Rectangles (batches
/// that only sample the solid white block) are fills. Destination: 32-bit premultiplied RGBA or
/// BGRA; atlas pages: premultiplied RGBA. A test keeps it pixel-equal to Skia's drawAtlas.
/// </summary>
internal static unsafe class SoftwareBlitter
{
    public static bool Supports(SKPixmap pm) =>
        pm.ColorType is SKColorType.Rgba8888 or SKColorType.Bgra8888 && pm.AlphaType != SKAlphaType.Unpremul && pm.GetPixels() != 0;

    /// <summary>x / 255, rounded, exact for x in [0, 255 * 255].</summary>
    private static uint Div255(uint x)
    {
        x += 128;
        return (x + (x >> 8)) >> 8;
    }

    public static void Blit(SKPixmap dst, SKRectI clip, SKPixmap? page, AtlasRenderer.QuadBatch batch)
    {
        if (batch.Count == 0 || page == null)
            return;
        bool bgra = dst.ColorType == SKColorType.Bgra8888;
        byte* d0 = (byte*)dst.GetPixels();
        int dStride = dst.RowBytes;
        byte* s0 = (byte*)page.GetPixels();
        int sStride = page.RowBytes;
        int clipL = Math.Max(0, clip.Left), clipT = Math.Max(0, clip.Top);
        int clipR = Math.Min(dst.Width, clip.Right), clipB = Math.Min(dst.Height, clip.Bottom);

        for (int q = 0; q < batch.Count; q++)
        {
            var src = batch.Tex[q];
            int dx = (int)MathF.Round(batch.Xforms[q].TX), dy = (int)MathF.Round(batch.Xforms[q].TY);
            int sx = (int)src.Left, sy = (int)src.Top, w = (int)src.Width, h = (int)src.Height;

            int x0 = Math.Max(dx, clipL), y0 = Math.Max(dy, clipT);
            int x1 = Math.Min(dx + w, clipR), y1 = Math.Min(dy + h, clipB);
            if (x0 >= x1 || y0 >= y1)
                continue;

            uint c = batch.Colors[q];
            uint ca = c >> 24;
            if (ca == 0)
                continue;
            // Premultiplied instance color, in destination channel order.
            uint cr = Div255(((c >> 16) & 0xFF) * ca), cg = Div255(((c >> 8) & 0xFF) * ca), cb = Div255((c & 0xFF) * ca);
            uint c0 = bgra ? cb : cr, c2 = bgra ? cr : cb;

            if (batch.Solid)
            {
                FillRect(d0, dStride, x0, y0, x1, y1, c0, cg, c2, ca);
                continue;
            }

            for (int y = y0; y < y1; y++)
            {
                byte* srow = s0 + (sy + (y - dy)) * sStride + (sx + (x0 - dx)) * 4;
                byte* drow = d0 + y * dStride + x0 * 4;
                for (int x = x0; x < x1; x++, srow += 4, drow += 4)
                {
                    uint ta = srow[3];
                    if (ta == 0)
                        continue;
                    // Texel (premul RGBA) ⊙ premul color → premul source in destination channel order.
                    uint t0 = bgra ? srow[2] : srow[0], t2 = bgra ? srow[0] : srow[2];
                    uint p0 = Div255(t0 * c0), p1 = Div255(srow[1] * cg), p2 = Div255(t2 * c2), pa = Div255(ta * ca);
                    if (pa == 255)
                    {
                        *(uint*)drow = p0 | (p1 << 8) | (p2 << 16) | 0xFF000000u;
                        continue;
                    }
                    uint inv = 255 - pa;
                    drow[0] = (byte)(p0 + Div255(drow[0] * inv));
                    drow[1] = (byte)(p1 + Div255(drow[1] * inv));
                    drow[2] = (byte)(p2 + Div255(drow[2] * inv));
                    drow[3] = (byte)(pa + Div255(drow[3] * inv));
                }
            }
        }
    }

    private static void FillRect(byte* d0, int stride, int x0, int y0, int x1, int y1, uint c0, uint c1, uint c2, uint ca)
    {
        if (ca == 255)
        {
            uint px = c0 | (c1 << 8) | (c2 << 16) | 0xFF000000u;
            for (int y = y0; y < y1; y++)
                new Span<uint>(d0 + y * stride + x0 * 4, x1 - x0).Fill(px);
            return;
        }
        uint inv = 255 - ca;
        for (int y = y0; y < y1; y++)
        {
            byte* drow = d0 + y * stride + x0 * 4;
            for (int x = x0; x < x1; x++, drow += 4)
            {
                drow[0] = (byte)(c0 + Div255(drow[0] * inv));
                drow[1] = (byte)(c1 + Div255(drow[1] * inv));
                drow[2] = (byte)(c2 + Div255(drow[2] * inv));
                drow[3] = (byte)(ca + Div255(drow[3] * inv));
            }
        }
    }
}
