using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// A Teams answer that arrives after the asking program exited (the pane is back at a shell
/// prompt) must never be typed: the shell would run it as a command. Also: single-digit answers
/// to <c>--menu</c> questions are typed without Enter. Fake panes, fake clock, temp folders, no
/// real HTTP.
/// </summary>
public class TeamsStaleAnswerTests : IDisposable
{
    private const string Secret = "SecretAnswer42";

    private readonly AskHarness _h = new();
    private readonly RecordingHttpHandler _handler = new();
    private readonly TeamsNotificationService _service;

    public TeamsNotificationOptions Options { get; set; } = new()
    {
        Enabled = true,
        WebhookUrl = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET",
        OnlyWhenInactive = true,
        // Notify cards are rate limited; the "already finished" notice must not be.
        MinIntervalSeconds = 3600,
        TwoWay = true,
        Recipient = AskHarness.Me,
    };

    public TeamsStaleAnswerTests()
    {
        _service = new TeamsNotificationService(() => Options, _handler, () => _h.Now, (_, _) => Task.CompletedTask, () => TimeSpan.Zero)
        {
            QuestionProvider = _h.Service.IssueQuestionFor,
            Log = _h.Service.Log,
        };
        _h.Service.FollowUps.Send = n => _service.DispatchAsync(n, Ctx());
        _h.Service.Processor.NotifyUser = n => _service.SendNoticeAsync(n, Ctx());
    }

    public void Dispose() => _h.Dispose();

    private static TeamsNotificationContext Ctx() =>
        new() { WorkspaceName = "Backend", PaneTitle = "Claude A", IsAppActive = false, IsAgent = true };

    private static TerminalNotification Question(IReadOnlyList<string>? menu = null, NotificationSource source = NotificationSource.Cli) => new()
    {
        WorkspaceId = "ws-1",
        SurfaceId = "surface-1",
        PaneId = "pane-a",
        Title = "Agent",
        Body = "Continue? (Yes/No)",
        Source = source,
        Ask = true,
        Menu = menu,
    };

    private async Task<string> AskAsync(IReadOnlyList<string>? menu = null, NotificationSource source = NotificationSource.Cli)
    {
        var r = await _service.DispatchAsync(Question(menu, source), Ctx());
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        return r.QuestionId!;
    }

    private JsonElement Payload(int i) => JsonDocument.Parse(_handler.Bodies[i]).RootElement;

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    // --- Fix 1: stale answers ---

    [Fact]
    public async Task PromptDrawnAfterQuestion_AnswerNotTyped_RejectedAgentFinished_NoticeSent()
    {
        _h.Host.SetState("pane-a"); // shell integration: prompt markers are seen
        var q = await AskAsync();
        _h.Host.Prompt("pane-a"); // the agent exited: the shell drew its prompt

        var d = await _h.Answer(q, "text", Secret);

        d.Delivered.Should().BeFalse();
        d.Reason.Should().Be("agent finished");
        _h.Host.TotalWrites.Should().Be(0);
        _h.Service.Store.Find(q)!.AnsweredAt.Should().NotBeNull("the answer is used up (at most once)");

        _handler.Bodies.Should().HaveCount(2);
        var notice = Payload(1);
        notice.GetProperty("kind").GetString().Should().Be("notify");
        notice.TryGetProperty("questionId", out _).Should().BeFalse();
        notice.GetProperty("text").GetString().Should().Be($"Claude A had already finished; your answer '{Secret}' was not typed.");
    }

    [Fact]
    public async Task StaleAnswer_AnsweredAgain_AlreadyAnswered_StillNothingTyped()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        _h.Host.Prompt("pane-a");
        await _h.Answer(q, "text", "No");

        (await _h.Answer(q, "text", "No")).Reason.Should().Be("already answered");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task StaleAnswer_LogHasReasonButNoAnswerText()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        _h.Host.Prompt("pane-a");

        await _h.Answer(q, "text", Secret);

