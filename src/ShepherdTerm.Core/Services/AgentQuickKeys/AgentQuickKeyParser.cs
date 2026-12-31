using System.Text;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services;

/// <summary>A parsed quick-key sequence: one byte chunk per key press, written separately.</summary>
/// <param name="Chunks">Bytes per key press, in order.</param>
/// <param name="Keys">Canonical key names per chunk ("Ctrl+X", "Esc", "text") for tooltips.</param>
public sealed record AgentQuickKeySequence(IReadOnlyList<byte[]> Chunks, IReadOnlyList<string> Keys)
{
    /// <summary>"Sends Ctrl+X, then Ctrl+S".</summary>
    public string Describe() => "Sends " + string.Join(", then ", Keys);
}

/// <summary>A configured quick key, ready for the bar.</summary>
public sealed record AgentQuickKeyButton(string Label, string ToolTip, AgentQuickKeySequence Sequence);

/// <summary>
/// Turns the quick-key notation from settings into key bytes. Whitespace separates key presses
/// (<c>Ctrl+X Ctrl+S</c> = two presses); each press is a named key from a fixed whitelist
/// (<c>Esc</c>, <c>Enter</c>, <c>Tab</c>, <c>Shift+Tab</c>, arrows, <c>F1</c>–<c>F12</c>, …),
/// <c>Ctrl+&lt;letter&gt;</c>, <c>Alt+&lt;letter, digit or Enter&gt;</c>, a single printable ASCII
/// character, or <c>text:word</c> / <c>text:"some words"</c> (typed text, control characters removed).
/// <para>
/// Config can never produce arbitrary escape sequences: the only ESC-prefixed bytes come from the
/// named keys below. Unknown tokens make the whole sequence invalid (nothing is sent).
/// </para>
/// </summary>
public static class AgentQuickKeyParser
{
    public const int MaxPresses = 16;
    public const int MaxTextLength = 200;
    public const string TextPrefix = "text:";

