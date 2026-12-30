using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Highlight rules recolor default-foreground text at draw time only.</summary>
public class HighlightRenderTests
{
    private const string HideCursor = "\u001b[?25l";

    private static readonly Color Blue = Color.FromRgb(0x60, 0xA5, 0xFA);
    private static readonly Color Orange = Color.FromRgb(0xFB, 0x92, 0x3C);
    private static readonly Color AppRed = Color.FromRgb(230, 30, 30);

    private static HighlightRuleSet Defaults => HighlightRules.Build(true, null, null);

    [Fact]
    public void ToolName_IsDrawnInRuleColor() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(highlight: Defaults);
        h.Feed(HideCursor + "⏺ \u001b[1mBash\u001b[0m(ls -la)");
        var px = h.Snapshot();
        var name = h.CellRect(0, 2, 4);

        px.CountNear(name, Blue, 40).Should().BeGreaterThan(10, "Bash( is a tool header");
        px.CountNear(name, TerminalHarness.Fg, 40).Should().Be(0, "no glyph pixels in the default foreground");
    });

    [Fact]
    public void AppColoredWord_KeepsAppColor() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(highlight: Defaults);
        h.Feed(HideCursor + "\u001b[38;2;230;30;30merror\u001b[0m error");
        var px = h.Snapshot();
        var appColored = h.CellRect(0, 0, 5);
        var plain = h.CellRect(0, 6, 5);

        px.CountNear(appColored, AppRed, 40).Should().BeGreaterThan(10);
        px.CountNear(appColored, Orange, 40).Should().Be(0, "colors chosen by the app are never overridden");
        px.CountNear(plain, Orange, 40).Should().BeGreaterThan(10, "the default-colored 'error' is highlighted");
    });

    [Fact]
    public void MasterSwitchOff_DrawsDefaultColor() => Sta.Run(() =>
    {
        var off = HighlightRuleSet.FromSettings(new ShepherdSettings { HighlightRulesEnabled = false });
        using var h = new TerminalHarness(highlight: off);
        h.Feed(HideCursor + "⏺ \u001b[1mBash\u001b[0m(ls -la)");
        var px = h.Snapshot();
        var name = h.CellRect(0, 2, 4);

        px.CountNear(name, TerminalHarness.Fg, 40).Should().BeGreaterThan(10);
        px.CountNear(name, Blue, 40).Should().Be(0);
    });

    [Fact]
    public void Render_DoesNotModifyTheBuffer() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(highlight: Defaults);
        h.Feed(HideCursor + "error here");
        h.Snapshot();
        h.Snapshot();

        var cell = h.Session.Buffer.CellAt(0, 0);
        cell.Attribute.Foreground.IsDefault.Should().BeTrue();
        cell.Attribute.Flags.Should().Be(CellFlags.None, "the bold of the rule is applied to the frame copy only");
        h.Control.HighlightCache.Hits.Should().BeGreaterThan(0, "the second frame reuses the evaluated row");
    });

    [Fact]
    public void SelectedCells_AreNotHighlighted() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(highlight: Defaults);
        h.Feed(HideCursor + "error here");
        h.Control.Selection.StartSelection(0, 0);
        h.Control.Selection.ExtendSelection(0, 4);
        var px = h.Snapshot();

        px.CountNear(h.CellRect(0, 0, 5, inset: 1), Orange, 40).Should().Be(0);
    });

    [Fact]
    public void LightTheme_RuleColorIsDarkenedForContrast() => Sta.Run(() =>
    {
        var theme = new ShepherdTerm.Core.Models.GhosttyTheme
        {
            Background = new TerminalColor(250, 250, 250),
            Foreground = new TerminalColor(20, 20, 20),
        };
        using var h = new TerminalHarness(theme: theme, highlight: Defaults);
        h.Feed(HideCursor + "  ⎿  Running tests");
        var px = h.Snapshot();
        var text = h.CellRect(0, 5, 7);

        // Grey #9CA3AF on near-white is unreadable; it must be drawn darker.
        px.CountNear(text, Color.FromRgb(0x9C, 0xA3, 0xAF), 12).Should().Be(0);
        px.CountDifferent(text, Color.FromRgb(250, 250, 250)).Should().BeGreaterThan(10);
    });
}