        var log = LogText();
        log.Should().Contain($"REJECTED reason=\"agent finished\" q={q[..6]}… pane=pane-a");
        log.Should().NotContain(Secret);
        log.Should().NotContain(q);
        log.Should().NotContain("sig=SECRET");
    }

    [Fact]
    public async Task StaleAnswer_NoticeIsNotRateLimited()
    {
        _h.Host.SetState("pane-a");
        // A notify card for the pane just went out: another plain one would be suppressed.
        Options = Options with { TwoWay = false };
        (await _service.DispatchAsync(Question() with { Ask = false }, Ctx())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        (await _service.DispatchAsync(Question() with { Ask = false }, Ctx())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        var q = await AskAsync(); // `sterm ask`: a question even with two-way off
        _h.Host.Prompt("pane-a");

        await _h.Answer(q, "text", "No");

        _handler.Bodies.Should().HaveCount(3);
        Payload(2).GetProperty("kind").GetString().Should().Be("notify");
    }

    [Fact]
    public async Task NoPaneState_Delivered()
    {
        var q = await AskAsync(); // no shell integration, no process id: no signal at all

        (await _h.Answer(q, "text", "No")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("No", "\r");
    }

    [Fact]
    public async Task ShellIntegrationButNoNewPrompt_Delivered()
    {
        _h.Host.SetState("pane-a", promptCount: 5);
        var q = await AskAsync();

        (await _h.Answer(q, "text", "No")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("No", "\r");
        _handler.Bodies.Should().HaveCount(1, "no notice when delivered");
    }

    [Fact]
    public async Task PromptDrawnBeforeQuestion_Delivered()
    {
        _h.Host.SetState("pane-a");
        _h.Host.Prompt("pane-a");
        _h.Host.Prompt("pane-a");
        var q = await AskAsync();

        (await _h.Answer(q, "text", "No")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("No", "\r");
    }

    [Fact]
    public async Task ShellHadChildAtQuestion_NoChildNow_RejectedAgentFinished()
    {
        _h.Host.SetState("pane-a", shellHasChild: true); // e.g. claude.exe running in the shell
        var q = await AskAsync();
        _h.Host.SetShellHasChild("pane-a", false);       // it exited

        var d = await _h.Answer(q, "text", "No");

        d.Reason.Should().Be("agent finished");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task ShellHadNoChildAtQuestion_StillNone_Delivered()
    {
        // A script running inside the shell itself: only prompt markers can tell it finished.
        _h.Host.SetState("pane-a", shellHasChild: false);
        var q = await AskAsync();

        (await _h.Answer(q, "text", "No")).Delivered.Should().BeTrue();
    }

    [Fact]
    public async Task ShellChildUnknownNow_Delivered()
    {
        _h.Host.SetState("pane-a", shellHasChild: true);
        var q = await AskAsync();
        _h.Host.SetShellHasChild("pane-a", null);

        (await _h.Answer(q, "text", "No")).Delivered.Should().BeTrue();
    }

    [Fact]
    public async Task StaleAnswer_FileMovedToRejected_WithReason()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        _h.Host.Prompt("pane-a");
        using var watcher = _h.Service.CreateWatcher(_h.Answers);
        _h.DropAnswer(q, "text", "No");

        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        await watcher.ScanOnceAsync();

        var rejected = Path.Combine(_h.Answers, TeamsAnswerWatcher.RejectedFolderName);
        File.ReadAllText(Path.Combine(rejected, q + ".json" + TeamsAnswerWatcher.ReasonSuffix)).Trim().Should().Be("agent finished");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task FollowUpQuestion_PromptDrawnAfterItWasIssued_Rejected()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        (await _h.Answer(q, "text", "maybe")).Delivered.Should().BeTrue();
        await _h.ElapseFollowUpAsync();
        var followUp = Payload(1).GetProperty("questionId").GetString()!;
        _h.Host.Prompt("pane-a");

        var d = await _h.Answer(followUp, "text", "No");

        d.Reason.Should().Be("agent finished");
        _h.Host.Writes("pane-a").Should().Equal("maybe", "\r");
    }

    [Fact]
    public async Task FollowUpQuestion_KeepsTheOriginalBaseline()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        (await _h.Answer(q, "text", "maybe")).Delivered.Should().BeTrue();
        // The prompt appears just as the follow-up goes out (after the window was evaluated): the
        // follow-up must still be compared with the original question's state.
        _h.Service.FollowUps.Send = n => { _h.Host.Prompt("pane-a"); return _service.DispatchAsync(n, Ctx()); };
        await _h.ElapseFollowUpAsync();
        var followUp = Payload(1).GetProperty("questionId").GetString()!;

        (await _h.Answer(followUp, "text", "No")).Reason.Should().Be("agent finished");
        _h.Host.Writes("pane-a").Should().Equal("maybe", "\r");
    }

    [Fact]
    public async Task PromptDrawnDuringFollowUpWindow_NoFollowUp_LogsAgentFinished()
    {
        _h.Host.SetState("pane-a");
        var q = await AskAsync();
        (await _h.Answer(q, "text", "maybe")).Delivered.Should().BeTrue();
        _h.Host.Prompt("pane-a");

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        LogText().Should().Contain($"FOLLOWUP skipped reason=agent finished q={q[..6]}… pane=pane-a");
    }

    // --- Fix 2: menu digits without Enter ---

    [Theory]
    [InlineData("2", new[] { "2" })]
    [InlineData(" 3 ", new[] { "3" })]
    [InlineData("1", new[] { "1" })]
    [InlineData("Yes", new[] { "Yes", "\r" })]
    [InlineData("4", new[] { "4", "\r" })]
    [InlineData("0", new[] { "0", "\r" })]
    [InlineData("12", new[] { "12", "\r" })]
    [InlineData("", new[] { "\r" })]
    public async Task MenuQuestion_SingleDigitInRange_TypedWithoutEnter(string answer, string[] writes)
    {
        var q = await AskAsync(menu: ["Yes", "Yes, always", "No"]);

        (await _h.Answer(q, "text", answer)).Delivered.Should().BeTrue();

        _h.Host.Writes("pane-a").Should().Equal(writes);
    }

    [Fact]
    public async Task QuestionWithoutMenu_Digit_TypedWithEnter()
    {
        var q = await AskAsync(source: NotificationSource.Osc9);

        (await _h.Answer(q, "text", "2")).Delivered.Should().BeTrue();

        _h.Host.Writes("pane-a").Should().Equal("2", "\r");
    }

    [Fact]
    public async Task MenuQuestion_MenuCountSurvivesRestart()
    {
        var q = await AskAsync(menu: ["a", "b"]);
        _h.Restart();

        (await _h.Answer(q, "text", "2")).Delivered.Should().BeTrue();

        _h.Host.Writes("pane-a").Should().Equal("2");
    }

    [Fact]
    public async Task MenuFollowUp_DigitAlsoWithoutEnter()
    {
        var q = await AskAsync(menu: ["Yes", "No"]);
        await _h.Answer(q, "text", "yes");
        await _h.ElapseFollowUpAsync();
        var followUp = Payload(1).GetProperty("questionId").GetString()!;

        (await _h.Answer(followUp, "text", "1")).Delivered.Should().BeTrue();

        _h.Host.Writes("pane-a").Should().Equal("yes", "\r", "1");
    }
}

/// <summary>Shell prompt signals counted by <see cref="TerminalSession.PromptCount"/>.</summary>
public class TerminalSessionPromptCountTests
{
    private static long Count(string output)
    {
        using var session = new TerminalSession("p", 80, 24);
        session.FeedOutput(Encoding.UTF8.GetBytes(output));
        return session.PromptCount;
    }

    [Theory]
    [InlineData("\u001b]133;A\u0007", 1)]
    [InlineData("\u001b]133;A\u001b\\", 1)]
    [InlineData("\u001b]633;A\u0007", 1)]
    [InlineData("\u001b]9;12\u0007", 1)]
    [InlineData("\u001b]9;9;\"C:\\Users\\x\"\u0007", 1)]
    [InlineData("\u001b]133;D;0\u0007\u001b]133;A\u0007$ \u001b]133;B\u0007", 1)]
    [InlineData("\u001b]133;B\u0007\u001b]133;C\u0007\u001b]133;D;0\u0007", 0)]
    [InlineData("\u001b]7;file://host/C:/x\u0007", 0)]
    [InlineData("\u001b]0;pwsh in user\u0007plain output\r\n", 0)]
    public void PromptSignals_AreCounted(string output, long expected) =>
        Count(output).Should().Be(expected);

    [Fact]
    public void OhMyPoshShellIntegration_TwoPrompts_CountsBoth()
    {
        // As captured from oh-my-posh 31.4 with "shell_integration": true and "pwd": "osc99".
        var prompt = "\u001b]133;D;0\u0007\u001b]133;A\u0007 user ~ \r\n> \u001b]133;B\u0007\u001b]9;9;C:\\Users\\user\u0007";
        Count(prompt + "\u001b]133;C;cmdline_url=cd\u0007" + prompt).Should().Be(4);
    }

    [Fact]
    public void Osc133_StillRaisesShellPromptMarker()
    {
        using var session = new TerminalSession("p", 80, 24);
        var markers = new List<char>();
        session.ShellPromptMarker += (m, _) => markers.Add(m);
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]133;A\u0007\u001b]633;B\u0007\u001b]633;P;Cwd=C:\\\u0007"));
        markers.Should().Equal('A', 'B');
    }
}

/// <summary><see cref="ShellChildProcesses"/> against real processes.</summary>
public class ShellChildProcessesTests
{
    [Fact]
    [Trait("OS", "Windows")]
    public void ProcessWithRunningChild_HasChild()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 10 127.0.0.1 >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            ShellChildProcesses.HasChild(Environment.ProcessId).Should().BeTrue();
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    [Trait("OS", "Unix")]
    public void ProcessWithRunningChild_HasChild_Unix()
    {
        if (OperatingSystem.IsWindows()) return;
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sleep", "10")
        {
            UseShellExecute = false,
        })!;
        try
        {
            ShellChildProcesses.HasChild(Environment.ProcessId).Should().BeTrue();
            ShellChildProcesses.ChildNames([Environment.ProcessId])![Environment.ProcessId].Should().Contain("sleep");
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void InvalidPid_Unknown() => ShellChildProcesses.HasChild(0).Should().BeNull();
}
