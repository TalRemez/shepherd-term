using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Services.Search;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>In-pane search (PaneFind + highlights + RevealLine) and the search-all panel.</summary>
public class SearchViewTests
{
    private static TerminalSession Session(int cols = 60, int rows = 5)
    {
        var s = new TerminalSession("search-test", cols, rows) { DaemonWrite = _ => Task.CompletedTask, DaemonResize = (_, _) => Task.CompletedTask };
        return s;
    }

    [Fact]
    public void PaneFind_SearchesScrollbackAndScreen_InAbsoluteLines()
    {
        using var s = Session();
        var sb = new StringBuilder();
        for (int i = 0; i < 20; i++)
            sb.Append(i % 5 == 0 ? $"ERROR at {i}\r\n" : $"ok {i}\r\n");
        s.FeedOutput(Encoding.UTF8.GetBytes(sb.ToString()));

        var result = PaneFind.Search(s, new PaneSearchOptions("error"), TestContext.Current.CancellationToken);
        result.Error.Should().BeNull();
        result.Hits.Should().HaveCount(4, "case-insensitive by default, scrollback included");
        result.Hits.Select(h => h.AbsLine).Should().Equal(0, 5, 10, 15);
        result.Hits.Should().OnlyContain(h => h.Column == 0 && h.Length == 5);

        PaneFind.Search(s, new PaneSearchOptions("error", CaseSensitive: true), TestContext.Current.CancellationToken).Hits.Should().BeEmpty();
        PaneFind.Search(s, new PaneSearchOptions(@"at 1\d", UseRegex: true), TestContext.Current.CancellationToken).Hits.Select(h => h.AbsLine).Should().Equal(10, 15);
        PaneFind.Search(s, new PaneSearchOptions("(", UseRegex: true), TestContext.Current.CancellationToken).Error.Should().NotBeNull("invalid regex is reported, not thrown");
    }

    [Fact]
    public async Task PaneFind_DoesNotHoldTheLockWhileSearching()
    {
        using var s = Session();
        s.FeedOutput(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i} aaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n"))));
        // A catastrophic pattern hits the regex timeout; the buffer lock stays free meanwhile.
        var ct = TestContext.Current.CancellationToken;
        var task = Task.Run(() => PaneFind.Search(s, new PaneSearchOptions("(a+)+$x", UseRegex: true), ct), ct);
        await Task.Delay(20, ct);
        bool free = Monitor.TryEnter(s.SyncRoot, 100);
        if (free) Monitor.Exit(s.SyncRoot);
        free.Should().BeTrue();
        var done = await task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        done.TimedOut.Should().BeTrue("the user regex has a match timeout");
    }

    [AvaloniaFact]
    public void Highlights_FollowTheirLines_AndRevealScrollsBack()
    {
        using var h = new ViewHarness(BlockOptions.Off);
        h.Feed(ViewHarness.HideCursor + string.Concat(Enumerable.Range(0, 60).Select(i => $"row {i}\r\n")));
        h.Frame();
        var result = PaneFind.Search(h.Session, new PaneSearchOptions("row 7"));
        result.Hits.Should().HaveCount(1);
        var hit = result.Hits[0];

        h.View.SetSearchHighlights(result.Hits, 0);
        int row = h.View.RevealAbsLine(hit.AbsLine);
        var f = h.Frame();
        h.View.ScrollOffset.Should().BeLessThan(0, "line 7 is in the scrollback");
        row.Should().BeInRange(0, h.View.VisibleRows - 1);
        f.Backgrounds.Take(f.BackgroundCount).Count(r => r.Row == row).Should().Be(5, "'row 7' is highlighted cell by cell as the current match");

        // More output: the highlight stays on its text.
        h.Feed("more\r\nmore\r\n");
        h.View.RevealAbsLine(hit.AbsLine);
        h.Frame();
        h.View.Selection.ClearSelection();
        var line = h.Session.Buffer.CopyText();
        line.Lines[(int)(hit.AbsLine - h.Session.Buffer.LinesEvicted)].Should().StartWith("row 7");
    }

    [AvaloniaFact]
    public void RevealLine_HighlightsOneMatchAsCurrent()
    {
        using var h = new ViewHarness(BlockOptions.Off);
        h.Feed(ViewHarness.HideCursor + string.Concat(Enumerable.Range(0, 40).Select(i => $"row {i}\r\n")));
        h.Frame();
        int visRow = h.View.RevealLine(3, 0, 5);
        h.View.SearchHighlights.Should().ContainSingle();
        h.View.CurrentSearchHighlight.Should().Be(0);
        var f = h.Frame();
        visRow.Should().BeGreaterThanOrEqualTo(0);
        h.View.Session!.Buffer.CopyText().Lines[3].Should().StartWith("row 3");
        f.BackgroundCount.Should().BeGreaterThanOrEqualTo(5);
    }

    [AvaloniaFact]
    public void SearchBar_EnterGoesUp_ShiftEnterDown_EscCloses()
    {
        var bar = new SearchBar();
        var window = new Window { Content = new Panel { Children = { bar } } };
        window.Show();
        bar.IsVisible = true;
        int prev = 0, next = 0, close = 0, changed = 0;
        bar.PreviousRequested += () => prev++;
        bar.NextRequested += () => next++;
        bar.CloseRequested += () => close++;
        bar.QueryChanged += () => changed++;

        bar.FocusQuery();
        bar.Query = "abc";
        Dispatcher.UIThread.RunJobs();
        changed.Should().BeGreaterThan(0);
        bar.QueryBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        bar.QueryBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Shift });
        bar.QueryBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        (prev, next, close).Should().Be((1, 1, 1));
        bar.SetStatus("3/17");
        bar.CountText.Should().Be("3/17");
    }

    private sealed class RecordingNavigator : IPaneSearchNavigator
    {
        public List<PaneSearchHit> Hits { get; } = [];
        public void NavigateTo(PaneSearchHit hit) => Hits.Add(hit);
    }

    [AvaloniaFact]
    public async Task SearchAllPanel_GroupsResultsPerPane_AndNavigates()
    {
        using var a = Session();
        using var b = Session();
        a.FeedOutput(Encoding.UTF8.GetBytes("build ok\r\nwarning: x\r\n"));
        b.FeedOutput(Encoding.UTF8.GetBytes("warning: y\r\nwarning: z\r\n"));
        var targets = new List<PaneSearchTarget>
        {
            PaneSearchTarget.ForBuffer(a.Buffer, "w1", "Work", "s1", "Tab", "p1", "left"),
            PaneSearchTarget.ForBuffer(b.Buffer, "w1", "Work", "s1", "Tab", "p2", "right"),
        };
        var nav = new RecordingNavigator();
        using var controller = new PaneSearchController(() => targets, nav, action => Dispatcher.UIThread.Post(action),
            new PaneSearchSettings { Debounce = TimeSpan.Zero });
        var panel = new SearchAllPanel { Controller = controller };
        var window = new Window { Width = 600, Height = 500, Content = panel };
        window.Show();

        panel.QueryBox.Text = "warning";
        await controller.Current;
        for (int i = 0; i < 50 && panel.HitButtons.Count < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
            await controller.Current;
        }

        panel.HitButtons.Should().HaveCount(3);
        panel.GroupHeaders.Should().Contain(t => t.StartsWith("Work", StringComparison.Ordinal));
        panel.StatusText.Should().Contain("3");

        panel.HitButtons[0].RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        nav.Hits.Should().ContainSingle().Which.Match.Should().Be("warning");
    }
}
