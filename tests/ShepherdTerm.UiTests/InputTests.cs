using System.Windows;
using System.Windows.Input;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Keyboard → shell input path. The contract that prevents doubled characters: each key is
/// written exactly once, either by KeyDown (non-text keys) or by TextInput (text), never both.
/// </summary>
public class InputTests
{
    /// <summary>Simulates WPF's keyboard pipeline: KeyDown first; TextInput only if KeyDown was not handled.</summary>
    private static void Type(TerminalHarness h, string text, ModifierKeys mods = ModifierKeys.None)
    {
        foreach (var ch in text)
        {
            var key = ch switch
            {
                >= 'a' and <= 'z' => Key.A + (ch - 'a'),
                >= 'A' and <= 'Z' => Key.A + (ch - 'A'),
                >= '0' and <= '9' => Key.D0 + (ch - '0'),
                ' ' => Key.Space,
                '-' => Key.OemMinus,
                '.' => Key.OemPeriod,
                _ => Key.None,
            };

            if (!h.Control.HandleKey(key, mods))
                h.Control.HandleTextInput(ch.ToString());
        }
    }

    [Fact]
    public void TypingCd_WritesEachCharacterExactlyOnce() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        Type(h, "cd");
        h.Writes.Should().Equal("c", "d");
        h.Control.CurrentInputLine.Should().Be("cd");
    });

    [Fact]
    public void TypingACommandWithSpacesAndDigits_IsNotDuplicated() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        Type(h, "cd .. 2");
        h.AllWrites.Should().Be("cd .. 2");
    });

    [Fact]
    public void Enter_SendsSingleCarriageReturn_AndSubmitsTrackedCommand() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var submitted = new List<string>();
        h.Control.CommandSubmitted += submitted.Add;

        Type(h, "ls");
        h.Control.HandleKey(Key.Enter, ModifierKeys.None).Should().BeTrue();
        h.Control.HandleTextInput("\r"); // WPF would not raise this after a handled KeyDown; must be harmless anyway

        h.AllWrites.Should().Be("ls\r");
        submitted.Should().Equal("ls");
        h.Control.CurrentInputLine.Should().BeEmpty();
    });

    [Fact]
    public void TextInputControlCharacters_AreNotForwarded() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.HandleTextInput("\r");
        h.Control.HandleTextInput("\n");
        h.Control.HandleTextInput("\t");
        h.Control.HandleTextInput("\b");
        h.Control.HandleTextInput("\x1b");
        h.Control.HandleTextInput("\x03");
        h.Writes.Should().BeEmpty();
    });

    [Fact]
    public void Backspace_SendsDelOnce_AndTrimsTrackedLine() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        Type(h, "cdd");
        h.Control.HandleKey(Key.Back, ModifierKeys.None).Should().BeTrue();
        h.AllWrites.Should().Be("cdd\x7f");
        h.Control.CurrentInputLine.Should().Be("cd");
    });

    [Fact]
    public void TrackInputText_HandlesBackspaceAndCarriageReturn() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var submitted = new List<string>();
        h.Control.CommandSubmitted += submitted.Add;

        h.Control.TrackInputText("gti\b\bit status\r");
        submitted.Should().Equal("git status");
        h.Control.CurrentInputLine.Should().BeEmpty();

        h.Control.TrackInputText("\b\b"); // backspace on an empty line is a no-op
        h.Control.CurrentInputLine.Should().BeEmpty();
    });

    [Fact]
    public void TrackInputText_CrLfSubmitsOnce() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var submitted = new List<string>();
        h.Control.CommandSubmitted += submitted.Add;

        h.Control.TrackInputText("echo 1\r\necho 2\r\n");
        submitted.Should().Equal("echo 1", "echo 2");
    });

    [Fact]
    public void RoutedTextInputEvent_WritesOnce_AndIsHandled() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var args = new TextCompositionEventArgs(InputManager.Current.PrimaryKeyboardDevice,
            new TextComposition(InputManager.Current, h.Control, "c"))
        {
            RoutedEvent = UIElement.TextInputEvent,
        };

        h.Control.RaiseEvent(args);

        h.Writes.Should().Equal("c");
        args.Handled.Should().BeTrue("unhandled TextInput would bubble to ancestors");
    });

    [Fact]
    public void CtrlC_WithoutSelection_SendsInterrupt_AndResetsLine() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        Type(h, "sleep");
        h.Control.HandleKey(Key.C, ModifierKeys.Control).Should().BeTrue();
        h.AllWrites.Should().Be("sleep\x03");
        h.Control.CurrentInputLine.Should().BeEmpty();
    });

    [Fact]
    public void CtrlLeft_SendsWordMotionSequence() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.HandleKey(Key.Left, ModifierKeys.Control).Should().BeTrue();
        h.AllWrites.Should().Be("\x1b[1;5D");
    });

    [Fact]
    public void AltB_SendsMetaB() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.HandleKey(Key.B, ModifierKeys.Alt).Should().BeTrue();
        h.AllWrites.Should().Be("\x1b" + "b");
    });

    [Theory]
    [InlineData(Key.D, ModifierKeys.Control | ModifierKeys.Shift)]
    [InlineData(Key.Right, ModifierKeys.Control | ModifierKeys.Alt)]
    [InlineData(Key.Tab, ModifierKeys.Control)]
    [InlineData(Key.F4, ModifierKeys.Alt)]
    public void AppShortcuts_AreNotConsumed(Key key, ModifierKeys mods) => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.HandleKey(key, mods).Should().BeFalse();
        h.Writes.Should().BeEmpty();
    });

    [Fact]
    public void InterceptedCommand_CancelsLineInsteadOfSendingEnter() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.CommandInterceptRequested += cmd => cmd == "agent hello";

        Type(h, "agent hello");
        h.Writes.Clear();
        h.Control.HandleKey(Key.Enter, ModifierKeys.None).Should().BeTrue();

        h.AllWrites.Should().Be("\x03");

        // The next Enter goes to the shell normally.
        h.Writes.Clear();
        h.Control.HandleKey(Key.Enter, ModifierKeys.None);
        h.AllWrites.Should().Be("\r");
    });

    [Fact]
    public void ApplicationCursorMode_IsHonoured() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed("\x1b[?1h");
        h.Control.HandleKey(Key.Up, ModifierKeys.None);
        h.AllWrites.Should().Be("\x1bOA");
    });
}
