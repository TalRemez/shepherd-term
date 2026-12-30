using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// "Still waiting" follow-up cards: after an answer is typed, a pane that prints no new line within
/// the follow-up window gets a new question card. Fake panes, fake clock, fake follow-up window,
/// temp folders, no real HTTP.
/// </summary>
public class TeamsFollowUpTests : IDisposable
{
    private const string Body = "Pick a color (red/green):";

    private readonly AskHarness _h = new();
    private readonly RecordingHttpHandler _handler = new();
    private readonly TeamsNotificationService _service;
    private bool _focused;

    public TeamsNotificationOptions Options { get; set; } = new()
    {
        Enabled = true,
        WebhookUrl = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET",
        OnlyWhenInactive = true,
        TwoWay = true,
        Recipient = AskHarness.Me,
    };

    public TeamsFollowUpTests()
    {
        _service = new TeamsNotificationService(() => Options, _handler, () => _h.Now, (_, _) => Task.CompletedTask, () => TimeSpan.Zero)
        {
            QuestionProvider = _h.Service.IssueQuestionFor,
            Log = _h.Service.Log,
        };
        _h.Service.FollowUps.Send = n => _service.DispatchAsync(n, Ctx());
    }

    public void Dispose() => _h.Dispose();

    private TeamsNotificationContext Ctx() =>
        new() { WorkspaceName = "Backend", PaneTitle = "Claude A", IsAppActive = _focused, IsAgent = true };

    private static TerminalNotification Question(IReadOnlyList<string>? options = null, IReadOnlyList<string>? menu = null) => new()
    {
        WorkspaceId = "ws-1",
        SurfaceId = "surface-1",
        PaneId = "pane-a",
        Title = "Agent",
        Body = Body,
        Source = NotificationSource.Cli,
        Ask = true,
        Options = options,
        Menu = menu,
    };

    /// <summary>Raises a question for pane A and returns its id (the card was posted).</summary>
    private async Task<string> AskAsync(IReadOnlyList<string>? options = null, IReadOnlyList<string>? menu = null)
    {
        var r = await _service.DispatchAsync(Question(options, menu), Ctx());
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        return r.QuestionId!;
    }

    private async Task AnswerAsync(string questionId, string action = "text", string? text = "red")
    {
        var d = await _h.Answer(questionId, action, text);
        d.Delivered.Should().BeTrue(d.Reason);
    }

    private JsonElement Payload(int i) => JsonDocument.Parse(_handler.Bodies[i]).RootElement;

    private static JsonElement Card(JsonElement payload) => JsonDocument.Parse(payload.GetProperty("card").GetString()!).RootElement;

