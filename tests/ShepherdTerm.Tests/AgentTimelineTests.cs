using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class AgentTimelineTests
{
    private DateTimeOffset _now = new(2026, 12, 29, 14, 0, 0, TimeSpan.Zero);
    private readonly AgentTimelineRecorder _recorder;

    public AgentTimelineTests()
    {
        _recorder = new AgentTimelineRecorder(() => _now);
    }

    private void Advance(double seconds) => _now = _now.AddSeconds(seconds);

    private AgentTimelineEvent Latest(string pane = "p1") => _recorder.Events(pane)[0];

    // ── State changes and their sources ─────────────────────────

    [Fact]
    public void StateChanged_AfterHookSignal_SourceIsHook()
    {
        _recorder.NoteSignal("p1", AgentTimelineSource.Hook);
        Advance(0.4);
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        Latest().Should().BeEquivalentTo(new { Kind = AgentTimelineEventKind.StateChanged, State = PaneActivity.Working, Source = "hook" });
    }

    [Fact]
    public void StateChanged_NoRecentSignal_InfersBellOutputPrompt()
    {
        _recorder.OnStateChanged("p1", PaneActivity.Working);
        Latest().Source.Should().Be(AgentTimelineSource.Output);
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        Latest().Source.Should().Be(AgentTimelineSource.Bell);
        _recorder.OnStateChanged("p1", PaneActivity.None);
        Latest().Source.Should().Be(AgentTimelineSource.Prompt);
        Latest().Summary.Should().Be("No agent (shell prompt)");
    }

    [Fact]
    public void StateChanged_SignalOlderThanWindow_IsIgnored()
    {
        _recorder.NoteSignal("p1", AgentTimelineSource.Teams);
        Advance(AgentTimelineRecorder.SignalWindow.TotalSeconds + 1);
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        Latest().Source.Should().Be(AgentTimelineSource.Output);
    }

    [Fact]
    public void StateChanged_SameState_RecordedOnce()
    {
        _recorder.OnStateChanged("p1", PaneActivity.Working);
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        _recorder.Events("p1").Should().HaveCount(1);
    }

    [Fact]
    public void StateChanged_NoneForPaneThatNeverHadAgent_NotRecorded()
    {
        _recorder.OnStateChanged("shell", PaneActivity.None);

        _recorder.Events("shell").Should().BeEmpty();
    }

    [Fact]
    public void Summary_TracksStateSince()
    {
        _recorder.OnStateChanged("p1", PaneActivity.Working);
        var start = _now;
        Advance(30);

        _recorder.Summary("p1").Should().BeEquivalentTo(new { State = PaneActivity.Working, StateSince = (DateTimeOffset?)start, HadAgent = true });
    }

    // ── Notifications, questions, Teams ─────────────────────────

    [Fact]
    public void Notification_IsCleanedTruncatedAndBecomesLastMessage()
    {
        var body = "line one\nline\ttwo " + new string('x', 400);
        _recorder.OnNotification("p1", "Build\u001b[31m done", body, question: false);

        var e = Latest();
        e.Kind.Should().Be(AgentTimelineEventKind.Notification);
        e.Title.Should().Be("Build [31m done");
        e.Detail!.Length.Should().BeLessThanOrEqualTo(AgentTimelineText.MaxDetailLength);
        e.Detail.Should().StartWith("line one line two x").And.EndWith("…");
        _recorder.Summary("p1")!.LastMessage.Should().StartWith("Build [31m done: line one");
    }

    [Fact]
    public void Notification_SecretsAndUrlQueriesAreRedacted()
    {
        _recorder.OnNotification("p1", "Deploy", "token=abc123secret see https://prod.example.com/workflows/x?sig=SIGNATURE", question: false);

        var detail = Latest().Detail!;
        detail.Should().NotContain("abc123secret").And.NotContain("SIGNATURE").And.NotContain("/workflows");
        detail.Should().Contain("https://prod.example.com/…");
    }

    [Fact]
    public void Question_RecordedAsQuestion_ThenNotificationIsSignalForNeedsYou()
    {
        _recorder.OnNotification("p1", "Claude Code", "Allow edit?", question: true);
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);

        var events = _recorder.Events("p1");
        events[1].Kind.Should().Be(AgentTimelineEventKind.Question);
        events[0].Source.Should().Be(AgentTimelineSource.Notification);
    }

    [Fact]
    public void TeamsQuestion_PendingUntilAnsweredFromTeams()
    {
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnTeamsQuestion("p1");
        _recorder.Summary("p1")!.TeamsQuestionPending.Should().BeTrue();

        _recorder.OnTeamsAnswer("p1", length: 12);

        var answer = Latest();
        answer.Kind.Should().Be(AgentTimelineEventKind.Answer);
        answer.Source.Should().Be(AgentTimelineSource.Teams);
        answer.Length.Should().Be(12);
        answer.Summary.Should().Be("Answered from Teams, 12 chars");
        _recorder.Summary("p1")!.TeamsQuestionPending.Should().BeFalse();
    }

    [Fact]
    public void TeamsQuestion_ClearedWhenPaneStopsNeedingYou()
    {
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnTeamsQuestion("p1");
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        _recorder.Summary("p1")!.TeamsQuestionPending.Should().BeFalse();
    }

    [Fact]
    public void LocalInput_WhileNeedsYou_RecordsOneAnswerTypedLocally()
    {
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnLocalInput("p1");
        _recorder.OnLocalInput("p1");
        _recorder.OnLocalInput("p1");

        var answers = _recorder.Events("p1").Where(e => e.Kind == AgentTimelineEventKind.Answer).ToList();
        answers.Should().ContainSingle();
        answers[0].Source.Should().Be(AgentTimelineSource.Input);
        answers[0].Summary.Should().Be("Answered (typed locally)");
    }

    [Fact]
    public void LocalInput_WhileWorking_RecordsNothingButIsTheSignal()
    {
        _recorder.OnStateChanged("p1", PaneActivity.Idle);
        _recorder.OnLocalInput("p1");
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        _recorder.Events("p1").Should().NotContain(e => e.Kind == AgentTimelineEventKind.Answer);
        Latest().Source.Should().Be(AgentTimelineSource.Input);
    }

    [Fact]
    public void LocalInput_NewNeedsYouEpisode_CanBeAnsweredAgain()
    {
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnLocalInput("p1");
        _recorder.OnStateChanged("p1", PaneActivity.Working);
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnLocalInput("p1");

        _recorder.Events("p1").Count(e => e.Kind == AgentTimelineEventKind.Answer).Should().Be(2);
    }

    [Fact]
    public void FollowUp_RecordsTitleOnly_NeverTheTypedAnswer()
    {
        const string answer = "my-private-answer-42";
        var root = new TerminalNotification { WorkspaceId = "w", SurfaceId = "s", PaneId = "p1", Title = "Question", Body = "Proceed?" };
        var question = new TeamsQuestion { Id = "q", PaneId = "p1", PaneTitle = "Agent" };
        var followUp = TeamsFollowUpService.BuildFollowUp(root, question, new TeamsPaneInfo("Work", "Agent"), answer);
        followUp.Body.Should().Contain(answer, "the card quotes it back; the timeline must not");

        _recorder.OnFollowUp("p1", followUp.Title);

        var e = Latest();
        e.Kind.Should().Be(AgentTimelineEventKind.FollowUp);
        e.Title.Should().Be("Agent is still waiting");
        AgentTimelineLog.Serialize(e).Should().NotContain(answer);
    }

    [Fact]
    public void Privacy_AnswersCarryNoText_InMemoryOrOnDisk()
    {
        const string answer = "rm -rf secret-answer-text";
        using var dir = new TempDir();
        var log = new AgentTimelineLog(dir.Path, utcNow: () => _now, zone: TimeZoneInfo.Utc) { Synchronous = true };
        _recorder.Recorded += log.Append;

        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnTeamsQuestion("p1");
        _recorder.OnTeamsAnswer("p1", answer.Length);
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);
        _recorder.OnLocalInput("p1");

        var memory = AgentTimelineRecorder.ToText(_recorder.Events("p1"), TimeZoneInfo.Utc);
        memory.Should().NotContain(answer);
        var disk = string.Join("\n", Directory.GetFiles(dir.Path).Select(File.ReadAllText));
        disk.Should().NotContain(answer).And.NotContain("secret");
        disk.Should().Contain("\"length\":" + answer.Length);
    }

    // ── Resume and sessions ─────────────────────────────────────

    [Fact]
    public void ResumePrepared_RecordsAgentAndSessionPrefix()
    {
        _recorder.OnResumePrepared("p1", "claude", "0123456789abcdef-ffff");

        Latest().Should().BeEquivalentTo(new { Kind = AgentTimelineEventKind.ResumePrepared, Agent = "claude", Session = "01234567" });
        Latest().Summary.Should().Be("Resume prepared (Claude 01234567)");
    }

    [Fact]
    public void AgentSession_NewSessionStarts_EndIsRecordedOnce()
    {
        var info = new AgentSessionInfo { Agent = "claude", SessionId = "aaaaaaaa-1111", UpdatedAt = _now, LastEvent = "SessionStart" };
        _recorder.OnAgentSession("p1", info);
        _recorder.OnAgentSession("p1", info with { LastEvent = "PreToolUse" });
        _recorder.OnAgentSession("p1", info with { LastEvent = "SessionEnd" });
        _recorder.OnAgentSession("p1", info with { LastEvent = "SessionEnd" });
        _recorder.OnAgentSession("p1", info with { SessionId = "bbbbbbbb-2222", LastEvent = "SessionStart" });

        _recorder.Events("p1").Select(e => (e.Kind, e.Session)).Should().Equal(
            (AgentTimelineEventKind.SessionStart, "bbbbbbbb"),
            (AgentTimelineEventKind.SessionEnd, "aaaaaaaa"),
            (AgentTimelineEventKind.SessionStart, "aaaaaaaa"));
    }

    [Fact]
    public void AgentSession_OldRestoredRecord_NoEventButMarksAgentPane()
    {
        _recorder.OnAgentSession("p1", new AgentSessionInfo { Agent = "codex", SessionId = "x", UpdatedAt = _now.AddHours(-5) });

        _recorder.Events("p1").Should().BeEmpty();
        _recorder.Summary("p1")!.HadAgent.Should().BeTrue();
    }

    [Fact]
    public void AgentSession_FreshRecord_IsHookSignal()
    {
        _recorder.OnAgentSession("p1", new AgentSessionInfo { Agent = "claude", SessionId = "s", UpdatedAt = _now });
        _recorder.OnStateChanged("p1", PaneActivity.Working);

        Latest().Source.Should().Be(AgentTimelineSource.Hook);
    }

    // ── Ring buffer ─────────────────────────────────────────────

    [Fact]
    public void RingBuffer_KeepsNewest500_NewestFirst()
    {
        for (var i = 0; i < 620; i++)
        {
            Advance(1);
            _recorder.OnNotification("p1", $"n{i}", null, question: false);
        }

        var events = _recorder.Events("p1");
        events.Should().HaveCount(AgentTimelineRecorder.DefaultCapacity);
        events[0].Title.Should().Be("n619");
        events[^1].Title.Should().Be("n120");
        events.Should().BeInDescendingOrder(e => e.At);
    }

    [Fact]
    public void RingBuffer_IsPerPane()
    {
        var small = new AgentTimelineRecorder(() => _now, capacity: 3);
        for (var i = 0; i < 5; i++)
            small.OnNotification("a", $"a{i}", null, false);
        small.OnNotification("b", "b0", null, false);

        small.Events("a").Select(e => e.Title).Should().Equal("a4", "a3", "a2");
        small.Events("b").Should().ContainSingle();
    }

    [Fact]
    public void ToText_HasTimeIconAndSummary()
    {
        _recorder.OnStateChanged("p1", PaneActivity.NeedsInput);

        Latest().ToText(TimeZoneInfo.Utc).Should().Be("2026-12-29 14:00:00  !  Needs you (bell)");
    }

    // ── JSONL persistence ───────────────────────────────────────

    [Fact]
    public void Log_AppendsJsonLinesToDailyFile_RoundTrips()
    {
        using var dir = new TempDir();
        var log = new AgentTimelineLog(dir.Path, utcNow: () => _now, zone: TimeZoneInfo.Utc) { Synchronous = true };
        _recorder.Recorded += log.Append;

        _recorder.OnStateChanged("p1", PaneActivity.Working);
        _recorder.OnNotification("p1", "Done", "All tests pass", question: false);

        var file = Path.Combine(dir.Path, "2026-12-29.jsonl");
        var lines = File.ReadAllLines(file);
        lines.Should().HaveCount(2);
        var parsed = lines.Select(AgentTimelineLog.Parse).ToList();
        parsed[0]!.Should().BeEquivalentTo(new { PaneId = "p1", Kind = AgentTimelineEventKind.StateChanged, State = PaneActivity.Working, Source = "output" });
        parsed[1]!.Should().BeEquivalentTo(new { Kind = AgentTimelineEventKind.Notification, Title = "Done", Detail = "All tests pass" });
    }

    [Fact]
    public void Log_RotatesDaily()
    {
        using var dir = new TempDir();
        var log = new AgentTimelineLog(dir.Path, utcNow: () => _now, zone: TimeZoneInfo.Utc) { Synchronous = true };
        _recorder.Recorded += log.Append;

        _recorder.OnStateChanged("p1", PaneActivity.Working);
        _now = _now.AddDays(1);
        _recorder.OnStateChanged("p1", PaneActivity.Idle);

        Directory.GetFiles(dir.Path).Select(Path.GetFileName).Should().BeEquivalentTo(["2026-12-29.jsonl", "2026-12-30.jsonl"]);
    }

    [Fact]
    public void Log_KeepsRetentionDays_DeletesOlderFilesOnly()
    {
        using var dir = new TempDir();
        for (var i = 0; i < 20; i++)
            File.WriteAllText(Path.Combine(dir.Path, $"{_now.AddDays(-i):yyyy-MM-dd}.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir.Path, "notes.jsonl"), "keep");
        var log = new AgentTimelineLog(dir.Path, () => 14, () => _now, TimeZoneInfo.Utc) { Synchronous = true };

        log.Append(new AgentTimelineEvent { At = _now, PaneId = "p1", Kind = AgentTimelineEventKind.Notification });

        var names = Directory.GetFiles(dir.Path).Select(Path.GetFileName).ToList();
        names.Should().HaveCount(15);
        names.Should().Contain("notes.jsonl");
        names.Should().Contain($"{_now.AddDays(-13):yyyy-MM-dd}.jsonl");
        names.Should().NotContain($"{_now.AddDays(-14):yyyy-MM-dd}.jsonl");
    }

    [Fact]
    public void Log_RetentionZero_KeepsEverything()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "2020-01-01.jsonl"), "{}\n");
        var log = new AgentTimelineLog(dir.Path, () => 0, () => _now, TimeZoneInfo.Utc);

        log.Prune().Should().Be(0);
        File.Exists(Path.Combine(dir.Path, "2020-01-01.jsonl")).Should().BeTrue();
    }

    [Fact]
    public void Log_Background_FlushWritesEverything()
    {
        using var dir = new TempDir();
        var log = new AgentTimelineLog(dir.Path, utcNow: () => _now, zone: TimeZoneInfo.Utc);
        for (var i = 0; i < 50; i++)
            log.Append(new AgentTimelineEvent { At = _now, PaneId = "p1", Kind = AgentTimelineEventKind.Notification, Title = $"n{i}" });

        log.Flush();

        SpinWait.SpinUntil(() => File.Exists(Path.Combine(dir.Path, "2026-12-29.jsonl"))
            && File.ReadAllLines(Path.Combine(dir.Path, "2026-12-29.jsonl")).Length == 50, TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    [Fact]
    public void Log_SessionIsStoredAsPrefixOnly()
    {
        var line = AgentTimelineLog.Serialize(new AgentTimelineEvent
        {
            At = _now, PaneId = "p1", Kind = AgentTimelineEventKind.SessionStart, Session = "0123456789abcdef",
        });

        line.Should().Contain("\"session\":\"01234567\"").And.NotContain("89abcdef");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sterm-timeline-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
