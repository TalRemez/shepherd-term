using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Indexed (palette) colors: SGR codes store a palette index instead of a hardcoded RGB value,
/// and the index is resolved through the theme palette at render time.
/// </summary>
public class PaletteTests
{
    private static TerminalAttribute AttrAfter(string sgr)
    {
        var s = Vt.New();
        s.Out(Vt.CSI + sgr + "m");
        return s.Buffer.CurrentAttribute;
    }

    [Theory]
    [InlineData(30, 0)]
    [InlineData(31, 1)]
    [InlineData(37, 7)]
    [InlineData(90, 8)]
    [InlineData(97, 15)]
    public void BasicAndBrightForeground_AreIndexed(int code, int index)
    {
        var fg = AttrAfter(code.ToString()).Foreground;
        fg.IsIndexed.Should().BeTrue();
        fg.IsDefault.Should().BeFalse();
        fg.Index.Should().Be(index);
        fg.Should().Be(TerminalColor.FromPalette(index));
    }

    [Theory]
    [InlineData(40, 0)]
    [InlineData(44, 4)]
    [InlineData(47, 7)]
    [InlineData(100, 8)]
    [InlineData(107, 15)]
    public void BasicAndBrightBackground_AreIndexed(int code, int index)
    {
        var bg = AttrAfter(code.ToString()).Background;
        bg.IsIndexed.Should().BeTrue();
        bg.Index.Should().Be(index);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(208)]
    [InlineData(255)]
    public void ExtendedIndexedColors_AreIndexed(int index)
    {
        var a = AttrAfter($"38;5;{index};48;5;{index}");
        a.Foreground.IsIndexed.Should().BeTrue();
        a.Foreground.Index.Should().Be(index);
        a.Background.IsIndexed.Should().BeTrue();
        a.Background.Index.Should().Be(index);
    }

    [Fact]
    public void ColonForm_IsIndexed()
    {
        AttrAfter("38:5:3").Foreground.Index.Should().Be(3);
    }

    [Fact]
    public void Truecolor_IsNotIndexed()
    {
        var a = AttrAfter("38;2;10;20;30;48;2;1;2;3");
        a.Foreground.IsIndexed.Should().BeFalse();
        a.Foreground.Index.Should().Be(-1);
        a.Foreground.Should().Be(TerminalColor.FromRgb(10, 20, 30));
        a.Background.Should().Be(TerminalColor.FromRgb(1, 2, 3));
    }

    [Fact]
    public void ResetCodes_ReturnToDefault()
    {
        var a = AttrAfter("31;41;39;49");
        a.Foreground.IsDefault.Should().BeTrue();
        a.Background.IsDefault.Should().BeTrue();
        a.Foreground.IsIndexed.Should().BeFalse();
    }

