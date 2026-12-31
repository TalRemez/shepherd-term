using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Terminal;

/// <summary>What a rule recolors when its regex matches a row.</summary>
public enum HighlightScope
{
    /// <summary>Only the matched text (or the rule's <see cref="HighlightRule.Group"/>).</summary>
    Match,
    /// <summary>The whole row.</summary>
    Line,
}

/// <summary>Foreground color and extra attributes a rule applies.</summary>
public readonly record struct HighlightStyle(TerminalColor Foreground, bool Bold = false, bool Italic = false, bool Underline = false)
{
    public static HighlightStyle Rgb(uint rgb, bool bold = false) =>
        new(new TerminalColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), bold);
}

/// <summary>
/// One highlight rule: a compiled regex plus a style. Regex instances are thread-safe and shared
/// between rules with the same pattern, so building rule sets is cheap after the first time.
/// </summary>
public sealed class HighlightRule
{
    /// <summary>Per-match budget. A row that exceeds it skips this rule (counted in <see cref="HighlightRuleSet.TimeoutCount"/>).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(5);

    private static readonly ConcurrentDictionary<(string Pattern, TimeSpan Timeout), Regex> RegexCache = new();

    public string Id { get; }
    public Regex Regex { get; }
    public HighlightStyle Style { get; }
    public HighlightScope Scope { get; }
    /// <summary>Named group to color instead of the whole match (Match scope only), or null.</summary>
    public string? Group { get; }

    public HighlightRule(string id, string pattern, HighlightStyle style,
        HighlightScope scope = HighlightScope.Match, string? group = null, TimeSpan? timeout = null)
    {
        Id = id;
        Style = style;
        Scope = scope;
        Group = group;
        var t = timeout ?? DefaultTimeout;
        Regex = RegexCache.GetOrAdd((pattern, t), static key => Create(key.Pattern, key.Timeout));
    }

    private static Regex Create(string pattern, TimeSpan timeout)
    {
        // A compiled regex is JIT-compiled on its first match, which alone can exceed the per-row
        // timeout. Do that first match here (once per pattern per process), so the first rows drawn
        // aren't skipped and the timeout only ever measures matching.
        var regex = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, timeout);
        for (int i = 0; i < 2; i++)
        {
            try
            {
                regex.IsMatch(WarmUpText);
                for (var m = regex.Match(WarmUpText); m.Success; m = m.NextMatch()) { }
            }
            catch (RegexMatchTimeoutException) { }
        }
        return regex;
    }

    private const string WarmUpText =
        @"⏺ Bash(ls) ⎿ x error warning 0 errors Failed: 0 Exception C:\a\b.cs /c/d src/e.cs:1 ./f ~/g 1.2s ↓ 375 tokens https://x.y done ✓";
}

/// <summary>
/// An ordered, immutable set of rules. Evaluation is "first rule wins" per column: earlier rules
/// claim columns, later rules only color what is still unclaimed. The renderer applies the result
/// only to cells with the default foreground (<see cref="IsEligible"/>); the buffer is never changed.
/// </summary>
public sealed class HighlightRuleSet
{
    public static readonly HighlightRuleSet Empty = new([]);

    private readonly HighlightRule[] _rules;
    private readonly ushort[] _ruleStyle;
    private readonly List<HighlightStyle> _styles = [default]; // index 0 = "no style"
    private long _timeouts;
    private readonly int[] _ruleTimeouts;

    /// <summary>A rule that times out this often is suspended for the rest of this set's life.</summary>
    public const int MaxTimeoutsPerRule = 8;

    [ThreadStatic] private static List<(int Start, int End)>? t_spans;

    public HighlightRuleSet(IEnumerable<HighlightRule> rules)
    {
        _rules = rules.ToArray();
        _ruleStyle = new ushort[_rules.Length];
        _ruleTimeouts = new int[_rules.Length];
        for (int i = 0; i < _rules.Length; i++)
        {
            int idx = _styles.IndexOf(_rules[i].Style, 1);
            if (idx < 0)
            {
                idx = _styles.Count;
                _styles.Add(_rules[i].Style);
            }
            _ruleStyle[i] = (ushort)idx;
        }
    }

    public IReadOnlyList<HighlightRule> Rules => _rules;
    public bool IsEmpty => _rules.Length == 0;

