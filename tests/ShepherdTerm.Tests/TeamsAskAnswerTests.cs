using System.Text.Json;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Question ids and the persisted question store (temp files only).</summary>
public class TeamsQuestionStoreTests : IDisposable
{
    private readonly AskHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void NewId_Is26LowercaseBase32Chars()
    {
        var id = TeamsQuestionStore.NewId();
        id.Should().HaveLength(26).And.MatchRegex("^[a-z2-7]{26}$");
        TeamsQuestionStore.IsWellFormedId(id).Should().BeTrue();
    }

    [Fact]
    public void NewId_ManyIds_AreUniqueAndUseTheWholeAlphabet()
    {
        var ids = Enumerable.Range(0, 2000).Select(_ => TeamsQuestionStore.NewId()).ToList();
        ids.Should().OnlyHaveUniqueItems();
        // Cryptographic randomness: every base32 symbol shows up, and no position is constant.
        ids.SelectMany(i => i).Distinct().Should().HaveCount(32);
        for (var pos = 0; pos < 25; pos++)
            ids.Select(i => i[pos]).Distinct().Count().Should().BeGreaterThan(16, $"position {pos} must vary");
    }

    [Theory]
    [InlineData("an2t5amjjr95q8hmkbb56g87y8", true)]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("short", false)]
    [InlineData("an2t5amjjr95q8hmkbb56g87y8-x", false)]
    [InlineData("../../etc/passwd/aaaaaaaaaaaaaaa", false)]
    [InlineData("0123456789abcdef0123456789abcdef0", false)]
    [InlineData(null, false)]
    public void IsWellFormedId(string? id, bool expected) => TeamsQuestionStore.IsWellFormedId(id).Should().Be(expected);

    [Fact]
    public void Issue_PersistsAcrossRestart()
    {
        var q = _h.Ask(_h.PaneA);
        _h.Restart();

        var found = _h.Service.Store.Find(q.Id);
        found.Should().NotBeNull();
        found!.PaneId.Should().Be("pane-a");
        found.ExpiresAt.Should().Be(_h.Now + TimeSpan.FromHours(24));
        File.ReadAllText(_h.StatePath).Should().Contain(q.Id);
    }

    [Fact]
    public void TryClaim_SucceedsOnce_AndIsPersisted()
    {
        var q = _h.Ask(_h.PaneA);
        _h.Service.Store.TryClaim(q.Id).Should().BeNull();
        _h.Service.Store.TryClaim(q.Id).Should().Be("already answered");
        _h.Restart();
        _h.Service.Store.TryClaim(q.Id).Should().Be("already answered");
    }

    [Fact]
    public void Issue_SeveralQuestionsPerPane_AllOutstanding()
    {
        var q1 = _h.Ask(_h.PaneA);
        var q2 = _h.Ask(_h.PaneA);
        q1.Id.Should().NotBe(q2.Id);
        _h.Service.Store.Outstanding().Select(q => q.Id).Should().BeEquivalentTo([q1.Id, q2.Id]);
    }

    [Fact]
    public void OldQuestions_ArePrunedAWeekAfterExpiry()
    {
        var old = _h.Ask(_h.PaneA);
        _h.Now += TimeSpan.FromHours(24) + TeamsQuestionStore.KeepAfterExpiry + TimeSpan.FromMinutes(1);
        _h.Ask(_h.PaneB);
        _h.Service.Store.Find(old.Id).Should().BeNull();
    }

    [Fact]
    public void CorruptStateFile_StartsEmpty()
    {
        File.WriteAllText(_h.StatePath, "{ not json");
        _h.Restart();
        _h.Service.Store.Outstanding().Should().BeEmpty();
        _h.Ask(_h.PaneA).Id.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void IssueQuestion_NoAnswersFolderOrDisabled_ReturnsNull()
    {
        _h.Options = _h.Options with { AnswersFolder = null };
        _h.Service.IssueQuestion(_h.PaneA, "Backend", "Claude A").Should().BeNull();
        _h.Options = _h.Options with { AnswersFolder = _h.Answers, Enabled = false };
        _h.Service.IssueQuestion(_h.PaneA, "Backend", "Claude A").Should().BeNull();
    }
}

/// <summary>Answer file parsing across the shapes a flow may write.</summary>
public class TeamsAnswerParserTests
{
    /// <summary>Exactly what the user's real flow wrote (ids, tenant and names anonymised).</summary>
    private const string RealFlowFile =
        """{"responseTime":"2026-12-30T00:19:30.0859907Z","responder":{"objectId":"00000000-0000-0000-0000-000000000001","tenantId":"00000000-0000-0000-0000-000000000002","email":"Jane.Doe@contoso.com","userPrincipalName":"jdoe@contoso.com","displayName":"Doe, Jane"},"submitActionId":"Send","messageId":"1798589803433","messageLink":"https://teams.microsoft.com/l/message/0/1","data":{"answer":"1","action":"text","questionId":"an2t5amjjr95q8hmkbb56g87y8"}}""";

