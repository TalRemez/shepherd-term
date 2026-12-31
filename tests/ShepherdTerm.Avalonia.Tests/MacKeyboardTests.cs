using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>macOS key mapping: Option-as-Meta, Ctrl chords to the shell (VtInput, pure).</summary>
public class MacKeyMappingTests
{
    [Theory]
    [InlineData(Key.B, KeyModifiers.Alt, "b", PhysicalKey.B, "\u001bb")]
    [InlineData(Key.B, KeyModifiers.Alt | KeyModifiers.Shift, "B", PhysicalKey.B, "\u001bB")]
    [InlineData(Key.D1, KeyModifiers.Alt | KeyModifiers.Shift, "!", PhysicalKey.Digit1, "\u001b!")]
    [InlineData(Key.Q, KeyModifiers.Alt, "q", PhysicalKey.Q, "\u001bq")]           // German Option+Q types «; Meta sends q
    [InlineData(Key.OemPeriod, KeyModifiers.Alt, ".", PhysicalKey.Period, "\u001b.")]
    [InlineData(Key.Space, KeyModifiers.Alt, " ", PhysicalKey.Space, "\u001b ")]
    public void OptionAsMeta_SendsEscAndTheKeysOwnCharacter(Key key, KeyModifiers modifiers, string alternate, PhysicalKey physical, string expected)
    {
        VtInput.TryGetOptionMetaSequence(key, modifiers, alternate, physical, out var sequence).Should().BeTrue();
        sequence.Should().Be(expected);
    }

    [Theory]
    [InlineData(Key.F, KeyModifiers.Alt, PhysicalKey.F, "\u001bf")]
    [InlineData(Key.M, KeyModifiers.Alt | KeyModifiers.Shift, PhysicalKey.M, "\u001bM")]
    [InlineData(Key.D7, KeyModifiers.Alt, PhysicalKey.Digit7, "\u001b7")]
    [InlineData(Key.None, KeyModifiers.Alt | KeyModifiers.Shift, PhysicalKey.Digit2, "\u001b@")]
    [InlineData(Key.None, KeyModifiers.Alt, PhysicalKey.Slash, "\u001b/")]
    public void OptionAsMeta_WithoutAlternateText_UsesTheKey(Key key, KeyModifiers modifiers, PhysicalKey physical, string expected)
    {
        VtInput.TryGetOptionMetaSequence(key, modifiers, null, physical, out var sequence).Should().BeTrue();
        sequence.Should().Be(expected);
    }

    [Theory]
    [InlineData(Key.Left, KeyModifiers.Alt, "\uF702")]            // macOS reports arrows as private-use text
    [InlineData(Key.Enter, KeyModifiers.Alt, "\r")]
    [InlineData(Key.Back, KeyModifiers.Alt, "\u007f")]
    [InlineData(Key.B, KeyModifiers.Alt | KeyModifiers.Control, "b")]
    [InlineData(Key.B, KeyModifiers.Alt | KeyModifiers.Meta, "b")]
    [InlineData(Key.B, KeyModifiers.None, "b")]
    public void OptionAsMeta_LeavesSpecialKeysAndOtherChords(Key key, KeyModifiers modifiers, string alternate) =>
        VtInput.TryGetOptionMetaSequence(key, modifiers, alternate, PhysicalKey.None, out _).Should().BeFalse();

    [Theory]
    [InlineData(Key.D2, false, "\0")]
    [InlineData(Key.D3, false, "\u001b")]
    [InlineData(Key.D6, false, "\u001e")]
    [InlineData(Key.D8, false, "\u007f")]
    [InlineData(Key.OemQuestion, false, "\u001f")]
    [InlineData(Key.OemMinus, true, "\u001f")]
    public void CtrlSymbols_AreXtermControlCharacters(Key key, bool shift, string expected)
    {
        VtInput.TryGetCtrlSymbolSequence(key, shift, out var sequence).Should().BeTrue();
        sequence.Should().Be(expected);
    }
}

/// <summary>macOS keys through a real <see cref="TerminalView"/> (KeyDown + TextInput events), headless.</summary>
public class MacKeyboardViewTests
{
    private static ViewHarness MacView(bool optionAsMeta = true)
    {
        var h = new ViewHarness(BlockOptions.Off);
        h.View.MacKeys = true;
        h.View.OptionAsMeta = optionAsMeta;
        return h;
    }

