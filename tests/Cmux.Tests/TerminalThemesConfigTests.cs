using Cmux.Core.Config;
using Cmux.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

public class TerminalThemesConfigTests
{
    [Fact]
    public void BuiltIn_AllThemesHave16ColorPaletteAndMatchingName()
    {
        TerminalThemes.BuiltIn.Should().NotBeEmpty();
        foreach (var (key, theme) in TerminalThemes.BuiltIn)
        {
            theme.Name.Should().Be(key);
            theme.Palette.Should().HaveCount(16, key);
            theme.Background.IsDefault.Should().BeFalse(key);
            theme.Foreground.IsDefault.Should().BeFalse(key);
        }
    }

    [Fact]
    public void Names_MatchesBuiltInKeys()
    {
        TerminalThemes.Names.Should().BeEquivalentTo(TerminalThemes.BuiltIn.Keys);
        TerminalThemes.Names.Should().Contain("Default Dark");
    }

    [Fact]
    public void Get_Unknown_FallsBackToDefaultDark()
    {
        TerminalThemes.Get("does not exist").Name.Should().Be("Default Dark");
        TerminalThemes.Get("Dracula").Name.Should().Be("Dracula");
    }

    [Fact]
    public void Get_DefaultSettingsThemeName_Exists()
    {
        TerminalThemes.BuiltIn.Should().ContainKey(new CmuxSettings().ThemeName);
    }

    [Theory]
    [InlineData("#FF8000", 0xFF, 0x80, 0x00)]
    [InlineData("ff8000", 0xFF, 0x80, 0x00)]
    [InlineData("  #0a0B0c  ", 0x0A, 0x0B, 0x0C)]
    [InlineData("#80FF8000", 0xFF, 0x80, 0x00)] // #AARRGGBB, alpha ignored
    public void TryParseHexColor_Valid(string input, byte r, byte g, byte b)
    {
        TerminalThemes.TryParseHexColor(input, out var c).Should().BeTrue();
        c.Should().Be(new TerminalColor(r, g, b));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("#1234567890")]
    [InlineData("red")]
    public void TryParseHexColor_Invalid(string? input)
    {
        TerminalThemes.TryParseHexColor(input, out var c).Should().BeFalse();
        c.IsDefault.Should().BeTrue();
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void TryParseHexColor_EmbeddedWhitespace_IsRejected()
    {
        // BUG: byte.TryParse with NumberStyles.HexNumber allows leading/trailing whitespace per pair, so "#1 2 34" parses as (1,2,0x34).
        TerminalThemes.TryParseHexColor("#1 2 34", out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void TryParseHexColor_InvalidAlphaDigits_IsRejected()
    {
        // BUG: for 9-char "#AARRGGBB" input the alpha pair is never validated, so "#XX112233" is accepted.
        TerminalThemes.TryParseHexColor("#XX112233", out _).Should().BeFalse();
    }

    [Fact]
    public void ToHex_RoundTripsThroughTryParse()
    {
        var color = new TerminalColor(0x12, 0xAB, 0xEF);
        var hex = TerminalThemes.ToHex(color);
        hex.Should().Be("#FF12ABEF");
        TerminalThemes.TryParseHexColor(hex, out var back).Should().BeTrue();
        back.Should().Be(color);
    }

    [Fact]
    public void ParseHexOrDefault_UsesFallbackOnInvalid()
    {
        var fb = new TerminalColor(1, 2, 3);
        TerminalThemes.ParseHexOrDefault("nope", fb).Should().Be(fb);
        TerminalThemes.ParseHexOrDefault("#010203", new TerminalColor(9, 9, 9)).Should().Be(fb);
    }

    [Fact]
    public void GetEffective_CustomDisabled_ReturnsBaseThemeInstance()
    {
        var s = new CmuxSettings { ThemeName = "Nord", UseCustomTerminalColors = false, CustomTerminalBackground = "#000000" };
        TerminalThemes.GetEffective(s).Should().BeSameAs(TerminalThemes.BuiltIn["Nord"]);
    }

    [Fact]
    public void GetEffective_CustomColors_OverrideBase()
    {
        var s = new CmuxSettings
        {
            ThemeName = "Nord",
            UseCustomTerminalColors = true,
            CustomTerminalBackground = "#010203",
            CustomTerminalForeground = "040506",
            CustomTerminalCursor = "#FF070809",
            CustomTerminalSelection = "",
        };
        var t = TerminalThemes.GetEffective(s);
        var nord = TerminalThemes.BuiltIn["Nord"];
        t.Name.Should().Be("Nord (custom)");
        t.Background.Should().Be(new TerminalColor(1, 2, 3));
        t.Foreground.Should().Be(new TerminalColor(4, 5, 6));
        t.CursorColor.Should().Be(new TerminalColor(7, 8, 9));
        t.SelectionBg.Should().Be(nord.SelectionBg);
        t.Palette.Should().Equal(nord.Palette);
    }

    [Fact]
    public void GetEffective_CustomInvalidHex_KeepsBaseColors()
    {
        var s = new CmuxSettings { ThemeName = "Dracula", UseCustomTerminalColors = true, CustomTerminalBackground = "garbage" };
        TerminalThemes.GetEffective(s).Background.Should().Be(TerminalThemes.BuiltIn["Dracula"].Background);
    }

    [Fact]
    public void GetEffective_Custom_PaletteIsACopy()
    {
        var s = new CmuxSettings { ThemeName = "Monokai", UseCustomTerminalColors = true };
        var t = TerminalThemes.GetEffective(s);
        var original = TerminalThemes.BuiltIn["Monokai"].Palette[1];
        t.Palette[1] = new TerminalColor(0, 0, 0);
        TerminalThemes.BuiltIn["Monokai"].Palette[1].Should().Be(original);
    }

    [Fact]
    public void GetEffective_UnknownThemeName_UsesDefaultDark()
    {
        var s = new CmuxSettings { ThemeName = "Bogus" };
        TerminalThemes.GetEffective(s).Name.Should().Be("Default Dark");
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void GetEffective_NullSettings_ReturnsDefaultTheme()
    {
        // BUG: GetEffective dereferences settings.ThemeName before its own `settings == null` check -> NullReferenceException.
        var act = () => TerminalThemes.GetEffective(null!);
        act.Should().NotThrow();
    }
}