    /// <summary>Number of (rule, row) evaluations skipped because the regex hit its timeout.</summary>
    public long TimeoutCount => Interlocked.Read(ref _timeouts);

    /// <summary>True when rule <paramref name="index"/> timed out <see cref="MaxTimeoutsPerRule"/> times and is no longer evaluated.</summary>
    public bool IsSuspended(int index) => Volatile.Read(ref _ruleTimeouts[index]) >= MaxTimeoutsPerRule;

    /// <summary>Style for an index returned by <see cref="Evaluate(string)"/> (0 = none).</summary>
    public HighlightStyle StyleAt(ushort index) => _styles[index];

    /// <summary>
    /// Matches every rule against <paramref name="text"/> (one char per column, see
    /// <see cref="BuildRowText"/>) and returns a style index per column (0 = unstyled), or an
    /// empty array when nothing matched.
    /// </summary>
    public ushort[] Evaluate(string text) => Evaluate(text, out _);

    /// <summary>
    /// <see cref="Evaluate(string)"/>, also reporting whether a rule timed out (the result is then
    /// incomplete and must not be cached).
    /// </summary>
    public ushort[] Evaluate(string text, out bool timedOut)
    {
        timedOut = false;
        if (_rules.Length == 0 || text.Length == 0)
            return [];

        ushort[]? styles = null;
        int unclaimed = text.Length;
        var spans = t_spans ??= [];

        for (int r = 0; r < _rules.Length && unclaimed > 0; r++)
        {
            if (Volatile.Read(ref _ruleTimeouts[r]) >= MaxTimeoutsPerRule)
                continue;
            var rule = _rules[r];
            try
            {
                try
                {
                    CollectSpans(rule, text, spans);
                }
                catch (RegexMatchTimeoutException)
                {
                    // The first time a compiled regex takes a new code path, the JIT compiles
                    // helpers inside the timed region. One retry tells that apart from a real
                    // pathological match.
                    CollectSpans(rule, text, spans);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Pathological pattern/row: skip this rule for this row rather than stall the frame.
                Interlocked.Increment(ref _timeouts);
                Interlocked.Increment(ref _ruleTimeouts[r]);
                timedOut = true;
                continue;
            }

            if (spans.Count == 0)
                continue;

            styles ??= new ushort[text.Length];
            var style = _ruleStyle[r];
            foreach (var (start, end) in spans)
            {
                for (int c = start; c < end; c++)
                {
                    if (styles[c] == 0)
                    {
                        styles[c] = style;
                        unclaimed--;
                    }
                }
            }
        }

        return styles ?? [];
    }

    private static void CollectSpans(HighlightRule rule, string text, List<(int Start, int End)> spans)
    {
        spans.Clear();
        if (rule.Scope == HighlightScope.Line)
        {
            if (rule.Regex.IsMatch(text))
                spans.Add((0, text.Length));
            return;
        }

        for (var m = rule.Regex.Match(text); m.Success; m = m.NextMatch())
        {
            Group g = rule.Group != null ? m.Groups[rule.Group] : m;
            if (g.Success && g.Length > 0)
                spans.Add((g.Index, g.Index + g.Length));
        }
    }

    /// <summary>
    /// Only cells that use the theme's default foreground and are drawn normally may be
    /// recolored: colors an application chose (SGR 30-37, 38;5, 38;2) always win.
    /// </summary>
    public static bool IsEligible(in TerminalCell cell) =>
        cell.Attribute.Foreground.IsDefault &&
        (cell.Attribute.Flags & (CellFlags.Inverse | CellFlags.Hidden)) == 0;

    /// <summary>
    /// Writes the row as one char per cell into <paramref name="dest"/> (same scheme as
    /// <see cref="UrlDetector.GetRowText"/>: a wide character's continuation cell becomes its low
    /// surrogate or <see cref="UrlDetector.WideContinuation"/>; combining marks are left out), so
    /// string indexes equal columns. Returns true when an eligible, non-blank cell exists.
    /// </summary>
    public static bool BuildRowText(ReadOnlySpan<TerminalCell> cells, Span<char> dest)
    {
        bool any = false;
        for (int c = 0; c < cells.Length; c++)
        {
            ref readonly var cell = ref cells[c];
            char ch = cell.Character;
            if (ch == '\0')
            {
                ch = ' ';
                if (cell.Width == 0 && c > 0)
                {
                    ref readonly var prev = ref cells[c - 1];
                    if (prev.Width == 2 && prev.Character != '\0')
                        ch = prev.LowSurrogate != '\0' ? prev.LowSurrogate : UrlDetector.WideContinuation;
                }
            }
            else if (!any && ch != ' ' && IsEligible(cell))
            {
                any = true;
            }
            dest[c] = ch;
        }
        return any;
    }

    /// <summary>
    /// Convenience for tests and tools: the style each cell would be drawn with, honoring
    /// <see cref="IsEligible"/> (null = unchanged).
    /// </summary>
    public HighlightStyle?[] Apply(ReadOnlySpan<TerminalCell> cells)
    {
        var result = new HighlightStyle?[cells.Length];
        var text = new char[cells.Length];
        if (!BuildRowText(cells, text))
            return result;

        var styles = Evaluate(new string(text));
        for (int c = 0; c < styles.Length; c++)
        {
            if (styles[c] != 0 && IsEligible(cells[c]))
                result[c] = _styles[styles[c]];
        }
        return result;
    }

    private static readonly object FromSettingsLock = new();
    private static string? s_lastKey;
    private static HighlightRuleSet s_last = Empty;

    /// <summary>
    /// The rule set for the given settings. Cached: every terminal shares one instance until the
    /// highlight settings change, so regexes are compiled once.
    /// </summary>
    public static HighlightRuleSet FromSettings(ShepherdSettings settings)
    {
        var custom = settings.CustomHighlightRules ?? [];
        var disabled = settings.DisabledBuiltInRules ?? [];
        var key = string.Join("\u0001",
            settings.HighlightRulesEnabled ? "1" : "0",
            string.Join(",", disabled.Order(StringComparer.Ordinal)),
            string.Join("\u0002", custom.Select(c => $"{c.Enabled}|{c.Bold}|{c.Color}|{c.Pattern}")));

        lock (FromSettingsLock)
        {
            if (key == s_lastKey)
                return s_last;
            s_last = HighlightRules.Build(settings.HighlightRulesEnabled, disabled, custom);
            s_lastKey = key;
            return s_last;
        }
    }
}

/// <summary>
/// Per-terminal cache of evaluated rows, keyed by the row text. UI-thread only. Scrolling or
/// redrawing an unchanged row costs one hash of the row text; regexes run only for new text.
/// </summary>
public sealed class HighlightRowCache(int capacity = 4096)
{
    private readonly record struct Entry(string Text, ushort[] Styles);

