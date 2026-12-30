using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// "Only when Shepherd Term isn't focused": plain notifications raised while Shepherd Term is focused are dropped,
/// but questions wait (deferred) until Shepherd Term loses focus or the user goes idle, and are cancelled
/// when the user answers in the pane first. Fake clock, fake idle time, no real HTTP.
/// </summary>
public class TeamsDeferredQuestionTests : IDisposable
{
    private const string Body = "Allow edit of Program.cs?";

    private readonly AskHarness _h = new();
    private readonly RecordingHttpHandler _handler = new();
    private TimeSpan _idle = TimeSpan.Zero;
    private readonly HashSet<string> _closedPanes = [];

    public TeamsNotificationOptions Options { get; set; } = new()
    {
        Enabled = true,
        WebhookUrl = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET",
        OnlyWhenInactive = true,
        TwoWay = true,
        QuestionIdleSeconds = 60,
        QuestionLifetime = TimeSpan.FromHours(24),
    };

    private readonly TeamsNotificationService _service;

    public TeamsDeferredQuestionTests()
    {
        _service = new TeamsNotificationService(() => Options, _handler, () => _h.Now, (_, _) => Task.CompletedTask, () => _idle)
        {
            QuestionProvider = (n, ctx) => _h.Service.IssueQuestion(new TeamsPaneRef(n.WorkspaceId, n.SurfaceId, n.PaneId!), ctx.WorkspaceName, ctx.PaneTitle)?.Id,
            Log = _h.Service.Log,
            PaneExists = pane => !_closedPanes.Contains(pane.PaneId),
        };
    }

    public void Dispose() => _h.Dispose();

    private static TerminalNotification Question(TeamsPaneRef? pane, string body = Body) => new()
    {
        WorkspaceId = pane?.WorkspaceId ?? "ws-1",
        SurfaceId = pane?.SurfaceId ?? "surface-1",
        PaneId = pane?.PaneId,
        Title = "Claude Code",
        Body = body,
        Source = NotificationSource.Osc9,
    };

    private static TeamsNotificationContext Ctx(bool focused) =>
        new() { WorkspaceName = "Backend", PaneTitle = "Claude A", IsAppActive = focused, IsAgent = true };

    private Task<TeamsDispatchResult> RaiseFocused(TeamsPaneRef pane, string body = Body) =>
        _service.DispatchAsync(Question(pane, body), Ctx(focused: true));

