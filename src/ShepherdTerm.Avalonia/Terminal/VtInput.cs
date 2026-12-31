using Avalonia.Input;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>
/// Key → terminal input bytes, the Avalonia port of the WPF TerminalControl mapping (same
/// sequences: xterm "CSI 1;m X" / "CSI n;m ~" for modified keys, SS3 for F1–F4 and application
/// cursor mode, Ctrl+letter as C0 controls, Alt+key as ESC prefix).
/// </summary>
public static class VtInput
{
    public static bool TryGetCtrlLetterSequence(Key key, out string sequence)
    {
        sequence = "";
        char? code = key switch
        {
            >= Key.A and <= Key.Z => (char)(key - Key.A + 1),
            Key.Space => '\0',             // Ctrl+Space => NUL (PSReadLine MenuComplete)
            Key.OemOpenBrackets => '\x1b', // Ctrl+[
            Key.OemPipe => '\x1c',         // Ctrl+\ (US layout)
            Key.OemCloseBrackets => '\x1d',// Ctrl+]
            _ => null,
        };
        if (code == null)
            return false;
        sequence = code.Value.ToString();
        return true;
    }

    /// <summary>
    /// The xterm control characters of Ctrl with digits and punctuation, for macOS where no Ctrl
    /// chord is an app shortcut (Cmd is): Ctrl+2/Ctrl+@ = NUL, Ctrl+3..7 = ESC, FS, GS, RS, US,
    /// Ctrl+8 = DEL, Ctrl+/ and Ctrl+_ (Ctrl+Shift+-) = US, Ctrl+^ (Ctrl+Shift+6) = RS.
    /// </summary>
    public static bool TryGetCtrlSymbolSequence(Key key, bool shift, out string sequence)
    {
        sequence = "";
        char? code = key switch
        {
            Key.D2 => '\0',
            Key.D3 => '\x1b',
            Key.D4 => '\x1c',
            Key.D5 => '\x1d',
            Key.D6 => '\x1e',
            Key.D7 => '\x1f',
            Key.D8 => '\x7f',
            Key.OemQuestion => '\x1f',
            Key.OemMinus when shift => '\x1f',
            _ => null,
        };
        if (code == null)
            return false;
        sequence = code.Value.ToString();
        return true;
    }

