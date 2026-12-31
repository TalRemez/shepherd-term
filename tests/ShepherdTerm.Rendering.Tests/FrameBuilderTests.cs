using FluentAssertions;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Rendering.Tests;

public class FrameBuilderTests
{
    private static GhosttyTheme Theme(Action<GhosttyTheme>? edit = null)
    {
        var t = new GhosttyTheme { Background = new TerminalColor(30, 30, 30), Foreground = new TerminalColor(220, 220, 220) };
        edit?.Invoke(t);
        return t;
    }

    private static FrameGlyph GlyphAt(TerminalFrame f, int row, int col) =>
        f.Glyphs.Take(f.GlyphCount).Single(g => g.Row == row && g.Col == col);

    private static bool HasGlyphAt(TerminalFrame f, int row, int col) =>
        f.Glyphs.Take(f.GlyphCount).Any(g => g.Row == row && g.Col == col);

    [Fact]
    public void PaletteColor_IsResolvedThroughTheThemeAtBuildTime()
    {
        using var h = new RenderHarness(theme: Theme(t => t.Palette[1] = new TerminalColor(1, 2, 3)));
        h.Feed("\u001b[31mX");
        GlyphAt(h.Build(), 0, 0).Argb.Should().Be(Argb.FromRgb(1, 2, 3));

        // A theme change recolors existing output (indexes are stored, not RGB).
        h.Builder.Theme = Theme(t => t.Palette[1] = new TerminalColor(4, 5, 6));
        GlyphAt(h.Build(), 0, 0).Argb.Should().Be(Argb.FromRgb(4, 5, 6));
    }

    [Fact]
    public void TrueColor_StaysRgb()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[38;2;10;20;30mX");
        GlyphAt(h.Build(), 0, 0).Argb.Should().Be(Argb.FromRgb(10, 20, 30));
    }

    [Fact]
    public void DefaultForeground_UsesTheThemeForeground()
    {
        using var h = new RenderHarness();
        h.Feed("X");
        GlyphAt(h.Build(), 0, 0).Argb.Should().Be(RenderHarness.Fg);
    }

    [Fact]
    public void DefaultBackground_PaintsNoCellRectangles()
    {
        using var h = new RenderHarness();
        h.Feed("hello world");
        h.Build().BackgroundCount.Should().Be(0);
    }

    [Fact]
    public void Inverse_SwapsResolvedColors()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[7mX");
        var f = h.Build();
        f.Backgrounds[0].Argb.Should().Be(RenderHarness.Fg);
        GlyphAt(f, 0, 0).Argb.Should().Be(RenderHarness.Bg);
    }