    [Fact]
    public void RealFlowFile_IsParsed()
    {
        TeamsAnswerParser.TryParse(RealFlowFile, out var a, out var error).Should().BeTrue(error);
        a.QuestionId.Should().Be("an2t5amjjr95q8hmkbb56g87y8");
        a.Action.Should().Be("text");
        a.Text.Should().Be("1");
        a.ResponderUpn.Should().Be("jdoe@contoso.com");
        a.ResponderName.Should().Be("Doe, Jane");
    }

    /// <summary>Real file for a quick button with the text box left empty: "answer" is absent, not "".</summary>
    private const string RealFlowButtonFile =
        """{"responseTime":"2026-12-30T00:31:02.1Z","responder":{"objectId":"00000000-0000-0000-0000-000000000001","tenantId":"00000000-0000-0000-0000-000000000002","email":"Jane.Doe@contoso.com","userPrincipalName":"jdoe@contoso.com","displayName":"Doe, Jane"},"submitActionId":"3) No","messageId":"1798590000000","messageLink":"https://teams.microsoft.com/l/message/0/2","data":{"action":"!3","questionId":"an2t5amjjr95q8hmkbb56g87y8"}}""";

    [Fact]
    public void RealFlowButtonFile_WithoutAnswerKey_IsParsed()
    {
        TeamsAnswerParser.TryParse(RealFlowButtonFile, out var a, out var error).Should().BeTrue(error);
        a.Action.Should().Be("!3");
        a.Text.Should().BeNull();
        a.ResponderUpn.Should().Be("jdoe@contoso.com");
    }

    [Theory]
    [InlineData("data")]
    [InlineData("body")]
    [InlineData("flat")]
    public void Shapes_AllParseToTheSameAnswer(string shape)
    {
        var json = AskHarness.AnswerJson("abcdefghijklmnopqrstuvwxyz", "!y", "hello", shape: shape);
        TeamsAnswerParser.TryParse(json, out var a, out var error).Should().BeTrue(error);
        a.QuestionId.Should().Be("abcdefghijklmnopqrstuvwxyz");
        a.Action.Should().Be("!y");
        a.Text.Should().Be("hello");
        if (shape != "flat")
            a.ResponderUpn.Should().Be(AskHarness.Me);
    }

    [Fact]
    public void DataAsJsonString_IsAccepted()
    {
        var json = JsonSerializer.Serialize(new { data = JsonSerializer.Serialize(new { questionId = "abcdefghijklmnopqrstuvwxyz", action = "!1" }) });
        TeamsAnswerParser.TryParse(json, out var a, out _).Should().BeTrue();
        a.Action.Should().Be("!1");
    }

    [Fact]
    public void PropertyNames_AreCaseInsensitive()
    {
        TeamsAnswerParser.TryParse("""{"Data":{"QuestionId":"abcdefghijklmnopqrstuvwxyz","Action":"!n"}}""", out var a, out _).Should().BeTrue();
        a.Action.Should().Be("!n");
        a.ResponderUpn.Should().BeNull();
    }