    // Two generations: when the current one fills up it becomes the previous one (instead of
    // clearing everything), and hits there are promoted. Clearing outright dropped the rows on
    // screen too, so the frame after the cache filled up (long scrollback sessions) re-ran
    // every rule on every visible row.
    private Dictionary<int, Entry> _entries = [];
    private Dictionary<int, Entry> _previous = [];
    private char[] _text = [];
    private HighlightRuleSet _rules = HighlightRuleSet.Empty;

    public HighlightRuleSet Rules
    {
        get => _rules;
        set
        {
            if (ReferenceEquals(_rules, value))
                return;
            _rules = value;
            _entries.Clear();
            _previous.Clear();
        }
    }

    /// <summary>Cached rows (both generations).</summary>
    public int Count => _entries.Count + _previous.Count;

    public int Hits { get; private set; }
    public int Misses { get; private set; }

    /// <summary>
    /// Style indexes (into <see cref="Rules"/>) per column of the row, or an empty span when
    /// nothing is highlighted. Callers must still check <see cref="HighlightRuleSet.IsEligible"/>.
    /// </summary>
    public ReadOnlySpan<ushort> GetRowStyles(ReadOnlySpan<TerminalCell> cells)
    {
        if (_rules.IsEmpty || cells.Length == 0)
            return default;

        if (_text.Length < cells.Length)
            _text = new char[cells.Length];
        var text = _text.AsSpan(0, cells.Length);
        if (!HighlightRuleSet.BuildRowText(cells, text))
            return default;

        int hash = string.GetHashCode(text);
        if (_entries.TryGetValue(hash, out var hit) && text.SequenceEqual(hit.Text))
        {
            Hits++;
            return hit.Styles;
        }

        if (_previous.TryGetValue(hash, out hit) && text.SequenceEqual(hit.Text))
        {
            Hits++;
            _previous.Remove(hash);
            Add(hash, hit);
            return hit.Styles;
        }

        Misses++;
        var s = new string(text);
        var styles = _rules.Evaluate(s, out bool timedOut);
        if (timedOut)
            return styles; // incomplete: evaluate again next frame instead of caching it
        Add(hash, new Entry(s, styles));
        return styles;
    }

