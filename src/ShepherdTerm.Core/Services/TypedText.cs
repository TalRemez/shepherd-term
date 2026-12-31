using System.Text;
using System.Text.RegularExpressions;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Text hygiene for anything Shepherd Term types into a pane on the user's behalf
/// (<c>sterm send</c>, quick-key <c>text:</c> buttons, resume and layout startup commands).
/// </summary>
public static partial class TypedText
{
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
    /// Makes text safe to type: removes every control character (so no escape sequences or
    /// key chords can be smuggled in) and turns line breaks into spaces (one Enter, at the end).
    /// </summary>
    public static string Sanitize(string? s)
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
