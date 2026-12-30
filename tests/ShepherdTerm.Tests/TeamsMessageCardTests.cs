using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The "Message an agent" card: one live card with a pane dropdown (opaque tokens), delivery to the
/// chosen pane only, the usual security checks, a fresh card after use, and throttled refreshes
/// when panes open or close. Fake panes, fake clock, temp folders, no real HTTP.
/// </summary>
public class TeamsMessageCardTests : IDisposable
{
    private readonly AskHarness _h = new();
    private readonly ConcurrentQueue<string> _posts = new();
    private TeamsMessageCardService _cards;

    public bool CanPost { get; set; } = true;
    public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.Accepted;
    public List<TerminalNotification> Notices { get; } = [];

    public TeamsMessageCardTests()
    {
        _cards = CreateCards();
        _h.Service.Processor.NotifyUser = n => { lock (Notices) Notices.Add(n); return Task.CompletedTask; };
    }

    public void Dispose() => _h.Dispose();

    private TeamsMessageCardService CreateCards() => new(
        _h.Service,
        () => CanPost,
        _h.Host.ListPanes,
        () => AskHarness.Me,
        json =>
        {
            _posts.Enqueue(json);
            var ok = (int)PostStatus < 300;
            return Task.FromResult(new TeamsSendResult(ok, (int)PostStatus, ok ? "OK" : "error", 1));
        },
        () => _h.Now);

    private List<string> Posts => _posts.ToList();

    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement Card(string json) => JsonDocument.Parse(Payload(json).GetProperty("card").GetString()!).RootElement;

