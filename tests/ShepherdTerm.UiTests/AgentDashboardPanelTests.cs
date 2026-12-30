using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services;
using ShepherdTerm.ViewModels;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

public class AgentDashboardPanelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 15, 0, 0, TimeSpan.Zero);

    private sealed class FakeSource : IAgentDashboardSource
    {
        public List<AgentDashboardPane> Panes { get; } = [];
        public IReadOnlyList<AgentDashboardPane> Snapshot() => Panes.ToList();
    }

    private sealed class FakeNavigator : IAgentPaneNavigator
    {
        public List<AgentDashboardPane> Navigated { get; } = [];
        public List<AgentDashboardPane> Timelines { get; } = [];
        public List<string> Copied { get; } = [];
        public void Navigate(AgentDashboardPane pane) => Navigated.Add(pane);
        public void OpenTimeline(AgentDashboardPane pane) => Timelines.Add(pane);
        public void CopyText(string text) => Copied.Add(text);
    }

    private static AgentDashboardPane Pane(string id, string workspace, PaneActivity state, int minutesAgo, string? session = null) => new()
    {
        PaneId = id,
        WorkspaceId = "ws-" + workspace,
        SurfaceId = "tab-" + id,
        WorkspaceName = workspace,
        PaneName = "pane " + id,
        State = state,
        StateSince = Now.AddMinutes(-minutesAgo),
        Agent = "claude",
        SessionId = session,
        HadAgent = true,
    };

    private static (AgentDashboardPanel Panel, FakeSource Source, FakeNavigator Navigator) Create()
    {
        var source = new FakeSource();
        source.Panes.Add(Pane("idle", "Docs", PaneActivity.Idle, 30));
        source.Panes.Add(Pane("work", "API", PaneActivity.Working, 12));
        source.Panes.Add(Pane("wait", "Web", PaneActivity.NeedsInput, 3, session: "0123456789abcdef"));
        var navigator = new FakeNavigator();
        var vm = new AgentDashboardViewModel(source, navigator, p => $"claude --resume {p.SessionId}", () => Now, TimeZoneInfo.Utc);
        var panel = new AgentDashboardPanel(vm);
        vm.Refresh();
        panel.Measure(new Size(380, 600));
        panel.Arrange(new Rect(0, 0, 380, 600));
        panel.UpdateLayout();
        return (panel, source, navigator);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }

    [Fact]
    public void Rows_BindAndOrder_NeedsYouFirst()
    {
        Sta.Run(() =>
        {
            var (panel, _, _) = Create();

            panel.RowElements.Select(e => ((AgentDashboardRow)e.Tag).PaneId).Should().Equal("wait", "work", "idle");
            panel.HeaderText.Should().Be("1 need you · 1 working · 1 idle");
            var texts = Descendants<TextBlock>(panel.RowElements[0]).Select(t => t.Text).ToList();
            texts.Should().Contain("Web / pane wait");
            texts.Should().Contain(t => t.Contains("waiting for 3 min") && t.Contains("Claude · 01234567"));
            Descendants<ActivityBadge>(panel.RowElements[0]).Single().State.Should().Be(PaneActivity.NeedsInput);
        });
    }

    [Fact]
    public void Rows_Update_WhenStateChanges()
    {
        Sta.Run(() =>
        {
            var (panel, source, _) = Create();
            source.Panes[1] = source.Panes[1] with { State = PaneActivity.NeedsInput, StateSince = Now.AddMinutes(-10) };

            panel.ViewModel.Refresh().Should().BeTrue();

            panel.RowElements.Select(e => ((AgentDashboardRow)e.Tag).PaneId).Should().Equal("work", "wait", "idle");
            panel.HeaderText.Should().Be("2 need you · 1 idle");
            panel.ViewModel.Refresh().Should().BeFalse("nothing changed");
        });
    }

    [Fact]
    public void ClickingRow_NavigatesToThatPane()
    {
        Sta.Run(() =>
        {
            var (panel, _, navigator) = Create();

            var row = panel.RowElements[1];
            row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });

            navigator.Navigated.Should().ContainSingle();
            navigator.Navigated[0].Should().BeEquivalentTo(new { PaneId = "work", WorkspaceId = "ws-API", SurfaceId = "tab-work" });
        });
    }

    [Fact]
    public void EnterOnRow_NavigatesToThatPane()
    {
        Sta.Run(() =>
        {
            var (panel, _, navigator) = Create();
            var row = panel.RowElements[0];
            var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("t"));
            try
            {
                row.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });
            }
            finally
            {
                source.Dispose();
            }

            navigator.Navigated.Select(p => p.PaneId).Should().Equal("wait");
        });
    }

    [Fact]
    public void RowActions_OpenTimelineAndCopyResume()
    {
        Sta.Run(() =>
        {
            var (panel, _, navigator) = Create();
            var buttons = Descendants<Button>(panel.RowElements[0]).ToList();
            var timeline = buttons.Single(b => (string)b.ToolTip == "Open timeline");
            var resume = buttons.Single(b => b.ToolTip is string t && t.StartsWith("Copy resume command"));

            timeline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            navigator.Timelines.Select(p => p.PaneId).Should().Equal("wait");
            navigator.Copied.Should().Equal("claude --resume 0123456789abcdef");
            navigator.Navigated.Should().BeEmpty("action buttons don't also jump to the pane");
        });
    }

    [Fact]
    public void CopyResume_DisabledWithoutKnownSession()
    {
        Sta.Run(() =>
        {
            var (panel, _, navigator) = Create();
            var row = panel.RowElements.Single(e => ((AgentDashboardRow)e.Tag).PaneId == "work");
            var resume = Descendants<Button>(row).Single(b => (string)b.ToolTip == "No agent session known");

            resume.IsEnabled.Should().BeFalse();
            panel.ViewModel.CopyResumeCommand((AgentDashboardRow)row.Tag).Should().BeFalse();
            navigator.Copied.Should().BeEmpty();
        });
    }

    [Fact]
    public void Empty_ShowsHint()
    {
        Sta.Run(() =>
        {
            var vm = new AgentDashboardViewModel(new FakeSource(), new FakeNavigator(), utcNow: () => Now);
            var panel = new AgentDashboardPanel(vm);
            vm.Refresh();

            panel.RowElements.Should().BeEmpty();
            panel.HeaderText.Should().Be("No agents running");
        });
    }

    [Fact]
    public void TimelineWindow_NewestFirst_FiltersByType_CopiesText()
    {
        Sta.Run(() =>
        {
            var now = Now;
            var recorder = new AgentTimelineRecorder(() => now);
            recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
            now = now.AddSeconds(5);
            recorder.OnLocalInput("p1");
            now = now.AddSeconds(5);
            recorder.OnStateChanged("p1", PaneActivity.Working);
            recorder.OnNotification("other", "Elsewhere", null, question: false);

            var window = new ShepherdTerm.Views.AgentTimelineWindow(recorder, "p1", "Web / agent");
            try
            {
                window.Shown.Select(e => e.Kind).Should().Equal(
                    AgentTimelineEventKind.StateChanged, AgentTimelineEventKind.Answer, AgentTimelineEventKind.StateChanged);
                window.Shown[0].State.Should().Be(PaneActivity.Working);

                window.FilterIndex = 3; // Answers
                window.Shown.Should().ContainSingle().Which.Source.Should().Be(AgentTimelineSource.Input);
                window.CopyText().Should().Contain("✓  Answered (typed locally)");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