    private List<string> SentIds() =>
        _handler.Bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("questionId").GetString()!).ToList();

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    [Fact]
    public async Task FocusedQuestion_IsQueuedNotSent_ThenSentOnDeactivate()
    {
        var r = await RaiseFocused(_h.PaneA);

        r.Outcome.Should().Be(TeamsDispatchOutcome.Deferred);
        r.QuestionId.Should().NotBeNull();
        _handler.Bodies.Should().BeEmpty();
        _service.PendingCount.Should().Be(1);

        await _service.OnAppFocusChanged(false);

        SentIds().Should().Equal(r.QuestionId);
        JsonDocument.Parse(_handler.Bodies[0]).RootElement.GetProperty("kind").GetString().Should().Be("question");
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task FocusedQuestion_ActivateDoesNotSend()
    {
        await RaiseFocused(_h.PaneA);
        await _service.OnAppFocusChanged(true);
        _handler.Bodies.Should().BeEmpty();
        _service.PendingCount.Should().Be(1);
    }

    [Fact]
    public async Task FocusedQuestion_SentAfterIdleThreshold()
    {
        var r = await RaiseFocused(_h.PaneA);

        _idle = TimeSpan.FromSeconds(59);
        _h.Now += TimeSpan.FromSeconds(59);
        await _service.ProcessPendingAsync();
        _handler.Bodies.Should().BeEmpty("the user has not been idle long enough");

        _idle = TimeSpan.FromSeconds(60);
        _h.Now += TimeSpan.FromSeconds(1);
        await _service.ProcessPendingAsync();
        SentIds().Should().Equal(r.QuestionId);
    }

    [Fact]
    public async Task IdleThreshold_ComesFromOptions()
    {
        Options = Options with { QuestionIdleSeconds = 10 };
        await RaiseFocused(_h.PaneA);
        _idle = TimeSpan.FromSeconds(10);
        await _service.ProcessPendingAsync();
        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task LocalInput_CancelsOnlyThatPanesPendingQuestions()
    {
        var a = await RaiseFocused(_h.PaneA);
        var b = await RaiseFocused(_h.PaneB);

        _service.OnLocalInput(_h.PaneB.PaneId);
        _service.PendingCount.Should().Be(1);

        await _service.OnAppFocusChanged(false);
        SentIds().Should().Equal(a.QuestionId);
        SentIds().Should().NotContain(b.QuestionId);
    }

    [Fact]
    public async Task LocalInput_ToAnotherPane_DoesNotCancel()
    {
        await RaiseFocused(_h.PaneA);
        _service.OnLocalInput("some-other-pane");
        _service.OnLocalInput(null);
        _service.PendingCount.Should().Be(1);
    }

    [Fact]
    public async Task CancelledQuestion_IsNeverSent_EvenWhenIdle()
    {
        await RaiseFocused(_h.PaneA);
        _service.OnLocalInput(_h.PaneA.PaneId);

        _idle = TimeSpan.FromHours(1);
        await _service.ProcessPendingAsync();
        await _service.OnAppFocusChanged(false);
        _handler.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task FocusedNotify_IsStillDropped()
    {
        // No pane → a plain notification, not a question.
        var r = await _service.DispatchAsync(Question(null), Ctx(focused: true));
        r.Outcome.Should().Be(TeamsDispatchOutcome.SkippedAppActive);

        // Two-way off: pane notifications are plain notifications too.
        Options = Options with { TwoWay = false };
        (await RaiseFocused(_h.PaneA)).Outcome.Should().Be(TeamsDispatchOutcome.SkippedAppActive);

        _service.PendingCount.Should().Be(0);
        await _service.OnAppFocusChanged(false);
        _handler.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task FocusedQuestion_WithoutAnswerPath_IsDroppedLikeNotify()
    {
        // The provider declines (e.g. no answers folder): it would be a notify card, so it's skipped.
        _h.Options = _h.Options with { AnswersFolder = null };
        (await RaiseFocused(_h.PaneA)).Outcome.Should().Be(TeamsDispatchOutcome.SkippedAppActive);
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task QuestionWhileUnfocused_IsSentImmediately()
    {
        var r = await _service.DispatchAsync(Question(_h.PaneA), Ctx(focused: false));
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task QuestionAfterKnownDeactivate_IsSentImmediately_EvenIfContextSaidFocused()
    {
        // The context was resolved just before the window was deactivated.
        await _service.OnAppFocusChanged(false);
        var r = await RaiseFocused(_h.PaneA);
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task AlreadySentQuestion_StaysAnswerable_AfterLocalInput()
    {
        var r = await _service.DispatchAsync(Question(_h.PaneA), Ctx(focused: false));
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);

        _service.OnLocalInput(_h.PaneA.PaneId);

        var decision = await _h.Answer(r.QuestionId!, "!y");
        decision.IsRejected.Should().BeFalse(decision.Reason);
        _h.Host.Typed("pane-a").Should().Be("y");
    }

    [Fact]
    public async Task DeferredThenSentQuestion_IsAnswerable()
    {
        var r = await RaiseFocused(_h.PaneA);
        await _service.OnAppFocusChanged(false);
        _service.OnLocalInput(_h.PaneA.PaneId);

        (await _h.Answer(r.QuestionId!, "text", "go ahead")).IsRejected.Should().BeFalse();
        _h.Host.Writes("pane-a").Should().Equal("go ahead", "\r");
    }

    [Fact]
    public async Task PaneClose_DropsItsPendingQuestions()
    {
        var a = await RaiseFocused(_h.PaneA);
        await RaiseFocused(_h.PaneB);

        _service.OnPaneClosed(_h.PaneB.PaneId);
        _service.PendingCount.Should().Be(1);

        await _service.OnAppFocusChanged(false);
        SentIds().Should().Equal(a.QuestionId);
    }

    [Fact]
    public async Task PaneGoneAtFlush_IsNotSent()
    {
        await RaiseFocused(_h.PaneA);
        _closedPanes.Add(_h.PaneA.PaneId);
        await _service.OnAppFocusChanged(false);
        _handler.Bodies.Should().BeEmpty();
        LogText().Should().Contain("DROPPED (pane closed)");
    }

    [Fact]
    public async Task MultipleQuestionsInOnePane_AreSentInOrder()
    {
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
            ids.Add((await RaiseFocused(_h.PaneA, $"question {i}")).QuestionId!);
        var b = await RaiseFocused(_h.PaneB);
        var last = await RaiseFocused(_h.PaneA, "question 3");

        _service.PendingCount.Should().Be(5);
        await _service.OnAppFocusChanged(false);

        SentIds().Should().Equal(ids[0], ids[1], ids[2], b.QuestionId, last.QuestionId);
        _handler.Bodies.Take(3).Select(x => JsonDocument.Parse(x).RootElement.GetProperty("text").GetString())
            .Should().Equal("question 0", "question 1", "question 2");
    }

    [Fact]
    public async Task Expiry_DropsPendingQuestions()
    {
        Options = Options with { QuestionLifetime = TimeSpan.FromHours(1) };
        await RaiseFocused(_h.PaneA);
        _h.Now += TimeSpan.FromMinutes(30);
        var fresh = await RaiseFocused(_h.PaneA);

        _h.Now += TimeSpan.FromMinutes(31);
        await _service.ProcessPendingAsync();
        _service.PendingCount.Should().Be(1, "the first question expired");

        await _service.OnAppFocusChanged(false);
        SentIds().Should().Equal(fresh.QuestionId);
        LogText().Should().Contain("EXPIRED");
    }

    [Fact]
    public async Task FocusFilterSwitchedOff_SendsPending()
    {
        await RaiseFocused(_h.PaneA);
        Options = Options with { OnlyWhenInactive = false };
        await _service.ProcessPendingAsync();
        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task PendingChanged_ReportsCount()
    {
        var counts = new List<int>();
        _service.PendingChanged += counts.Add;
        await RaiseFocused(_h.PaneA);
        await RaiseFocused(_h.PaneA);
        _service.OnLocalInput(_h.PaneA.PaneId);
        counts.Should().Equal(1, 2, 0);
    }

    [Fact]
    public async Task Log_RecordsQueuedSentCancelled_WithIdPrefixesOnly()
    {
        var a = await RaiseFocused(_h.PaneA, "secret question text");
        var b = await RaiseFocused(_h.PaneB, "secret question text");
        _service.OnLocalInput(_h.PaneB.PaneId);
        await _service.OnAppFocusChanged(false);

        var log = LogText();
        log.Should().Contain($"QUEUED (Shepherd Term focused) q={a.QuestionId![..6]}… pane=pane-a");
        log.Should().Contain($"CANCELLED (local input) q={b.QuestionId![..6]}… pane=pane-b");
        log.Should().Contain($"SENT (deferred, app deactivated) q={a.QuestionId[..6]}… pane=pane-a");
        log.Should().NotContain("secret question text");
        log.Should().NotContain(a.QuestionId);
        log.Should().NotContain(b.QuestionId);
        log.Should().NotContain("example.invalid");
    }

    [Fact]
    public void OptionsFromSettings_MapsIdleSecondsAndLifetime()
    {
        new ShepherdSettings().TeamsQuestionIdleSeconds.Should().Be(60);
        var o = TeamsNotificationOptions.FromSettings(
            new ShepherdSettings { TeamsNotificationsEnabled = true, TeamsQuestionIdleSeconds = 120, TeamsQuestionLifetimeHours = 2 },
            () => null);
        o.QuestionIdleSeconds.Should().Be(120);
        o.QuestionLifetime.Should().Be(TimeSpan.FromHours(2));
        TeamsNotificationOptions.FromSettings(new ShepherdSettings { TeamsQuestionIdleSeconds = 0 }, () => null)
            .QuestionIdleSeconds.Should().Be(5);
    }

    [Fact]
    public void UserIdle_NeverThrows_AndIsNonNegative()
    {
        UserIdle.GetIdleTime().Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }
}
