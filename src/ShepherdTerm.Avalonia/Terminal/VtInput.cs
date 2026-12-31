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
