using ShepherdTerm.Controls;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Wheel deltas scroll proportionally (touchpads send many small deltas per gesture).</summary>
public class WheelScrollTests
{
    [Fact]
    public void OneNotch_ScrollsLinesPerNotch_UpIsNegative()
    {
        int rem = 0;
        TerminalControl.WheelLines(120, 3, ref rem).Should().Be(-3);
        TerminalControl.WheelLines(-120, 3, ref rem).Should().Be(3);
    }

    [Fact]
    public void SmallTouchpadDeltas_Accumulate_InsteadOfThreeLinesEach()
    {
        int rem = 0, total = 0;
        for (int i = 0; i < 12; i++)
            total += TerminalControl.WheelLines(10, 3, ref rem); // 12 x 10 = one notch in tiny steps
        total.Should().Be(-3, "a full notch's worth of tiny deltas scrolls 3 lines, not 36");
    }

    [Fact]
    public void DirectionChange_DropsLeftover()
    {
        int rem = 0;
        TerminalControl.WheelLines(30, 3, ref rem).Should().Be(0);   // 0.75 line pending upward
        TerminalControl.WheelLines(-30, 3, ref rem).Should().Be(0);  // reverse: leftover discarded, 0.75 down pending
        TerminalControl.WheelLines(-30, 3, ref rem).Should().Be(1);  // 1.5 down -> 1 line
    }

    [Fact]
    public void PagePerNotchSetting_UsesTenLines()
    {
        int rem = 0;
        TerminalControl.WheelLines(-120, -1, ref rem).Should().Be(10);
    }

    [Theory]
    [InlineData(0, 3, 3)]
    [InlineData(-1, 3, 3)]
    [InlineData(1, 3, 1)]
    [InlineData(5, 3, 5)]
    public void LinesPerNotch_AppSettingWins_ZeroMeansWindows(int app, int windows, int expected) =>
        TerminalControl.LinesPerNotch(app, windows).Should().Be(expected);

    [Fact]
    public void WheelLines_OneLinePerNotch_ScrollsOneLinePerNotch()
    {
        int rem = 0;
        TerminalControl.WheelLines(120, TerminalControl.LinesPerNotch(1, 3), ref rem).Should().Be(-1);
    }
}
