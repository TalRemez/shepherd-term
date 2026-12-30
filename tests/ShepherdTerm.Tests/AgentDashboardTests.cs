using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class AgentDashboardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 15, 0, 0, TimeSpan.Zero);

    private static AgentDashboardPane Pane(string id, PaneActivity state, TimeSpan? ago, int order = 0, string? agent = "claude") => new()
    {
        PaneId = id,
        WorkspaceId = "w",
        SurfaceId = "s",
        WorkspaceName = "Work",
        PaneName = id,
        State = state,
        StateSince = ago is { } a ? Now - a : null,
        Agent = agent,
        HadAgent = true,
        Order = order,
    };

    [Fact]
    public void Build_NeedsYouFirst_LongestWaitingFirst_ThenWorking_ThenIdle()
    {
        var rows = AgentDashboard.Build(
        [
            Pane("idle-old", PaneActivity.Idle, TimeSpan.FromMinutes(50), 0),
            Pane("work-short", PaneActivity.Working, TimeSpan.FromMinutes(2), 1),
            Pane("need-short", PaneActivity.NeedsInput, TimeSpan.FromMinutes(1), 2),
            Pane("exited", PaneActivity.None, TimeSpan.FromMinutes(5), 3),
            Pane("work-long", PaneActivity.Working, TimeSpan.FromMinutes(12), 4),
            Pane("need-long", PaneActivity.NeedsInput, TimeSpan.FromMinutes(3), 5),
            Pane("idle-new", PaneActivity.Idle, TimeSpan.FromMinutes(1), 6),
        ], Now, TimeZoneInfo.Utc);

        rows.Select(r => r.PaneId).Should().Equal(
            "need-long", "need-short", "work-long", "work-short", "idle-new", "idle-old", "exited");
    }

    [Fact]
    public void Build_UnknownSince_SortsAfterKnownInSameState()
    {
        var rows = AgentDashboard.Build(
        [
            Pane("unknown", PaneActivity.NeedsInput, null, 0),
            Pane("known", PaneActivity.NeedsInput, TimeSpan.FromSeconds(10), 1),
        ], Now, TimeZoneInfo.Utc);

        rows.Select(r => r.PaneId).Should().Equal("known", "unknown");
    }

    [Fact]
    public void Build_PaneWithoutAgent_IsNotListed()
    {
        var plain = Pane("shell", PaneActivity.None, null, agent: null) with { HadAgent = false };
        var exited = Pane("exited", PaneActivity.None, null, agent: null) with { HadAgent = true };

        AgentDashboard.Build([plain, exited], Now).Select(r => r.PaneId).Should().Equal("exited");
    }

    [Theory]
    [InlineData(PaneActivity.NeedsInput, 180, "waiting for 3 min")]
    [InlineData(PaneActivity.NeedsInput, 20, "waiting for <1 min")]
    [InlineData(PaneActivity.Working, 720, "working for 12 min")]
    [InlineData(PaneActivity.Working, 3900, "working for 1 h 5 min")]
    [InlineData(PaneActivity.Working, 7200, "working for 2 h")]
    [InlineData(PaneActivity.Idle, 3480, "idle since 14:02")]
    [InlineData(PaneActivity.None, 600, "agent exited 14:50")]
    public void DurationText_WithFakeClock(PaneActivity state, int secondsAgo, string expected)
    {
        AgentDashboard.DurationText(state, Now.AddSeconds(-secondsAgo), Now, TimeZoneInfo.Utc).Should().Be(expected);
    }

    [Fact]
    public void DurationText_UnknownSince_StateOnly()
    {
        AgentDashboard.DurationText(PaneActivity.NeedsInput, null, Now).Should().Be("waiting");
        AgentDashboard.DurationText(PaneActivity.None, null, Now).Should().Be("no agent running");
    }

    [Fact]
    public void FormatDuration_Days()
    {
        AgentDashboard.FormatDuration(TimeSpan.FromHours(28)).Should().Be("1 d 4 h");
        AgentDashboard.FormatDuration(TimeSpan.FromDays(2)).Should().Be("2 d");
    }

    [Fact]
    public void HeaderText_CountsPerState()
    {
        var rows = AgentDashboard.Build(
        [
            Pane("a", PaneActivity.NeedsInput, TimeSpan.FromMinutes(1)),
            Pane("b", PaneActivity.NeedsInput, TimeSpan.FromMinutes(2)),
            Pane("c", PaneActivity.Working, TimeSpan.FromMinutes(1)),
            Pane("d", PaneActivity.Working, TimeSpan.FromMinutes(1)),
            Pane("e", PaneActivity.Working, TimeSpan.FromMinutes(1)),
            Pane("f", PaneActivity.Idle, TimeSpan.FromMinutes(1)),
            Pane("g", PaneActivity.None, TimeSpan.FromMinutes(1)),
        ], Now);

        AgentDashboard.HeaderText(rows).Should().Be("2 need you · 3 working · 1 idle");
        AgentDashboard.HeaderText([]).Should().Be("No agents running");
    }

    [Fact]
    public void ToRow_ShowsAgentSessionPrefixFolderAndBranch()
    {
        var pane = Pane("p", PaneActivity.Working, TimeSpan.FromMinutes(1), agent: "codex") with
        {
            SessionId = "0123456789abcdef",
            Folder = @"C:\Users\me\src\ShepherdTerm",
            GitBranch = "main",
            WorkspaceName = "Backend",
            PaneName = "Agent",
        };

        var row = AgentDashboard.ToRow(pane, Now);

        row.Location.Should().Be("Backend / Agent");
        row.AgentText.Should().Be("Codex · 01234567");
        row.Details.Should().Be(@"…\src\ShepherdTerm  ⎇ main");
    }

    [Fact]
    public void SameFolder_IgnoresCaseAndTrailingSeparator()
    {
        AgentDashboard.SameFolder(@"C:\Src\App\", @"c:\src\app").Should().BeTrue();
        AgentDashboard.SameFolder(@"C:\src\app", @"C:\src\other").Should().BeFalse();
        AgentDashboard.SameFolder(null, @"C:\src").Should().BeFalse();
    }

    [Fact]
    public void Settings_Defaults_AreOn()
    {
        var s = new ShepherdSettings();
        s.AgentDashboardButton.Should().BeTrue();
        s.AgentTimelinePersist.Should().BeTrue();
        s.AgentTimelineRetentionDays.Should().Be(14);
    }

    [Fact]
    public void Settings_OldFileWithoutKeys_KeepsDefaults()
    {
        var s = SettingsService.Deserialize("{\"fontSize\": 15, \"agentStatusEnabled\": true}", out var recovered);

        recovered.Should().BeFalse();
        s.FontSize.Should().Be(15);
        s.AgentDashboardButton.Should().BeTrue();
        s.AgentTimelinePersist.Should().BeTrue();
        s.AgentTimelineRetentionDays.Should().Be(14);
    }

    [Fact]
    public void Settings_SavedValues_RoundTrip()
    {
        var s = SettingsService.Deserialize(
            "{\"agentDashboardButton\": false, \"agentTimelinePersist\": false, \"agentTimelineRetentionDays\": 3}", out _);

        s.AgentDashboardButton.Should().BeFalse();
        s.AgentTimelinePersist.Should().BeFalse();
        s.AgentTimelineRetentionDays.Should().Be(3);
    }
}
