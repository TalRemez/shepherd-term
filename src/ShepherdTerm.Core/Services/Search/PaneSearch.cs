using System.Text.RegularExpressions;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Services.Search;

/// <summary>What to search for in all panes.</summary>
public sealed record PaneSearchOptions(string Query, bool CaseSensitive = false, bool UseRegex = false);

/// <summary>
/// A pane to search. <see cref="CopyText"/> runs on a background thread and must copy the pane's
/// text under its session's SyncRoot (<see cref="TerminalBuffer.CopyText"/> does), never search
/// while holding it.
/// </summary>
public sealed class PaneSearchTarget
{
    public string WorkspaceId { get; init; } = "";
    public string WorkspaceName { get; init; } = "";
    public string SurfaceId { get; init; } = "";
    public string SurfaceName { get; init; } = "";
    public string PaneId { get; init; } = "";
    public string PaneName { get; init; } = "";
    public required Func<BufferTextCopy?> CopyText { get; init; }

    /// <summary>A target over a live buffer (the copy takes the buffer's SyncRoot).</summary>
    public static PaneSearchTarget ForBuffer(TerminalBuffer buffer, string workspaceId, string workspaceName,
        string surfaceId, string surfaceName, string paneId, string paneName) => new()
    {
        WorkspaceId = workspaceId,
        WorkspaceName = workspaceName,
        SurfaceId = surfaceId,
        SurfaceName = surfaceName,
        PaneId = paneId,
        PaneName = paneName,
        CopyText = buffer.CopyText,
    };
}

/// <summary>
/// One match. <see cref="Line"/> indexes the pane's text copy (scrollback first, then screen rows;
/// <see cref="ScrollbackCount"/> lines of scrollback at search time); <see cref="Column"/> is the
/// cell column (one char per cell).
/// </summary>
public sealed record PaneSearchHit
{
    public string WorkspaceId { get; init; } = "";
    public string SurfaceId { get; init; } = "";
    public string PaneId { get; init; } = "";
    public int Line { get; init; }
    public int ScrollbackCount { get; init; }
    public int Column { get; init; }
    public int Length { get; init; }
    /// <summary>The whole line as searched (one char per cell), used to find it again on navigation.</summary>
    public string LineText { get; init; } = "";
    /// <summary>Display context: text before the match, the match, text after (shortened).</summary>
    public string Before { get; init; } = "";
    public string Match { get; init; } = "";
    public string After { get; init; } = "";
    /// <summary>1-based line number for display.</summary>
    public int LineNumber => Line + 1;
}

/// <summary>Matches of one pane.</summary>
public sealed class PaneSearchResult
{
    public required PaneSearchTarget Target { get; init; }
    public List<PaneSearchHit> Hits { get; } = [];
    /// <summary>More matches than the per-pane cap: only the newest are kept.</summary>
    public bool Truncated { get; set; }
    /// <summary>The regex hit its timeout on this pane; the matches found so far are kept.</summary>
    public bool TimedOut { get; set; }
}

/// <summary>Searches text copies (no locks, no UI): plain text or regex with a match timeout.</summary>
public static class PaneTextSearcher
{
    public const int ContextBefore = 40;
    public const int ContextMax = 160;

    /// <summary>
    /// Compiles the query. Returns null with <paramref name="error"/> set for an invalid regex,
    /// null without error for an empty query.
    /// </summary>
    public static Regex? BuildRegex(PaneSearchOptions options, TimeSpan timeout, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(options.Query))
            return null;

        var pattern = options.UseRegex ? options.Query : Regex.Escape(options.Query);
        var flags = RegexOptions.CultureInvariant;
        if (!options.CaseSensitive)
            flags |= RegexOptions.IgnoreCase;
        try
        {
            return new Regex(pattern, flags, timeout);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Finds matches in <paramref name="text"/>, newest lines first, keeping at most
    /// <paramref name="maxHits"/>; the result lists them in line order. Zero-length regex matches
    /// are skipped. Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public static PaneSearchResult Search(PaneSearchTarget target, BufferTextCopy text, Regex regex, int maxHits, CancellationToken ct = default)
    {
        var result = new PaneSearchResult { Target = target };
        var lines = text.Lines;
        try
        {
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if ((i & 63) == 0)
                    ct.ThrowIfCancellationRequested();

                var line = lines[i];
                if (line.Length == 0)
                    continue;

                // Newest match of the line first, so the cap keeps the newest matches.
                List<PaneSearchHit>? lineHits = null;
                for (var m = regex.Match(line); m.Success; m = m.NextMatch())
                {
                    if (m.Length == 0)
                        continue;
                    (lineHits ??= []).Add(MakeHit(target, text, i, m.Index, m.Length));
                }
                if (lineHits == null)
                    continue;

                for (int h = lineHits.Count - 1; h >= 0; h--)
                {
                    if (result.Hits.Count >= maxHits)
                    {
                        result.Truncated = true;
                        break;
                    }
                    result.Hits.Add(lineHits[h]);
                }
                if (result.Truncated)
                    break;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            result.TimedOut = true;
        }

        result.Hits.Reverse();
        return result;
    }

    private static PaneSearchHit MakeHit(PaneSearchTarget target, BufferTextCopy text, int line, int index, int length)
    {
        var s = text.Lines[line];
        int start = Math.Max(0, index - ContextBefore);
        int end = Math.Min(s.Length, Math.Max(index + length, start + ContextMax));
        return new PaneSearchHit
        {
            WorkspaceId = target.WorkspaceId,
            SurfaceId = target.SurfaceId,
            PaneId = target.PaneId,
            Line = line,
            ScrollbackCount = text.ScrollbackCount,
            Column = index,
            Length = length,
            LineText = s,
            Before = Display(s[start..index]).TrimStart(),
            Match = Display(s.Substring(index, length)),
            After = Display(s[(index + length)..end]),
        };
    }

    private static string Display(string s) =>
        s.Contains(UrlDetector.WideContinuation) ? s.Replace(UrlDetector.WideContinuation.ToString(), "") : s;
}

/// <summary>Finds a hit's line again after the pane received more output.</summary>
public static class PaneSearchLocator
{
    /// <summary>How far to look around the recorded line when the scrollback was trimmed or moved.</summary>
    public const int SearchRadius = 2000;

    /// <summary>
    /// The current line index of <paramref name="hit"/> in <paramref name="now"/>: the recorded
    /// line when its text is unchanged, else the nearest line (preferring earlier ones: a full
    /// scrollback drops lines at the top) with the same text, else the recorded index clamped.
    /// </summary>
    public static int Locate(BufferTextCopy now, PaneSearchHit hit)
    {
        var lines = now.Lines;
        if (lines.Length == 0)
            return 0;
        if (hit.Line < lines.Length && lines[hit.Line] == hit.LineText)
            return hit.Line;

        for (int d = 1; d <= SearchRadius; d++)
        {
            int up = hit.Line - d;
            if (up >= 0 && up < lines.Length && lines[up] == hit.LineText)
                return up;
            int down = hit.Line + d;
            if (down < lines.Length && lines[down] == hit.LineText)
                return down;
            if (up < 0 && down >= lines.Length)
                break;
        }
        return Math.Clamp(hit.Line, 0, lines.Length - 1);
    }
}

/// <summary>Brings a hit into view (select workspace/surface/pane, scroll, highlight).</summary>
public interface IPaneSearchNavigator
{
    void NavigateTo(PaneSearchHit hit);
}