    private static List<(string Title, string Value)> Choices(string json) =>
        Card(json).GetProperty("body").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "Input.ChoiceSet")
            .GetProperty("choices").EnumerateArray()
            .Select(c => (c.GetProperty("title").GetString()!, c.GetProperty("value").GetString()!))
            .ToList();

    private string Token(string json, string title) => Choices(json).Single(c => c.Title == title).Value;

    private async Task<(string Id, string Json)> PostFirstAsync()
    {
        var id = await _cards.TickAsync();
        id.Should().NotBeNull();
        return (id!, Posts[^1]);
    }

    private string LogText() => SharedFileRead.ReadAllText(_h.LogPath);

    // --- Card JSON ---

    [Fact]
    public async Task Card_Is14Question_WithPaneDropdownOfTokens_NoRawPaneIds()
    {
        var (id, json) = await PostFirstAsync();

        var payload = Payload(json);
        payload.GetProperty("kind").GetString().Should().Be("question");
        payload.GetProperty("questionId").GetString().Should().Be(id);
        payload.GetProperty("recipient").GetString().Should().Be(AskHarness.Me);
        var card = Card(json);
        card.GetProperty("version").GetString().Should().Be("1.4");
        var body = card.GetProperty("body").EnumerateArray().ToList();
        body[0].GetProperty("text").GetString().Should().Be("💬 Message an agent");

        var choiceSet = body.Single(e => e.GetProperty("type").GetString() == "Input.ChoiceSet");
        choiceSet.GetProperty("id").GetString().Should().Be("pane");
        choiceSet.GetProperty("style").GetString().Should().Be("compact");
        var choices = Choices(json);
        choices.Select(c => c.Title).Should().Equal("Backend / Claude A", "Backend / Claude B");
        choices.Select(c => c.Value).Should().OnlyHaveUniqueItems().And.AllSatisfy(v => v.Should().MatchRegex("^[a-z2-7]{10}$"));

        var input = body.Single(e => e.GetProperty("type").GetString() == "Input.Text");
        input.GetProperty("id").GetString().Should().Be("answer");
        var actions = body.Single(e => e.GetProperty("type").GetString() == "ActionSet").GetProperty("actions").EnumerateArray().ToList();
        actions.Should().ContainSingle();
        actions[0].GetProperty("title").GetString().Should().Be("Send");
        actions[0].GetProperty("data").GetProperty("questionId").GetString().Should().Be(id);
        actions[0].GetProperty("data").GetProperty("action").GetString().Should().Be("text");

        foreach (var raw in new[] { "pane-a", "pane-b", "surface-1", "ws-1" })
            json.Should().NotContain(raw, "pane ids never leave Shepherd Term");
    }

    [Fact]
    public void ChoiceLabels_ArePlainOneLineAndCapped()
    {
        TeamsCardBuilder.PaneChoiceLabel("Back*end", "Claude\nA").Should().Be("Back*end / Claude A", "a dropdown label is not markdown");
        TeamsCardBuilder.PaneChoiceLabel(null, "  ").Should().Be("pane");
        TeamsCardBuilder.PaneChoiceLabel("W", new string('x', 200)).Length.Should().BeLessThanOrEqualTo(TeamsCardBuilder.MaxChoiceLabelLength);
    }

    [Fact]
    public async Task Card_TokensDifferPerCard()
    {
        var (_, first) = await PostFirstAsync();
        _cards = CreateCards();
        _h.Now += TimeSpan.FromDays(2); // expired → a fresh card
        var second = await _cards.TickAsync();
        second.Should().NotBeNull();
        Choices(Posts[^1]).Select(c => c.Value).Should().NotIntersectWith(Choices(first).Select(c => c.Value));
    }

    // --- Answer parsing ---

    [Fact]
    public void Parser_ReadsPaneField()
    {
        var json = AskHarness.AnswerJson("an2t5amjjr95q8hmkbb56g87y8", "text", "hi", pane: "tok1234567");
        TeamsAnswerParser.TryParse(json, out var answer, out _).Should().BeTrue();
        answer.Pane.Should().Be("tok1234567");
        answer.Text.Should().Be("hi");
    }

    [Fact]
    public void Parser_WithoutPane_PaneIsNull_OtherFieldsUnchanged()
    {
        TeamsAnswerParser.TryParse(AskHarness.AnswerJson("an2t5amjjr95q8hmkbb56g87y8", "text", "yes"), out var answer, out _).Should().BeTrue();
        answer.Pane.Should().BeNull();
        answer.Action.Should().Be("text");
    }

    [Fact]
    public void Parser_PaneInFlatAndBodyShapes()
    {
        var flat = """{"questionId":"an2t5amjjr95q8hmkbb56g87y8","action":"text","answer":"x","pane":"abc"}""";
        TeamsAnswerParser.TryParse(flat, out var a, out _).Should().BeTrue();
        a.Pane.Should().Be("abc");
        var body = """{"body":{"responder":{"userPrincipalName":"tal@contoso.com"},"data":{"questionId":"an2t5amjjr95q8hmkbb56g87y8","action":"text","answer":"x","pane":"def"}}}""";
        TeamsAnswerParser.TryParse(body, out var b, out _).Should().BeTrue();
        b.Pane.Should().Be("def");
        b.ResponderUpn.Should().Be("tal@contoso.com");
    }

    // --- Delivery ---

    [Fact]
    public async Task Answer_TypedIntoChosenPaneOnly()
    {
        var (id, json) = await PostFirstAsync();

        var d = await _h.Answer(id, "text", "run the tests", pane: Token(json, "Backend / Claude B"));

        d.Delivered.Should().BeTrue();
        d.Target!.PaneId.Should().Be("pane-b");
        _h.Host.Writes("pane-b").Should().Equal("run the tests", "\r");
        _h.Host.Writes("pane-a").Should().BeEmpty();
        LogText().Should().Contain("kind=message").And.Contain("pane=pane-b").And.NotContain("run the tests");
    }

    [Fact]
    public async Task Answer_Sanitized()
    {
        var (id, json) = await PostFirstAsync();
        await _h.Answer(id, "text", "a\u001b]0;x\u0007b\r\nc", pane: Token(json, "Backend / Claude A"));
        _h.Host.Typed("pane-a").Should().Be("a]0;xb c\r");
    }

    [Fact]
    public async Task Answer_UnknownToken_Rejected_NothingTyped()
    {
        var (id, _) = await PostFirstAsync();

        var d = await _h.Answer(id, "text", "hi", pane: "pane-a");

        d.Reason.Should().Be("unknown pane choice", "a raw pane id is not a token");
        _h.Host.TotalWrites.Should().Be(0);
        _h.Service.Store.Find(id)!.AnsweredAt.Should().BeNull();
    }

    [Fact]
    public async Task Answer_TokenFromAnotherCard_Rejected()
    {
        var (first, firstJson) = await PostFirstAsync();
        await _h.Answer(first, "text", "one", pane: Token(firstJson, "Backend / Claude A"));
        await _cards.WhenIdle();
        var second = _cards.LiveCardId!;
        second.Should().NotBe(first);

        var d = await _h.Answer(second, "text", "two", pane: Token(firstJson, "Backend / Claude A"));

        d.Reason.Should().Be("unknown pane choice");
        _h.Host.Typed("pane-a").Should().Be("one\r");
    }

    [Fact]
    public async Task Answer_NoPaneChosen_Rejected()
    {
        var (id, _) = await PostFirstAsync();
        var d = await _h.Answer(id, "text", "hi");
        d.Reason.Should().Be("no pane chosen");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task Answer_EmptyText_NothingTyped()
    {
        var (id, json) = await PostFirstAsync();
        var d = await _h.Answer(id, "text", "", pane: Token(json, "Backend / Claude A"));
        d.Reason.Should().Be("empty message");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task Answer_PaneClosed_Rejected_UserTold()
    {
        var (id, json) = await PostFirstAsync();
        _h.Host.Remove("pane-b");

        var d = await _h.Answer(id, "text", "hello", pane: Token(json, "Backend / Claude B"));

        d.Reason.Should().Be("pane no longer exists");
        _h.Host.TotalWrites.Should().Be(0);
        Notices.Should().ContainSingle().Which.Body.Should().Contain("Backend / Claude B is no longer open");
    }

    [Fact]
    public async Task Answer_PaneAtShellPrompt_NotTyped_UserTold()
    {
        _h.Host.SetShellHasChild("pane-a", false);
        var (id, json) = await PostFirstAsync();

        var d = await _h.Answer(id, "text", "rm -rf build", pane: Token(json, "Backend / Claude A"));

        d.Reason.Should().Be("no agent running");
        _h.Host.TotalWrites.Should().Be(0, "text sent to a shell prompt would run as a command");
        _h.Service.Store.Find(id)!.AnsweredAt.Should().NotBeNull("the answer is used up either way");
        Notices.Should().ContainSingle().Which.Body.Should().Contain("is at a shell prompt").And.Contain("rm -rf build");
        LogText().Should().NotContain("rm -rf");
    }

    [Fact]
    public async Task Answer_AgentRunning_Delivered()
    {
        _h.Host.SetState("pane-a", promptCount: 3, shellHasChild: true);
        var (id, json) = await PostFirstAsync();
        (await _h.Answer(id, "text", "continue", pane: Token(json, "Backend / Claude A"))).Delivered.Should().BeTrue();
    }

    [Fact]
    public async Task Answer_AtMostOnce()
    {
        var (id, json) = await PostFirstAsync();
        var token = Token(json, "Backend / Claude A");
        (await _h.Answer(id, "text", "one", pane: token)).Delivered.Should().BeTrue();
        (await _h.Answer(id, "text", "two", pane: token)).Reason.Should().Be("already answered");
        _h.Host.Typed("pane-a").Should().Be("one\r");
    }

    [Fact]
    public async Task Answer_OtherResponder_Rejected()
    {
        _h.Options = _h.Options with { MyAccount = AskHarness.Me };
        var (id, json) = await PostFirstAsync();
        var d = await _h.Answer(id, "text", "hi", upn: "mallory@contoso.com", pane: Token(json, "Backend / Claude A"));
        d.Reason.Should().Be("responder is not my account");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task Answer_KeyAction_Rejected()
    {
        var (id, json) = await PostFirstAsync();
        var d = await _h.Answer(id, "!y", pane: Token(json, "Backend / Claude A"));
        d.Reason.Should().Be("invalid action");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task Answer_GetsNoFollowUp()
    {
        var (id, json) = await PostFirstAsync();
        await _h.Answer(id, "text", "hi", pane: Token(json, "Backend / Claude A"));
        _h.Service.FollowUps.ActiveWatches.Should().Be(0);
    }

    // --- Re-post after use, single live card ---

    [Fact]
    public async Task AfterUse_FreshCardPostedRightAway()
    {
        var (id, json) = await PostFirstAsync();

        await _h.Answer(id, "text", "hi", pane: Token(json, "Backend / Claude A"));
        await _cards.WhenIdle();

        Posts.Should().HaveCount(2);
        _cards.LiveCardId.Should().NotBe(id).And.Be(Payload(Posts[1]).GetProperty("questionId").GetString());
        LogText().Should().Contain("MESSAGECARD posted").And.Contain("reason=used");
    }

    [Fact]
    public async Task AfterRejectedSubmission_FreshCardPostedToo()
    {
        var (id, _) = await PostFirstAsync();
        await _h.Answer(id, "text", "hi"); // no pane chosen: rejected, but the Teams card is used up
        await _cards.WhenIdle();
        Posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task RepeatedTicks_OnlyOneLiveCard()
    {
        await PostFirstAsync();
        for (var i = 0; i < 20; i++)
        {
            _h.Now += TimeSpan.FromMinutes(1);
            (await _cards.TickAsync()).Should().BeNull();
        }
        Posts.Should().HaveCount(1);
    }

    [Fact]
    public async Task Restart_LiveCardRemembered_NoSecondCard()
    {
        var (id, _) = await PostFirstAsync();
        _h.Restart();
        _cards = CreateCards();

        (await _cards.TickAsync("startup")).Should().BeNull();
        Posts.Should().HaveCount(1);
        _cards.LiveCardId.Should().Be(id);
    }

    [Fact]
    public async Task Expired_Reposted()
    {
        await PostFirstAsync();
        _h.Now += TimeSpan.FromHours(24);
        (await _cards.TickAsync()).Should().NotBeNull();
        Posts.Should().HaveCount(2);
    }

    // --- Refresh when panes change ---

    [Fact]
    public async Task PaneOpened_RefreshedAtMostEvery5Minutes()
    {
        var (first, _) = await PostFirstAsync();
        _h.Host.Add(new TeamsPaneRef("ws-2", "surface-9", "pane-c"), "Frontend", "Codex");

        _h.Now += TimeSpan.FromMinutes(4);
        (await _cards.TickAsync()).Should().BeNull("the last card is younger than 5 minutes");

        _h.Now += TimeSpan.FromMinutes(1);
        var second = await _cards.TickAsync();
        second.Should().NotBeNull();
        Choices(Posts[^1]).Select(c => c.Title).Should().Contain("Frontend / Codex");
        _h.Service.Store.Find(first)!.SupersededBy.Should().Be(second);
        LogText().Should().Contain("reason=panes changed");

        _h.Now += TimeSpan.FromMinutes(10);
        (await _cards.TickAsync()).Should().BeNull("the card was not used and the pane list didn't change again");
        Posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task PaneClosed_Refreshed()
    {
        await PostFirstAsync();
        _h.Host.Remove("pane-b");
        _h.Now += TimeSpan.FromMinutes(5);
        (await _cards.TickAsync()).Should().NotBeNull();
        Choices(Posts[^1]).Select(c => c.Title).Should().Equal("Backend / Claude A");
    }

    [Fact]
    public async Task PaneTitleChanged_NotReposted()
    {
        await PostFirstAsync();
        _h.Host.Add(_h.PaneA, "Backend", "✳ Claude A (working)");
        _h.Now += TimeSpan.FromMinutes(30);
        (await _cards.TickAsync()).Should().BeNull();
        Posts.Should().HaveCount(1);
    }

    [Fact]
    public async Task SupersededCard_StillWorks_WhilePaneExists()
    {
        var (first, firstJson) = await PostFirstAsync();
        _h.Host.Add(new TeamsPaneRef("ws-2", "surface-9", "pane-c"), "Frontend", "Codex");
        _h.Now += TimeSpan.FromMinutes(5);
        var second = await _cards.TickAsync();

        var d = await _h.Answer(first, "text", "from the old card", pane: Token(firstJson, "Backend / Claude A"));

        d.Delivered.Should().BeTrue();
        _h.Host.Typed("pane-a").Should().Be("from the old card\r");
        await _cards.WhenIdle();
        _cards.LiveCardId.Should().Be(second, "answering an older card doesn't replace the live one");
        Posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task SupersededCard_PaneGone_Rejected()
    {
        var (first, firstJson) = await PostFirstAsync();
        _h.Host.Remove("pane-b");
        _h.Now += TimeSpan.FromMinutes(5);
        await _cards.TickAsync();

        var d = await _h.Answer(first, "text", "hi", pane: Token(firstJson, "Backend / Claude B"));
        d.Reason.Should().Be("pane no longer exists");
    }

    // --- When no card is posted ---

    [Fact]
    public async Task SettingOff_NoCard()
    {
        _h.Options = _h.Options with { MessageCard = false };
        (await _cards.TickAsync()).Should().BeNull();
        Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task TeamsOff_OrNotConfigured_NoCard_NoQuestionIssued()
    {
        CanPost = false;
        (await _cards.TickAsync()).Should().BeNull();
        _h.Options = _h.Options with { Enabled = false };
        CanPost = true;
        (await _cards.TickAsync()).Should().BeNull();
        Posts.Should().BeEmpty();
        _h.Service.Store.Outstanding().Should().BeEmpty();
    }

    [Fact]
    public async Task NoPanes_NoCard()
    {
        _h.Host.Remove("pane-a");
        _h.Host.Remove("pane-b");
        (await _cards.TickAsync()).Should().BeNull();
        Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task PostFailed_RetriedAfterAMinute_NotEveryTick()
    {
        PostStatus = HttpStatusCode.BadRequest;
        (await _cards.TickAsync()).Should().BeNull();
        _h.Now += TimeSpan.FromSeconds(30);
        (await _cards.TickAsync()).Should().BeNull();
        Posts.Should().HaveCount(1);
        _cards.LiveCardId.Should().BeNull();

        PostStatus = HttpStatusCode.Accepted;
        _h.Now += TimeSpan.FromSeconds(31);
        (await _cards.TickAsync()).Should().NotBeNull();
        Posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task ManyPanes_CappedAt50()
    {
        for (var i = 0; i < 60; i++)
            _h.Host.Add(new TeamsPaneRef("ws-x", "s-x", $"p{i}"), "W", $"P{i}");
        var (_, json) = await PostFirstAsync();
        Choices(json).Should().HaveCount(TeamsMessageCardService.MaxPanes);
    }

    // --- Settings ---

    [Fact]
    public void Setting_DefaultOn()
    {
        new ShepherdSettings().TeamsMessageCardEnabled.Should().BeTrue();
        TeamsAskOptions.FromSettings(new ShepherdSettings(), _ => null).MessageCard.Should().BeTrue();
    }

    [Fact]
    public void Setting_OldSettingsFileWithoutKey_On()
    {
        var s = SettingsService.Deserialize("""{"teamsNotificationsEnabled": true, "teamsQuestionLifetimeHours": 48}""", out _);
        s.TeamsMessageCardEnabled.Should().BeTrue();
        s.TeamsQuestionLifetimeHours.Should().Be(48);
    }

    [Fact]
    public void Setting_ExplicitOff_Kept()
    {
        var s = SettingsService.Deserialize("""{"teamsMessageCardEnabled": false}""", out _);
        s.TeamsMessageCardEnabled.Should().BeFalse();
        TeamsAskOptions.FromSettings(s, _ => null).MessageCard.Should().BeFalse();
    }
}