    private void Add(int hash, Entry entry)
    {
        if (_entries.Count >= Math.Max(1, capacity / 2) && !_entries.ContainsKey(hash))
        {
            (_previous, _entries) = (_entries, _previous);
            _entries.Clear();
        }
        _entries[hash] = entry;
    }
}

/// <summary>Built-in rule catalog and rule-set construction.</summary>
public static class HighlightRules
{
    // Color-blind-safe palette (blue / orange / cyan / yellow / magenta): never relies on red vs green.
    public const uint Blue = 0x60A5FA;
    public const uint LightCyan = 0x67E8F9;
    public const uint Grey = 0x9CA3AF;
    public const uint Orange = 0xFB923C;
    public const uint Magenta = 0xE879F9;
    public const uint Yellow = 0xFACC15;
    public const uint Cyan = 0x22D3EE;
    public const uint Teal = 0x5EEAD4;
    public const uint LightBlue = 0x93C5FD;

    public const string ToolHeadersId = "tool-headers";
    public const string ToolResultsId = "tool-results";
    public const string DiffId = "diff";
    public const string ErrorsId = "errors";
    public const string PathsId = "paths";
    public const string DurationsId = "durations";
    public const string UrlsId = "urls";
    public const string SuccessId = "success";

    public sealed record BuiltInInfo(string Id, string Name, string Description, uint SampleColor);

    /// <summary>Built-in rule groups, in the order shown in Settings.</summary>
    public static IReadOnlyList<BuiltInInfo> BuiltIns { get; } =
    [
        new(ToolHeadersId, "Agent tool headers", "Bash(…), Read(…), Edit(…), Codex • Ran …: name bold blue, arguments light cyan", Blue),
        new(ToolResultsId, "Tool results", "⎿ / └ result lines in dim grey", Grey),
        new(DiffId, "Diff lines", "+ added blue, - removed orange, @@ hunks magenta (also numbered diff rows)", Orange),
        new(ErrorsId, "Errors and warnings", "error, failed, Exception, Traceback, fatal in bold orange; warning in yellow", Yellow),
        new(PathsId, "File paths", @"C:\…, /c/…, /usr/…, src/foo.cs, foo.py:12 in cyan", Cyan),
        new(DurationsId, "Durations and tokens", "37s, 1.2s, 416340 tokens, ↓ 375 tokens in teal", Teal),
        new(UrlsId, "URLs", "http(s):// links in light blue", LightBlue),
        new(SuccessId, "Success words", "passed, succeeded, done, ✓ in blue (not green)", Blue),
    ];

    private const string ToolNames =
        "Bash|BashOutput|PowerShell|Read|Write|Edit|MultiEdit|Update|Grep|Glob|Search|LS|List|WebFetch|Fetch|WebSearch|" +
        "Task|Agent|TodoWrite|NotebookEdit|NotebookRead|KillShell|KillBash|Skill|ExitPlanMode|" +
        @"apply_patch|shell|exec|update_plan|mcp__[\w-]+";

    // Optional leading bullet (Claude ⏺, Codex •, …); a wide bullet is followed by its continuation placeholder.
    private const string Bullet = @"^[ \t]*(?:[⏺●•∙◦*✻✶✳◆▶►]\uFFFF?[ \t]*)?";

    private const string ToolHeader = Bullet + "(?<name>" + ToolNames + @")(?<args>\(.*?)\s*$";
    private const string CodexHeader =
        @"^[ \t]*[•●]\uFFFF?[ \t]*(?<name>Ran|Edited|Explored|Added|Deleted|Read|Searched|Listed|Called|Updated Plan|Waited)\b(?<args>[ \t]+\S.*?)?\s*$";

