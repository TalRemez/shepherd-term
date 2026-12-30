using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services.Search;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Search-all panel bindings, result navigation, and colors restored from a snapshot.</summary>
public class SessionFeaturesUiTests
{
    private const string Csi = "\x1b[";
    private const string HideCursor = "\x1b[?25l";

    private sealed class FakeNavigator : IPaneSearchNavigator
    {
        public List<PaneSearchHit> Visited { get; } = [];
        public void NavigateTo(PaneSearchHit hit) => Visited.Add(hit);
    }

    private static TerminalSession Pane(string text)
    {
        var s = new TerminalSession("p", 40, 4);
        s.FeedOutput(Encoding.UTF8.GetBytes(text));
        return s;
    }

    /// <summary>Runs queued dispatcher work (the controller posts results through the dispatcher).</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitAndPump(PaneSearchController c)
    {
        c.Current.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        Pump();
    }

    [Fact]
    public void SearchPanel_ShowsResultsGroupedByWorkspaceAndPane() => Sta.Run(() =>
    {
        var a1 = Pane("one error\r\ntwo error");
        var b1 = Pane("error here");
        var targets = new[]
        {
            PaneSearchTarget.ForBuffer(a1.Buffer, "A", "Alpha", "s", "Tab", "a1", "claude"),
            PaneSearchTarget.ForBuffer(b1.Buffer, "B", "Beta", "s", "Tab", "b1", "shell"),
        };
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var controller = new PaneSearchController(() => targets, new FakeNavigator(),
            a => dispatcher.BeginInvoke(a), new PaneSearchSettings { Debounce = TimeSpan.FromMilliseconds(5) });
        var panel = new SearchAllPanel { Controller = controller };

        panel.QueryBox.Text = "error";
        WaitAndPump(controller);

        panel.HitButtons.Should().HaveCount(3);
        panel.GroupHeaders.Should().ContainInOrder("Alpha  (2)", "Tab › claude  (2)", "Beta  (1)", "Tab › shell  (1)");
        panel.StatusText.Should().Be("3 matches in 2 panes");

        panel.QueryBox.Text = "";
        Pump();
        panel.HitButtons.Should().BeEmpty("clearing the query clears the results");
    });

    [Fact]
    public void SearchPanel_RegexToggleAndClick_NavigateToTheHit() => Sta.Run(() =>
    {
        var pane = Pane("id=42 ok\r\nid=7");
        var targets = new[] { PaneSearchTarget.ForBuffer(pane.Buffer, "W", "Work", "S", "Tab", "P", "pane") };
        var nav = new FakeNavigator();
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var controller = new PaneSearchController(() => targets, nav,
            a => dispatcher.BeginInvoke(a), new PaneSearchSettings { Debounce = TimeSpan.FromMilliseconds(5) });
        var panel = new SearchAllPanel { Controller = controller };

        panel.RegexToggle.IsChecked = true;
        panel.RegexToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        panel.QueryBox.Text = @"id=\d+";
        WaitAndPump(controller);

        panel.HitButtons.Should().HaveCount(2);
        panel.HitButtons[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        nav.Visited.Should().ContainSingle();
        nav.Visited[0].PaneId.Should().Be("P");
        nav.Visited[0].Match.Should().Be("id=7");
        nav.Visited[0].Line.Should().Be(1);
    });

    [Fact]
    public void RevealLine_ScrollsHistoryLineIntoViewAndHighlightsIt() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        var sb = new StringBuilder();
        for (int i = 0; i < 100; i++)
            sb.Append($"line {i}\r\n");
        h.Feed(HideCursor + sb);
        int scrollback = h.Session.Buffer.ScrollbackCount;
        scrollback.Should().BeGreaterThan(20);

        int visRow = h.Control.RevealLine(10, 0, 4);

        h.Control.ScrollOffsetForTests.Should().BeLessThan(0, "a history line needs scrolling back");
        visRow.Should().BeGreaterThanOrEqualTo(0);
        var px = h.Snapshot();
        var rect = h.CellRect(visRow, 0, 4, inset: 1);
        px.CountNear(rect, Color.FromRgb(0xFB, 0x92, 0x3C), 120).Should().BeGreaterThan(0, "the match uses the search highlight");
    });

    [Fact]
    public void RestoredSnapshot_RendersItsColors() => Sta.Run(() =>
    {
        var red = new TerminalColor(0x12, 0x34, 0xF0);
        var theme = new GhosttyTheme
        {
            Background = new TerminalColor(TerminalHarness.Bg.R, TerminalHarness.Bg.G, TerminalHarness.Bg.B),
            Foreground = new TerminalColor(TerminalHarness.Fg.R, TerminalHarness.Fg.G, TerminalHarness.Fg.B),
        };
        theme.Palette[1] = red;

        // Output captured in one session (e.g. the daemon), restored into the UI's session.
        var source = new TerminalSession("src", 120, 30);
        source.FeedOutput(Encoding.UTF8.GetBytes($"{HideCursor}{Csi}41m   {Csi}0m {Csi}48;2;0;200;100m   {Csi}0m"));
        var json = source.CreateBufferSnapshot().ToJson();

        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor);
        h.Session.RestoreBufferSnapshot(TerminalBufferSnapshot.FromJson(json)!);
        var px = h.Snapshot();

        var paletteRect = h.CellRect(0, 0, 3, inset: 1);
        px.CountNear(paletteRect, Color.FromRgb(red.R, red.G, red.B), 10).Should().Be(paletteRect.Width * paletteRect.Height,
            "a restored palette color is still resolved through the theme");
        var rgbRect = h.CellRect(0, 4, 3, inset: 1);
        px.CountNear(rgbRect, Color.FromRgb(0, 200, 100), 10).Should().Be(rgbRect.Width * rgbRect.Height, "truecolor survives restore");
    });
}