    /// <summary>Named keys → the bytes a terminal sends (normal cursor mode, like xterm / Windows Terminal).</summary>
    private static readonly Dictionary<string, (string Name, string Bytes)> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["esc"] = ("Esc", "\u001b"),
        ["escape"] = ("Esc", "\u001b"),
        ["enter"] = ("Enter", "\r"),
        ["return"] = ("Enter", "\r"),
        ["tab"] = ("Tab", "\t"),
        ["shift+tab"] = ("Shift+Tab", "\u001b[Z"),
        ["backspace"] = ("Backspace", "\u007f"),
        ["space"] = ("Space", " "),
        ["up"] = ("Up", "\u001b[A"),
        ["down"] = ("Down", "\u001b[B"),
        ["right"] = ("Right", "\u001b[C"),
        ["left"] = ("Left", "\u001b[D"),
        ["home"] = ("Home", "\u001b[H"),
        ["end"] = ("End", "\u001b[F"),
        ["pageup"] = ("PageUp", "\u001b[5~"),
        ["pagedown"] = ("PageDown", "\u001b[6~"),
        ["insert"] = ("Insert", "\u001b[2~"),
        ["delete"] = ("Delete", "\u001b[3~"),
        ["del"] = ("Delete", "\u001b[3~"),
        ["f1"] = ("F1", "\u001bOP"),
        ["f2"] = ("F2", "\u001bOQ"),
        ["f3"] = ("F3", "\u001bOR"),
        ["f4"] = ("F4", "\u001bOS"),
        ["f5"] = ("F5", "\u001b[15~"),
        ["f6"] = ("F6", "\u001b[17~"),
        ["f7"] = ("F7", "\u001b[18~"),
        ["f8"] = ("F8", "\u001b[19~"),
        ["f9"] = ("F9", "\u001b[20~"),
        ["f10"] = ("F10", "\u001b[21~"),
        ["f11"] = ("F11", "\u001b[23~"),
        ["f12"] = ("F12", "\u001b[24~"),
        ["alt+enter"] = ("Alt+Enter", "\u001b\r"),
    };

    /// <summary>Parses a notation; false (and nothing to send) when any token isn't whitelisted.</summary>
    public static bool TryParse(string? notation, out AgentQuickKeySequence sequence, out string error)
    {
        sequence = new AgentQuickKeySequence([], []);
        error = "";
        if (!TrySplit(notation ?? "", out var tokens, out error))
            return false;
        if (tokens.Count == 0)
        {
            error = "no keys";
            return false;
        }
        if (tokens.Count > MaxPresses)
        {
            error = $"too many key presses (at most {MaxPresses})";
            return false;
        }

        var chunks = new List<byte[]>(tokens.Count);
        var names = new List<string>(tokens.Count);
        foreach (var token in tokens)
        {
            if (!TryParseToken(token, out var bytes, out var name, out error))
                return false;
            chunks.Add(Encoding.UTF8.GetBytes(bytes));
            names.Add(name);
        }
        sequence = new AgentQuickKeySequence(chunks, names);
        return true;
    }

    /// <summary>Splits on whitespace; <c>text:"…"</c> keeps its quoted spaces.</summary>
    private static bool TrySplit(string notation, out List<string> tokens, out string error)
    {
        tokens = [];
        error = "";
        int i = 0;
        while (i < notation.Length)
        {
            if (char.IsWhiteSpace(notation[i]))
            {
                i++;
                continue;
            }
            int start = i;
            if (string.Compare(notation, i, TextPrefix, 0, TextPrefix.Length, StringComparison.OrdinalIgnoreCase) == 0
                && i + TextPrefix.Length < notation.Length && notation[i + TextPrefix.Length] == '"')
            {
                int close = notation.IndexOf('"', i + TextPrefix.Length + 1);
                if (close < 0)
                {
                    error = "missing closing quote after text:\"";
                    return false;
                }
                i = close + 1;
                if (i < notation.Length && !char.IsWhiteSpace(notation[i]))
                {
                    error = "expected a space after text:\"…\"";
                    return false;
                }
            }
            else
            {
                while (i < notation.Length && !char.IsWhiteSpace(notation[i]))
                    i++;
            }
            tokens.Add(notation[start..i]);
        }
        return true;
    }

    private static bool TryParseToken(string token, out string bytes, out string name, out string error)
    {
        bytes = "";
        name = "";
        error = "";

        if (token.StartsWith(TextPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var raw = token[TextPrefix.Length..];
            if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
                raw = raw[1..^1];
            // Typed text never carries control characters (no smuggled ESC / Ctrl chords) or newlines.
            var text = TeamsAnswerKeys.SanitizeTypedText(raw);
            if (text.Length == 0)
            {
                error = "text: needs some text";
                return false;
            }
            if (text.Length > MaxTextLength)
            {
                error = $"text: is too long (at most {MaxTextLength} characters)";
                return false;
            }
            bytes = text;
            name = "\"" + text + "\"";
            return true;
        }

        if (NamedKeys.TryGetValue(token, out var named))
        {
            (name, bytes) = named;
            return true;
        }

        // Single printable ASCII character: y, n, 1, /, ?
        if (token.Length == 1 && token[0] is > ' ' and < '\u007f')
        {
            bytes = token;
            name = token;
            return true;
        }

        var plus = token.IndexOf('+');
        if (plus > 0 && plus == token.LastIndexOf('+') && plus < token.Length - 1)
        {
            var modifier = token[..plus];
            var key = token[(plus + 1)..];
            if (key.Length == 1 && char.IsAsciiLetter(key[0]) && modifier.Equals("ctrl", StringComparison.OrdinalIgnoreCase))
            {
                var upper = char.ToUpperInvariant(key[0]);
                bytes = ((char)(upper & 0x1F)).ToString();
                name = "Ctrl+" + upper;
                return true;
            }
            if (key.Length == 1 && (char.IsAsciiLetter(key[0]) || char.IsAsciiDigit(key[0])) && modifier.Equals("alt", StringComparison.OrdinalIgnoreCase))
            {
                var lower = char.ToLowerInvariant(key[0]);
                bytes = "\u001b" + lower;
                name = "Alt+" + char.ToUpperInvariant(key[0]);
                return true;
            }
            if (key.Length == 1 && char.IsAsciiLetter(key[0]) && modifier.Equals("shift", StringComparison.OrdinalIgnoreCase))
            {
                var upper = char.ToUpperInvariant(key[0]);
                bytes = upper.ToString();
                name = "Shift+" + upper;
                return true;
            }
        }

        error = $"unknown key \"{token}\"";
        return false;
    }

    /// <summary>
    /// The valid buttons for an agent's configured keys (invalid or empty entries are skipped).
    /// Tooltips say what the key does (when described) and which keys it sends.
    /// </summary>
    public static IReadOnlyList<AgentQuickKeyButton> BuildButtons(IEnumerable<AgentQuickKey>? keys)
    {
        var buttons = new List<AgentQuickKeyButton>();
        foreach (var key in keys ?? [])
        {
            if (key == null || !TryParse(key.Keys, out var sequence, out _))
                continue;
            var label = string.IsNullOrWhiteSpace(key.Label) ? key.Keys.Trim() : key.Label.Trim();
            var described = sequence.Describe();
            var tip = string.IsNullOrWhiteSpace(key.Description) ? described : $"{key.Description.Trim()}\n{described}";
            buttons.Add(new AgentQuickKeyButton(label, tip, sequence));
        }
        return buttons;
    }

    // ── Settings text format: one "Label | Keys | Description" per line ──

    /// <summary>One line per key: <c>Label | Keys</c> or <c>Label | Keys | Description</c>.</summary>
    public static string FormatList(IEnumerable<AgentQuickKey>? keys) =>
        string.Join(Environment.NewLine, (keys ?? []).Where(k => k != null).Select(k =>
            string.IsNullOrWhiteSpace(k.Description)
                ? $"{k.Label} | {k.Keys}"
                : $"{k.Label} | {k.Keys} | {k.Description}"));

    /// <summary>
    /// Parses the Settings text (blank lines and lines starting with <c>#</c> are skipped). A line
    /// without <c>|</c> uses the keys as the label. Every key sequence is validated; the first
    /// problem is reported as "line N: …".
    /// </summary>
    public static bool TryParseList(string? text, out List<AgentQuickKey> keys, out string error)
    {
        keys = [];
        error = "";
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            var line = lines[n].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts = line.Split('|', 3);
            string label, notation, description;
            if (parts.Length == 1)
            {
                notation = parts[0].Trim();
                label = notation;
                description = "";
            }
            else
            {
                label = parts[0].Trim();
                notation = parts[1].Trim();
                description = parts.Length > 2 ? parts[2].Trim() : "";
            }
            if (!TryParse(notation, out _, out var keyError))
            {
                error = $"line {n + 1}: {keyError}";
                return false;
            }
            keys.Add(new AgentQuickKey(label.Length == 0 ? notation : label, notation, description));
        }
        return true;
    }
}
