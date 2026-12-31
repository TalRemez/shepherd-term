using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>The agent dashboard panel and the timeline window (port of the WPF AgentDashboardPanelTests).</summary>
public class DashboardTests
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

    private static (AgentDashboardPanel Panel, FakeSource Source, FakeNavigator Navigator, Window Window) Create()
    {
        var source = new FakeSource();
        source.Panes.Add(Pane("idle", "Docs", PaneActivity.Idle, 30));
        source.Panes.Add(Pane("work", "API", PaneActivity.Working, 12));
        source.Panes.Add(Pane("wait", "Web", PaneActivity.NeedsInput, 3, session: "0123456789abcdef"));
        var navigator = new FakeNavigator();
        var vm = new AgentDashboardViewModel(source, navigator, p => $"claude --resume {p.SessionId}", () => Now, TimeZoneInfo.Utc);
        var panel = new AgentDashboardPanel(vm);
        vm.Refresh();
        var window = new Window { Width = 380, Height = 600, Content = panel };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (panel, source, navigator, window);
    }

    private static IEnumerable<T> Descendants<T>(ILogical root) where T : class =>
        root.GetLogicalDescendants().OfType<T>();

    [AvaloniaFact]
    public void Rows_BindAndOrder_NeedsYouFirst()
    {
        var (panel, _, _, _) = Create();

        panel.RowElements.Select(e => ((AgentDashboardRow)e.Tag!).PaneId).Should().Equal("wait", "work", "idle");
        panel.HeaderText.Should().Be("1 need you · 1 working · 1 idle");
        var texts = Descendants<TextBlock>(panel.RowElements[0]).Select(t => t.Text).ToList();
        texts.Should().Contain("Web / pane wait");
        texts.Should().Contain(t => t != null && t.Contains("waiting for 3 min") && t.Contains("Claude · 01234567"));
        Descendants<ActivityBadge>(panel.RowElements[0]).Single().State.Should().Be(PaneActivity.NeedsInput);
    }

    [AvaloniaFact]
    public void Status_IsNeverColorOnly_GlyphWordsAndNames()
    {
        var (panel, _, _, _) = Create();

        // Needs you: "!" on the badge plus the state in words; working: the spinner glyph.
        var waiting = panel.RowElements[0];
        Descendants<ActivityBadge>(waiting).Single().GlyphText.Should().Be("!");
        Descendants<TextBlock>(waiting).Should().Contain(t => t.Text != null && t.Text.StartsWith("Needs you"));
        AutomationProperties.GetName(waiting).Should().StartWith("Needs you: Web / pane wait");
        var working = panel.RowElements[1];
        Descendants<ActivityBadge>(working).Single().GlyphText.Should().BeOneOf(ActivityVisualSettings.WorkingSpinner, ActivityVisualSettings.WorkingStatic);
        Descendants<TextBlock>(working).Should().Contain(t => t.Text != null && t.Text.StartsWith("Working"));
        AutomationProperties.GetName(panel).Should().Be("Agent dashboard");
    }

    [AvaloniaFact]
    public void Rows_Update_WhenStateChanges()
    {
        var (panel, source, _, _) = Create();
        source.Panes[1] = source.Panes[1] with { State = PaneActivity.NeedsInput, StateSince = Now.AddMinutes(-10) };

        panel.ViewModel.Refresh().Should().BeTrue();

        panel.RowElements.Select(e => ((AgentDashboardRow)e.Tag!).PaneId).Should().Equal("work", "wait", "idle");
        panel.HeaderText.Should().Be("2 need you · 1 idle");
        panel.ViewModel.Refresh().Should().BeFalse("nothing changed");
    }

    [AvaloniaFact]
    public void ClickingRow_NavigatesToThatPane()
    {
        var (panel, _, navigator, window) = Create();
        var row = panel.RowElements[1];
        var point = row.TranslatePoint(new Point(60, 12), window)!.Value;

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);

        navigator.Navigated.Should().ContainSingle();
        navigator.Navigated[0].Should().BeEquivalentTo(new { PaneId = "work", WorkspaceId = "ws-API", SurfaceId = "tab-work" });
    }

    [AvaloniaFact]
    public void EnterOnRow_NavigatesToThatPane()
    {
        var (panel, _, navigator, window) = Create();
        panel.RowElements[0].Focus();

        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

        navigator.Navigated.Select(p => p.PaneId).Should().Equal("wait");
    }

    [AvaloniaFact]
    public void RowActions_OpenTimelineAndCopyResume()
    {
        var (panel, _, navigator, _) = Create();
        var buttons = Descendants<Button>(panel.RowElements[0]).ToList();
        var timeline = buttons.Single(b => (string?)ToolTip.GetTip(b) == "Open timeline");
        var resume = buttons.Single(b => ToolTip.GetTip(b) is string t && t.StartsWith("Copy resume command"));

        timeline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        navigator.Timelines.Select(p => p.PaneId).Should().Equal("wait");
        navigator.Copied.Should().Equal("claude --resume 0123456789abcdef");
        navigator.Navigated.Should().BeEmpty("action buttons don't also jump to the pane");
    }

    [AvaloniaFact]
    public void CopyResume_DisabledWithoutKnownSession()
    {
        var (panel, _, navigator, _) = Create();
        var row = panel.RowElements.Single(e => ((AgentDashboardRow)e.Tag!).PaneId == "work");
        var resume = Descendants<Button>(row).Single(b => (string?)ToolTip.GetTip(b) == "No agent session known");

        resume.IsEnabled.Should().BeFalse();
        panel.ViewModel.CopyResumeCommand((AgentDashboardRow)row.Tag!).Should().BeFalse();
        navigator.Copied.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Empty_ShowsHint()
    {
        var vm = new AgentDashboardViewModel(new FakeSource(), new FakeNavigator(), utcNow: () => Now);
        var panel = new AgentDashboardPanel(vm);
        vm.Refresh();

        panel.RowElements.Should().BeEmpty();
        panel.HeaderText.Should().Be("No agents running");
    }

    [AvaloniaFact]
    public void TimelineWindow_NewestFirst_FiltersByType_CopiesText()
    {
        var now = Now;
        var recorder = new AgentTimelineRecorder(() => now);
        recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        now = now.AddSeconds(5);
        recorder.OnLocalInput("p1");
        now = now.AddSeconds(5);
        recorder.OnStateChanged("p1", PaneActivity.Working);
        recorder.OnNotification("other", "Elsewhere", null, question: false);

        var window = new AgentTimelineWindow(recorder, "p1", "Web / agent");
        try
        {
            window.Show();
            window.Shown.Select(e => e.Kind).Should().Equal(
                AgentTimelineEventKind.StateChanged, AgentTimelineEventKind.Answer, AgentTimelineEventKind.StateChanged);
            window.Shown[0].State.Should().Be(PaneActivity.Working);
            window.RowElements.Should().HaveCount(3);
            AutomationProperties.GetName(window.RowElements[0]).Should().NotBeNullOrEmpty("each row names its event type and summary");

            window.FilterIndex = 3; // Answers
            window.Shown.Should().ContainSingle().Which.Source.Should().Be(AgentTimelineSource.Input);
            window.CopyText().Should().Contain("✓  Answered (typed locally)");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TimelineWindow_UpdatesLive_ForItsPaneOnly()
    {
        var recorder = new AgentTimelineRecorder(() => Now);
        var window = new AgentTimelineWindow(recorder, "p1", "Web / agent");
        try
        {
            window.Show();
            window.Shown.Should().BeEmpty();

            recorder.OnNotification("p2", "Elsewhere", null, question: false);
            recorder.OnNotification("p1", "Build done", "All green", question: false);
            Dispatcher.UIThread.RunJobs();

            window.Shown.Should().ContainSingle().Which.Kind.Should().Be(AgentTimelineEventKind.Notification);
        }
        finally
        {
            window.Close();
        }
    }
}
