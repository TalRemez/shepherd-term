using System.Windows.Input;
using ShepherdTerm.Controls;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

public class KeyMappingTests
{
    [Theory]
    [InlineData(Key.Up, "\x1b[A")]
    [InlineData(Key.Down, "\x1b[B")]
    [InlineData(Key.Right, "\x1b[C")]
    [InlineData(Key.Left, "\x1b[D")]
    [InlineData(Key.Home, "\x1b[H")]
    [InlineData(Key.End, "\x1b[F")]
    public void CursorKeys_NormalMode(Key key, string expected) =>
        TerminalControl.KeyToVtSequence(key, ModifierKeys.None, appCursor: false).Should().Be(expected);

    [Theory]
    [InlineData(Key.Up, "\x1bOA")]
    [InlineData(Key.Left, "\x1bOD")]
    [InlineData(Key.Home, "\x1bOH")]
    public void CursorKeys_ApplicationMode(Key key, string expected) =>
        TerminalControl.KeyToVtSequence(key, ModifierKeys.None, appCursor: true).Should().Be(expected);

    [Theory]
    [InlineData(Key.Left, ModifierKeys.Control, "\x1b[1;5D")]
    [InlineData(Key.Right, ModifierKeys.Control, "\x1b[1;5C")]
    [InlineData(Key.Up, ModifierKeys.Shift, "\x1b[1;2A")]
    [InlineData(Key.Home, ModifierKeys.Shift, "\x1b[1;2H")]
    [InlineData(Key.Left, ModifierKeys.Alt, "\x1b[1;3D")]
    public void ModifiedCursorKeys_UseXtermParameters(Key key, ModifierKeys mods, string expected)
    {
        // Same result in application-cursor mode: modified keys always use the CSI form.
        TerminalControl.KeyToVtSequence(key, mods, appCursor: false).Should().Be(expected);
        TerminalControl.KeyToVtSequence(key, mods, appCursor: true).Should().Be(expected);
    }

    [Theory]
    [InlineData(Key.Insert, ModifierKeys.None, "\x1b[2~")]
    [InlineData(Key.Delete, ModifierKeys.None, "\x1b[3~")]
    [InlineData(Key.Delete, ModifierKeys.Control, "\x1b[3;5~")]
    [InlineData(Key.PageUp, ModifierKeys.None, "\x1b[5~")]
    [InlineData(Key.PageDown, ModifierKeys.Shift, "\x1b[6;2~")]
    [InlineData(Key.F1, ModifierKeys.None, "\x1bOP")]
    [InlineData(Key.F4, ModifierKeys.None, "\x1bOS")]
    [InlineData(Key.F1, ModifierKeys.Shift, "\x1b[1;2P")]
    [InlineData(Key.F5, ModifierKeys.None, "\x1b[15~")]
    [InlineData(Key.F10, ModifierKeys.None, "\x1b[21~")]
    [InlineData(Key.F12, ModifierKeys.Control, "\x1b[24;5~")]
    public void EditingAndFunctionKeys(Key key, ModifierKeys mods, string expected) =>
        TerminalControl.KeyToVtSequence(key, mods, appCursor: false).Should().Be(expected);

    [Theory]
    [InlineData(Key.Enter, ModifierKeys.None, "\r")]
    [InlineData(Key.Escape, ModifierKeys.None, "\x1b")]
    [InlineData(Key.Back, ModifierKeys.None, "\x7f")]
    [InlineData(Key.Back, ModifierKeys.Alt, "\x1b\x7f")]
    [InlineData(Key.Tab, ModifierKeys.None, "\t")]
    [InlineData(Key.Tab, ModifierKeys.Shift, "\x1b[Z")]
    public void SimpleKeys(Key key, ModifierKeys mods, string expected) =>
        TerminalControl.KeyToVtSequence(key, mods, appCursor: false).Should().Be(expected);

    [Theory]
    [InlineData(Key.C)]
    [InlineData(Key.D)]
    [InlineData(Key.Space)]
    [InlineData(Key.D1)]
    [InlineData(Key.OemPeriod)]
    public void PrintableKeys_HaveNoKeyDownSequence(Key key)
    {
        // Printable keys must only be sent from TextInput; a KeyDown sequence as well would
        // send every typed character twice.
        TerminalControl.KeyToVtSequence(key, ModifierKeys.None, appCursor: false).Should().BeNull();
        TerminalControl.KeyToVtSequence(key, ModifierKeys.Shift, appCursor: false).Should().BeNull();
    }

    [Theory]
    [InlineData(Key.A, "\x01")]
    [InlineData(Key.C, "\x03")]
    [InlineData(Key.R, "\x12")]
    [InlineData(Key.Z, "\x1a")]
    [InlineData(Key.Space, "\0")]
    [InlineData(Key.OemOpenBrackets, "\x1b")]
    [InlineData(Key.OemCloseBrackets, "\x1d")]
    public void CtrlKeys_MapToControlCodes(Key key, string expected)
    {
        TerminalControl.TryGetCtrlLetterSequence(key, out var seq).Should().BeTrue();
        seq.Should().Be(expected);
    }

    [Theory]
    [InlineData(Key.D1)]
    [InlineData(Key.F1)]
    [InlineData(Key.Enter)]
    public void CtrlNonLetter_IsNotAControlCode(Key key) =>
        TerminalControl.TryGetCtrlLetterSequence(key, out _).Should().BeFalse();

    [Theory]
    [InlineData(Key.B, false, "\x1b" + "b")]
    [InlineData(Key.F, true, "\x1b" + "F")]
    [InlineData(Key.D5, false, "\x1b" + "5")]
    public void AltKeys_AreEscPrefixed(Key key, bool shift, string expected)
    {
        TerminalControl.TryGetAltSequence(key, shift, out var seq).Should().BeTrue();
        seq.Should().Be(expected);
    }

    [Fact]
    public void AltShiftDigit_IsLeftToTextInput() =>
        TerminalControl.TryGetAltSequence(Key.D5, shift: true, out _).Should().BeFalse();
}
