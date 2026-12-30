using System.Windows;
using System.Windows.Media;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Offscreen rendering of TerminalControl via RenderTargetBitmap.</summary>
public class RenderTests
{
    private const string HideCursor = "\x1b[?25l";

    [Fact]
    public void Layout_ComputesGrid_AndResizesAttachedSession() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 480, height: 160);
        h.Control.CellWidth.Should().BeGreaterThan(1);
        h.Control.CellHeight.Should().BeGreaterThan(1);
        h.Control.Columns.Should().Be((int)(480 / h.Control.CellWidth));
        h.Control.VisibleRows.Should().Be((int)(160 / h.Control.CellHeight));
        h.Session.Buffer.Cols.Should().Be(h.Control.Columns);
        h.Session.Buffer.Rows.Should().Be(h.Control.VisibleRows);
    });

    [Fact]
    public void AttachingASecondSession_ToALaidOutControl_ResizesIt() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        using var other = new TerminalSession("other", 200, 50) { DaemonResize = (_, _) => Task.CompletedTask };
        h.Control.AttachSession(other);
        other.Buffer.Cols.Should().Be(h.Control.Columns);
        other.Buffer.Rows.Should().Be(h.Control.VisibleRows);
    });

    [Fact]
    public void Hello_IsDrawnInTheForegroundColor() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "Hello");
        var px = h.Snapshot();

        var text = h.CellRect(0, 0, 5);
        px.CountNear(text, TerminalHarness.Fg).Should().BeGreaterThan(10, "glyph cores should be painted in the theme foreground");
        px.In(text).Should().NotContain(c => Pixels.Distance(c, TerminalHarness.Fg) > 40 && Pixels.Distance(c, TerminalHarness.Bg) > 40
            && !IsBetween(c, TerminalHarness.Bg, TerminalHarness.Fg), "only fg/bg (and antialiased blends) are expected");

        // Nothing drawn after the text.
        px.CountDifferent(h.CellRect(0, 6, 10), TerminalHarness.Bg).Should().Be(0);
        px.CountDifferent(h.CellRect(2, 0, 10), TerminalHarness.Bg).Should().Be(0);
    });

    [Fact]
    public void Background_IsThemeBackground() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor);
        var px = h.Snapshot();
        Pixels.Distance(px.At(px.Width / 2, px.Height / 2), TerminalHarness.Bg).Should().BeLessThan(4);
    });

    [Fact]
    public void DefaultAttributes_NeverRenderBlackOnBlack() => Sta.Run(() =>
    {
        // A theme whose foreground equals its background (e.g. unset colors) must still be readable.
        var theme = new GhosttyTheme { Background = new TerminalColor(0, 0, 0), Foreground = new TerminalColor(0, 0, 0) };
        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor + "Hello");
        var px = h.Snapshot();

        h.Control.EffectiveForeground.Should().NotBe(Colors.Black);
        px.CountDifferent(h.CellRect(0, 0, 5), Colors.Black, tolerance: 120).Should().BeGreaterThan(10);
    });

    [Fact]
    public void UnsetThemeColors_FallBackToReadableDefaults() => Sta.Run(() =>
    {
        var theme = new GhosttyTheme { Background = TerminalColor.Default, Foreground = TerminalColor.Default };
        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor + "Hi");
        var px = h.Snapshot();

        var bg = h.Control.EffectiveBackground;
        bg.A.Should().Be(255);
        Pixels.Distance(px.At(px.Width - 5, px.Height - 5), bg).Should().BeLessThan(4);
        px.CountDifferent(h.CellRect(0, 0, 2), bg, tolerance: 120).Should().BeGreaterThan(5);
    });

    [Fact]
    public void HiddenText_IsNotDrawn() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[8mSECRET\x1b[28m");
        var px = h.Snapshot();
        px.CountDifferent(h.CellRect(0, 0, 6), TerminalHarness.Bg).Should().Be(0);
    });

    [Fact]
    public void HiddenText_StillPaintsItsBackground() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[8;41mXX\x1b[0m");
        var px = h.Snapshot();
        var red = PaletteColor(1); // SGR 41 resolves through the theme palette
        var cells = h.CellRect(0, 0, 2, inset: 1);
        px.CountNear(cells, red, 10).Should().Be(cells.Width * cells.Height);
    });

    [Fact]
    public void Inverse_SwapsDefaultColors() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[7m \x1b[27m");
        var px = h.Snapshot();
        var cell = h.CellRect(0, 0, inset: 1);
        px.CountNear(cell, TerminalHarness.Fg, 10).Should().Be(cell.Width * cell.Height);
    });

    [Fact]
    public void ExplicitBackgroundRun_HasNoSeamsBetweenCells() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[44m          \x1b[0m");
        var px = h.Snapshot();
        var blue = PaletteColor(4); // SGR 44 resolves through the theme palette
        var run = h.CellRect(0, 0, 10, inset: 1);
        px.CountNear(run, blue, 10).Should().Be(run.Width * run.Height, "adjacent cell backgrounds must merge without hairlines");
    });

    [Fact]
    public void ResolveCellColors_DefaultAndInverse() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var (fg, bg) = h.Control.ResolveCellColors(TerminalAttribute.Default, isSelected: false);
        fg.Should().Be(TerminalHarness.Fg);
        bg.Should().BeNull();

        var inverse = TerminalAttribute.Default;
        inverse.Flags = CellFlags.Inverse;
        (fg, bg) = h.Control.ResolveCellColors(inverse, isSelected: false);
        fg.Should().Be(TerminalHarness.Bg);
        bg.Should().Be(TerminalHarness.Fg);
    });

    [Fact]
    public void Selection_WithoutThemeSelectionColor_Inverts() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var (fg, bg) = h.Control.ResolveCellColors(TerminalAttribute.Default, isSelected: true);
        fg.Should().Be(TerminalHarness.Bg);
        bg.Should().Be(TerminalHarness.Fg);
    });

    [Fact]
    public void Selection_WithLowContrastSelectionColor_KeepsTextReadable() => Sta.Run(() =>
    {
        // TerminalTheme.SelectionBg defaults to black; selected default text must stay visible.
        var theme = new GhosttyTheme
        {
            Background = new TerminalColor(0, 0, 0),
            Foreground = new TerminalColor(204, 204, 204),
            SelectionBackground = new TerminalColor(0, 0, 0),
        };
        using var h = new TerminalHarness(theme: theme);

        var dark = TerminalAttribute.Default;
        dark.Foreground = TerminalColor.FromRgb(5, 5, 5);
        var (fg, bg) = h.Control.ResolveCellColors(dark, isSelected: true);
        bg.Should().Be(Colors.Black);
        ShepherdTerm.Controls.TerminalControl.ContrastRatio(fg, bg!.Value).Should().BeGreaterThan(2.0);
    });

    [Fact]
    public void SelectedText_IsPaintedWithSelectionBackground() => Sta.Run(() =>
    {
        var theme = new GhosttyTheme
        {
            Background = new TerminalColor(30, 30, 30),
            Foreground = new TerminalColor(220, 220, 220),
            SelectionBackground = new TerminalColor(0x26, 0x4F, 0x78),
        };
        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor + "select me");
        h.Control.Selection.StartSelection(0, 0);
        h.Control.Selection.ExtendSelection(0, 5);
        var px = h.Snapshot();

        px.CountNear(h.CellRect(0, 0, 5, inset: 1), Color.FromRgb(0x26, 0x4F, 0x78), 10).Should().BeGreaterThan(20);
        px.CountNear(h.CellRect(0, 0, 5), TerminalHarness.Fg).Should().BeGreaterThan(5, "selected text keeps its foreground");
    });

    [Fact]
    public void PowerlineGlyph_RendersSomething() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[38;2;0;135;216m\x1b[0m");
        var px = h.Snapshot();

        var cell = h.CellRect(0, 0);
        // With a Nerd Font the separator is a big filled triangle. Without one (e.g. CI runners) it
        // comes from a fallback font and is smaller, so only require that it's clearly drawn.
        var minimum = ShepherdTerm.Controls.TerminalFontResolver.NerdFont != null ? cell.Width * cell.Height / 5 : cell.Width * cell.Height / 20;
        px.CountDifferent(cell, TerminalHarness.Bg).Should().BeGreaterThan(minimum,
            "the powerline separator should be drawn in its cell");
        px.CountDifferent(h.CellRect(0, 1, 3, inset: 1), TerminalHarness.Bg).Should().Be(0, "the glyph must stay inside its cell");
    });

    [Fact]
    public void Emoji_RendersWithinItsTwoCells() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\U0001F680x");
        h.Session.Buffer.CellAt(0, 0).Width.Should().Be(2);
        var px = h.Snapshot();

        px.CountDifferent(h.CellRect(0, 0, 2), TerminalHarness.Bg).Should().BeGreaterThan(10);
        px.CountNear(h.CellRect(0, 2), TerminalHarness.Fg).Should().BeGreaterThan(3, "'x' must land in column 2, after the wide emoji");
        px.CountDifferent(h.CellRect(0, 3, 4, inset: 1), TerminalHarness.Bg).Should().Be(0);
    });

    [Fact]
    public void CjkWideChar_RendersAcrossTwoCells_AndNextCharIsAligned() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "中A");
        var px = h.Snapshot();
        px.CountDifferent(h.CellRect(0, 0, 2), TerminalHarness.Bg).Should().BeGreaterThan(10);
        px.CountNear(h.CellRect(0, 2), TerminalHarness.Fg).Should().BeGreaterThan(3);
    });

    [Fact]
    public void SupplementaryPlaneChar_IsDrawnFromItsSurrogatePair() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\U0001D400"); // MATHEMATICAL BOLD CAPITAL A
        h.Session.Buffer.CellAt(0, 0).LowSurrogate.Should().NotBe('\0');
        var px = h.Snapshot();
        px.CountDifferent(h.CellRect(0, 0), TerminalHarness.Bg).Should().BeGreaterThan(3);
    });

    [Fact]
    public void CombiningMark_RendersWithItsBase() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "éx");
        h.Session.Buffer.CellAt(0, 0).Combining.Should().Be("́");
        var px = h.Snapshot();
        px.CountDifferent(h.CellRect(0, 0), TerminalHarness.Bg).Should().BeGreaterThan(3);
        px.CountNear(h.CellRect(0, 1), TerminalHarness.Fg).Should().BeGreaterThan(3);
    });

    [Fact]
    public void CursorRect_OnWideChar_CoversTwoCells() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed("中\x1b[1G"); // wide char, then cursor back to column 1
        var rect = h.Control.GetCursorRect();
        rect.Should().NotBeNull();
        rect!.Value.Width.Should().BeApproximately(2 * h.Control.CellWidth, 0.01);

        h.Feed("\x1b[2G"); // cursor on the continuation cell snaps to the wide char
        h.Control.GetCursorRect()!.Value.X.Should().BeApproximately(0, 0.01);
        h.Control.GetCursorRect()!.Value.Width.Should().BeApproximately(2 * h.Control.CellWidth, 0.01);
    });

    [Fact]
    public void BlockCursor_KeepsTheGlyphUnderItLegible() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.IsPaneFocused = true;
        h.Feed("\x1b[2 qW\b"); // steady block cursor over 'W'
        var px = h.Snapshot();

        var cell = h.CellRect(0, 0, inset: 1);
        int cursorPixels = px.CountNear(cell, TerminalHarness.Fg, 20);
        int glyphPixels = px.CountNear(cell, TerminalHarness.Bg, 60);
        cursorPixels.Should().BeGreaterThan(cell.Width * cell.Height / 3, "the block cursor fills the cell");
        glyphPixels.Should().BeGreaterThan(3, "the character is redrawn in the background color on top of the block");
    });

    [Fact]
    public void UnfocusedPane_ShowsHollowCursor() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.IsPaneFocused = false;
        h.Feed("\x1b[3;5H");
        var px = h.Snapshot();
        px.CountDifferent(h.CellRect(2, 4), TerminalHarness.Bg).Should().BeGreaterThan(0);
        px.CountDifferent(h.CellRect(2, 4, inset: 3), TerminalHarness.Bg).Should().Be(0, "only the outline is drawn");
    });

    [Fact]
    public void DimText_IsBetweenBackgroundAndForeground() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[2m██\x1b[0m"); // full blocks
        var px = h.Snapshot();
        var center = px.At((int)(h.Control.CellWidth / 2), (int)(h.Control.CellHeight / 2));
        IsBetween(center, TerminalHarness.Bg, TerminalHarness.Fg).Should().BeTrue();
        Pixels.Distance(center, TerminalHarness.Fg).Should().BeGreaterThan(60);
        Pixels.Distance(center, TerminalHarness.Bg).Should().BeGreaterThan(60);
    });

    [Fact]
    public void ScrolledOutput_RendersLastLines() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        for (int i = 0; i < 40; i++)
            h.Feed($"line {i}\r\n");
        h.Feed(HideCursor + "END");
        h.Session.Buffer.ScrollbackCount.Should().BeGreaterThan(0);
        var px = h.Snapshot();
        int lastRow = h.Session.Buffer.CursorRow;
        px.CountNear(h.CellRect(lastRow, 0, 3), TerminalHarness.Fg).Should().BeGreaterThan(5);
    });

    private static bool IsBetween(Color c, Color a, Color b)
    {
        static bool Within(byte v, byte x, byte y) => v >= Math.Min(x, y) - 8 && v <= Math.Max(x, y) + 8;
        return Within(c.R, a.R, b.R) && Within(c.G, a.G, b.G) && Within(c.B, a.B, b.B);
    }

    private static Color PaletteColor(int index)
    {
        var c = new GhosttyTheme().Palette[index];
        return Color.FromRgb(c.R, c.G, c.B);
    }
}
