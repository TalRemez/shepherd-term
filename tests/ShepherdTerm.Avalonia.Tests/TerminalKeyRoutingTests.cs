using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Terminal;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// Which keys a focused terminal keeps instead of the window's shortcut table (Windows/Linux:
/// Ctrl+letter is shell input, as in the WPF app; macOS app shortcuts are Cmd).
/// </summary>
public class TerminalKeyRoutingTests
{
    [Theory]
    [InlineData(Key.D)]   // end of input (was Split Right)
    [InlineData(Key.W)]   // delete word (was Close Pane)
    [InlineData(Key.B)]   // readline back-char (was Toggle Sidebar)
    [InlineData(Key.N)]
    [InlineData(Key.T)]
    [InlineData(Key.I)]
    [InlineData(Key.F)]
    public void CtrlLetter_GoesToTheShell_OnWindowsAndLinux(Key key) =>
        Shortcuts.TerminalKeepsKey(key, KeyModifiers.Control, isMac: false).Should().BeTrue();

    [Theory]
    [InlineData(Key.D, KeyModifiers.Control | KeyModifiers.Shift)]   // Split Down
    [InlineData(Key.Right, KeyModifiers.Control | KeyModifiers.Alt)] // focus next pane
    [InlineData(Key.Tab, KeyModifiers.Control)]                      // next tab
    [InlineData(Key.D1, KeyModifiers.Control)]                       // workspace 1
    [InlineData(Key.OemComma, KeyModifiers.Control)]                 // Settings
    [InlineData(Key.D, KeyModifiers.None)]
    public void AppChords_StayAppShortcuts(Key key, KeyModifiers modifiers) =>
        Shortcuts.TerminalKeepsKey(key, modifiers, isMac: false).Should().BeFalse();

    [Fact]
    public void OnMac_TheWindowNeverClaimsCtrl_SoNothingNeedsKeeping() =>
        Shortcuts.TerminalKeepsKey(Key.D, KeyModifiers.Control, isMac: true).Should().BeFalse(
            "macOS app shortcuts are Cmd chords; Ctrl chords already reach the shell");
}
