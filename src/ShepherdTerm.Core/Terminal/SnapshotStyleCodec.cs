using System.Globalization;
using System.Text;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// Compact run-length encoding of cell styles for <see cref="TerminalBufferSnapshot"/>.
/// <para>
/// <b>Style table</b> (<see cref="TerminalBufferSnapshot.StyleTable"/>): one string per distinct
/// attribute, <c>fg;bg;flags</c> with trailing empty fields dropped. A color is empty (default),
/// a decimal palette index (<see cref="TerminalColor.FromPalette"/>, resolved through the theme at
/// render time) or <c>#RRGGBB</c> (truecolor). Flags are the decimal <see cref="CellFlags"/>.
/// Entry 0 is always "" (default). Examples: <c>1</c> = palette red, <c>;;1</c> = bold,
/// <c>#FF8800;4;9</c> = orange on palette blue, bold+underline.
/// </para>
/// <para>
/// <b>Line</b>: comma-separated runs over the line's <i>cells</i> (columns, not chars), each
/// <c>style</c> or <c>style*count</c>; the trailing default run is omitted, so "" means "all
/// default". Runs cover blank cells too (trailing spaces with a background color survive although
/// the text is trimmed). Optionally <c>|</c> + width overrides: <c>w</c>col (a cell that was wide
/// although <see cref="CharWidth.Of"/> now says 1) or <c>n</c>col (narrow although it says 2), so the
/// text is laid out with the original cell widths. Combining marks travel in the text itself.
/// </para>
/// Decoding never throws: a malformed line string is ignored (that line restores unstyled).
/// </summary>
public static class SnapshotStyleCodec
{
    /// <summary>
    /// Cap on distinct styles per snapshot. Per-cell truecolor gradients would otherwise make the
    /// table larger than the text; once full, lines needing new styles are stored unstyled.
    /// </summary>
    public const int MaxStyles = 4096;

    /// <summary>Collects styles for one snapshot.</summary>
    public sealed class Encoder
    {
        private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal) { [""] = 0 };
        private readonly StringBuilder _sb = new();

        public List<string> Table { get; } = [""];

        /// <summary>True once any line produced a non-empty style string.</summary>
        public bool Any { get; private set; }

        /// <summary>Encodes one row of cells (see the class remarks for the format).</summary>
        public string EncodeLine(ReadOnlySpan<TerminalCell> cells)
        {
            _sb.Clear();
            int tableCountBefore = Table.Count;
            int lastNonDefault = -1;
            for (int c = cells.Length - 1; c >= 0; c--)
            {
                if (!IsDefault(cells[c].Attribute))
                {
                    lastNonDefault = c;
                    break;
                }
            }

            int col = 0;
            while (col <= lastNonDefault)
            {
                var attr = cells[col].Attribute;
                int runEnd = col + 1;
                while (runEnd <= lastNonDefault && SameStyle(cells[runEnd].Attribute, attr))
                    runEnd++;

                int style = StyleIndex(attr);
                if (style < 0)
                {
                    // Table full: drop this line's styles (and any entries it added) rather than
                    // grow the snapshot without bound.
                    Table.RemoveRange(tableCountBefore, Table.Count - tableCountBefore);
                    foreach (var key in _index.Where(kv => kv.Value >= tableCountBefore).Select(kv => kv.Key).ToList())
                        _index.Remove(key);
                    _sb.Clear();
                    break;
                }

                if (_sb.Length > 0) _sb.Append(',');
                _sb.Append(style.ToString(CultureInfo.InvariantCulture));
                int count = runEnd - col;
                if (count > 1)
                    _sb.Append('*').Append(count.ToString(CultureInfo.InvariantCulture));
                col = runEnd;
            }

            AppendWidthOverrides(cells, _sb);

            if (_sb.Length == 0)
                return "";
            Any = true;
            return _sb.ToString();
        }