    private static List<string?> Texts(JsonElement card) =>
        card.GetProperty("body").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "TextBlock")
            .Select(e => e.GetProperty("text").GetString()).ToList();

    private static List<string?> Actions(JsonElement card) =>
        card.GetProperty("body").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "ActionSet")
            .SelectMany(e => e.GetProperty("actions").EnumerateArray())
            .Select(a => a.GetProperty("data").GetProperty("action").GetString()).ToList();

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    private static string Prefix(string id) => id[..6] + "…";

    [Fact]
    public async Task NoNewLineWithinWindow_SendsStillWaitingCard_ForTheSamePane()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Host.Output("pane-a", "red"); // the echo of the typed answer: no new line

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(2);
        var followUp = Payload(1);
        followUp.GetProperty("kind").GetString().Should().Be("question");
        var newId = followUp.GetProperty("questionId").GetString()!;
        newId.Should().NotBe(q);
        _h.Service.Store.Find(newId)!.PaneId.Should().Be("pane-a");

        var texts = Texts(Card(followUp));
        texts[0].Should().Be("Claude A is still waiting");
        texts.Should().Contain(t => t!.Contains(Body) && t.Contains("Your answer 'red' was typed but the agent hasn't moved on."));
        Actions(Card(followUp)).Should().Equal("text");
        _h.FollowUpDelays.Should().Equal(TimeSpan.FromSeconds(8));
        LogText().Should().Contain($"FOLLOWUP sent q={Prefix(newId)} after={Prefix(q)} pane=pane-a");
    }

    [Fact]
    public async Task FollowUpCard_IsAnswerable_AndTypesIntoTheSamePane()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        await _h.ElapseFollowUpAsync();
        var newId = Payload(1).GetProperty("questionId").GetString()!;

        await AnswerAsync(newId, text: "green");

        _h.Host.Writes("pane-a").Should().Equal("red", "\r", "green", "\r");
    }

    [Theory]
    [InlineData("\r\nThanks!\r\n")]
    [InlineData("red\n")]
    public async Task NewLineAppears_NoFollowUp_LogsMovedOn(string output)
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Host.Output("pane-a", output);

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        LogText().Should().Contain("FOLLOWUP skipped reason=moved on");
    }

    [Fact]
    public async Task LocalInputAfterDelivery_NoFollowUp()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Service.FollowUps.OnLocalInput("pane-a");

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        LogText().Should().Contain("FOLLOWUP skipped reason=local input");
    }

    [Fact]
    public async Task LocalInputInAnotherPane_StillSendsFollowUp()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Service.FollowUps.OnLocalInput("pane-b");

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(2);
    }

    [Fact]
    public async Task PaneClosedAfterDelivery_NoFollowUp()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Service.FollowUps.OnPaneClosed("pane-a");

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        LogText().Should().Contain("FOLLOWUP skipped reason=pane closed");
    }

    [Fact]
    public async Task PaneGoneWhenWindowEnds_NoFollowUp()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _h.Host.Remove("pane-a");

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        LogText().Should().Contain("FOLLOWUP skipped reason=pane closed");
    }

    [Fact]
    public async Task AtMostThreeFollowUps_PerOriginalQuestion()
    {
        var id = await AskAsync();
        for (var i = 1; i <= 4; i++)
        {
            await AnswerAsync(id, text: $"try {i}");
            await _h.ElapseFollowUpAsync();
            if (i <= 3)
            {
                _handler.Bodies.Should().HaveCount(1 + i);
                id = Payload(i).GetProperty("questionId").GetString()!;
            }
        }

        _handler.Bodies.Should().HaveCount(4, "the original plus three follow-ups");
        LogText().Should().Contain("FOLLOWUP skipped reason=cap");
    }

    [Fact]
    public async Task SecondFollowUp_RepeatsTheOriginalQuestion_NotTheFirstFollowUp()
    {
        var q = await AskAsync();
        await AnswerAsync(q, text: "one");
        await _h.ElapseFollowUpAsync();
        await AnswerAsync(Payload(1).GetProperty("questionId").GetString()!, text: "two");
        await _h.ElapseFollowUpAsync();

        var texts = Texts(Card(Payload(2)));
        texts[0].Should().Be("Claude A is still waiting");
        var body = texts.Single(t => t!.Contains(Body))!;
        body.Should().Contain("Your answer 'two' was typed").And.NotContain("'one'");
        body.Split(Body).Should().HaveCount(2, "the original question appears once");
    }

    [Fact]
    public async Task WhileShepherdTermFocused_FollowUpIsDeferred_ThenSentOnDeactivate()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _focused = true;

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1);
        _service.PendingCount.Should().Be(1);
        await _service.OnAppFocusChanged(false);
        _handler.Bodies.Should().HaveCount(2);
        Texts(Card(Payload(1)))[0].Should().Be("Claude A is still waiting");
    }

    [Fact]
    public async Task WhileShepherdTermFocusedButAway_FollowUpIsSentRightAway()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _focused = true;
        Options = Options with { Away = true };

        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(2);
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task DeferredFollowUp_IsCancelledByLocalInput()
    {
        var q = await AskAsync();
        await AnswerAsync(q);
        _focused = true;
        await _h.ElapseFollowUpAsync();

        _service.OnLocalInput("pane-a");
        await _service.OnAppFocusChanged(false);

        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task FollowUp_CarriesTheOriginalOptionsHint()
    {
        var q = await AskAsync(options: ["red", "green"]);
        await AnswerAsync(q, text: "blue");
        await _h.ElapseFollowUpAsync();

        var card = Card(Payload(1));
        Texts(card).Should().Contain("Reply with one of: red · green");
        Actions(card).Should().Equal("text");
    }

    [Fact]
    public async Task FollowUp_CarriesTheOriginalMenuHint()
    {
        var q = await AskAsync(menu: ["Yes", "Yes, always", "No"]);
        await AnswerAsync(q, text: "yes");
        await _h.ElapseFollowUpAsync();

        Texts(Card(Payload(1))).Should().Contain("Reply with the number: 1) Yes  2) Yes, always  3) No");
    }

    [Theory]
    [InlineData("!2", null, "2")]
    [InlineData("!enter", null, "enter")]
    [InlineData("text", "", "Enter")]
    [InlineData("text:1", null, "1")]
    public async Task Summary_IsTheTypedTextOrKeyName(string action, string? text, string summary)
    {
        var q = await AskAsync();
        await AnswerAsync(q, action, text);
        await _h.ElapseFollowUpAsync();

        Texts(Card(Payload(1))).Should().Contain(t => t!.Contains($"Your answer '{summary}' was typed"));
    }

    [Fact]
    public async Task Summary_IsTruncatedTo40Characters()
    {
        var q = await AskAsync();
        await AnswerAsync(q, text: new string('a', 60));
        await _h.ElapseFollowUpAsync();

        var expected = new string('a', 39) + "…";
        Texts(Card(Payload(1))).Should().Contain(t => t!.Contains($"Your answer '{expected}' was typed"));
    }

    [Fact]
    public async Task Log_NeverContainsTheAnswerText()
    {
        var q = await AskAsync();
        await AnswerAsync(q, text: "secret-answer-text");
        await _h.ElapseFollowUpAsync();

        LogText().Should().Contain("FOLLOWUP sent").And.NotContain("secret-answer-text");
    }

    [Fact]
    public async Task OutputWatch_IsActiveOnlyDuringTheWindow()
    {
        var q = await AskAsync();
        _h.Host.Watchers("pane-a").Should().Be(0);
        await AnswerAsync(q);
        _h.Host.Watchers("pane-a").Should().Be(1);
        _h.Service.FollowUps.ActiveWatches.Should().Be(1);

        await _h.ElapseFollowUpAsync();

        _h.Host.Watchers("pane-a").Should().Be(0);
        _h.Service.FollowUps.ActiveWatches.Should().Be(0);
    }

    [Fact]
    public async Task FollowUpsOff_WhenWindowIsZero()
    {
        _h.Options = _h.Options with { FollowUpWindow = TimeSpan.Zero };
        var q = await AskAsync();
        await AnswerAsync(q);
        await _h.ElapseFollowUpAsync();

        _h.Host.Watchers("pane-a").Should().Be(0);
        _handler.Bodies.Should().HaveCount(1);
    }

    [Fact]
    public async Task QuestionNotIssuedThroughDispatch_GetsNoFollowUp()
    {
        var q = _h.Ask(_h.PaneA); // e.g. issued before a restart: what was asked is unknown
        await AnswerAsync(q.Id);
        await _h.ElapseFollowUpAsync();

        _h.FollowUpDelays.Should().BeEmpty();
        _handler.Bodies.Should().BeEmpty();
    }

    [Fact]
    public void FollowUpSeconds_ComesFromSettings_Default8()
    {
        new ShepherdSettings().TeamsFollowUpSeconds.Should().Be(8);
        TeamsAskOptions.FromSettings(new ShepherdSettings(), _ => null).FollowUpWindow.Should().Be(TimeSpan.FromSeconds(8));
        TeamsAskOptions.FromSettings(new ShepherdSettings { TeamsFollowUpSeconds = 0 }, _ => null).FollowUpWindow.Should().Be(TimeSpan.Zero);
        TeamsAskOptions.FromSettings(new ShepherdSettings { TeamsFollowUpSeconds = 30 }, _ => null).FollowUpWindow.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void FeedOutput_RaisesRawOutputReceived_SoDaemonPanesCanBeWatched()
    {
        var session = new TerminalSession("pane-x", 80, 24);
        var seen = new List<byte[]>();
        session.RawOutputReceived += seen.Add;

        session.FeedOutput(Encoding.UTF8.GetBytes("hello\r\n"));

        seen.Should().ContainSingle().Which.Should().Equal(Encoding.UTF8.GetBytes("hello\r\n"));
    }
}