    [Fact]
    public void EmailIsUsed_WhenUpnMissing()
    {
        TeamsAnswerParser.TryParse("""{"responder":{"email":"a@b.c"},"data":{"questionId":"abcdefghijklmnopqrstuvwxyz","action":"!n"}}""", out var a, out _).Should().BeTrue();
        a.ResponderUpn.Should().Be("a@b.c");
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[1,2]", "not a JSON object")]
    [InlineData("""{"data":{"action":"!1"}}""", "no questionId")]
    [InlineData("""{"data":{"questionId":"abcdefghijklmnopqrstuvwxyz"}}""", "no action")]
    [InlineData("""{"responder":{}}""", "no card data")]
    public void Invalid_ReportsReason(string json, string reason)
    {
        TeamsAnswerParser.TryParse(json, out _, out var error).Should().BeFalse();
        error.Should().StartWith(reason);
    }
}

/// <summary>Validation and delivery of answers (fake panes, temp state, fake clock).</summary>
public class TeamsAnswerProcessorTests : IDisposable
{
    private readonly AskHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData("!1", "1")]
    [InlineData("!3", "3")]
    [InlineData("!9", "9")]
    [InlineData("!y", "y")]
    [InlineData("!n", "n")]
    [InlineData("!enter", "\r")]
    [InlineData("!esc", "\u001b")]
    [InlineData("!up", "\u001b[A")]
    [InlineData("!down", "\u001b[B")]
    [InlineData("!tab", "\t")]
    [InlineData("!ctrl-c", "\u0003")]
    [InlineData("!ENTER", "\r")]
    public async Task KeyAction_SendsExactlyThatKey(string action, string bytes)
    {
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, action, text: "ignored when a button is pressed");
        d.Delivered.Should().BeTrue(d.Reason);
        _h.Host.Writes("pane-a").Should().Equal(bytes);
        _h.Delays.Should().BeEmpty();
    }

    [Fact]
    public async Task QuickButton_WithAnswerKeyAbsent_SendsTheKey()
    {
        var q = _h.Ask(_h.PaneA);
        var file = $$$"""{"responder":{"userPrincipalName":"{{{AskHarness.Me}}}"},"submitActionId":"3) No","data":{"action":"!3","questionId":"{{{q.Id}}}"}}""";
        var d = await _h.Service.Processor.HandleAsync(new TeamsAnswerFile(Path.Combine(_h.Answers, q.Id + ".json"), file, _h.Now));
        d.Delivered.Should().BeTrue(d.Reason);
        _h.Host.Writes("pane-a").Should().Equal("3");
    }

    [Fact]
    public async Task TextAction_TypesText_ThenEnterAsSeparateWriteAfterDelay()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text", "yes, option 2")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("yes, option 2", "\r");
        _h.Delays.Should().Equal(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task TextAction_StripsControlCharacters_AndJoinsLines()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text", "line one\r\nline\u001b[31m two\u0003\tend")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("line one line[31m two end", "\r");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(" \u001b\u0007 ")]
    public async Task TextAction_EmptyAnswer_PressesEnterAlone(string? text)
    {
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, "text", text);
        d.Delivered.Should().BeTrue();
        d.Action.Should().Be("text");
        _h.Host.Writes("pane-a").Should().Equal("\r");
        _h.Delays.Should().BeEmpty("there is no text to separate the Enter from");
    }

    [Fact]
    public async Task OptionAction_TypesItsLabel_ThenEnterAfterDelay_IgnoringTheTextBox()
    {
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, "text:Yes don't ask again", "typed in the box");
        d.Delivered.Should().BeTrue();
        d.Action.Should().Be("option");
        _h.Host.Writes("pane-a").Should().Equal("Yes don't ask again", "\r");
        _h.Delays.Should().Equal(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task OldCardTextAction_Digit_TypesTheDigitThenEnter()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text:1")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("1", "\r");
        _h.Delays.Should().Equal(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task OptionAction_IsSanitizedLikeTypedText()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text:ok\u001b[2J\u0003")).Delivered.Should().BeTrue();
        _h.Host.Writes("pane-a").Should().Equal("ok[2J", "\r");
    }

    [Fact]
    public async Task OptionAction_DeliveredOnce()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text:Yes")).Delivered.Should().BeTrue();
        (await _h.Answer(q.Id, "text:No")).Delivered.Should().BeFalse();
        _h.Host.Typed("pane-a").Should().Be("Yes\r");
    }

    [Theory]
    [InlineData("!screen")]
    [InlineData("!rm -rf")]
    [InlineData("type")]
    [InlineData("!")]
    public async Task InvalidAction_IsRejected(string action)
    {
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, action);
        d.Reason.Should().Be("invalid action");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task UnknownQuestion_IsRejected()
    {
        var d = await _h.Answer(TeamsQuestionStore.NewId(), "!y");
        d.Delivered.Should().BeFalse();
        d.Reason.Should().Be("unknown question");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task AlreadyAnswered_SecondAnswerIsRejected()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "!1")).Delivered.Should().BeTrue();
        var second = await _h.Answer(q.Id, "!2");
        second.Reason.Should().Be("already answered");
        _h.Host.Typed("pane-a").Should().Be("1");
    }

    [Fact]
    public async Task AlreadyAnswered_SurvivesRestart()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "!1")).Delivered.Should().BeTrue();
        _h.Restart();
        (await _h.Answer(q.Id, "!1")).Reason.Should().Be("already answered");
    }

    [Fact]
    public async Task Expired_IsRejected()
    {
        var q = _h.Ask(_h.PaneA);
        _h.Now += TimeSpan.FromHours(24);
        var d = await _h.Answer(q.Id, "!y");
        d.Reason.Should().Be("expired");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task ConfigurableLifetime_IsHonoured()
    {
        _h.Options = _h.Options with { QuestionLifetime = TimeSpan.FromHours(2) };
        var q = _h.Ask(_h.PaneA);
        _h.Now += TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1);
        (await _h.Answer(q.Id, "!y")).Reason.Should().Be("expired");
    }

    [Fact]
    public async Task PaneGone_IsRejected_NothingWritten()
    {
        var q = _h.Ask(_h.PaneA);
        _h.Host.Remove("pane-a");
        var d = await _h.Answer(q.Id, "!y");
        d.Reason.Should().Be("pane no longer exists");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task ResponderMismatch_WithConfiguredAccount_IsRejected()
    {
        _h.Options = _h.Options with { MyAccount = AskHarness.Me };
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, "!y", upn: "mallory@contoso.com");
        d.Reason.Should().Be("responder is not my account");
        _h.Host.TotalWrites.Should().Be(0);
        (await _h.Answer(q.Id, "!y", upn: "TAL@contoso.com")).Delivered.Should().BeTrue("UPNs compare case-insensitively");
    }

    [Fact]
    public async Task ResponderIsLearnedFromFirstValidAnswer_ThenEnforced()
    {
        var q1 = _h.Ask(_h.PaneA);
        (await _h.Answer(q1.Id, "!y")).Delivered.Should().BeTrue();
        _h.Service.Store.LearnedAccount.Should().Be(AskHarness.Me);

        var q2 = _h.Ask(_h.PaneA);
        (await _h.Answer(q2.Id, "!y", upn: "mallory@contoso.com")).Reason.Should().Be("responder is not my account");
    }

    [Fact]
    public async Task ResponderMissing_IsAllowed_SoftCheck()
    {
        _h.Options = _h.Options with { MyAccount = AskHarness.Me };
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "!y", upn: null)).Delivered.Should().BeTrue();
        _h.Service.Store.LearnedAccount.Should().BeNull();
    }

    [Fact]
    public async Task FileNameNotMatchingQuestionId_IsRejected()
    {
        var q = _h.Ask(_h.PaneA);
        var d = await _h.Answer(q.Id, "!y", fileStem: "something-else");
        d.Reason.Should().Be("file name does not match questionId");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task MalformedQuestionId_IsRejected()
    {
        var d = await _h.Answer("x", "!y");
        d.Reason.Should().Be("malformed questionId");
    }

    [Fact]
    public async Task OlderQuestion_StillDelivers_AfterPaneAskedAgain()
    {
        var older = _h.Ask(_h.PaneA);
        var newer = _h.Ask(_h.PaneA);
        (await _h.Answer(older.Id, "!1")).Delivered.Should().BeTrue();
        (await _h.Answer(newer.Id, "!2")).Delivered.Should().BeTrue();
        _h.Host.Typed("pane-a").Should().Be("12");
    }

    [Fact]
    public async Task TooLongText_IsRejected()
    {
        var q = _h.Ask(_h.PaneA);
        (await _h.Answer(q.Id, "text", new string('x', 2001))).Reason.Should().StartWith("answer too long");
    }

    [Fact]
    public async Task Delivery_RaisesAnsweredEvent_WithPaneLabel()
    {
        var events = new List<TeamsAnsweredEvent>();
        _h.Service.Processor.Answered += events.Add;
        var q = _h.Ask(_h.PaneB);
        _h.Now += TimeSpan.FromSeconds(42);
        await _h.Answer(q.Id, "!enter");
        var e = events.Should().ContainSingle().Subject;
        e.PaneLabel.Should().Be("Backend • Claude B");
        e.Action.Should().Be("!enter");
        e.Elapsed.Should().Be(TimeSpan.FromSeconds(42));
        _h.Service.Processor.LastStatus.Should().StartWith("Last answer: ✅ Backend • Claude B");
    }

    [Fact]
    public async Task TestQuestion_IsAnswered_WithoutTypingAnything()
    {
        var events = new List<TeamsAnsweredEvent>();
        _h.Service.Processor.Answered += events.Add;
        var q = _h.Service.IssueTestQuestion();
        (await _h.Answer(q.Id, "!enter")).Delivered.Should().BeTrue();
        _h.Host.TotalWrites.Should().Be(0);
        events.Should().ContainSingle().Which.Question.IsTest.Should().BeTrue();
    }

    [Fact]
    public async Task Log_RecordsDecisions_ButNeverAnswerTextOrFullId()
    {
        var q = _h.Ask(_h.PaneA);
        await _h.Answer(q.Id, "text", "my secret answer");
        await _h.Answer(q.Id, "text", "second secret");
        var log = SharedFileRead.ReadAllText(_h.LogPath);
        log.Should().Contain("DELIVERED").And.Contain("REJECTED reason=\"already answered\"").And.Contain("pane=pane-a");
        log.Should().NotContain("secret");
        log.Should().NotContain(q.Id);
    }
}