    private static bool KeyDown(TerminalView view, Key key, KeyModifiers modifiers = KeyModifiers.None, string? alternate = null, PhysicalKey physical = PhysicalKey.None)
    {
        var e = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            AlternateKeyText = alternate,
            PhysicalKey = physical,
        };
        view.RaiseEvent(e);
        return e.Handled;
    }

    private static void TextInput(TerminalView view, string text) =>
        view.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });

    [AvaloniaFact]
    public void OptionAsMeta_On_SendsEscKey_AndDropsTheComposedCharacter()
    {
        using var h = MacView();
        KeyDown(h.View, Key.F, KeyModifiers.Alt, "f", PhysicalKey.F).Should().BeTrue();
        TextInput(h.View, "ƒ");
        h.Writes.Should().Be("\u001bf");
    }

    [AvaloniaFact]
    public void OptionAsMeta_On_ShiftedAndSpecialKeys()
    {
        using var h = MacView();
        KeyDown(h.View, Key.D1, KeyModifiers.Alt | KeyModifiers.Shift, "!", PhysicalKey.Digit1);
        TextInput(h.View, "⁄");
        KeyDown(h.View, Key.Enter, KeyModifiers.Alt, "\r", PhysicalKey.Enter);
        KeyDown(h.View, Key.Back, KeyModifiers.Alt, "\u007f", PhysicalKey.Backspace);
        KeyDown(h.View, Key.Left, KeyModifiers.Alt, "\uF702", PhysicalKey.ArrowLeft);
        h.Writes.Should().Be("\u001b!" + "\u001b\r" + "\u001b\u007f" + "\u001b[1;3D");
    }

    [AvaloniaFact]
    public void OptionAsMeta_Off_LetsOptionComposeCharacters()
    {
        using var h = MacView(optionAsMeta: false);
        KeyDown(h.View, Key.F, KeyModifiers.Alt, "f", PhysicalKey.F).Should().BeFalse("the character comes as TextInput");
        TextInput(h.View, "ƒ");
        h.Writes.Should().Be("ƒ");
    }

    [AvaloniaFact]
    public void DeadKey_WithOptionAsMetaOff_ProducesTheComposedCharacterOnce()
    {
        using var h = MacView(optionAsMeta: false);
        var ime = h.View.InputMethodClient;
        KeyDown(h.View, Key.E, KeyModifiers.Alt, "e", PhysicalKey.E).Should().BeFalse();
        ime.SetPreeditText("´");
        h.View.PreeditText.Should().Be("´");
        h.Writes.Should().BeEmpty("nothing reaches the shell while the input method composes");

        KeyDown(h.View, Key.E, KeyModifiers.None, "e", PhysicalKey.E).Should().BeFalse("the input method owns the key while composing");
        ime.SetPreeditText(null);
        TextInput(h.View, "é");
        h.Writes.Should().Be("é");
        h.View.PreeditText.Should().BeNull();
    }

    [AvaloniaFact]
    public void DeadKey_WithOptionAsMetaOn_IsCancelled_SoTheNextKeyIsPlain()
    {
        using var h = MacView();
        var ime = h.View.InputMethodClient;
        KeyDown(h.View, Key.E, KeyModifiers.Alt, "e", PhysicalKey.E).Should().BeTrue();
        ime.SetPreeditText("´"); // the input method starts its dead key for the same key event
        h.View.PreeditText.Should().BeNull("the key was already sent as Meta");

        KeyDown(h.View, Key.E, KeyModifiers.None, "e", PhysicalKey.E).Should().BeFalse();
        TextInput(h.View, "e");
        h.Writes.Should().Be("\u001be" + "e");
    }

    [AvaloniaFact]
    public void Composition_KeepsEnterAndBackspaceForTheInputMethod_AndShowsThePreeditAtTheCursor()
    {
        using var h = MacView();
        h.Feed("ab");
        h.View.InputMethodClient.SetPreeditText("にほん");
        KeyDown(h.View, Key.Back).Should().BeFalse();
        KeyDown(h.View, Key.Enter).Should().BeFalse();
        h.Writes.Should().BeEmpty();

        var frame = h.Frame();
        Enumerable.Range(0, frame.ShapeCount).Select(i => frame.Shapes[i])
            .Should().Contain(s => s.Kind == ShapeKind.Text && s.Text == "にほん"
                && Math.Abs(s.X - (h.View.GridLeft + 2 * h.View.CellWidth + 1)) < 0.01);
        h.View.InputMethodClient.CursorRectangle.Should().Be(new Rect(h.View.GridLeft + 2 * h.View.CellWidth, 0, h.View.CellWidth, h.View.CellHeight),
            "the candidate window goes to the cursor cell");

        h.View.InputMethodClient.SetPreeditText(null);
        TextInput(h.View, "日本");
        h.Writes.Should().Be("日本");
    }

    [AvaloniaFact]
    public void ImeClient_IsTheTerminalsOwn()
    {
        using var h = MacView();
        var e = new global::Avalonia.Input.TextInput.TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        h.View.RaiseEvent(e);
        e.Client.Should().BeSameAs(h.View.InputMethodClient);
        e.Client!.SupportsPreedit.Should().BeTrue();
        e.Client.TextViewVisual.Should().BeSameAs(h.View);
    }

    [AvaloniaTheory]
    [InlineData(Key.R, KeyModifiers.Control, "\u0012")]
    [InlineData(Key.C, KeyModifiers.Control, "\u0003")]
    [InlineData(Key.Space, KeyModifiers.Control, "\0")]
    [InlineData(Key.OemOpenBrackets, KeyModifiers.Control, "\u001b")]
    [InlineData(Key.R, KeyModifiers.Control | KeyModifiers.Shift, "\u0012")]
    [InlineData(Key.OemMinus, KeyModifiers.Control | KeyModifiers.Shift, "\u001f")]
    [InlineData(Key.D2, KeyModifiers.Control | KeyModifiers.Shift, "\0")]
    [InlineData(Key.X, KeyModifiers.Control | KeyModifiers.Alt, "\u001b\u0018")]
    public void CtrlChords_AlwaysReachTheShell(Key key, KeyModifiers modifiers, string expected)
    {
        using var h = MacView();
        h.Feed("hello");
        h.View.HandleKey(key, modifiers).Should().BeTrue();
        h.Writes.Should().Be(expected);
    }

    [AvaloniaFact]
    public void CtrlC_WithASelection_IsStillTheInterrupt()
    {
        using var h = MacView();
        h.Feed("hello");
        h.View.HandleLeftButtonDown(h.CellCenter(0, 1), 2); // word selection
        h.View.HandleKey(Key.C, KeyModifiers.Control).Should().BeTrue();
        h.Writes.Should().Be("\u0003");
        h.Copied.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData(Key.K)]
    [InlineData(Key.T)]
    [InlineData(Key.D)]
    public void CmdChords_AreAppShortcuts_NotShellInput(Key key)
    {
        using var h = MacView();
        h.View.HandleKey(key, KeyModifiers.Meta).Should().BeFalse("they bubble to the window and its menu");
        h.Writes.Should().BeEmpty();
    }
}
