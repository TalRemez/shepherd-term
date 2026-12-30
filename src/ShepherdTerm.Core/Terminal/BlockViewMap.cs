namespace ShepherdTerm.Core.Terminal;

/// <summary>A run of hidden lines (a collapsed block's output), in virtual line indexes (0 = oldest scrollback line), inclusive.</summary>
public readonly record struct HiddenRange(int Start, int End, CommandBlock? Block = null)
{
    public int Count => End - Start + 1;
}

/// <summary>
/// Maps view rows to buffer lines when collapsed blocks hide output lines (render-only collapse):
/// each hidden range shows as one placeholder row. Pure functions over virtual line indexes
/// (scrollback lines first, then the screen) and sorted, non-overlapping ranges.
/// </summary>
public static class BlockViewMap
{
    /// <summary>Marker in <c>lines</c> for a view row below the end of the buffer.</summary>
    public const int NoLine = -1;

    /// <summary>
    /// Fills one entry per view row starting at virtual line <paramref name="start"/>:
    /// <paramref name="lines"/>[r] is the virtual line shown in row r (the first hidden line for a
    /// placeholder row, <see cref="NoLine"/> past the end) and <paramref name="placeholder"/>[r] the
    /// index of the hidden range drawn as a placeholder there (-1 for normal rows). A start inside
    /// a hidden range shows that range's placeholder first. Returns the number of rows filled.
    /// </summary>
    public static int Build(int start, int rows, int totalLines, IReadOnlyList<HiddenRange> hidden, Span<int> lines, Span<int> placeholder)
    {
        int line = Math.Max(0, start);
        int filled = 0;
        for (int r = 0; r < rows; r++)
        {
            if (line >= totalLines)
            {
                lines[r] = NoLine;
                placeholder[r] = -1;
                continue;
            }

            int idx = IndexOf(hidden, line);
            if (idx >= 0)
            {
                lines[r] = hidden[idx].Start;
                placeholder[r] = idx;
                line = hidden[idx].End + 1;
            }
            else
            {
                lines[r] = line;
                placeholder[r] = -1;
                line++;
            }
            filled++;
        }
        return filled;
    }

    /// <summary>
    /// Moves a view start by <paramref name="delta"/> view rows (negative = up), counting each
    /// hidden range as one row, clamped to [0, <paramref name="maxStart"/>].
    /// </summary>
    public static int Step(int start, int delta, int maxStart, IReadOnlyList<HiddenRange> hidden)
    {
        int line = Math.Clamp(start, 0, Math.Max(0, maxStart));
        int idx = IndexOf(hidden, line);
        if (idx >= 0)
            line = hidden[idx].Start;

        for (int i = 0; i < Math.Abs(delta); i++)
        {
            if (delta < 0)
            {
                if (line <= 0)
                    break;
                int prev = IndexOf(hidden, line - 1);
                line = prev >= 0 ? hidden[prev].Start : line - 1;
            }
            else
            {
                int at = IndexOf(hidden, line);
                int next = at >= 0 ? hidden[at].End + 1 : line + 1;
                if (next > maxStart)
                {
                    line = maxStart;
                    break;
                }
                line = next;
            }
        }
        return Math.Clamp(line, 0, Math.Max(0, maxStart));
    }

    /// <summary>Index of the hidden range containing <paramref name="line"/>, or -1.</summary>
    public static int IndexOf(IReadOnlyList<HiddenRange> hidden, int line)
    {
        int lo = 0, hi = hidden.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var r = hidden[mid];
            if (line < r.Start) hi = mid - 1;
            else if (line > r.End) lo = mid + 1;
            else return mid;
        }
        return -1;
    }
}
