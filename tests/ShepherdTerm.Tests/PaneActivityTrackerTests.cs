using System.Text;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Every transition of the agent status state machine, with a fake clock.</summary>
public class PaneActivityTrackerTests
{
    private const string Pane = "pane-1";

    private sealed class Harness
    {
        public DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public PaneActivityOptions Options = new();
        public PaneActivityTracker Tracker { get; }
        public List<(string Pane, PaneActivityInfo Info)> Changes { get; } = [];

        public Harness()
        {
            Tracker = new PaneActivityTracker(() => Now, () => Options);
            Tracker.StateChanged += (pane, info) => Changes.Add((pane, info));
        }

        public PaneActivity State(string pane = Pane)
        {
            Tracker.Tick();
            return Tracker.GetState(pane);
        }

        public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds);

        /// <summary>A pane that showed agent signs (an explicit report that then timed out would be slower).</summary>
        public void MakeAgentPane(string pane = Pane) => Tracker.SetProcessHints(pane, agentDetected: true, hasChild: true);
    }

    [Fact]
    public void UnknownPane_IsNone()
    {
        new Harness().State("nope").Should().Be(PaneActivity.None);
    }

    [Fact]
    public void Output_InAgentPane_IsWorking()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnOutput(Pane, 2000);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void Silence_InAgentPane_BecomesIdle()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnOutput(Pane, 2000);
        h.State().Should().Be(PaneActivity.Working);

        h.Advance(2.9);
        h.State().Should().Be(PaneActivity.Working);
        h.Advance(0.2);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void PlainShell_OutputAndSilence_StaysNone()
    {
        var h = new Harness();
        h.Tracker.OnOutput(Pane, 5000);
        h.State().Should().Be(PaneActivity.None, "plain shells are not decorated");
        h.Advance(10);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void ChildProcessWithOutput_IsWorking_ButSilenceIsNoneNotIdle()
    {
        var h = new Harness();
        h.Tracker.SetProcessHints(Pane, agentDetected: false, hasChild: true);
        h.Tracker.OnOutput(Pane, 5000);
        h.State().Should().Be(PaneActivity.Working);
        h.Advance(5);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void WorkingWindow_IsConfigurable()
    {
        var h = new Harness { Options = new PaneActivityOptions { WorkingWindow = TimeSpan.FromSeconds(10) } };
        h.MakeAgentPane();
        h.Tracker.OnOutput(Pane, 2000);
        h.Advance(8);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void Notification_MakesNeedsInput_AndAgentPane()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void NeedsInput_ClearedByLocalInput_ThenIdle()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);

        h.Tracker.OnLocalInput(Pane);
        h.State().Should().Be(PaneActivity.Idle, "a pane that raised a notification is an agent pane");
    }

    [Fact]
    public void NeedsInput_ClearedByAnswerDelivered()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.Tracker.OnAnswerDelivered(Pane);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void NeedsInput_OutlivesOutput()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.Tracker.OnOutput(Pane, 5000);
        h.State().Should().Be(PaneActivity.NeedsInput, "an agent redrawing its question still waits for the user");
        h.Advance(3600);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void PromptMarker_ClearsNeedsInputAndWorking_ToNone()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.Tracker.OnOutput(Pane, 5000);
        h.Tracker.OnPromptDrawn(Pane);
        h.State().Should().Be(PaneActivity.None, "the agent exited: back at the shell prompt");
    }

    [Fact]
    public void PromptMarker_KeepsExplicitIdle()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Idle);
        h.Tracker.OnPromptDrawn(Pane);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void PromptMarker_ThenShellOutput_StaysNone()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Tracker.OnPromptDrawn(Pane);
        h.Tracker.OnOutput(Pane, 3000);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void ExplicitReport_WinsOverHeuristics()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.Report(Pane, PaneActivity.Idle);
        h.Tracker.OnOutput(Pane, 5000);
        h.State().Should().Be(PaneActivity.Idle, "the hook said idle; output alone doesn't override it");

        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Advance(60);
        h.State().Should().Be(PaneActivity.Working, "working until the next report even without output");
    }

    [Fact]
    public void ExplicitReport_TimesOutAfterTenMinutesWithoutOutput()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Advance(9 * 60);
        h.State().Should().Be(PaneActivity.Working);
        h.Advance(61);
        h.State().Should().Be(PaneActivity.Idle, "falls back to heuristics: an agent pane, quiet");
    }

    [Fact]
    public void ExplicitReport_TimeoutCountsFromLastOutput()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Advance(9 * 60);
        h.Tracker.OnOutput(Pane, 4000);
        h.Advance(9 * 60);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void ExplicitNeedsInput_SurvivesTimeout_UntilAnswered()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.NeedsInput);
        h.Advance(30 * 60);
        h.State().Should().Be(PaneActivity.NeedsInput, "the user may be away longer than the timeout");
        h.Tracker.OnLocalInput(Pane);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void ExplicitWorking_ClearsPendingAttention()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void AttentionAfterExplicitWorking_IsNeedsInput()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Tracker.OnAttention(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void ExplicitClear_FallsBackToHeuristics()
    {
        var h = new Harness();
        h.Tracker.Report(Pane, PaneActivity.Working);
        h.Tracker.Report(Pane, null);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void EchoOfLocalTyping_IsNotWork()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnLocalInput(Pane);
        h.Advance(0.05);
        h.Tracker.OnOutput(Pane, 40);
        h.State().Should().Be(PaneActivity.Idle, "the echo of a keystroke is not the agent working");
    }

    [Fact]
    public void LargeOutputAfterTyping_IsWork()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnLocalInput(Pane);
        h.Advance(0.05);
        h.Tracker.OnOutput(Pane, 20_000);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void OutputLaterThanEchoWindow_IsWork()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnLocalInput(Pane);
        h.Advance(0.4);
        h.Tracker.OnOutput(Pane, 40);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void EchoBudget_IsConsumed()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnLocalInput(Pane);
        for (int i = 0; i < 20; i++)
            h.Tracker.OnOutput(Pane, 100);
        h.State().Should().Be(PaneActivity.Working, "much more than one keystroke's echo");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Progress_ActiveStates_AreWorking(int state)
    {
        var h = new Harness();
        h.Tracker.OnProgress(Pane, state);
        h.Advance(60);
        h.State().Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void Progress_Removed_IsIdleAgentPane()
    {
        var h = new Harness();
        h.Tracker.OnProgress(Pane, 3);
        h.Tracker.OnProgress(Pane, 0);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void Progress_FromOsc94_ReachesTheSession()
    {
        var session = new TerminalSession("p");
        var seen = new List<(int, int)>();
        session.ProgressChanged += (s, p) => seen.Add((s, p));
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]9;4;3;0\u0007x\u001b]9;4;1;42\u001b\\\u001b]9;4;0\u0007"));
        seen.Should().Equal((3, 0), (1, 42), (0, 0));
    }

    [Fact]
    public void Osc94_IsNotANotification()
    {
        var session = new TerminalSession("p");
        var notified = false;
        session.NotificationReceived += (_, _, _) => notified = true;
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]9;4;3;0\u0007"));
        notified.Should().BeFalse();
    }

    [Fact]
    public void PromptDrawn_IsRaisedBySession()
    {
        var session = new TerminalSession("p");
        var prompts = 0;
        session.PromptDrawn += () => prompts++;
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]133;A\u0007$ \u001b]9;9;\"C:\\\\x\"\u0007"));
        prompts.Should().Be(2);
    }

    [Fact]
    public void Bell_FromUnfocusedPane_NeedsInput()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void Bell_FromFocusedPane_IsIgnored()
    {
        var h = new Harness();
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void Bell_FromFocusedPane_WhileShepherdTermInactive_NeedsInput()
    {
        var h = new Harness();
        h.Tracker.SetFocus(Pane, appActive: false);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void Bell_WhenSettingOff_IsIgnored()
    {
        var h = new Harness { Options = new PaneActivityOptions { BellMeansAttention = false } };
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void Attention_IsUnacknowledged_UntilThePaneIsFocused()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnAttention(Pane);
        h.Tracker.Tick();
        h.Tracker.GetInfo(Pane).NeedsAttention.Should().BeTrue();

        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.Tick();
        var info = h.Tracker.GetInfo(Pane);
        info.State.Should().Be(PaneActivity.NeedsInput, "focusing acknowledges; it still needs input");
        info.NeedsAttention.Should().BeFalse();
    }

    [Fact]
    public void Attention_OnFocusedPane_InActiveApp_IsAcknowledgedRightAway()
    {
        var h = new Harness();
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnAttention(Pane);
        h.Tracker.Tick();
        h.Tracker.GetInfo(Pane).NeedsAttention.Should().BeFalse();
    }

    [Fact]
    public void StateChanged_FiresOnlyOnChange()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnOutput(Pane, 2000);
        h.Tracker.Tick();
        for (int i = 0; i < 50; i++)
        {
            h.Tracker.OnOutput(Pane, 2000);
            h.Tracker.Tick();
        }
        h.Changes.Should().ContainSingle().Which.Info.State.Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void Output_DoesNotRaiseEvents_WithoutTick()
    {
        var h = new Harness();
        h.MakeAgentPane();
        h.Tracker.OnOutput(Pane, 2000);
        h.Changes.Should().BeEmpty("output only updates fields; publishing is coalesced into Tick");
    }

    [Fact]
    public void ClosedPane_IsRemoved_AndPublishesNone()
    {
        var h = new Harness();
        h.Tracker.OnAttention(Pane);
        h.Tracker.Tick();
        h.Tracker.RemovePane(Pane);
        h.Tracker.KnownPanes.Should().NotContain(Pane);
        h.Tracker.GetState(Pane).Should().Be(PaneActivity.None);
        h.Changes.Last().Should().Be((Pane, default(PaneActivityInfo)));
    }

    [Theory]
    [InlineData(new[] { PaneActivity.Idle, PaneActivity.Working, PaneActivity.NeedsInput, PaneActivity.None }, PaneActivity.NeedsInput)]
    [InlineData(new[] { PaneActivity.Idle, PaneActivity.Working, PaneActivity.None }, PaneActivity.Working)]
    [InlineData(new[] { PaneActivity.None, PaneActivity.Idle }, PaneActivity.Idle)]
    [InlineData(new[] { PaneActivity.None }, PaneActivity.None)]
    [InlineData(new PaneActivity[0], PaneActivity.None)]
    public void Aggregate_WorstWins(PaneActivity[] states, PaneActivity expected)
    {
        PaneActivityTracker.Aggregate(states).Should().Be(expected);
    }

    [Fact]
    public void Describe_CountsForTooltip()
    {
        PaneActivityTracker.Describe(2, 1, 1).Should().Be("2 panes need you · 1 working · 1 idle");
        PaneActivityTracker.Describe(1, 0, 3).Should().Be("1 pane needs you · 3 idle");
        PaneActivityTracker.Describe(0, 0, 0).Should().BeEmpty();
    }

    [Theory]
    [InlineData("working", PaneActivity.Working)]
    [InlineData("IDLE", PaneActivity.Idle)]
    [InlineData("needs-input", PaneActivity.NeedsInput)]
    [InlineData("needs_input", PaneActivity.NeedsInput)]
    [InlineData(" clear ", null)]
    public void TryParseReport_KnownValues(string text, PaneActivity? expected)
    {
        PaneActivityTracker.TryParseReport(text, out var state).Should().BeTrue();
        state.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("sleeping")]
    public void TryParseReport_Unknown_IsFalse(string? text)
    {
        PaneActivityTracker.TryParseReport(text, out _).Should().BeFalse();
    }

    [Fact]
    public void HandleStateCommand_ReportsAndPublishes()
    {
        var h = new Harness();
        var reply = h.Tracker.HandleStateCommand(new Dictionary<string, string> { ["state"] = "working", ["paneId"] = Pane });
        reply.Should().Contain("\"ok\":true").And.Contain("\"state\":\"working\"");
        h.Tracker.GetState(Pane).Should().Be(PaneActivity.Working, "published right away, no timer needed");
    }

    [Fact]
    public void HandleStateCommand_UnknownPane_IsError()
    {
        var h = new Harness();
        var reply = h.Tracker.HandleStateCommand(new Dictionary<string, string> { ["state"] = "idle", ["paneId"] = "ghost" }, _ => false);
        reply.Should().Contain("error").And.Contain("ghost");
        h.Tracker.KnownPanes.Should().BeEmpty();
    }

    [Fact]
    public void HandleStateCommand_BadState_IsError()
    {
        var h = new Harness();
        h.Tracker.HandleStateCommand(new Dictionary<string, string> { ["state"] = "nap", ["paneId"] = Pane })
            .Should().Contain("Unknown state");
    }

    [Fact]
    public async Task ThreadSafety_ConcurrentOutputAndTicks()
    {
        var h = new Harness();
        h.MakeAgentPane();
        var writers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            for (int n = 0; n < 5000; n++)
                h.Tracker.OnOutput($"pane-{i}", 100);
        })).ToArray();
        for (int n = 0; n < 200; n++)
            h.Tracker.Tick();
        await Task.WhenAll(writers);
        h.Tracker.Tick();
        h.Tracker.KnownPanes.Should().BeEquivalentTo("pane-0", "pane-1", "pane-2", "pane-3");
    }
}

