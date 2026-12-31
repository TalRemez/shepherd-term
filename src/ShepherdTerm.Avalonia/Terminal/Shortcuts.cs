using Avalonia.Input;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>
/// Platform shortcut conventions. App shortcuts use Ctrl on Windows/Linux (as the WPF app) and Cmd
/// on macOS, so on a Mac every Ctrl+key still reaches the shell (Ctrl+C, Ctrl+D, Ctrl+R…).
/// Terminal copy/paste: Ctrl+C (with a selection) / Ctrl+V on Windows/Linux, Cmd+C / Cmd+V on macOS.
/// </summary>
public static class Shortcuts
{
    public static bool IsMac => OperatingSystem.IsMacOS();

    /// <summary>The app-shortcut modifier: Cmd on macOS, Ctrl elsewhere.</summary>
    public static KeyModifiers Primary => IsMac ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>True when <paramref name="modifiers"/> hold the app-shortcut modifier.</summary>
    public static bool HasPrimary(KeyModifiers modifiers) => (modifiers & Primary) != 0;

    /// <summary>Strips the primary modifier and maps it to the "Ctrl" slot the WPF-era shortcut tables use.</summary>
    public static (bool Primary, bool Shift, bool Alt) Split(KeyModifiers m) =>
        (HasPrimary(m), (m & KeyModifiers.Shift) != 0, (m & KeyModifiers.Alt) != 0);

    /// <summary>
    /// True when a focused terminal keeps this key instead of the window's shortcut table: on
    /// Windows/Linux, Ctrl+letter without Shift/Alt is a shell control character (Ctrl+D end of input,
    /// Ctrl+W delete word, Ctrl+B/F/N/T readline…), so it goes to the shell, as in the WPF app; the
    /// window's Ctrl+letter shortcuts work when focus is elsewhere. Ctrl+Shift/Ctrl+Alt chords, Ctrl+Tab
    /// and Ctrl+digit/punctuation stay app shortcuts. On macOS app shortcuts use Cmd, never Ctrl.
    /// </summary>
    public static bool TerminalKeepsKey(Key key, KeyModifiers modifiers, bool isMac) =>
        !isMac
        && (modifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Meta)) == KeyModifiers.Control
        && key is >= Key.A and <= Key.Z;

    /// <summary>A menu/tooltip gesture with the platform's primary modifier.</summary>
    public static KeyGesture Gesture(string key, bool shift = false, bool alt = false, bool terminalCopy = false)
    {
        var modifiers = Primary;
        if (shift) modifiers |= KeyModifiers.Shift;
        if (alt) modifiers |= KeyModifiers.Alt;
        return new KeyGesture(Enum.Parse<Key>(key), modifiers);
    }

    /// <summary>"Ctrl+Shift+D" / "⌘⇧D" for labels and tooltips.</summary>
    public static string Label(string key, bool shift = false, bool alt = false) => IsMac
        ? $"{(alt ? "⌥" : "")}{(shift ? "⇧" : "")}⌘{key}"
        : $"Ctrl+{(alt ? "Alt+" : "")}{(shift ? "Shift+" : "")}{key}";
}
