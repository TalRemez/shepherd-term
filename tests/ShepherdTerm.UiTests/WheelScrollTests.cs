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
}
