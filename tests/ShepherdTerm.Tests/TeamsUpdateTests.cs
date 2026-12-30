using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Updates that don't wait for a reply (<c>sterm notify --update</c>, OSC "[update] …"): an
/// answerable card worded as an update, plain-notification focus rules and rate limit, never
/// deferred, no follow-ups, and a reply typed into the pane with the usual safety rules. Fake
/// panes, fake clock, temp folders, no real HTTP.
/// </summary>
public class TeamsUpdateTests : IDisposable
{
    private readonly AskHarness _h = new();
    private readonly RecordingHttpHandler _handler = new();
    private readonly TeamsNotificationService _service;

    public TeamsNotificationOptions Options { get; set; } = new()
    {
        Enabled = true,
        WebhookUrl = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET",
        OnlyWhenInactive = true,
        MinIntervalSeconds = 60,
        TwoWay = true,
        Recipient = AskHarness.Me,
    };

    public TeamsUpdateTests()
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

    private static TeamsNotificationContext Ctx(bool active = false) =>
        new() { WorkspaceName = "Backend", PaneTitle = "Claude A", IsAppActive = active, IsAgent = true };

    private static TerminalNotification Update(string body = "Tests passed, starting the build", string? paneId = "pane-a") => new()
    {
        WorkspaceId = "ws-1",
        SurfaceId = "surface-1",
        PaneId = paneId,
        Title = "Build",
        Body = body,
        Source = NotificationSource.Cli,
        IsUpdate = true,
    };

    private JsonElement Payload(int i) => JsonDocument.Parse(_handler.Bodies[i]).RootElement;

    private static JsonElement Card(JsonElement payload) => JsonDocument.Parse(payload.GetProperty("card").GetString()!).RootElement;

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    private async Task<string> SendUpdateAsync(string body = "Tests passed, starting the build")
    {
        var r = await _service.DispatchAsync(Update(body), Ctx());
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        r.IsUpdate.Should().BeTrue();
        return r.QuestionId!;
    }

    // --- Card ---

    [Fact]
    public async Task UpdateCard_IsAnswerable14Card_WordedAsUpdate()
    {
        var id = await SendUpdateAsync();

        var payload = Payload(0);
        payload.GetProperty("kind").GetString().Should().Be("question", "the flow only takes replies to question cards");
        payload.GetProperty("questionId").GetString().Should().Be(id);
        var card = Card(payload);
        card.GetProperty("version").GetString().Should().Be("1.4");
        var body = card.GetProperty("body").EnumerateArray().ToList();
        body[0].GetProperty("text").GetString().Should().Be("ℹ Claude A: Build");
        var input = body.Single(e => e.GetProperty("type").GetString() == "Input.Text");
        input.GetProperty("id").GetString().Should().Be("answer");
        input.GetProperty("placeholder").GetString().Should().Be("Reply (optional)…");
        var actions = body.Single(e => e.GetProperty("type").GetString() == "ActionSet").GetProperty("actions").EnumerateArray().ToList();
        actions.Should().ContainSingle();
        actions[0].GetProperty("title").GetString().Should().Be("Send to agent");
        actions[0].GetProperty("data").GetProperty("questionId").GetString().Should().Be(id);
        actions[0].GetProperty("data").GetProperty("action").GetString().Should().Be("text");
        _h.Service.Store.Find(id)!.IsUpdate.Should().BeTrue();
    }

    [Fact]
    public async Task Update_WithoutPane_IsPlainNotifyCardWithUpdateTitle()
    {
        var r = await _service.DispatchAsync(Update(paneId: null), new TeamsNotificationContext { WorkspaceName = "Backend" });

        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        r.QuestionId.Should().BeNull();
        Payload(0).GetProperty("kind").GetString().Should().Be("notify");
        Card(Payload(0)).GetProperty("body")[0].GetProperty("text").GetString().Should().Be("ℹ Backend: Build");
        _handler.Bodies[0].Should().NotContain("Input.Text");
    }

    [Fact]
    public async Task Update_SentEvenWhenTwoWayRepliesAreOff()
    {
        Options = Options with { TwoWay = false };
        var r = await _service.DispatchAsync(Update(), Ctx());
        r.QuestionId.Should().NotBeNull("an update always offers the optional reply when answers can come back");
    }