/// <summary>Status color presets and the "everything on by default" settings.</summary>
public class AgentStatusSettingsTests
{
    [Fact]
    public void Defaults_AreAllOn_WithBlueBlackRed()
    {
        var s = new ShepherdSettings();
        s.AgentStatusEnabled.Should().BeTrue();
        s.AgentStatusGlyphs.Should().BeTrue();
        s.AgentStatusPulse.Should().BeTrue();
        s.AgentStatusFlashWorkspaces.Should().BeTrue();
        s.AgentStatusFlashTaskbar.Should().BeTrue();
        s.AgentStatusPopWindow.Should().BeTrue();
        s.AgentStatusBellMeansAttention.Should().BeTrue();
        s.AgentStatusTabDots.Should().BeTrue();
        s.AgentStatusBarCounts.Should().BeTrue();
        s.AgentStatusPreset.Should().Be("Default");
        (s.AgentStatusWorkingColor, s.AgentStatusIdleColor, s.AgentStatusNeedsInputColor)
            .Should().Be(("#FF3B82F6", "#FF111827", "#FFEF4444"));
    }

    [Fact]
    public void OldSettingsFile_WithoutTheNewKeys_GetsThemOn()
    {
        // A settings.json written before agent status existed (and one that turned other bools off).
        const string json = """{ "fontFamily": "Consolas", "bellSound": false, "teamsAway": false }""";
        var s = SettingsService.Deserialize(json, out var recovered);
        recovered.Should().BeFalse();
        s.FontFamily.Should().Be("Consolas");
        s.AgentStatusEnabled.Should().BeTrue();
        s.AgentStatusGlyphs.Should().BeTrue();
        s.AgentStatusPulse.Should().BeTrue();
        s.AgentStatusFlashWorkspaces.Should().BeTrue();
        s.AgentStatusFlashTaskbar.Should().BeTrue();
        s.AgentStatusPopWindow.Should().BeTrue();
        s.AgentStatusBellMeansAttention.Should().BeTrue();
        s.AgentStatusTabDots.Should().BeTrue();
        s.AgentStatusBarCounts.Should().BeTrue();
        s.AgentStatusPreset.Should().Be(AgentStatusColors.DefaultPreset);
    }

    [Fact]
    public void Presets_HaveTheChosenColors()
    {
        AgentStatusColors.Default.Should().Be(new AgentStatusColorSet("#FF3B82F6", "#FF111827", "#FFEF4444"));
        AgentStatusColors.ColorBlind.Should().Be(new AgentStatusColorSet("#FF3B82F6", "#FF9CA3AF", "#FFFACC15"));
        AgentStatusColors.Presets.Select(p => p.Label).Should().Equal(
            "Default (blue / black / red)", "Color-blind friendly (blue / grey / yellow)", "Custom");
    }

    [Fact]
    public void Resolve_PresetWins_CustomUsesIndividualColors()
    {
        var s = new ShepherdSettings { AgentStatusPreset = "ColorBlind", AgentStatusNeedsInputColor = "#FF00FF00" };
        AgentStatusColors.Resolve(s).Should().Be(AgentStatusColors.ColorBlind);

        s.AgentStatusPreset = "Custom";
        AgentStatusColors.Resolve(s).NeedsInput.Should().Be("#FF00FF00");

        s.AgentStatusWorkingColor = "not a color";
        AgentStatusColors.Resolve(s).Working.Should().Be(AgentStatusColors.Default.Working);
    }
}
