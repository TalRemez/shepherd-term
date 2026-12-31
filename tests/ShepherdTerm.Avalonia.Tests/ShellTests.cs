using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

public class VtInputTests
{
    [Theory]
    [InlineData(Key.Up, KeyModifiers.None, false, "\u001b[A")]
    [InlineData(Key.Up, KeyModifiers.None, true, "\u001bOA")]
    [InlineData(Key.Left, KeyModifiers.Control, false, "\u001b[1;5D")]
    [InlineData(Key.Delete, KeyModifiers.Shift, false, "\u001b[3;2~")]
    [InlineData(Key.F1, KeyModifiers.None, false, "\u001bOP")]
    [InlineData(Key.F5, KeyModifiers.None, false, "\u001b[15~")]
    [InlineData(Key.Tab, KeyModifiers.Shift, false, "\u001b[Z")]
    [InlineData(Key.Back, KeyModifiers.Alt, false, "\u001b\u007f")]
    [InlineData(Key.Enter, KeyModifiers.None, false, "\r")]
    public void SpecialKeys_MapToXtermSequences(Key key, KeyModifiers modifiers, bool appCursor, string expected) =>
        VtInput.KeyToVtSequence(key, modifiers, appCursor).Should().Be(expected);

    [Fact]
    public void CtrlLetters_AreC0Controls()
    {
        VtInput.TryGetCtrlLetterSequence(Key.C, out var c).Should().BeTrue();
        c.Should().Be("\u0003");
        VtInput.TryGetCtrlLetterSequence(Key.Space, out var nul).Should().BeTrue();
        nul.Should().Be("\0");
    }

    [Fact]
    public void AltLetters_AreEscPrefixed()
    {
        VtInput.TryGetAltSequence(Key.B, shift: false, out var b).Should().BeTrue();
        b.Should().Be("\u001bb");
        VtInput.TryGetAltSequence(Key.B, shift: true, out var shiftB).Should().BeTrue();
        shiftB.Should().Be("\u001bB");
    }
}

public class ActivityBadgeTests
{
    private static ActivityBadge Shown(PaneActivity state, ActivityVisualOptions? options = null)
    {
        ActivityVisualSettings.Set(options ?? new ActivityVisualOptions());
        var badge = new ActivityBadge { State = state };
        var window = new Window { Content = badge };
        window.Show();
        return badge;
    }

    [AvaloniaFact]
    public void NeedsYou_ShowsExclamation_Pulses_AndIsNamed()
    {
        var badge = Shown(PaneActivity.NeedsInput);
        badge.GlyphText.Should().Be("!", "color is never the only cue (red/green color-blind user)");
        badge.IsPulsing.Should().BeTrue();
        AutomationProperties.GetName(badge).Should().ContainEquivalentOf("needs you");
        ToolTip.GetTip(badge).Should().NotBeNull();
    }

    [AvaloniaFact]
    public void NeedsYou_Acknowledged_StaysButStopsPulsing()
    {
        var badge = Shown(PaneActivity.NeedsInput);
        badge.Acknowledged = true;
        badge.GlyphText.Should().Be("!");
        badge.IsPulsing.Should().BeFalse();
    }

    [AvaloniaFact]
    public void Working_ShowsSpinner_OrStaticArrowWithoutAnimations()
    {
        Shown(PaneActivity.Working).GlyphText.Should().Be(ActivityVisualSettings.WorkingSpinner);
        var still = Shown(PaneActivity.Working, new ActivityVisualOptions { Animations = false });
        still.GlyphText.Should().Be(ActivityVisualSettings.WorkingStatic);
        still.IsSpinning.Should().BeFalse();
    }

    [AvaloniaFact]
    public void None_IsHidden()
    {
        Shown(PaneActivity.None).IsVisible.Should().BeFalse();
    }
}

public class StatusTextTests
{
    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(1, 0, "● 1 needs you")]
    [InlineData(2, 1, "● 2 need you · 1 working")]
    [InlineData(0, 3, "● 3 working")]
    public void StatusBarActivityText_MatchesTheWpfApp(int needs, int working, string expected) =>
        MainViewModel.StatusBarActivityText(needs, working).Should().Be(expected);
}

public class ShortcutTests
{
    [Fact]
    public void PrimaryModifier_IsCmdOnMac_CtrlElsewhere() =>
        Shortcuts.Primary.Should().Be(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    [Fact]
    public void Labels_FollowThePlatform() =>
        Shortcuts.Label("D", shift: true).Should().Be(OperatingSystem.IsMacOS() ? "⇧⌘D" : "Ctrl+Shift+D");
}
