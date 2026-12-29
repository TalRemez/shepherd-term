using System.Globalization;
using Cmux.Core.Config;
using Cmux.Core.Models;
using Cmux.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// GhosttyConfigReader.ReadConfig reads the user's real ghostty config, so the private parser
/// (ParseConfigFile / TryParseColor) is exercised against temp files instead.
/// </summary>
public class GhosttyConfigReaderConfigTests
{
    private static GhosttyTheme Parse(string content)
    {
        using var tmp = new TempDir();
        var path = tmp.File("config", content);
        var theme = new GhosttyTheme();
        Priv.InvokeStatic(typeof(GhosttyConfigReader), "ParseConfigFile", path, theme);
        return theme;
    }

    private static (bool Ok, TerminalColor Color) Color(string value)
    {
        var args = new object?[] { value, null };
        var mi = typeof(GhosttyConfigReader).GetMethod("TryParseColor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool ok;
        try { ok = (bool)mi.Invoke(null, args)!; }
        catch (System.Reflection.TargetInvocationException ex) { throw ex.InnerException!; }
        return (ok, (TerminalColor)args[1]!);
    }

    [Fact]
    public void Parse_BasicColors()
    {
        var t = Parse("background = #282a36\nforeground=#f8f8f2\ncursor-color = #ff00ff\nselection-background = #44475a\nselection-foreground = #ffffff\n");
        t.Background.Should().Be(new TerminalColor(0x28, 0x2A, 0x36));
        t.Foreground.Should().Be(new TerminalColor(0xF8, 0xF8, 0xF2));
        t.CursorColor.Should().Be(new TerminalColor(0xFF, 0x00, 0xFF));
        t.SelectionBackground.Should().Be(new TerminalColor(0x44, 0x47, 0x5A));
        t.SelectionForeground.Should().Be(new TerminalColor(0xFF, 0xFF, 0xFF));
    }

    [Fact]
    public void Parse_CommentsBlankLinesAndUnknownKeysIgnored()
    {
        var defaults = new GhosttyTheme();
        var t = Parse("# comment = #ffffff\n\n   # indented comment\nwindow-decoration = false\nnonsense line without equals\nkeybind = ctrl+a=reload_config\n");
        t.Background.Should().Be(defaults.Background);
        t.Foreground.Should().Be(defaults.Foreground);
        t.FontFamily.Should().Be(defaults.FontFamily);
    }

    [Fact]
    public void Parse_FontFamilyWithSpacesAndQuotes()
    {
        Parse("font-family = JetBrains Mono NL").FontFamily.Should().Be("JetBrains Mono NL");
        Parse("font-family = \"Cascadia Code PL\"").FontFamily.Should().Be("Cascadia Code PL");
        Parse("font-family = 'Fira Code'").FontFamily.Should().Be("Fira Code");
    }

    [Fact]
    public void Parse_EmptyFontFamily_KeepsDefault()
    {
        Parse("font-family = ").FontFamily.Should().Be(new GhosttyTheme().FontFamily);
    }

    [Theory]
    [InlineData("font-size = 15", 15.0)]
    [InlineData("font-size = 12.5", 12.5)]
    [InlineData("font-size = 0", 13.0)]
    [InlineData("font-size = -4", 13.0)]
    [InlineData("font-size = big", 13.0)]
    public void Parse_FontSize(string line, double expected)
    {
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { Parse(line).FontSize.Should().Be(expected); }
        finally { CultureInfo.CurrentCulture = prev; }
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void Parse_FontSize_IsCultureInvariant()
    {
        // BUG: double.TryParse uses the current culture; on de-DE "12.5" parses as 125 (font becomes enormous).
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try { Parse("font-size = 12.5").FontSize.Should().Be(12.5); }
        finally { CultureInfo.CurrentCulture = prev; }
    }

    [Fact]
    public void Parse_PaletteEntries()
    {
        var t = Parse("palette = 0=#000000\npalette = 15 = #fefefe\npalette=9=#ff0000\n");
        t.Palette[0].Should().Be(new TerminalColor(0, 0, 0));
        t.Palette[9].Should().Be(new TerminalColor(0xFF, 0, 0));
        t.Palette[15].Should().Be(new TerminalColor(0xFE, 0xFE, 0xFE));
    }

    [Fact]
    public void Parse_PaletteOutOfRangeOrMalformed_Ignored()
    {
        var defaults = new GhosttyTheme().Palette;
        var t = Parse("palette = 16=#ffffff\npalette = -1=#ffffff\npalette = x=#ffffff\npalette = #ffffff\n");
        t.Palette.Should().Equal(defaults);
    }

    [Fact]
    public void Parse_LastValueWins()
    {
        Parse("background = #000000\nbackground = #111111").Background.Should().Be(new TerminalColor(0x11, 0x11, 0x11));
    }

    [Fact]
    public void Parse_KeysAreCaseSensitive()
    {
        Parse("Background = #000000").Background.Should().Be(new GhosttyTheme().Background);
    }

    [Fact]
    public void Parse_InvalidColorName_KeepsDefault()
    {
        Parse("background = notacolor").Background.Should().Be(new GhosttyTheme().Background);
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void Parse_InvalidHexDigits_DoesNotAbortRestOfFile()
    {
        // BUG: TryParseColor uses Convert.ToByte(hex,16), which THROWS on "#zzzzzz"; the exception aborts
        // ParseConfigFile so every later line (here: foreground) is silently ignored.
        var t = Parse("background = #zzzzzz\nforeground = #123456\n");
        t.Foreground.Should().Be(new TerminalColor(0x12, 0x34, 0x56));
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void Parse_HexWithoutHash_IsAccepted()
    {
        // BUG: Ghostty accepts "RRGGBB" without '#', but TryParseColor requires the '#' prefix.
        Parse("background = 282a36").Background.Should().Be(new TerminalColor(0x28, 0x2A, 0x36));
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void Parse_QuotedColorValue_IsAccepted()
    {
        // BUG: quotes are only stripped for font-family; Ghostty allows quoting any value, e.g. background = "#282a36".
        Parse("background = \"#282a36\"").Background.Should().Be(new TerminalColor(0x28, 0x2A, 0x36));
    }

    [Theory]
    [InlineData("#abc", 0xAA, 0xBB, 0xCC)]
    [InlineData("#AbCdEf", 0xAB, 0xCD, 0xEF)]
    [InlineData("rgb(1, 2, 3)", 1, 2, 3)]
    [InlineData("RGB(255,0,128)", 255, 0, 128)]
    [InlineData("Red", 0xCC, 0, 0)]
    [InlineData("white", 0xCC, 0xCC, 0xCC)]
    public void TryParseColor_SupportedFormats(string value, byte r, byte g, byte b)
    {
        var (ok, c) = Color(value);
        ok.Should().BeTrue();
        c.Should().Be(new TerminalColor(r, g, b));
    }

    [Theory]
    [InlineData("rgb(1,2)")]
    [InlineData("rgb(256,0,0)")]
    [InlineData("rgb(a,b,c)")]
    [InlineData("#1234")]
    [InlineData("")]
    [InlineData("orange")]
    public void TryParseColor_Unsupported_ReturnsFalse(string value)
    {
        Color(value).Ok.Should().BeFalse();
    }

    [Fact]
    public void GhosttyTheme_DefaultPaletteHas16Entries()
    {
        new GhosttyTheme().Palette.Should().HaveCount(16);
        new GhosttyTheme().Palette.Should().NotBeSameAs(new GhosttyTheme().Palette);
    }
}
