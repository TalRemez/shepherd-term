using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Every dispatch leaves a DISPATCH line in the inbound log (a pane notification that never turns
/// into a card must never be silent again), and "Away from Shepherd Term" sends right away while focused.
/// Fake clock and HTTP; temp log.
/// </summary>
public class TeamsDispatchLogAndAwayTests : IDisposable
{
    private const string Url = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET";
    private const string Body = "Allow edit of Program.cs?";

    private readonly AskHarness _h = new();
    private readonly RecordingHttpHandler _handler = new();
    private readonly TeamsNotificationService _service;

    public TeamsNotificationOptions Options { get; set; } = new()
    {
        Enabled = true,
        WebhookUrl = Url,
        OnlyWhenInactive = true,
        TwoWay = true,
        MinIntervalSeconds = 0,
    };

    public TeamsDispatchLogAndAwayTests()
    {
        _service = new TeamsNotificationService(() => Options, _handler, () => _h.Now, (_, _) => Task.CompletedTask, () => TimeSpan.Zero)
        {
            QuestionProvider = (n, ctx) => _h.Service.IssueQuestion(new TeamsPaneRef(n.WorkspaceId, n.SurfaceId, n.PaneId!), ctx.WorkspaceName, ctx.PaneTitle)?.Id,
            Log = _h.Service.Log,
        };
    }

    public void Dispose() => _h.Dispose();

    /// <summary>Shaped like SurfaceViewModel's pane notifications (OSC 9/99/777 → source Osc9).</summary>
    private static TerminalNotification PaneNotification(string? paneId = "pane-a", NotificationSource source = NotificationSource.Osc9) => new()
    {
        WorkspaceId = "ws-1",
        SurfaceId = "surface-1",
        PaneId = paneId,
        Title = "Claude Code",
        Body = Body,
        Source = source,
    };

    private static TeamsNotificationContext Ctx(bool focused) =>
        new() { WorkspaceName = "Backend", PaneTitle = "Claude A", IsAppActive = focused, IsAgent = true };

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    private List<string> Kinds() =>
        _handler.Bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("kind").GetString()!).ToList();

    [Fact]
    public async Task PaneNotification_Sent_LogsIssuedAndDispatchSentQuestion()
    {
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));

        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        LogText().Should().Contain("ISSUED q=").And.Contain("DISPATCH outcome=Sent kind=question pane=pane-a src=Osc9 q=");
    }

    [Fact]
    public async Task PaneNotification_Focused_LogsDeferred()
    {
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));
        LogText().Should().Contain("DISPATCH outcome=Deferred kind=question pane=pane-a src=Osc9");
    }

    [Fact]
    public async Task PlainNotification_Focused_LogsSkippedAppActive()
    {
        Options = Options with { TwoWay = false };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));
        LogText().Should().Contain("DISPATCH outcome=SkippedAppActive kind=notify pane=pane-a src=Osc9");
    }

    [Fact]
    public async Task NotAgent_LogsSkippedNotAgent()
    {
        Options = Options with { OnlyAgentNotifications = true };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false) with { IsAgent = false });
        LogText().Should().Contain("DISPATCH outcome=SkippedNotAgent kind=notify pane=pane-a");
    }

    [Fact]
    public async Task NoWebhook_LogsNoWebhookUrl()
    {
        Options = Options with { WebhookUrl = null };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        LogText().Should().Contain("DISPATCH outcome=NoWebhookUrl");
    }

    [Fact]
    public async Task RateLimitedNotify_LogsSuppressed()
    {
        Options = Options with { TwoWay = false, MinIntervalSeconds = 60 };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        LogText().Should().Contain("DISPATCH outcome=Sent kind=notify").And.Contain("DISPATCH outcome=Suppressed kind=notify");
    }

    [Fact]
    public async Task PaneLessNotification_LogsDashForPane()
    {
        Options = Options with { TwoWay = false };
        await _service.DispatchAsync(PaneNotification(paneId: null, source: NotificationSource.Cli), Ctx(focused: false));
        LogText().Should().Contain("DISPATCH outcome=Sent kind=notify pane=- src=Cli");
    }

    [Fact]
    public async Task HttpFailure_LogsFailedWithStatus()
    {
        _handler.Status = System.Net.HttpStatusCode.Forbidden;
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        LogText().Should().Contain("DISPATCH outcome=Failed kind=question pane=pane-a src=Osc9").And.Contain("status=403");
    }

    [Fact]
    public async Task ThrowingProvider_LogsErrorAndNoQuestion_StillSendsNotification()
    {
        _service.QuestionProvider = (_, _) => throw new InvalidOperationException("store broke");
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));

        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        Kinds().Should().Equal("notify");
        LogText().Should().Contain("ERROR question provider pane=pane-a: InvalidOperationException: store broke")
            .And.Contain("NO QUESTION")
            .And.Contain("DISPATCH outcome=Sent kind=notify pane=pane-a");
    }

    [Fact]
    public async Task AnswersFolderMissing_LogsNotIssuedReason()
    {
        _h.Options = _h.Options with { AnswersFolder = null };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        LogText().Should().Contain("NOT ISSUED (no answers folder) pane=pane-a");
    }

    [Fact]
    public async Task UnexpectedException_LogsOutcomeError_WithTypeAndMessage()
    {
        var service = new TeamsNotificationService(() => throw new InvalidOperationException("boom"), _handler)
        {
            Log = _h.Service.Log,
        };
        var r = await service.DispatchAsync(PaneNotification(), Ctx(focused: false));

        r.Outcome.Should().Be(TeamsDispatchOutcome.Failed);
        LogText().Should().Contain("DISPATCH outcome=Error kind=notify pane=pane-a src=Osc9 error=InvalidOperationException: boom");
    }

    [Fact]
    public async Task DispatchLog_NeverContainsUrlBodyOrFullQuestionId()
    {
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        var log = LogText();
        log.Should().NotContain("example.invalid").And.NotContain("SECRET").And.NotContain(Body).And.NotContain(r.QuestionId!);
    }

    [Fact]
    public async Task Disabled_IsNotLogged()
    {
        Options = Options with { Enabled = false };
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: false));
        LogText().Should().NotContain("DISPATCH");
    }

    // ── Away from Shepherd Term ──────────────────────────────────────────

    [Fact]
    public async Task Away_QuestionWhileFocused_IsSentImmediately()
    {
        Options = Options with { Away = true };
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));

        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        r.IsQuestion.Should().BeTrue();
        Kinds().Should().Equal("question");
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task Away_PlainNotifyWhileFocused_IsSent()
    {
        Options = Options with { Away = true, TwoWay = false };
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));

        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        Kinds().Should().Equal("notify");
    }

    [Fact]
    public async Task TurningAwayOn_FlushesDeferredQuestions_OldestFirst()
    {
        var first = await _service.DispatchAsync(PaneNotification("pane-a"), Ctx(focused: true));
        var second = await _service.DispatchAsync(PaneNotification("pane-b"), Ctx(focused: true));
        _service.PendingCount.Should().Be(2);
        _handler.Bodies.Should().BeEmpty();

        Options = Options with { Away = true };
        await _service.OnAwayChanged(true);

        _service.PendingCount.Should().Be(0);
        _handler.Bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("questionId").GetString())
            .Should().Equal(first.QuestionId, second.QuestionId);
        LogText().Should().Contain("SENT (deferred, away)");
    }

    [Fact]
    public async Task TurningAwayOff_SendsNothing()
    {
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));
        await _service.OnAwayChanged(false);
        _handler.Bodies.Should().BeEmpty();
        _service.PendingCount.Should().Be(1);
    }

    [Fact]
    public async Task ProcessPending_WhileAway_Flushes()
    {
        await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));
        Options = Options with { Away = true };
        await _service.ProcessPendingAsync();
        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task AwayOff_NormalRulesApply()
    {
        var r = await _service.DispatchAsync(PaneNotification(), Ctx(focused: true));
        r.Outcome.Should().Be(TeamsDispatchOutcome.Deferred);
    }

    [Fact]
    public void Away_ComesFromSettings_DefaultOff()
    {
        new ShepherdSettings().TeamsAway.Should().BeFalse();
        new ShepherdSettings().TeamsAwayAutoOff.Should().BeFalse();
        var s = new ShepherdSettings { TeamsNotificationsEnabled = true, TeamsAway = true };
        TeamsNotificationOptions.FromSettings(s, () => Url).Away.Should().BeTrue();
    }
}
