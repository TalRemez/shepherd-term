using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Rendering.Tests;

/// <summary>
/// Retina (2x) rendering: glyphs are rasterised at the device scale (sharp, twice the ink of 1x,
/// not a 1x bitmap stretched) and cells are whole device pixels.
/// </summary>
public class RetinaRenderTests
{
    private static (int W, int H, int FullInk) Ink(RenderHarness h, Pixels px)
    {
        var (x0, y0, x1, y1) = h.CellRect(0, 0, inset: 0);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, full = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                var c = px.At(x, y);
                int g = Argb.G(c);
                if (g < 80)
                    continue; // background (30) and faint anti-aliasing
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                if (g >= 200)
                    full++;
            }
        return maxX < 0 ? (0, 0, 0) : (maxX - minX + 1, maxY - minY + 1, full);
    }

    [Fact]
    public void Scale2_CellsAreWholeDevicePixels_TwiceThe1xCell()
    {
        using var one = new RenderHarness(scale: 1.0);
        using var two = new RenderHarness(scale: 2.0);
        two.Metrics.PixelSize.Should().Be(28, "a 14 DIP font is rasterised at 28 device pixels");
        (two.Metrics.CellWidth * 2).Should().Be(two.Metrics.CellWidthPx, "a cell is a whole number of device pixels");
        (two.Metrics.CellHeight * 2).Should().Be(two.Metrics.CellHeightPx);
        two.Metrics.CellWidthPx.Should().BeInRange(2 * one.Metrics.CellWidthPx - 1, 2 * one.Metrics.CellWidthPx + 1);
        two.Metrics.CellHeightPx.Should().BeInRange(2 * one.Metrics.CellHeightPx - 2, 2 * one.Metrics.CellHeightPx + 2);
        two.Metrics.LinePx.Should().Be(2, "underlines are one DIP thick");
    }

    [Fact]
    public void Scale2_GlyphIsRasterisedAtDeviceResolution()
    {
        using var one = new RenderHarness(scale: 1.0);
        using var two = new RenderHarness(scale: 2.0);
        one.Feed("\u001b[?25lH");
        two.Feed("\u001b[?25lH");
        var ink1 = Ink(one, one.Render());
        var ink2 = Ink(two, two.Render());
        two.Frame.Font.Scale.Should().Be(2.0);

        ink1.H.Should().BeGreaterThan(4);
        ink2.H.Should().BeInRange(2 * ink1.H - 2, 2 * ink1.H + 2, "the glyph covers twice the device pixels");
        ink2.W.Should().BeInRange(2 * ink1.W - 2, 2 * ink1.W + 2);
        ink2.FullInk.Should().BeGreaterThan(3 * Math.Max(1, ink1.FullInk), "the stems cover twice the width and height");

        // Sharp, not a stretched 1x bitmap: quads are drawn 1:1 from the atlas, and the 2x atlas
        // slot holds the glyph at device size.
        var slot = GlyphAtlas.For(two.Metrics, null).Get('H', null, GlyphStyle.None, 1)!.Value.Src;
        slot.Width.Should().BeGreaterThanOrEqualTo(ink2.W);
        slot.Height.Should().BeGreaterThanOrEqualTo(ink2.H);
        var slot1 = GlyphAtlas.For(one.Metrics, null).Get('H', null, GlyphStyle.None, 1)!.Value.Src;
        slot.Height.Should().BeGreaterThan(1.6f * slot1.Height);
    }
}
