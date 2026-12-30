using System.Text;
using System.Text.RegularExpressions;

namespace ShepherdTerm.Core.Terminal;

public static partial class UrlDetector
{
    /// <summary>
    /// Placeholder emitted by <see cref="GetRowText"/> for the continuation cell of a wide BMP
    /// character, so string indexes stay equal to buffer columns while a URL containing wide
    /// characters is still matched as one run. It is removed from the reported URL text.
    /// </summary>
    public const char WideContinuation = '\uFFFF';

    [GeneratedRegex(@"(?:https?://|ftp://|file://)[\w\-.~:/?#\[\]@!$&'()*+,;=%\uFFFF]+", RegexOptions.Compiled)]
    private static partial Regex UrlPattern();

    /// <summary>
    /// Finds URLs in a line. Returned columns are string indexes into <paramref name="line"/>
    /// (which equal buffer columns when the line came from <see cref="GetRowText"/>);
    /// endCol is inclusive.
    /// </summary>
    public static List<(int startCol, int endCol, string url)> FindUrls(string line)
    {
        var results = new List<(int, int, string)>();
        if (string.IsNullOrEmpty(line))
            return results;

        foreach (Match match in UrlPattern().Matches(line))
        {
            int start = match.Index;
            int length = TrimUrlEnd(line, start, match.Length);

            // Nothing left after the scheme (e.g. "https://" or "https://.").
            int schemeEnd = line.IndexOf("://", start, StringComparison.Ordinal) + 3;
            if (start + length <= schemeEnd)
                continue;

            var url = line.Substring(start, length);
            if (url.IndexOf(WideContinuation) >= 0)
                url = url.Replace(WideContinuation.ToString(), "");
            results.Add((start, start + length - 1, url));
        }
        return results;
    }

    /// <summary>
    /// Drops trailing sentence punctuation, quotes and unbalanced closing brackets,
    /// keeping balanced brackets that are part of the URL (e.g. Wikipedia links).
    /// </summary>
    private static int TrimUrlEnd(string line, int start, int length)
    {
        while (length > 0)
        {
            char last = line[start + length - 1];
            switch (last)
            {
                case '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"':
                    length--;
                    continue;
                case ')' when !IsBalanced(line, start, length, '(', ')'):
                case ']' when !IsBalanced(line, start, length, '[', ']'):
                case '}' when !IsBalanced(line, start, length, '{', '}'):
                    length--;
                    continue;
            }
            break;
        }
        return length;
    }

    private static bool IsBalanced(string line, int start, int length, char open, char close)
    {
        int depth = 0;
        for (int i = start; i < start + length; i++)
        {
            if (line[i] == open) depth++;
            else if (line[i] == close) depth--;
        }
        return depth >= 0;
    }

    /// <summary>
    /// Returns the row text with exactly one char per column, so string indexes map to cells.
    /// Wide-char continuation cells become <see cref="WideContinuation"/> (or the low surrogate
    /// of a preceding wide supplementary character); empty cells become spaces.
    /// </summary>
    /// <summary>
    /// Same as <see cref="GetRowText(TerminalBuffer,int)"/> for a row of cells already copied
    /// (e.g. the renderer's viewport copy, which is what is on screen, also when scrolled back).
    /// </summary>
    public static string GetRowText(ReadOnlySpan<TerminalCell> cells)
    {
        var chars = new char[cells.Length];
        for (int c = 0; c < cells.Length; c++)
        {
            var cell = cells[c];
            var ch = cell.Character;
            if (ch == '\0')
            {
                chars[c] = ' ';
                if (cell.Width == 0 && c > 0)
                {
                    var prev = cells[c - 1];
                    if (prev.Width == 2 && prev.Character != '\0')
                        chars[c] = prev.LowSurrogate != '\0' ? prev.LowSurrogate : WideContinuation;
                }
            }
            else
            {
                chars[c] = ch;
            }
        }
        return new string(chars);
    }

    public static string GetRowText(TerminalBuffer buffer, int row)
    {
        if (row < 0 || row >= buffer.Rows)
            return string.Empty;

        var chars = new char[buffer.Cols];
        for (int c = 0; c < buffer.Cols; c++)
        {
            var cell = buffer.CellAt(row, c);
            var ch = cell.Character;
            if (ch == '\0')
            {
                chars[c] = ' ';
                if (cell.Width == 0 && c > 0)
                {
                    var prev = buffer.CellAt(row, c - 1);
                    if (prev.Width == 2 && prev.Character != '\0')
                        chars[c] = prev.LowSurrogate != '\0' ? prev.LowSurrogate : WideContinuation;
                }
            }
            else
            {
                chars[c] = ch;
            }
        }
        return new string(chars);
    }
}
