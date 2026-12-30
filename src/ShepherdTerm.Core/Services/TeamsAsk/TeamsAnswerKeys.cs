using System.Text;
using System.Text.RegularExpressions;

namespace ShepherdTerm.Core.Services;

public enum TeamsAnswerActionKind
{
    /// <summary>
    /// Press one key (<c>!1</c>, <c>!y</c>, <c>!enter</c>, …). New cards no longer have key buttons;
    /// still accepted so cards already sitting in users' chats keep working.
    /// </summary>
    Key,
    /// <summary>
    /// Type text, then press Enter: the card's text input (Send), or an old <c>--options</c> button's
    /// label (<see cref="TeamsAnswerAction.OptionText"/>). Empty text presses Enter alone.
    /// </summary>
    Text,
    Invalid,
}

/// <summary>A parsed card action: a whitelisted key name, or "type the answer text".</summary>
/// <param name="OptionText">For <c>text:&lt;label&gt;</c> (an <c>--options</c> button): the text to type instead of the text input.</param>
public sealed record TeamsAnswerAction(TeamsAnswerActionKind Kind, string KeyName = "", string? OptionText = null)
{
    /// <summary>For logs and the in-app toast: "!1", "!enter", "text", "option" (never the text itself).</summary>
    public string Describe() => Kind switch
    {
        TeamsAnswerActionKind.Key => "!" + KeyName,
        TeamsAnswerActionKind.Text => OptionText != null ? "option" : "text",
        _ => "invalid",
    };
}

/// <summary>Card action tokens → key bytes, and text hygiene for typed answers.</summary>
public static partial class TeamsAnswerKeys
{
    /// <summary>The action token of the card's Send button (types the text input).</summary>
    public const string TextAction = "text";

    /// <summary>
    /// Prefix of an old <c>--options</c> button's action: <c>text:&lt;label&gt;</c> types the label,
    /// then Enter. New cards only have Send; kept for cards already in users' chats.
    /// </summary>
    public const string OptionTextPrefix = "text:";

    /// <summary>
    /// Key names → the bytes a terminal sends for them. Cursor keys use normal (CSI) mode; ConPTY
    /// translates VT input into key events either way. Only these keys can ever be sent.
    /// </summary>
    public static IReadOnlyDictionary<string, string> KeySequences { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = "\r",
        ["esc"] = "\u001b",
        ["up"] = "\u001b[A",
        ["down"] = "\u001b[B",
        ["tab"] = "\t",
        ["y"] = "y",
        ["n"] = "n",
        ["1"] = "1", ["2"] = "2", ["3"] = "3", ["4"] = "4", ["5"] = "5",
        ["6"] = "6", ["7"] = "7", ["8"] = "8", ["9"] = "9",
        ["ctrl-c"] = "\u0003",
    };

    /// <summary>Parses an <c>Action.Submit</c> action token: <c>!key</c> from the whitelist, or <c>text</c>.</summary>
    public static TeamsAnswerAction ParseAction(string? token)
    {
        var t = (token ?? "").Trim();
        if (t.Equals(TextAction, StringComparison.OrdinalIgnoreCase))
            return new(TeamsAnswerActionKind.Text);
        // The label travels in the action (not in "answer"): Teams merges the card's text input
        // into the submitted data under "answer", which would overwrite it.
        if (t.StartsWith(OptionTextPrefix, StringComparison.OrdinalIgnoreCase) && t.Length > OptionTextPrefix.Length)
            return new(TeamsAnswerActionKind.Text, OptionText: t[OptionTextPrefix.Length..]);
        if (t.Length > 1 && t[0] == '!' && KeySequences.ContainsKey(t[1..]))
            return new(TeamsAnswerActionKind.Key, t[1..].ToLowerInvariant());
        return new(TeamsAnswerActionKind.Invalid);
    }

    /// <summary>Bytes for a key name (throws for unknown keys; parse first).</summary>
    public static byte[] KeyBytes(string keyName) => Encoding.UTF8.GetBytes(KeySequences[keyName]);

    /// <summary>
    /// Mobile keyboards "smarten" punctuation. Agents expect ASCII: map curly quotes, primes,
    /// dashes, ellipsis and odd spaces to their ASCII equivalents.
    /// </summary>
    public static string NormalizePunctuation(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\u2018': case '\u2019': case '\u201A': case '\u201B': case '\u2032': case '\u00B4':
                    sb.Append('\''); break;
                case '\u201C': case '\u201D': case '\u201E': case '\u201F': case '\u2033': case '\u00AB': case '\u00BB':
                    sb.Append('"'); break;
                case '\u2010': case '\u2011': case '\u2012': case '\u2013': case '\u2014': case '\u2015': case '\u2212':
                    sb.Append('-'); break;
                case '\u2026':
                    sb.Append("..."); break;
                case '\u00A0': case '\u2007': case '\u2009': case '\u202F': case '\u3000':
                    sb.Append(' '); break;
                case '\uFF01':
                    sb.Append('!'); break;
                case '\uFF03':
                    sb.Append('#'); break;
                default:
                    sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Makes answer text safe to type: removes every control character (so no escape sequences or
    /// key chords can be smuggled in) and turns line breaks into spaces (one Enter, at the end).
    /// </summary>
    public static string SanitizeTypedText(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in NormalizePunctuation(s))
        {
            if (c is '\n' or '\r' or '\t')
                sb.Append(' ');
            else if (char.IsControl(c) || c is '\u2028' or '\u2029' or '\u200B' or '\uFEFF')
                continue;
            else
                sb.Append(c);
        }
        return SpacesRegex().Replace(sb.ToString(), " ").Trim();
    }

    [GeneratedRegex(@"[ ]{2,}")]
    private static partial Regex SpacesRegex();
}