    [Fact]
    public void IndexedColor_IsStoredInCells()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "30;47mX");
        var attr = s.Buffer.CellAt(0, 0).Attribute;
        attr.Foreground.Should().Be(TerminalColor.FromPalette(0));
        attr.Background.Should().Be(TerminalColor.FromPalette(7));
    }

    [Fact]
    public void Equality_DistinguishesIndexedFromRgb()
    {
        var indexed = TerminalColor.FromPalette(1);
        var rgb = TerminalColor.StandardRgb(1);
        indexed.R.Should().Be(rgb.R);
        indexed.Should().NotBe(rgb);
        indexed.Should().Be(TerminalColor.FromPalette(1));
        indexed.GetHashCode().Should().Be(TerminalColor.FromPalette(1).GetHashCode());
        TerminalColor.FromPalette(1).Should().NotBe(TerminalColor.FromPalette(9));
        TerminalColor.Default.Should().Be(TerminalColor.Default);
        TerminalColor.Default.Should().NotBe(TerminalColor.FromPalette(0));
    }

    [Fact]
    public void DefaultStruct_IsPlainRgbBlack_NotPaletteZero()
    {
        default(TerminalColor).IsIndexed.Should().BeFalse();
        default(TerminalColor).Index.Should().Be(-1);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    public void FromPalette_OutOfRange_IsDefault(int index)
    {
        TerminalColor.FromPalette(index).IsDefault.Should().BeTrue();
    }

    [Fact]
    public void Resolve_UsesThemePalette()
    {
        var palette = new GhosttyTheme().Palette.ToArray();
        palette[1] = new TerminalColor(0x12, 0x34, 0x56);

        var resolved = TerminalColor.FromPalette(1).Resolve(palette);
        resolved.Should().Be(new TerminalColor(0x12, 0x34, 0x56));
        resolved.IsIndexed.Should().BeFalse();
    }

    [Fact]
    public void Resolve_256Index_UsesStandardCube_WhenPaletteHas16Entries()
    {
        var palette = new GhosttyTheme().Palette;
        palette.Length.Should().Be(16);
        TerminalColor.FromPalette(196).Resolve(palette).Should().Be(new TerminalColor(255, 0, 0));
        TerminalColor.FromPalette(232).Resolve(palette).Should().Be(new TerminalColor(8, 8, 8));
    }

    [Fact]
    public void Resolve_256Index_UsesPalette_WhenItHas256Entries()
    {
        var palette = Enumerable.Range(0, 256).Select(TerminalColor.StandardRgb).ToArray();
        palette[200] = new TerminalColor(1, 2, 3);
        TerminalColor.FromPalette(200).Resolve(palette).Should().Be(new TerminalColor(1, 2, 3));
    }

    [Fact]
    public void Resolve_NullPalette_UsesStandardColors_AndLeavesOthersAlone()
    {
        TerminalColor.FromPalette(4).Resolve(null).Should().Be(TerminalColor.StandardRgb(4));
        TerminalColor.FromRgb(9, 8, 7).Resolve(null).Should().Be(TerminalColor.FromRgb(9, 8, 7));
        TerminalColor.Default.Resolve(null).IsDefault.Should().BeTrue();
    }

    // --- Theme palettes ---

    private static double Luminance(TerminalColor c)
    {
        static double Ch(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static double Contrast(TerminalColor a, TerminalColor b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    public static IEnumerable<object[]> DefaultThemes()
    {
        var g = new GhosttyTheme();
        yield return ["GhosttyTheme default", g.Background, g.Palette];
        var d = TerminalThemes.Get("Default Dark");
        yield return ["Default Dark", d.Background, d.Palette];
    }

    [Theory]
    [MemberData(nameof(DefaultThemes))]
    public void DefaultTheme_AllSixteenColorsReadableOnDefaultBackground(string name, TerminalColor background, TerminalColor[] palette)
    {
        palette.Length.Should().BeGreaterThanOrEqualTo(16, name);
        for (int i = 0; i < 16; i++)
        {
            var color = TerminalColor.FromPalette(i).Resolve(palette);
            color.Should().NotBe(background, $"{name}: palette {i} must differ from the background");
            double min = i == 0 ? 1.5 : 3.0;
            Contrast(color, background).Should().BeGreaterThanOrEqualTo(min, $"{name}: palette {i} on the default background");
        }
    }

    [Fact]
    public void BuiltInThemes_HaveSixteenColorPalettes_WithBlackDistinctFromBackground()
    {
        foreach (var (name, theme) in TerminalThemes.BuiltIn)
        {
            theme.Palette.Should().HaveCount(16, name);
            theme.Palette.Should().OnlyContain(c => !c.IsDefault && !c.IsIndexed, name);
            theme.Palette[0].Should().NotBe(theme.Background, $"{name}: SGR 30 text would be invisible");
        }
    }

    [Fact]
    public void GetEffective_CopiesPalette()
    {
        var theme = TerminalThemes.GetEffective(new ShepherdSettings { ThemeName = "Dracula" });
        theme.Palette.Should().Equal(TerminalThemes.Get("Dracula").Palette);
    }

    // --- Ghostty config palette ---

    [Fact]
    public void GhosttyConfig_PaletteEntries_AreApplied()
    {
        var t = GhosttyConfigReader.ParseConfigText("palette = 0=#112233\npalette = 9 = #abcdef\npalette = 4=445566\n");
        t.Palette.Should().HaveCount(16);
        t.Palette[0].Should().Be(new TerminalColor(0x11, 0x22, 0x33));
        t.Palette[9].Should().Be(new TerminalColor(0xAB, 0xCD, 0xEF));
        t.Palette[4].Should().Be(new TerminalColor(0x44, 0x55, 0x66));
        TerminalColor.FromPalette(9).Resolve(t.Palette).Should().Be(new TerminalColor(0xAB, 0xCD, 0xEF));
    }

    [Fact]
    public void GhosttyConfig_256ColorPaletteEntry_GrowsPalette()
    {
        var defaults = new GhosttyTheme().Palette;
        var t = GhosttyConfigReader.ParseConfigText("palette = 1=#010101\npalette = 200=#c8c8c8\n");
        t.Palette.Should().HaveCount(256);
        t.Palette[1].Should().Be(new TerminalColor(1, 1, 1));
        t.Palette[2].Should().Be(defaults[2]);
        t.Palette[200].Should().Be(new TerminalColor(0xC8, 0xC8, 0xC8));
        t.Palette[16].Should().Be(TerminalColor.StandardRgb(16));
        TerminalColor.FromPalette(200).Resolve(t.Palette).Should().Be(new TerminalColor(0xC8, 0xC8, 0xC8));
    }
}