    [Fact]
    public void AdjacentBackgrounds_AreMergedIntoOneRun()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[41m    \u001b[0m  \u001b[42mab\u001b[0m");
        var f = h.Build();
        f.BackgroundCount.Should().Be(2);
        f.Backgrounds[0].Should().Match<FrameRect>(r => r.Col == 0 && r.Span == 4);
        f.Backgrounds[1].Should().Match<FrameRect>(r => r.Col == 6 && r.Span == 2);
    }

    [Fact]
    public void WideCharacter_IsOneGlyphSpanningTwoCells_ContinuationDrawsNothing()
    {
        using var h = new RenderHarness();
        h.Feed("日x");
        var f = h.Build();
        var g = GlyphAt(f, 0, 0);
        g.Span.Should().Be(2);
        g.CodePoint.Should().Be(0x65E5);
        HasGlyphAt(f, 0, 1).Should().BeFalse();
        GlyphAt(f, 0, 2).CodePoint.Should().Be('x');
    }

    [Fact]
    public void SurrogatePair_BecomesOneCodePoint()
    {
        using var h = new RenderHarness();
        h.Feed("\U0001F600 \U000F0219");
        var f = h.Build();
        GlyphAt(f, 0, 0).CodePoint.Should().Be(0x1F600);
        GlyphAt(f, 0, 0).Span.Should().Be(2);
        // Nerd Font Material icon (Private Use plane 15): one cell, like ConPTY.
        GlyphAt(f, 0, 3).CodePoint.Should().Be(0xF0219);
        GlyphAt(f, 0, 3).Span.Should().Be(1);
    }

    [Fact]
    public void CombiningMarks_StayWithTheirBaseCell()
    {
        using var h = new RenderHarness();
        h.Feed("éx");
        var f = h.Build();
        GlyphAt(f, 0, 0).Combining.Should().Be("́");
        GlyphAt(f, 0, 1).CodePoint.Should().Be('x');
    }

    [Fact]
    public void HiddenText_DrawsNoGlyph()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[8mX\u001b[0mY");
        var f = h.Build();
        HasGlyphAt(f, 0, 0).Should().BeFalse();
        HasGlyphAt(f, 0, 1).Should().BeTrue();
    }

    [Fact]
    public void Dim_HalvesTheAlpha()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[2mX");
        Argb.A(GlyphAt(h.Build(), 0, 0).Argb).Should().Be(128);
    }

    [Fact]
    public void BoldItalic_SelectTheStyle_WithoutBrighteningPaletteColors()
    {
        using var h = new RenderHarness(theme: Theme(t => t.Palette[1] = new TerminalColor(1, 2, 3)));
        h.Feed("\u001b[1;3;31mX");
        var g = GlyphAt(h.Build(), 0, 0);
        g.Style.Should().Be(GlyphStyle.Bold | GlyphStyle.Italic);
        g.Argb.Should().Be(Argb.FromRgb(1, 2, 3));
    }

    [Fact]
    public void UnderlineAndStrike_AreRunsAcrossTheirCells()
    {
        using var h = new RenderHarness();
        h.Feed("\u001b[4mab c\u001b[0m \u001b[9mxy\u001b[0m");
        var f = h.Build();
        var decos = f.Decorations.Take(f.DecorationCount).Where(d => d.Kind is RectKind.Underline or RectKind.Strike).ToList();
        decos.Should().ContainSingle(d => d.Kind == RectKind.Underline && d.Col == 0 && d.Span == 4);
        decos.Should().ContainSingle(d => d.Kind == RectKind.Strike && d.Col == 5 && d.Span == 2);
    }

    [Fact]
    public void Selection_WithoutThemeColors_Inverts()
    {
        using var h = new RenderHarness();
        h.Feed("abc");
        h.State.Selection = (new SelectionPoint(0, 0), new SelectionPoint(0, 1));
        var f = h.Build();
        f.Backgrounds[0].Should().Match<FrameRect>(r => r.Col == 0 && r.Span == 2 && r.Argb == RenderHarness.Fg);
        GlyphAt(f, 0, 0).Argb.Should().Be(RenderHarness.Bg);
        GlyphAt(f, 0, 2).Argb.Should().Be(RenderHarness.Fg);
    }

    [Fact]
    public void Selection_WithThemeBackground_KeepsTextReadable()
    {
        using var h = new RenderHarness(theme: Theme(t => t.SelectionBackground = new TerminalColor(220, 220, 220)));
        h.Feed("abc");
        h.State.Selection = (new SelectionPoint(0, 0), new SelectionPoint(0, 0));
        var f = h.Build();
        f.Backgrounds[0].Argb.Should().Be(Argb.FromRgb(220, 220, 220));
        // fg 220 on bg 220 is unreadable: replaced by a contrasting color.
        ArgbContrast.ContrastRatio(GlyphAt(f, 0, 0).Argb, Argb.FromRgb(220, 220, 220)).Should().BeGreaterThan(2.0);
    }

    [Fact]
    public void HighlightRules_RecolorDefaultForegroundOnly()
    {
        using var h = new RenderHarness();
        h.Builder.Highlighting = HighlightRules.Build(true, null, null);
        h.Feed("error: x\r\n\u001b[32merror: y\u001b[0m");
        var f = h.Build();
        GlyphAt(f, 0, 0).Argb.Should().NotBe(RenderHarness.Fg, "built-in rules color 'error'");
        var green = h.Builder.ToArgb(TerminalColor.FromPalette(2));
        GlyphAt(f, 1, 0).Argb.Should().Be(green, "colors a program chose always win");
        // The buffer itself is untouched (render-only).
        h.Session.Buffer.CellAt(0, 0).Attribute.Foreground.IsDefault.Should().BeTrue();
    }

    [Theory]
    [InlineData("bar", 0, RectKind.CursorBar)]
    [InlineData("underline", 0, RectKind.CursorUnderline)]
    [InlineData("block", 0, RectKind.Cell)]
    [InlineData("bar", 2, RectKind.Cell)]       // DECSCUSR 2 (steady block) beats the setting
    [InlineData("block", 6, RectKind.CursorBar)] // DECSCUSR 6 (steady bar)
    public void Cursor_Shape_FollowsAppRequestThenSetting(string setting, int decscusr, RectKind expected)
    {
        using var h = new RenderHarness();
        h.State.CursorStyleSetting = setting;
        if (decscusr > 0) h.Feed($"\u001b[{decscusr} q");
        h.Feed("ab");
        var f = h.Build();
        f.Decorations.Take(f.DecorationCount).Should().ContainSingle(d => d.Kind == expected && d.Col == 2 && d.Row == 0);
    }

    [Fact]
    public void BlockCursor_RedrawsTheGlyphInAReadableColor()
    {
        using var h = new RenderHarness();
        h.State.CursorStyleSetting = "block";
        h.Feed("ab\u001b[1D");
        var f = h.Build();
        f.CursorGlyph.Span.Should().Be(1);
        f.CursorGlyph.CodePoint.Should().Be('b');
        f.CursorGlyph.Argb.Should().Be(RenderHarness.Bg);
    }

    [Fact]
    public void UnfocusedPane_ShowsAHollowCursor()
    {
        using var h = new RenderHarness();
        h.State.PaneFocused = false;
        var f = h.Build();
        f.Decorations.Take(f.DecorationCount).Should().ContainSingle(d => d.Kind == RectKind.Outline);
    }

    [Fact]
    public void BlinkOffPhase_HidesABlinkingCursor_ButNotASteadyOne()
    {
        using var h = new RenderHarness();
        h.State.CursorBlinkOn = false;
        h.Build().DecorationCount.Should().Be(0);
        h.Feed("\u001b[6 q"); // steady bar
        h.Build().DecorationCount.Should().Be(1);
    }

    [Fact]
    public void CursorOnWideContinuation_CoversTheWholeGlyph()
    {
        using var h = new RenderHarness();
        h.State.CursorStyleSetting = "block";
        h.Feed("日\u001b[1D"); // cursor back onto... the continuation column first
        h.Feed("\u001b[2G");    // column 2 (1-based) = continuation cell
        var f = h.Build();
        f.Decorations.Take(f.DecorationCount).Should().ContainSingle(d => d.Kind == RectKind.Cell && d.Col == 0 && d.Span == 2);
    }

    [Fact]
    public void ScrolledBack_HidesTheCursor_AndShowsTheIndicator()
    {
        using var h = new RenderHarness(rows: 3);
        for (int i = 0; i < 10; i++) h.Feed($"line {i}\r\n");
        var f = h.Build(scrollOffset: -2);
        f.DecorationCount.Should().Be(0);
        f.ScrollIndicator.Should().Be("[2/" + h.Session.Buffer.ScrollbackCount + "]");
    }

    [Fact]
    public void Build_SteadyState_DoesNotAllocate()
    {
        using var h = new RenderHarness(cols: 120, rows: 30);
        for (int i = 0; i < 30; i++) h.Feed($"\u001b[3{i % 7 + 1}mline {i} \u001b[41m bg \u001b[0m 日本 é \U0001F600\r\n");
        h.Build();
        h.Build();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
            h.Build();
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);
    }
}
