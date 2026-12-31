using FluentAssertions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Pane header colors shared by the WPF and Avalonia apps (parsing and the contrast rule).</summary>
public class PaneHeaderColorsTests
{
    [Fact]
    public void FromSettings_EmptyOrInvalid_IsDefault()
    {
        PaneHeaderColors.FromSettings(new ShepherdSettings()).IsDefault.Should().BeTrue();
        PaneHeaderColors.FromSettings(new ShepherdSettings { PaneHeaderBackground = "not a color" }).IsDefault.Should().BeTrue();
    }

    [Fact]
    public void FromSettings_ParsesHexWithOrWithoutHash()
    {
        PaneHeaderColors.FromSettings(new ShepherdSettings { PaneHeaderBackground = "#FF1E3A8A" }).Background.Should().Be(new TerminalColor(0x1E, 0x3A, 0x8A));
        PaneHeaderColors.FromSettings(new ShepherdSettings { PaneHeaderForeground = "1E3A8A" }).Foreground.Should().Be(new TerminalColor(0x1E, 0x3A, 0x8A));
    }

    [Theory]
    [InlineData(0x1E, 0x3A, 0x8A, false)]
    [InlineData(0x00, 0x00, 0x00, false)]
    [InlineData(0xFD, 0xE6, 0x8A, true)]
    [InlineData(0xFF, 0xFF, 0xFF, true)]
    public void TitleOn_PicksBlackOrWhite_UnlessAForegroundIsSet(byte r, byte g, byte b, bool dark)
    {
        var bg = new TerminalColor(r, g, b);
        PaneHeaderColors.Default.TitleOn(bg).Should().Be(dark ? new TerminalColor(0x11, 0x18, 0x27) : new TerminalColor(0xFF, 0xFF, 0xFF));
        new PaneHeaderColors(bg, new TerminalColor(1, 2, 3)).TitleOn(bg).Should().Be(new TerminalColor(1, 2, 3));
    }

    [Fact]
    public void Equality_IsByValue()
    {
        new PaneHeaderColors(new TerminalColor(1, 2, 3), null).Should().Be(new PaneHeaderColors(new TerminalColor(1, 2, 3), null));
    }
}
