using System.Text;
using System.Text.RegularExpressions;

namespace Cmux.Core.Services;

public enum TeamsInboundCommandKind
{
    /// <summary>Type the text, then press Enter.</summary>
    Text,
    /// <summary>Send one or more keys (<c>!enter</c>, <c>!down</c>, …).</summary>
    Keys,
    /// <summary>Reply with the pane's last lines.</summary>
    Screen,
    Empty,
    Invalid,
}

public sealed record TeamsInboundCommand(
    TeamsInboundCommandKind Kind,
    string Text = "",
    IReadOnlyList<string>? KeyNames = null,
    string? Error = null)
{
    public IReadOnlyList<string> Keys => KeyNames ?? [];
}

/// <summary>Reply command syntax, key → VT byte mapping and text hygiene for inbound replies.</summary>
public static partial class TeamsInboundCommands
{
    public const int MaxKeysPerMessage = 10;
    public const int ScreenLines = 25;

    /// <summary>
    /// Key names → the bytes a terminal sends for them. Cursor keys use normal (CSI) mode; ConPTY
    /// translates VT input into key events either way.
    /// </summary>
    public static IReadOnlyDictionary<string, string> KeySequences { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = "\r",
        ["return"] = "\r",
        ["esc"] = "\u001b",
        ["escape"] = "\u001b",
        ["up"] = "\u001b[A",
        ["down"] = "\u001b[B",
        ["right"] = "\u001b[C",
        ["left"] = "\u001b[D",
        ["tab"] = "\t",
        ["space"] = " ",
        ["backspace"] = "\u007f",
        ["y"] = "y",
        ["n"] = "n",
        ["1"] = "1", ["2"] = "2", ["3"] = "3", ["4"] = "4", ["5"] = "5",
        ["6"] = "6", ["7"] = "7", ["8"] = "8", ["9"] = "9",
        ["ctrl-c"] = "\u0003",
        ["ctrl+c"] = "\u0003",
        ["ctrlc"] = "\u0003",
        ["^c"] = "\u0003",
    };

    public static string SyntaxHelp =>
        "Reply with #CODE and your answer, e.g. \"#K7Q yes, option 2\". Keys: #K7Q !enter, !esc, !up, !down, !1…!9, !y, !n, !ctrl-c (several allowed: \"#K7Q !down !enter\"). #K7Q !screen shows the pane (if enabled). \"status\" lists active codes.";

    /// <summary>Parses the text that follows the reply code.</summary>
    public static TeamsInboundCommand Parse(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0)
            return new(TeamsInboundCommandKind.Empty, Error: "nothing to send after the code");

        if (!t.StartsWith('!'))
            return new(TeamsInboundCommandKind.Text, t);

        var tokens = t.Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1 && tokens[0].Equals("!screen", StringComparison.OrdinalIgnoreCase))
            return new(TeamsInboundCommandKind.Screen);

        if (tokens.Length > MaxKeysPerMessage)
            return new(TeamsInboundCommandKind.Invalid, Error: $"at most {MaxKeysPerMessage} keys per message");

        var keys = new List<string>();
        foreach (var token in tokens)
        {
            var name = token.StartsWith('!') ? token[1..] : "";
            if (name.Length == 0 || !KeySequences.ContainsKey(name))
                return new(TeamsInboundCommandKind.Invalid, Error: $"unknown key \"{Shorten(token, 20)}\"");
            keys.Add(name.ToLowerInvariant());
        }
        return new(TeamsInboundCommandKind.Keys, KeyNames: keys);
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
    /// Makes reply text safe to type: removes every control character (so no escape sequences or
    /// key chords can be smuggled in) and turns line breaks into spaces (one Enter, at the end).
    /// </summary>
    public static string SanitizeTypedText(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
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

    /// <summary>Last <paramref name="maxLines"/> lines with ANSI removed, trailing blanks dropped and secrets redacted.</summary>
    public static IReadOnlyList<string> PrepareScreen(IEnumerable<string>? lines, int maxLines = ScreenLines)
    {
        if (lines == null)
            return [];
        var list = lines.Select(l => RedactSecrets(TeamsCardBuilder.Sanitize(l).Replace('\n', ' ').TrimEnd())).ToList();
        while (list.Count > 0 && list[^1].Length == 0)
            list.RemoveAt(list.Count - 1);
        while (list.Count > 0 && list[0].Length == 0)
            list.RemoveAt(0);
        return list.Count > maxLines ? list[^maxLines..] : list;
    }

    /// <summary>Heuristic secret redaction for screen captures (keys, tokens, passwords, signed URLs).</summary>
    public static string RedactSecrets(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return "";
        var s = line;
        s = UrlQueryRegex().Replace(s, "$1?[redacted]");
        s = KeyValueSecretRegex().Replace(s, "$1$2[redacted]");
        s = BearerRegex().Replace(s, "$1 [redacted]");
        s = KnownTokenRegex().Replace(s, "[redacted]");
        s = JwtRegex().Replace(s, "[redacted]");
        s = LongOpaqueRegex().Replace(s, "[redacted]");
        return s;
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [GeneratedRegex(@"[ ]{2,}")]
    private static partial Regex SpacesRegex();

    [GeneratedRegex(@"(https?://[^\s?""'<>]+)\?[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlQueryRegex();

    [GeneratedRegex(@"(?i)\b((?:[a-z0-9_]*?)(?:api[_-]?key|apikey|secret|token|passw(?:or)?d|pwd|client[_-]?secret|access[_-]?key|private[_-]?key|connection[_-]?string|sig))(\s*[:=]\s*[""']?)[^\s""']+")]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)\b(bearer|basic|authorization:)\s+[A-Za-z0-9._~+/=-]{8,}")]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abposr]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{30,}|glpat-[A-Za-z0-9_-]{20,})")]
    private static partial Regex KnownTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex JwtRegex();

    /// <summary>Long base64/hex-ish runs with mixed letters and digits (40+ chars) are likely keys.</summary>
    [GeneratedRegex(@"\b(?=[A-Za-z0-9+/_-]*[0-9])(?=[A-Za-z0-9+/_-]*[A-Za-z])[A-Za-z0-9+/_-]{40,}={0,2}")]
    private static partial Regex LongOpaqueRegex();
}
