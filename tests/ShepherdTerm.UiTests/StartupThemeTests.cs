using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>New terminals start with the Shepherd Term theme from Settings, not GhosttyTheme's fallback palette.</summary>
public class StartupThemeTests
{
    [Fact]
    public void NewTerminal_WithoutGhosttyConfig_UsesShepherdTermThemePalette() => Sta.Run(() =>
    {
        if (GhosttyConfigReader.HasConfigFile())
            return; // an explicit Ghostty config wins; nothing to check on this machine

        var expected = TerminalThemes.GetEffective(SettingsService.Current);
        var control = new TerminalControl();

        control.CurrentTheme.Palette.Should().Equal(expected.Palette);
        control.CurrentTheme.Background.Should().Be(expected.Background);
        control.CurrentTheme.Foreground.Should().Be(expected.Foreground);
    });

    [Fact]
    public void DefaultDarkTheme_HasDistinctGreenAndCyan()
    {
        // The old fallback palette used the same teal for green and cyan, so diffs looked blue-green.
        var palette = TerminalThemes.Get("Default Dark").Palette;
        palette[2].Should().NotBe(palette[6]);
    }

    [Fact]
    public void ToGhosttyTheme_CarriesPaletteAndFont()
    {
        var theme = TerminalThemes.Get("Default Dark");
        var g = TerminalControl.ToGhosttyTheme(theme, "Consolas", 15);
        g.Palette.Should().Equal(theme.Palette);
        g.FontFamily.Should().Be("Consolas");
        g.FontSize.Should().Be(15);
    }
}