    /// <summary>
    /// macOS Option-as-Meta: Option+key (and Option+Shift+key) → ESC + the key's character without
    /// Option. <paramref name="alternateKeyText"/> is Avalonia's <c>KeyEventArgs.AlternateKeyText</c>
    /// (<c>NSEvent.charactersIgnoringModifiers</c>: Option ignored, Shift and the layout applied, so
    /// a German Option+Q gives "q", not "«"). Without it the character comes from the key (letters,
    /// digits, space) or the physical key on a US layout. False for keys without text (arrows,
    /// Enter, Backspace…: <see cref="KeyToVtSequence"/> encodes those) and for chords with Ctrl or Cmd.
    /// </summary>
    public static bool TryGetOptionMetaSequence(Key key, KeyModifiers modifiers, string? alternateKeyText, PhysicalKey physicalKey, out string sequence)
    {
        sequence = "";
        if (!modifiers.HasFlag(KeyModifiers.Alt) || modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta))
            return false;
        // Arrows, Enter, Backspace, F-keys…: encoded by KeyToVtSequence (macOS reports private-use
        // characters such as U+F700 as their "text").
        if (KeyToVtSequence(key, KeyModifiers.None, false) != null)
            return false;
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        var text = alternateKeyText is { Length: > 0 } alt && !alt.Any(c => char.IsControl(c) || c is >= '\uF700' and <= '\uF8FF')
            ? alt
            : BaseCharacter(key, physicalKey, shift);
        if (text == null)
            return false;
        sequence = "\x1b" + text;
        return true;
    }

    /// <summary>The character of a key without Option (US layout for punctuation), or null for keys without text.</summary>
    internal static string? BaseCharacter(Key key, PhysicalKey physicalKey, bool shift)
    {
        if (key is >= Key.A and <= Key.Z)
            return ((char)((shift ? 'A' : 'a') + (key - Key.A))).ToString();
        if (key == Key.Space || physicalKey == PhysicalKey.Space)
            return " ";
        if (key is >= Key.D0 and <= Key.D9 && !shift)
            return ((char)('0' + (key - Key.D0))).ToString();
        if (physicalKey is >= PhysicalKey.A and <= PhysicalKey.Z)
            return ((char)((shift ? 'A' : 'a') + (physicalKey - PhysicalKey.A))).ToString();
        var (plain, shifted) = physicalKey switch
        {
            PhysicalKey.Digit1 => ('1', '!'),
            PhysicalKey.Digit2 => ('2', '@'),
            PhysicalKey.Digit3 => ('3', '#'),
            PhysicalKey.Digit4 => ('4', '$'),
            PhysicalKey.Digit5 => ('5', '%'),
            PhysicalKey.Digit6 => ('6', '^'),
            PhysicalKey.Digit7 => ('7', '&'),
            PhysicalKey.Digit8 => ('8', '*'),
            PhysicalKey.Digit9 => ('9', '('),
            PhysicalKey.Digit0 => ('0', ')'),
            PhysicalKey.Minus => ('-', '_'),
            PhysicalKey.Equal => ('=', '+'),
            PhysicalKey.BracketLeft => ('[', '{'),
            PhysicalKey.BracketRight => (']', '}'),
            PhysicalKey.Backslash => ('\\', '|'),
            PhysicalKey.Semicolon => (';', ':'),
            PhysicalKey.Quote => ('\'', '"'),
            PhysicalKey.Backquote => ('`', '~'),
            PhysicalKey.Comma => (',', '<'),
            PhysicalKey.Period => ('.', '>'),
            PhysicalKey.Slash => ('/', '?'),
            _ => ('\0', '\0'),
        };
        return plain == '\0' ? null : (shift ? shifted : plain).ToString();
    }

    /// <summary>Alt+letter/digit as ESC-prefixed meta sequences (xterm "metaSendsEscape").</summary>
    public static bool TryGetAltSequence(Key key, bool shift, out string sequence)
    {
        sequence = "";
        if (key is >= Key.A and <= Key.Z)
        {
            sequence = "\x1b" + (char)((shift ? 'A' : 'a') + (key - Key.A));
            return true;
        }
        if (key is >= Key.D0 and <= Key.D9 && !shift)
        {
            sequence = "\x1b" + (char)('0' + (key - Key.D0));
            return true;
        }
        return false;
    }

    public static string? KeyToVtSequence(Key key, KeyModifiers modifiers, bool appCursor)
    {
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        bool alt = modifiers.HasFlag(KeyModifiers.Alt);
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control);
        int mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        bool hasMod = mod > 1;

        char? cursorFinal = key switch
        {
            Key.Up => 'A',
            Key.Down => 'B',
            Key.Right => 'C',
            Key.Left => 'D',
            Key.Home => 'H',
            Key.End => 'F',
            _ => null,
        };
        if (cursorFinal is { } cf)
        {
            if (hasMod) return $"\x1b[1;{mod}{cf}";
            return appCursor ? $"\x1bO{cf}" : $"\x1b[{cf}";
        }

        char? ss3Final = key switch
        {
            Key.F1 => 'P',
            Key.F2 => 'Q',
            Key.F3 => 'R',
            Key.F4 => 'S',
            _ => null,
        };
        if (ss3Final is { } sf)
            return hasMod ? $"\x1b[1;{mod}{sf}" : $"\x1bO{sf}";

        int? tildeCode = key switch
        {
            Key.Insert => 2,
            Key.Delete => 3,
            Key.PageUp => 5,
            Key.PageDown => 6,
            Key.F5 => 15,
            Key.F6 => 17,
            Key.F7 => 18,
            Key.F8 => 19,
            Key.F9 => 20,
            Key.F10 => 21,
            Key.F11 => 23,
            Key.F12 => 24,
            _ => null,
        };
        if (tildeCode is { } tc)
            return hasMod ? $"\x1b[{tc};{mod}~" : $"\x1b[{tc}~";

        return key switch
        {
            Key.Enter => alt ? "\x1b\r" : "\r",
            Key.Escape => "\x1b",
            Key.Back => alt ? "\x1b\x7f" : "\x7f",
            Key.Tab => shift ? "\x1b[Z" : "\t",
            _ => null,
        };
    }
}