    [Fact]
    public async Task Update_IsLoggedAsKindUpdate()
    {
        await SendUpdateAsync();
        LogText().Should().Contain("DISPATCH outcome=Sent kind=update pane=pane-a").And.Contain("ISSUED update");
        LogText().Should().NotContain("Tests passed");
    }

    // --- Focus rules: like plain notifications, never deferred ---

    [Fact]
    public async Task Update_WhileShepherdTermFocused_SkippedNotDeferred()
    {
        var r = await _service.DispatchAsync(Update(), Ctx(active: true));

        r.Outcome.Should().Be(TeamsDispatchOutcome.SkippedAppActive);
        _service.PendingCount.Should().Be(0);
        _handler.Bodies.Should().BeEmpty();
        _h.Service.Store.Outstanding().Should().BeEmpty("a skipped update must not leave a question behind");
    }

    [Fact]
    public async Task Update_WhileFocused_AwayOn_SentRightAway()
    {
        Options = Options with { Away = true };
        var r = await _service.DispatchAsync(Update(), Ctx(active: true));
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        _service.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task Update_OnlyAgentFilter_SkipsNonAgentPanes()
    {
        Options = Options with { OnlyAgentNotifications = true };
        var r = await _service.DispatchAsync(Update(), Ctx() with { IsAgent = false });
        r.Outcome.Should().Be(TeamsDispatchOutcome.SkippedNotAgent);
    }

    // --- Rate limit ---

    [Fact]
    public async Task Updates_RateLimitedPerPane_BurstCollapsedIntoNextCard()
    {
        await SendUpdateAsync("one");
        (await _service.DispatchAsync(Update("two"), Ctx())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        (await _service.DispatchAsync(Update("three"), Ctx())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        _handler.Bodies.Should().HaveCount(1);
        _h.Service.Store.Outstanding().Should().HaveCount(1, "suppressed updates issue no question");

        _h.Now += TimeSpan.FromSeconds(61);
        await SendUpdateAsync("four");
        _handler.Bodies.Should().HaveCount(2);
        Card(Payload(1)).GetProperty("body").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "TextBlock")
            .Select(e => e.GetProperty("text").GetString())
            .Should().Contain("+2 more updates from this pane collapsed since the last message");
    }

    [Fact]
    public async Task Updates_DoNotUseUpTheRateSlotOfPlainNotifications()
    {
        Options = Options with { TwoWay = false };
        await SendUpdateAsync();
        var plain = await _service.DispatchAsync(Update() with { IsUpdate = false }, Ctx());
        plain.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
    }

    [Fact]
    public async Task Updates_OtherPanes_NotRateLimitedTogether()
    {
        await SendUpdateAsync();
        var other = await _service.DispatchAsync(Update() with { PaneId = "pane-b" }, Ctx());
        other.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
    }

    // --- Replies ---

    [Fact]
    public async Task Reply_TypedIntoPaneThenEnter()
    {
        var id = await SendUpdateAsync();

        var d = await _h.Answer(id, "text", "also run the linter");

        d.Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("also run the linter", "\r");
        _h.Host.Writes("pane-b").Should().BeEmpty();
    }

    [Fact]
    public async Task Reply_ControlCharactersStripped()
    {
        var id = await SendUpdateAsync();
        await _h.Answer(id, "text", "ok\u001b[2J\u0003 go\nnow");
        _h.Host.Typed("pane-a").Should().Be("ok[2J go now\r");
    }

    [Fact]
    public async Task Reply_Empty_NothingTyped()
    {
        var id = await SendUpdateAsync();

        var d = await _h.Answer(id, "text", "   ");

        d.Delivered.Should().BeFalse();
        d.Reason.Should().Be("empty message");
        _h.Host.TotalWrites.Should().Be(0, "nobody is waiting: a stray Enter could accept the agent's next prompt");
    }

    [Fact]
    public async Task Reply_KeyAction_Rejected()
    {
        var id = await SendUpdateAsync();
        var d = await _h.Answer(id, "!y");
        d.Reason.Should().Be("invalid action");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task Reply_AtMostOnce()
    {
        var id = await SendUpdateAsync();
        (await _h.Answer(id, "text", "first")).Delivered.Should().BeTrue();
        var second = await _h.Answer(id, "text", "second");
        second.Reason.Should().Be("already answered");
        _h.Host.Typed("pane-a").Should().Be("first\r");
    }

    [Fact]
    public async Task Reply_AfterAgentExited_NotTyped_UserTold()
    {
        _h.Host.SetState("pane-a", shellHasChild: true);
        var id = await SendUpdateAsync();
        _h.Host.Prompt("pane-a");

        var d = await _h.Answer(id, "text", "keep going");

        d.Reason.Should().Be("agent finished");
        _h.Host.TotalWrites.Should().Be(0);
        _handler.Bodies.Should().HaveCount(2);
        Payload(1).GetProperty("kind").GetString().Should().Be("notify");
        Payload(1).GetProperty("text").GetString().Should().Contain("had already finished");
    }

    [Fact]
    public async Task Reply_GetsNoStillWaitingFollowUp()
    {
        var id = await SendUpdateAsync();

        await _h.Answer(id, "text", "noted");
        _h.Service.FollowUps.ActiveWatches.Should().Be(0, "nobody waits on an update, so nothing is watched");
        await _h.ElapseFollowUpAsync();

        _handler.Bodies.Should().HaveCount(1, "no 'still waiting' card for an update");
        LogText().Should().NotContain("FOLLOWUP");
    }

    [Fact]
    public async Task Reply_FromOtherAccount_Rejected()
    {
        _h.Options = _h.Options with { MyAccount = AskHarness.Me };
        var id = await SendUpdateAsync();
        var d = await _h.Answer(id, "text", "hi", upn: "mallory@contoso.com");
        d.Reason.Should().Be("responder is not my account");
        _h.Host.TotalWrites.Should().Be(0);
    }

    // --- Marking: CLI, OSC, NotificationService ---

    [Fact]
    public void NotificationService_UpdateFlag_SetsIsUpdate_NotForAsk()
    {
        var service = new NotificationService();
        TerminalNotification? added = null;
        service.NotificationAdded += n => added = n;

        service.AddNotification("ws", "s", "p", "Build", null, "done", NotificationSource.Cli, update: true);
        added!.IsUpdate.Should().BeTrue();
        added.Ask.Should().BeFalse();

        service.AddNotification("ws", "s", "p", "Q", null, "?", NotificationSource.Cli, ask: true, update: true);
        added.IsUpdate.Should().BeFalse("a question is something the agent waits on");
    }

    [Theory]
    [InlineData("[update] Claude", "Tests passed", true, "Claude", "Tests passed")]
    [InlineData("Terminal", "[UPDATE] Tests passed", true, "Terminal", "Tests passed")]
    [InlineData("  [update]", "x", true, "", "x")]
    [InlineData("Claude", "Needs input [update]", false, "Claude", "Needs input [update]")]
    [InlineData("Claude", "Allow edit?", false, "Claude", "Allow edit?")]
    public void UpdateMarker_OnlyAtTheStart(string title, string body, bool expected, string expectedTitle, string expectedBody)
    {
        TeamsUpdateMarker.TryStrip(title, body, out var t, out var b).Should().Be(expected);
        t.Should().Be(expectedTitle);
        b.Should().Be(expectedBody);
    }

    [Fact]
    public void Cli_NotifyUpdate_TextBecomesBody_TitleDefaultsToUpdate()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--update", "tests passed, starting the build"], ask: false, _ => null);

        args["update"].Should().Be("true");
        args["body"].Should().Be("tests passed, starting the build");
        args["title"].Should().Be("Update");
        args.Should().NotContainKey("ask");
    }

    [Fact]
    public void Cli_NotifyUpdate_KeepsExplicitTitleAndBody()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "Claude", "--body", "Build started", "--update"], ask: false, _ => null);

        args["update"].Should().Be("true");
        args["title"].Should().Be("Claude");
        args["body"].Should().Be("Build started");
    }

    [Fact]
    public void Cli_PlainNotify_HasNoUpdateFlag()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "T", "--body", "B"], ask: false, _ => null);
        args.Should().NotContainKey("update");
    }

    [Fact]
    public void Cli_Ask_IgnoresUpdate()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--body", "Proceed?", "--update"], ask: true, _ => null);
        args.Should().NotContainKey("update");
    }
}
