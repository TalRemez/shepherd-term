using System.Collections.Concurrent;
using ShepherdTerm.Core.Services.Search;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>"Search all panes": matching, grouping, regex timeout, cancellation, navigation.</summary>
[Collection("RealTimeTimers")]
public class PaneSearchTests
{
    private sealed class FakeNavigator : IPaneSearchNavigator
    {
        public List<PaneSearchHit> Visited { get; } = [];
        public void NavigateTo(PaneSearchHit hit) => Visited.Add(hit);
    }

    private static TerminalSession Pane(string text, int cols = 40, int rows = 4)
    {
        var s = Vt.New(cols, rows);
        s.Out(text);
        return s;
    }

    private static PaneSearchTarget Target(TerminalSession s, string ws, string pane, string surface = "s1") =>
        PaneSearchTarget.ForBuffer(s.Buffer, ws, "WS " + ws, surface, "Surface " + surface, pane, "Pane " + pane);

    private static PaneSearchController Controller(IReadOnlyList<PaneSearchTarget> targets, FakeNavigator? nav = null, PaneSearchSettings? settings = null) =>
        new(() => targets, nav ?? new FakeNavigator(), a => a(), settings ?? new PaneSearchSettings { Debounce = TimeSpan.FromMilliseconds(5) });

    private static async Task Run(PaneSearchController c, string query)
    {
        c.Query = query;
        await c.Current.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Search_FindsMatchesInEveryPane_GroupedByWorkspaceAndPane()
    {
        var a1 = Pane("build ok\r\nERROR one\r\nerror two");
        var a2 = Pane("nothing here");
        var b1 = Pane("an error\r\nfine");
        using var c = Controller([Target(a1, "A", "a1"), Target(a2, "A", "a2"), Target(b1, "B", "b1")]);

        await Run(c, "error");

        c.Groups.Select(g => g.WorkspaceId).Should().Equal("A", "B");
        c.Groups[0].Panes.Select(p => p.PaneId).Should().Equal(["a1"], "panes without matches are left out");
        c.Groups[0].Panes[0].MatchCount.Should().Be(2, "matching ignores case by default");
        c.Groups[0].MatchCount.Should().Be(2);
        c.Groups[1].Panes[0].MatchCount.Should().Be(1);
        c.TotalMatches.Should().Be(3);
        c.Status.Should().Be("3 matches in 2 panes");
        c.IsSearching.Should().BeFalse();
        c.Groups[0].Panes[0].Header.Should().Be("Surface s1 › Pane a1  (2)");
        c.Groups[0].Header.Should().Be("WS A  (2)");
    }

    [Fact]
    public async Task Search_ReportsLineColumnAndContext_IncludingScrollback()
    {
        var s = Pane("first match here\r\n2\r\n3\r\n4\r\n5\r\nlast", cols: 30, rows: 3);
        s.Buffer.ScrollbackCount.Should().Be(3);
        using var c = Controller([Target(s, "A", "p")]);

        await Run(c, "match");

        var hit = c.Groups.Single().Panes.Single().Hits.Single();
        hit.Line.Should().Be(0, "the oldest scrollback line is line 0");
        hit.ScrollbackCount.Should().Be(3);
        hit.Column.Should().Be(6);
        hit.Length.Should().Be(5);
        hit.Before.Should().Be("first ");
        hit.Match.Should().Be("match");
        hit.After.Should().Be(" here");
        hit.LineNumber.Should().Be(1);
    }

    [Fact]
    public async Task Search_ColumnsCountCells_ForWideCharacters()
    {
        var s = Pane("中文 needle");
        using var c = Controller([Target(s, "A", "p")]);

        await Run(c, "needle");

        var hit = c.Groups.Single().Panes.Single().Hits.Single();
        hit.Column.Should().Be(5, "two wide chars take four cells, then a space");
        hit.Before.Should().Be("中文 ", "the continuation placeholder isn't shown");
    }

    [Fact]
    public async Task CaseSensitiveAndRegexToggles_ChangeMatching()
    {
        var s = Pane("Error\r\nerror\r\nerrno 5");
        using var c = Controller([Target(s, "A", "p")]);

        await Run(c, "error");
        c.TotalMatches.Should().Be(2);

        c.CaseSensitive = true;
        await c.Current.WaitAsync(TimeSpan.FromSeconds(10));
        c.TotalMatches.Should().Be(1);

        c.CaseSensitive = false;
        c.UseRegex = true;
        await Run(c, "err(or|no)");
        c.TotalMatches.Should().Be(3);

        c.UseRegex = false;
        await c.Current.WaitAsync(TimeSpan.FromSeconds(10));
        c.TotalMatches.Should().Be(0, "without regex mode the pattern is literal text");
    }

    [Fact]
    public async Task InvalidRegex_ShowsErrorAndNoResults()
    {
        using var c = Controller([Target(Pane("x"), "A", "p")]);
        c.UseRegex = true;

        await Run(c, "(unclosed");

        c.Groups.Should().BeEmpty();
        c.Status.Should().StartWith("Invalid regex");
    }

    [Fact]
    public async Task CatastrophicRegex_TimesOutInsteadOfHanging()
    {
        var line = new string('a', 40) + "!";
        var s = Pane(line + "\r\nok", cols: 60);
        using var c = Controller([Target(s, "A", "p")], settings: new PaneSearchSettings
        {
            Debounce = TimeSpan.FromMilliseconds(5),
            RegexTimeout = TimeSpan.FromMilliseconds(20),
        });
        c.UseRegex = true;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Run(c, "(a+)+$");

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        c.Status.Should().Contain("timed out");
    }

    [Fact]
    public void Searcher_MarksTimedOutPane()
    {
        var text = new BufferTextCopy([new string('a', 40) + "!"], 0);
        var regex = PaneTextSearcher.BuildRegex(new PaneSearchOptions("(a+)+$", UseRegex: true), TimeSpan.FromMilliseconds(10), out _)!;

        var result = PaneTextSearcher.Search(new PaneSearchTarget { CopyText = () => text }, text, regex, 10);

        result.TimedOut.Should().BeTrue();
    }

    [Fact]
    public async Task PerPaneCap_KeepsTheNewestMatches()
    {
        var lines = Enumerable.Range(0, 30).Select(i => $"hit {i}");
        var s = Pane(string.Join("\r\n", lines), rows: 5);
        using var c = Controller([Target(s, "A", "p")], settings: new PaneSearchSettings { Debounce = TimeSpan.FromMilliseconds(5), MaxHitsPerPane = 10 });

        await Run(c, "hit");

        var pane = c.Groups.Single().Panes.Single();
        pane.Result.Truncated.Should().BeTrue();
        pane.Hits.Should().HaveCount(10);
        pane.Hits.Select(h => h.LineText).Should().Equal(Enumerable.Range(20, 10).Select(i => $"hit {i}"), "newest matches, in line order");
        pane.Header.Should().Contain("10+");
    }

    [Fact]
    public async Task QueryChangeDuringDebounce_SearchesOnlyTheLatestQuery()
    {
        int copies = 0;
        var s = Pane("alpha beta");
        var target = new PaneSearchTarget
        {
            WorkspaceId = "A", PaneId = "p",
            CopyText = () => { Interlocked.Increment(ref copies); return s.Buffer.CopyText(); },
        };
        using var c = Controller([target], settings: new PaneSearchSettings { Debounce = TimeSpan.FromMilliseconds(200) });

        c.Query = "alpha";
        var first = c.Current;
        c.Query = "beta";
        await c.Current.WaitAsync(TimeSpan.FromSeconds(10));
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        copies.Should().Be(1, "the first query was cancelled before its debounce ended");
        c.Groups.Single().Panes.Single().Hits.Single().Match.Should().Be("beta");
    }

    [Fact]
    public async Task QueryChangeMidSearch_DropsTheOldSearchsResults()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var slow = Pane("old new");
        var fast = Pane("old new");
        int slowCalls = 0;
        var slowTarget = new PaneSearchTarget
        {
            WorkspaceId = "A", PaneId = "slow",
            CopyText = () =>
            {
                if (Interlocked.Increment(ref slowCalls) == 1)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                return slow.Buffer.CopyText();
            },
        };
        var added = new ConcurrentQueue<string>();
        using var c = Controller([slowTarget, Target(fast, "B", "fast")]);
        c.ResultAdded += r => added.Enqueue(r.Hits[0].Match);

        c.Query = "old";
        var first = c.Current;
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        c.Query = "new";
        release.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await c.Current.WaitAsync(TimeSpan.FromSeconds(10));

        added.Should().OnlyContain(m => m == "new", "results of the cancelled search never reach the list");
        c.Groups.SelectMany(g => g.Panes).SelectMany(p => p.Hits).Should().OnlyContain(h => h.Match == "new");
        c.TotalMatches.Should().Be(2);
    }