    private const string ToolResult = @"^[ \t]*(?<r>[⎿└]\uFFFF?.*?)\s*$";

    private const string Hunk = @"^[ \t]*@@ .*@@";
    private const string NumberedAdded = @"^[ \t]*\d+[ \t]+\+";
    private const string NumberedRemoved = @"^[ \t]*\d+[ \t]+-(?!-)";
    private const string Added = @"^\+(?!\+\+)";
    private const string Removed = @"^-(?!--)";

    // "0 errors" / "Failed: 0" are counts, not problems.
    private const string NotZeroBefore = @"(?<!\b0[ \t])";
    private const string NotZeroAfter = @"(?!:?[ \t]+0\b)";
    private const string Errors = NotZeroBefore +
        @"(?:\b(?:[Ee]rrors?|ERRORS?|[Ff]ailed|FAILED|[Ff]ailures?|FAILURES?|[Ff]atal|FATAL|Traceback|panicked)\b|\b\w*Exception\b)" + NotZeroAfter;
    private const string Warnings = NotZeroBefore + @"\b(?:[Ww]arnings?|WARNINGS?|WARN|[Ww]arn)\b" + NotZeroAfter;

    private const string Urls = @"\b(?:https?|ftp|file)://[^\s<>""'`\uFFFF]*[^\s<>""'`\uFFFF.,;:!?)\]}]";

    private const string Success = @"\b(?:[Pp]assed|PASSED|PASS|[Ss]ucceeded|SUCCEEDED|[Ss]uccess(?:ful(?:ly)?)?|SUCCESS|[Dd]one|DONE)\b|[✓✔]";