        private int StyleIndex(TerminalAttribute attr)
        {
            var key = FormatStyle(attr);
            if (_index.TryGetValue(key, out int i))
                return i;
            if (Table.Count >= MaxStyles)
                return -1;
            i = Table.Count;
            Table.Add(key);
            _index[key] = i;
            return i;
        }
    }

    private static void AppendWidthOverrides(ReadOnlySpan<TerminalCell> cells, StringBuilder sb)
    {
        bool first = true;
        for (int c = 0; c < cells.Length; c++)
        {
            ref readonly var cell = ref cells[c];
            if (cell.Width == 0 || cell.Character == '\0')
                continue;

            int cp = cell.LowSurrogate != '\0' && char.IsHighSurrogate(cell.Character)
                ? char.ConvertToUtf32(cell.Character, cell.LowSurrogate)
                : cell.Character;
            int measured = CharWidth.Of(cp);
            if (measured == 0 || measured == cell.Width)
                continue;

            sb.Append(first ? '|' : ',');
            first = false;
            sb.Append(cell.Width == 2 ? 'w' : 'n').Append(c.ToString(CultureInfo.InvariantCulture));
        }
    }

    public static bool IsDefault(TerminalAttribute attr) =>
        attr.Flags == CellFlags.None && attr.Foreground.IsDefault && attr.Background.IsDefault;

    private static bool SameStyle(TerminalAttribute a, TerminalAttribute b) =>
        a.Flags == b.Flags && a.Foreground == b.Foreground && a.Background == b.Background;

    /// <summary>Formats an attribute as a style-table entry ("" for the default style).</summary>
    public static string FormatStyle(TerminalAttribute attr)
    {
        var fg = FormatColor(attr.Foreground);
        var bg = FormatColor(attr.Background);
        var flags = attr.Flags == CellFlags.None ? "" : ((ushort)attr.Flags).ToString(CultureInfo.InvariantCulture);
        if (flags.Length > 0) return $"{fg};{bg};{flags}";
        if (bg.Length > 0) return $"{fg};{bg}";
        return fg;
    }

    private static string FormatColor(TerminalColor c)
    {
        if (c.IsDefault) return "";
        if (c.IsIndexed) return c.Index.ToString(CultureInfo.InvariantCulture);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    /// <summary>Parses a style-table entry. False (and the default style) when malformed.</summary>
    public static bool TryParseStyle(string? text, out TerminalAttribute attr)
    {
        attr = TerminalAttribute.Default;
        if (string.IsNullOrEmpty(text))
            return true;

        var parts = text.Split(';');
        if (parts.Length > 3)
            return false;
        if (!TryParseColor(parts[0], out var fg))
            return false;
        var bg = TerminalColor.Default;
        if (parts.Length > 1 && !TryParseColor(parts[1], out bg))
            return false;
        var flags = CellFlags.None;
        if (parts.Length > 2 && parts[2].Length > 0)
        {
            if (!ushort.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var f))
                return false;
            flags = (CellFlags)f;
        }

        attr = new TerminalAttribute { Foreground = fg, Background = bg, Flags = flags };
        return true;
    }

    private static bool TryParseColor(string s, out TerminalColor color)
    {
        color = TerminalColor.Default;
        if (s.Length == 0)
            return true;
        if (s[0] == '#')
        {
            if (s.Length != 7 || !uint.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                return false;
            color = new TerminalColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index > 255)
            return false;
        color = TerminalColor.FromPalette(index);
        return true;
    }

    /// <summary>Parses the whole style table; malformed entries become the default style.</summary>
    public static TerminalAttribute[] ParseTable(IReadOnlyList<string>? table)
    {
        if (table == null || table.Count == 0)
            return [TerminalAttribute.Default];
        var result = new TerminalAttribute[table.Count];
        for (int i = 0; i < table.Count; i++)
            result[i] = TryParseStyle(table[i], out var a) ? a : TerminalAttribute.Default;
        return result;
    }

    /// <summary>A decoded line: style per column (null = no styles) and width overrides by column.</summary>
    public readonly record struct DecodedLine(int[]? StyleIndexes, Dictionary<int, int>? WidthOverrides);

    /// <summary>
    /// Decodes one line string for a row of <paramref name="cols"/> cells. Runs beyond the row are
    /// cut off. Returns an empty result for "" and for malformed input.
    /// </summary>
    public static DecodedLine DecodeLine(string? text, int cols, int tableCount)
    {
        if (string.IsNullOrEmpty(text) || cols <= 0)
            return default;

        int bar = text.IndexOf('|');
        var runsPart = bar >= 0 ? text.AsSpan(0, bar) : text.AsSpan();
        var widthPart = bar >= 0 ? text.AsSpan(bar + 1) : ReadOnlySpan<char>.Empty;

        int[]? styles = null;
        if (runsPart.Length > 0)
        {
            styles = new int[cols];
            int col = 0;
            foreach (var range in runsPart.Split(','))
            {
                var run = runsPart[range];
                int star = run.IndexOf('*');
                var stylePart = star >= 0 ? run[..star] : run;
                int count = 1;
                if (!int.TryParse(stylePart, NumberStyles.None, CultureInfo.InvariantCulture, out int style)
                    || (star >= 0 && !int.TryParse(run[(star + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out count))
                    || count <= 0)
                {
                    return default;
                }
                if (style >= tableCount)
                    style = 0;
                for (int i = 0; i < count && col < cols; i++)
                    styles[col++] = style;
                if (col >= cols)
                    break;
            }
        }

        Dictionary<int, int>? widths = null;
        if (widthPart.Length > 0)
        {
            foreach (var range in widthPart.Split(','))
            {
                var entry = widthPart[range];
                if (entry.Length < 2 || (entry[0] != 'w' && entry[0] != 'n')
                    || !int.TryParse(entry[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int c))
                {
                    return new DecodedLine(styles, null);
                }
                widths ??= [];
                widths[c] = entry[0] == 'w' ? 2 : 1;
            }
        }

        return new DecodedLine(styles, widths);
    }
}