    [Fact]
    public async Task ResultsStreamIn_OnePaneAtATime()
    {
        var targets = Enumerable.Range(0, 4).Select(i => Target(Pane($"needle {i}"), "A", $"p{i}")).ToList();
        var seenCounts = new List<int>();
        using var c = Controller(targets);
        c.ResultAdded += _ => seenCounts.Add(c.TotalMatches);

        await Run(c, "needle");

        seenCounts.Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task EmptyQuery_ClearsResults()
    {
        using var c = Controller([Target(Pane("abc"), "A", "p")]);
        await Run(c, "abc");
        c.Groups.Should().NotBeEmpty();

        await Run(c, "");

        c.Groups.Should().BeEmpty();
        c.Status.Should().BeEmpty();
    }

    [Fact]
    public async Task Navigate_HandsTheHitToTheNavigator()
    {
        var nav = new FakeNavigator();
        using var c = Controller([Target(Pane("go here"), "W", "P", surface: "S")], nav);
        await Run(c, "here");

        var hit = c.Groups.Single().Panes.Single().Hits.Single();
        c.Navigate(hit);

        nav.Visited.Should().ContainSingle();
        nav.Visited[0].WorkspaceId.Should().Be("W");
        nav.Visited[0].SurfaceId.Should().Be("S");
        nav.Visited[0].PaneId.Should().Be("P");
        nav.Visited[0].Column.Should().Be(3);
    }

    [Fact]
    public async Task CopyText_WaitsForTheSessionLock()
    {
        var s = Pane("locked");
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (s.SyncRoot)
            {
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        holder.Start();
        holding.Wait();

        var copy = Task.Run(() => s.Buffer.CopyText());
        (await Task.WhenAny(copy, Task.Delay(150))).Should().NotBeSameAs(copy, "the copy is taken under SyncRoot");

        release.Set();
        var result = await copy.WaitAsync(TimeSpan.FromSeconds(5));
        result.Lines[0].Should().Be("locked");
        holder.Join();
    }

    [Fact]
    public void CopyText_IsOneCharPerCell()
    {
        var s = Pane("中x");
        var copy = s.Buffer.CopyText();

        copy.Lines[0].Should().Be("中" + UrlDetector.WideContinuation + "x");
        copy.ScrollbackCount.Should().Be(0);
        copy.Lines.Should().HaveCount(4, "one string per screen row");
    }

    [Fact]
    public void Locator_FindsTheLineAgainAfterScrollbackShifted()
    {
        var hit = new PaneSearchHit { Line = 5, LineText = "target line" };
        var shifted = new BufferTextCopy(["a", "b", "target line", "c", "d", "e", "f"], 4);

        PaneSearchLocator.Locate(shifted, hit).Should().Be(2);
        PaneSearchLocator.Locate(new BufferTextCopy(["x", "y", "z", "w", "v", "target line"], 3), hit).Should().Be(5);
        PaneSearchLocator.Locate(new BufferTextCopy(["x"], 0), hit).Should().Be(0, "clamped when the line is gone");
    }
}
