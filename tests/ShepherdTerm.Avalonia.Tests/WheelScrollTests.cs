using FluentAssertions;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Views;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Scroll speed: the app setting, the Windows "lines per notch" setting, and precise (trackpad) deltas.</summary>
public class WheelScrollTests
{
    [Theory]
    [InlineData(5, 7, 5)]   // the app's own choice wins
    [InlineData(0, 7, 7)]   // 0 = the Windows setting
    [InlineData(0, null, 3)] // macOS/Linux: no system value → 3
    [InlineData(-1, null, 3)]
    public void LinesPerNotch_AppSettingThenSystemThenDefault(int app, int? system, int expected) =>
        WheelScroll.LinesPerNotch(app, system).Should().Be(expected);

    [Fact]
    public void SystemSetting_IsReadOnWindowsOnly()
    {
        var lines = WheelScroll.SystemLinesPerNotch();
        if (OperatingSystem.IsWindows())
            lines.Should().NotBeNull().And.BeGreaterThan(0);
        else
            lines.Should().BeNull("only Windows has a lines-per-notch setting");
        WheelScroll.SystemSettingAvailable.Should().Be(OperatingSystem.IsWindows());
    }

    [Fact]
    public void OneNotch_ScrollsLinesPerNotch_UpIsNegative()
    {
        double remainder = 0;
        WheelScroll.Lines(1.0, 3, ref remainder).Should().Be(-3);
        WheelScroll.Lines(-1.0, 3, ref remainder).Should().Be(3);
    }

    [Fact]
    public void PreciseDeltas_ScrollProportionally()
    {
        // A trackpad sends many small fractions: 30 × 0.1 notch at 3 lines/notch = 9 lines, none lost.
        double remainder = 0;
        int total = 0;
        for (int i = 0; i < 30; i++)
            total += WheelScroll.Lines(0.1, 3, ref remainder);
        total.Should().Be(-9);

        remainder = 0;
        total = 0;
        for (int i = 0; i < 100; i++)
            total += WheelScroll.Lines(-0.01, 3, ref remainder);
        total.Should().Be(3, "deltas far below one line still add up");
    }

    [Fact]
    public void DirectionChange_DropsTheLeftover()
    {
        double remainder = 0;
        WheelScroll.Lines(0.3, 3, ref remainder).Should().Be(0); // 0.9 line up pending
        WheelScroll.Lines(-0.1, 3, ref remainder).Should().Be(0, "the pending upward 0.9 is dropped, not netted");
        remainder.Should().BeApproximately(0.3, 1e-9);
    }

    [Fact]
    public void SettingsLabel_NamesTheWindowsSetting_OrTheDefault()
    {
        SettingsWindow.ScrollSpeedDefaultLabel(4).Should().Be("Windows setting (4 lines)");
        SettingsWindow.ScrollSpeedDefaultLabel(null).Should().Be("Default (3 lines per notch)");
    }
}
