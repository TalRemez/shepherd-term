using FluentAssertions;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Rendering.Tests;

/// <summary>Pixel tests of the atlas renderer on a CPU raster canvas (same draw code as the GPU path).</summary>
public class AtlasRendererTests
{
    private static bool Near(uint a, uint b, int tol = 8) =>
        Math.Abs(Argb.R(a) - Argb.R(b)) <= tol && Math.Abs(Argb.G(a) - Argb.G(b)) <= tol && Math.Abs(Argb.B(a) - Argb.B(b)) <= tol;

    [Fact]
    public void RasterAtlas_IsSharedWithinAThread_ButNotAcrossThreads()
    {
        // The atlas isn't thread-safe; raster renderers on two threads must not share one
        // (parallel test classes corrupted a shared atlas's dictionaries on macOS CI).
        var m = CellMetrics.For(new FontMetricsKey("Consolas, Menlo, DejaVu Sans Mono", 14, 1));
        var mine = GlyphAtlas.For(m, null);
        GlyphAtlas.For(m, null).Should().BeSameAs(mine);
        GlyphAtlas? other = null;
        var thread = new Thread(() => other = GlyphAtlas.For(m, null));
        thread.Start();
        thread.Join();
        other.Should().NotBeNull().And.NotBeSameAs(mine);
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void ShapingClusters_DoesNotCopyFontFilesIntoManagedMemory()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // HarfBuzz used to get a pinned managed copy of every font it shaped with: 13 MB for Segoe
        // UI Emoji as soon as an emoji with a variation selector or skin tone appeared. DirectWrite
        // already maps the file; the HarfBuzz face shares that memory.
        var m = CellMetrics.For(new FontMetricsKey("Consolas", 13.75, 1)); // fresh atlas: no HarfBuzz faces yet
        var atlas = GlyphAtlas.For(m, null);
        atlas.Get('a', null, GlyphStyle.None, 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        atlas.Get('e', "\u0301", GlyphStyle.None, 1);    // combining mark: primary font
        atlas.Get(0x1F44D, "\U0001F3FD", GlyphStyle.None, 2); // emoji + skin tone: Segoe UI Emoji
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.Should().BeLessThan(256 * 1024);
    }

    [Fact]
    public void EmptyScreen_IsThemeBackgroundEverywhere()
    {
        using var h = new RenderHarness();
        h.State.PaneFocused = false; // no focus ring
        h.State.CursorStyleSetting = "bar";
        h.Feed("\u001b[?25l"); // hide cursor
        var px = h.Render();
        px.In((0, 0, px.Width, px.Height)).Should().OnlyContain(c => c == RenderHarness.Bg);
    }

    [Fact]
    public void CellBackground_FillsItsCellsExactly()
    {
        using var h = new RenderHarness();
        h.State.PaneFocused = false; // no focus ring over the top row
        h.Feed("\u001b[?25l  \u001b[48;2;200;10;10m   \u001b[0m");
        var px = h.Render();
        px.In(h.CellRect(0, 2, 3, inset: 0)).Should().OnlyContain(c => c == Argb.FromRgb(200, 10, 10));
        // Neighbours keep the theme background (no bleed, no seams).
        px.In(h.CellRect(0, 1, 1, inset: 0)).Where((_, i) => true).Should().Contain(RenderHarness.Bg);
        px.At(5 * h.Metrics.CellWidthPx, h.Metrics.CellHeightPx / 2).Should().Be(RenderHarness.Bg);
    }

    [Fact]
    public void Glyph_IsTintedWithItsForeground()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[?25l\u001b[38;2;255;0;0m█"); // full block: solid foreground in the cell
        var px = h.Render();
        var (x0, y0, x1, y1) = h.CellRect(0, 0, inset: 2);
        px.At((x0 + x1) / 2, (y0 + y1) / 2).Should().Match(c => Near(c, Argb.FromRgb(255, 0, 0), 30));
    }

    [Fact]
    public void WideGlyph_DrawsAcrossBothCells()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[?25l日");
        var px = h.Render();
        px.In(h.CellRect(0, 0)).Should().Contain(c => c != RenderHarness.Bg);
        px.In(h.CellRect(0, 1)).Should().Contain(c => c != RenderHarness.Bg, "a wide glyph covers its continuation cell");
        px.In(h.CellRect(0, 3)).Should().OnlyContain(c => c == RenderHarness.Bg);
    }

    [Fact]
    public void ColorEmoji_IsNotTintedWithTheForeground()
    {
        using var h = new RenderHarness();
        var face = h.Metrics.Fonts.ForCodePoint(0x1F600, GlyphStyle.None);
        if (!face.FamilyName.Contains("Emoji", StringComparison.OrdinalIgnoreCase))
            return; // no color emoji font on this machine (e.g. a bare CI image)
        h.Feed("\u001b[?25l\u001b[38;2;0;0;255m\U0001F600");
        var px = h.Render();
        // A yellow-ish face: pixels with much more red than blue exist; a tinted glyph would be blue only.
        px.In(h.CellRect(0, 0, 2)).Should().Contain(c => Argb.R(c) > 150 && Argb.B(c) < 100);
    }

    [Fact]
    public void BlockCursor_PaintsCursorColor_AndRedrawsTheGlyphOnTop()
    {
        using var h = new RenderHarness();
        h.State.CursorStyleSetting = "block";
        h.Feed("█\u001b[1D");
        var px = h.Render();
        var (x0, y0, x1, y1) = h.CellRect(0, 0, inset: 2);
        // Cursor = theme foreground; the full block glyph on it is drawn in the background color.
        px.At((x0 + x1) / 2, (y0 + y1) / 2).Should().Match(c => Near(c, RenderHarness.Bg, 30));
    }

    [Fact]
    public void Underline_IsDrawnAtTheCellBottom()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[?25l\u001b[4;38;2;0;255;0m   ");
        var px = h.Render();
        int y = h.Metrics.CellHeightPx - 1;
        px.At(h.Metrics.CellWidthPx + 2, y).Should().Be(Argb.FromRgb(0, 255, 0));
        px.At(h.Metrics.CellWidthPx + 2, y / 2).Should().Be(RenderHarness.Bg);
    }

    [Fact]
    public void CachedGlyphs_DrawTheSamePixelsAsFreshlyRasterisedOnes()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[?25lHello \u001b[1mbold\u001b[0m \u001b[3mitalic\u001b[0m 日本 é ");
        var first = h.Render().Raw;   // rasterises into the atlas
        var second = h.Render().Raw;  // replays from the atlas
        second.Should().Equal(first);
    }

    [Fact]
    public void FullColouredScreen_TakesAFewDrawCalls()
    {
        using var h = new RenderHarness(cols: 120, rows: 30);
        for (int i = 0; i < 30; i++)
            h.Feed($"\u001b[3{i % 7 + 1}mline {i} \u001b[4{i % 7 + 1}m with background \u001b[0m plain text \u001b[1mbold\u001b[0m\r\n");
        h.Render();
        h.Renderer.LastDrawCalls.Should().BeLessThanOrEqualTo(5);
        h.Renderer.LastGlyphCount.Should().BeGreaterThan(30 * 20);
    }

    [Fact]
    public void FractionalScale_SnapsCellsToWholePixels()
    {
        using var h = new RenderHarness(scale: 1.25);
        h.State.PaneFocused = false;
        h.Metrics.CellWidth.Should().Be(h.Metrics.CellWidthPx / 1.25);
        h.Feed("\u001b[?25l\u001b[48;2;0;0;200m \u001b[0m");
        var px = h.Render();
        // The whole first cell is the background color: no anti-aliased fractional edge.
        px.In(h.CellRect(0, 0, inset: 0)).Should().OnlyContain(c => c == Argb.FromRgb(0, 0, 200));
    }

    [Fact]
    public void SoftwareBlitter_DrawsTheSamePixelsAsSkiaDrawAtlas()
    {
        using var h = new RenderHarness(cols: 60, rows: 8);
        h.State.Selection = (new Core.Terminal.SelectionPoint(1, 2), new Core.Terminal.SelectionPoint(2, 10));
        h.Feed("plain \u001b[1mbold\u001b[0m \u001b[3mitalic\u001b[0m \u001b[2mdim\u001b[0m \u001b[4munder\u001b[0m \u001b[9mstrike\u001b[0m\r\n");
        h.Feed("\u001b[31mred \u001b[42mgreen bg\u001b[0m \u001b[7minverse\u001b[0m \u001b[38;2;255;128;0mtruecolor\u001b[0m\r\n");
        h.Feed("日本語 é \U0001F600  ✓\r\n$ ");
        h.Build();
        var blit = h.RenderFrame().Raw;
        var skia = h.RenderFrame(skiaAtlas: true).Raw;
        int worst = 0;
        for (int i = 0; i < blit.Length; i++)
            worst = Math.Max(worst, Math.Abs(blit[i] - skia[i]));
        worst.Should().BeLessThanOrEqualTo(2, "the CPU fallback must look like the GPU path (rounding only)");
    }
}