    // Paths: only plausible ones (a drive, a leading slash with more segments, two or more
    // segments, or a known file extension), so prose like "and/or" or "e.g." stays plain.
    private const string KnownExt =
        "cs|csproj|sln|slnx|props|targets|xaml|resx|py|pyi|ipynb|js|mjs|cjs|ts|mts|tsx|jsx|json|jsonc|md|txt|ya?ml|toml|xml|html?|" +
        "css|scss|go|rs|java|kt|kts|c|h|cc|cpp|hpp|rb|php|sh|bash|zsh|ps1|psm1|psd1|bat|cmd|sql|lock|cfg|ini|conf|log|" +
        "swift|vue|svelte|dart|lua|ex|exs|gradle|tf|proto|graphql|csv|exe|dll|zip|png|jpg|svg|diff|patch";
    private const string Seg = @"[\w.@+~-]";
    private const string SegEnd = @"[\w@+~-]";
    private const string LineSuffix = @"(?::\d+){0,2}(?:\(\d+(?:,\d+)?\))?";
    private const string NoPathBefore = @"(?<![\w.~/\\:@+-])";
    private const string Paths =
        @"(?:\b[A-Za-z]:[\\/](?:" + Seg + @"+[\\/])*(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "/(?:" + Seg + "+/)+(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "/" + SegEnd + Seg + @"*\.(?:" + KnownExt + @")\b" +
        "|" + NoPathBefore + @"(?:~|\.{1,2})/(?:" + Seg + "+/)*(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "(?:" + Seg + "+/)+" + SegEnd + Seg + @"*\.[A-Za-z][A-Za-z0-9]{0,9}\b" +
        "|" + NoPathBefore + @"[A-Za-z_][\w.@+-]*/(?:[A-Za-z_.][\w.@+-]*/)+(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + SegEnd + Seg + @"*\.(?:" + KnownExt + @")\b" +
        "|" + NoPathBefore + SegEnd + Seg + @"*\.[A-Za-z]\w*(?=:\d)" +
        ")" + LineSuffix;

    private const string Durations =
        @"(?:[↑↓][ \t]*)?\b\d[\d,]*(?:\.\d+)?[kKmM]?[ \t]*tokens?\b" +
        @"|\b\d+(?:\.\d+)?(?:ms|s|m|h)\b(?:[ \t]+\d+(?:\.\d+)?(?:ms|s|m)\b){0,2}" +
        @"|\b\d+[ \t]+tool uses?\b";

    /// <summary>The compiled rules of one built-in group (see <see cref="BuiltIns"/>).</summary>
    public static IEnumerable<HighlightRule> CreateBuiltIn(string id) => id switch
    {
        ToolHeadersId =>
        [
            new(id, ToolHeader, HighlightStyle.Rgb(Blue, bold: true), group: "name"),
            new(id, ToolHeader, HighlightStyle.Rgb(LightCyan), group: "args"),
            new(id, CodexHeader, HighlightStyle.Rgb(Blue, bold: true), group: "name"),
            new(id, CodexHeader, HighlightStyle.Rgb(LightCyan), group: "args"),
        ],
        ToolResultsId => [new(id, ToolResult, HighlightStyle.Rgb(Grey), group: "r")],
        DiffId =>
        [
            new(id, Hunk, HighlightStyle.Rgb(Magenta), HighlightScope.Line),
            new(id, NumberedAdded, HighlightStyle.Rgb(Blue), HighlightScope.Line),
            new(id, NumberedRemoved, HighlightStyle.Rgb(Orange), HighlightScope.Line),
            new(id, Added, HighlightStyle.Rgb(Blue), HighlightScope.Line),
            new(id, Removed, HighlightStyle.Rgb(Orange), HighlightScope.Line),
        ],
        ErrorsId =>
        [
            new(id, Errors, HighlightStyle.Rgb(Orange, bold: true)),
            new(id, Warnings, HighlightStyle.Rgb(Yellow)),
        ],
        PathsId => [new(id, Paths, HighlightStyle.Rgb(Cyan))],
        DurationsId => [new(id, Durations, HighlightStyle.Rgb(Teal))],
        UrlsId => [new(id, Urls, HighlightStyle.Rgb(LightBlue))],
        SuccessId => [new(id, Success, HighlightStyle.Rgb(Blue))],
        _ => [],
    };

    // Evaluation order (first rule wins per column): specific shapes before generic tokens, and the
    // grey tool-result line last so words inside it (errors, paths, durations) keep their colors.
    private static readonly string[] EvaluationOrder =
        [ToolHeadersId, DiffId, ErrorsId, UrlsId, SuccessId, PathsId, DurationsId, ToolResultsId];

    /// <summary>
    /// Builds a rule set: custom rules first (so they override built-ins), then the enabled
    /// built-ins. Invalid custom rules are skipped. <paramref name="enabled"/> false = no rules.
    /// </summary>
    public static HighlightRuleSet Build(bool enabled, IEnumerable<string>? disabledBuiltIns, IEnumerable<CustomHighlightRule>? custom)
    {
        if (!enabled)
            return HighlightRuleSet.Empty;

        var disabled = new HashSet<string>(disabledBuiltIns ?? [], StringComparer.OrdinalIgnoreCase);
        var rules = new List<HighlightRule>();
        int n = 0;
        foreach (var c in custom ?? [])
        {
            n++;
            if (c == null || !c.Enabled || !TryValidatePattern(c.Pattern, out _) || !TryParseColor(c.Color, out var color))
                continue;
            rules.Add(new HighlightRule($"custom-{n}", c.Pattern, new HighlightStyle(color, c.Bold)));
        }

        foreach (var id in EvaluationOrder)
        {
            if (!disabled.Contains(id))
                rules.AddRange(CreateBuiltIn(id));
        }
        return rules.Count == 0 ? HighlightRuleSet.Empty : new HighlightRuleSet(rules);
    }

    /// <summary>Checks a custom rule pattern; <paramref name="error"/> is a user-facing message.</summary>
    public static bool TryValidatePattern(string? pattern, out string? error)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "The pattern is empty.";
            return false;
        }
        try
        {
            var regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            try
            {
                if (regex.Match("").Success)
                {
                    error = "The pattern matches empty text; it must match at least one character.";
                    return false;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Can't tell; the render-time timeout guards it anyway.
            }
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"Invalid regular expression: {ex.Message}";
            return false;
        }
    }

    /// <summary>Parses <c>#RRGGBB</c> (or <c>RRGGBB</c>).</summary>
    public static bool TryParseColor(string? text, out TerminalColor color)
    {
        color = TerminalColor.Default;
        var s = text?.Trim().TrimStart('#');
        if (s is not { Length: 6 } || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return false;
        color = new TerminalColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }
}
