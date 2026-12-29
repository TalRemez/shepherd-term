using System.Text;
using System.Text.Json.Nodes;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>In-memory panes: records every byte written, serves fixed screen lines.</summary>
internal sealed class FakePaneHost : ITeamsInboundPaneHost
{
    private readonly object _lock = new();
    private readonly Dictionary<TeamsPaneRef, (TeamsPaneInfo Info, List<byte[]> Writes, string[] Screen)> _panes = [];

    public void Add(TeamsPaneRef pane, string workspace, string title, params string[] screen)
    {
        lock (_lock) _panes[pane] = (new TeamsPaneInfo(workspace, title), [], screen);
    }

    public void Remove(TeamsPaneRef pane)
    {
        lock (_lock) _panes.Remove(pane);
    }

    public IReadOnlyList<byte[]> Writes(TeamsPaneRef pane)
    {
        lock (_lock) return _panes.TryGetValue(pane, out var p) ? p.Writes.ToList() : [];
    }

    public string Typed(TeamsPaneRef pane) => string.Concat(Writes(pane).Select(Encoding.UTF8.GetString));

    public TeamsPaneInfo? FindPane(TeamsPaneRef pane)
    {
        lock (_lock) return _panes.TryGetValue(pane, out var p) ? p.Info : null;
    }

    public bool Write(TeamsPaneRef pane, byte[] data)
    {
        lock (_lock)
        {
            if (!_panes.TryGetValue(pane, out var p)) return false;
            p.Writes.Add(data);
            return true;
        }
    }

    public IReadOnlyList<string>? ReadScreen(TeamsPaneRef pane)
    {
        lock (_lock) return _panes.TryGetValue(pane, out var p) ? p.Screen : null;
    }
}

/// <summary>A TeamsInboundService over temp files, a fake clock, fake panes and a card sink.</summary>
internal sealed class InboundHarness : IDisposable
{
    public const string User = "user-1";
    public const string Chat = "19:chat-1@thread.v2";

    private int _nextId;

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "cmux-inbound-tests-" + Guid.NewGuid().ToString("N"));
    public DateTimeOffset Now { get; set; }
    public TeamsInboundOptions Options { get; set; }
    public FakePaneHost Host { get; } = new();
    public List<JsonObject> Cards { get; } = [];
    public List<TimeSpan> Delays { get; } = [];
    public TeamsInboundService Service { get; private set; }
    public TeamsPaneRef PaneA { get; } = new("ws-1", "surf-1", "pane-a");
    public TeamsPaneRef PaneB { get; } = new("ws-2", "surf-2", "pane-b");

    public string StatePath => Path.Combine(Dir, "state", "teams-inbound-state.json");
    public string LogPath => Path.Combine(Dir, "logs", "teams-inbound.log");
    public string Inbox => Path.Combine(Dir, "inbox");

    public InboundHarness(DateTimeOffset? now = null)
    {
        Directory.CreateDirectory(Dir);
        Now = now ?? new DateTimeOffset(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);
        Options = new TeamsInboundOptions { Enabled = true, InboxFolder = Inbox, AllowScreen = false };
        Host.Add(PaneA, "Backend", "claude");
        Host.Add(PaneB, "Frontend", "codex");
        Service = Create();
    }

    public TeamsInboundService Create() => new(
        () => Options,
        Host,
        (card, _) => { lock (Cards) Cards.Add(card); return Task.CompletedTask; },
        StatePath,
        LogPath,
        () => Now,
        (d, _) => { Delays.Add(d); return Task.CompletedTask; })
    {
        StableFor = TimeSpan.FromSeconds(1),
    };

    /// <summary>Simulates an app restart: new service over the same state file.</summary>
    public void Restart() => Service = Create();

    public TeamsInboundProcessor Processor => Service.Processor;

    public void PairDirect(string user = User, string? chat = Chat, string name = "Tal") =>
        Service.Store.Update(s => s.Pairing = new TeamsInboundPairing { UserId = user, ChatId = chat, DisplayName = name, PairedAt = Now });

    public string Issue(TeamsPaneRef pane, string question = "Allow edit?") =>
        Service.IssueReplyCode(pane, Host.FindPane(pane)?.WorkspaceName, Host.FindPane(pane)?.PaneTitle, question)!;

    public TeamsInboundMessage Msg(
        string text,
        string? sender = User,
        string? chat = Chat,
        string? quoted = null,
        TeamsSenderKind kind = TeamsSenderKind.User,
        DateTimeOffset? created = null,
        string? id = null) => new()
        {
            Id = id ?? $"msg-{++_nextId}",
            ChatId = chat,
            CreatedAt = created ?? Now,
            SenderId = sender,
            SenderName = "Tal",
            SenderKind = kind,
            MessageType = "message",
            ExplicitText = text,
            QuotedText = quoted ?? "",
        };

    public Task<TeamsInboundDecision> Handle(TeamsInboundMessage msg) => Processor.HandleAsync(msg);

    public JsonObject LastCard => Cards[^1];

    public static string CardText(JsonObject payload)
    {
        var body = payload["attachments"]![0]!["content"]!["body"]!.AsArray();
        return string.Join("\n", body.Select(b => b?["text"]?.GetValue<string>() ?? ""));
    }

    public string LogText => File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";

    public void Dispose()
    {
        Service.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }
}

public class TeamsInboundProcessorTests : IDisposable
{
    private readonly InboundHarness _h = new();

    public void Dispose() => _h.Dispose();

    private string PairAndIssueA()
    {
        _h.PairDirect();
        return _h.Issue(_h.PaneA);
    }

    // ── Routing ─────────────────────────────────────────────────

    [Fact]
    public async Task Routing_ExplicitCode_TypesTextThenEnterIntoThatPane()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg($"#{code} yes, option 2"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
        d.Pane.Should().Be(_h.PaneA);
        var writes = _h.Host.Writes(_h.PaneA);
        writes.Should().HaveCount(2);
        Encoding.UTF8.GetString(writes[0]).Should().Be("yes, option 2");
        Encoding.UTF8.GetString(writes[1]).Should().Be("\r");
        _h.Host.Writes(_h.PaneB).Should().BeEmpty();
    }

    [Fact]
    public async Task Routing_EnterIsSentAfterADelay_NotInTheSameChunk()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} go"));
        _h.Delays.Should().Contain(_h.Options.EnterDelay);
    }

    [Fact]
    public async Task Routing_CodeIsCaseInsensitiveAndMayAppearAnywhere()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg($"sounds good #{code.ToLowerInvariant()}"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
        _h.Host.Typed(_h.PaneA).Should().Be("sounds good\r");
    }

    [Fact]
    public async Task Routing_CodeOnlyInQuotedCard_RoutesWholeTypedText()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg("yes", quoted: $"Claude needs permission. Reply with #{code} followed by your answer"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
    }

    [Fact]
    public async Task Routing_TypedCodeWinsOverQuotedCode()
    {
        _h.PairDirect();
        var a = _h.Issue(_h.PaneA);
        var b = _h.Issue(_h.PaneB);

        var d = await _h.Handle(_h.Msg($"#{b} 2", quoted: $"Reply with #{a}"));

        d.Pane.Should().Be(_h.PaneB);
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
        _h.Host.Typed(_h.PaneB).Should().Be("2\r");
    }

    [Fact]
    public async Task Routing_MultipleActiveCodes_RejectedWithHelpCard()
    {
        _h.PairDirect();
        var a = _h.Issue(_h.PaneA);
        var b = _h.Issue(_h.PaneB);

        var d = await _h.Handle(_h.Msg($"#{a} yes #{b} no"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Rejected);
        d.Reason.Should().Be("multiple codes");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
        _h.Host.Writes(_h.PaneB).Should().BeEmpty();
        InboundHarness.CardText(_h.LastCard).Should().Contain("Several codes");
    }

    [Fact]
    public async Task Routing_NoCode_RejectedWithHelpListingActiveCodes()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg("yes please"));

        d.Reason.Should().Be("no code");
        var text = InboundHarness.CardText(_h.LastCard);
        text.Should().Contain($"#{code}").And.Contain("Backend / claude");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Routing_UnknownCodeLikeToken_IsIgnoredInFavourOfTheRealCode()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg($"#{code} see issue #4567"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
        _h.Host.Typed(_h.PaneA).Should().Be("see issue #4567\r");
    }

    [Fact]
    public async Task Routing_ExpiredCode_RejectedAsExpired()
    {
        var code = PairAndIssueA();
        _h.Now += TimeSpan.FromHours(25);

        var d = await _h.Handle(_h.Msg($"#{code} yes"));

        d.Reason.Should().Be("expired code");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Routing_PaneClosed_RejectedAndNothingWritten()
    {
        var code = PairAndIssueA();
        _h.Host.Remove(_h.PaneA);

        var d = await _h.Handle(_h.Msg($"#{code} yes"));

        d.Reason.Should().Be("pane closed");
        InboundHarness.CardText(_h.LastCard).Should().Contain("no longer exists");
    }

    [Fact]
    public async Task Routing_CodeOnly_RejectedAsEmpty()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code}"));
        d.Reason.Should().Be("empty reply");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Routing_PostsConfirmationCard()
    {
        var code = PairAndIssueA();

        await _h.Handle(_h.Msg($"#{code} yes, option 2"));

        var text = InboundHarness.CardText(_h.LastCard);
        text.Should().Contain($"✅ #{code} → _Backend / claude_: sent ‘yes, option 2’");
    }

    [Fact]
    public async Task Routing_ControlCharactersInText_AreStripped()
    {
        var code = PairAndIssueA();

        await _h.Handle(_h.Msg($"#{code} rm\u001b[2J -rf\u0003 x"));

        var typed = _h.Host.Typed(_h.PaneA);
        typed.Should().Be("rm[2J -rf x\r");
        typed.Should().NotContain("\u001b").And.NotContain("\u0003");
    }

    [Fact]
    public async Task Routing_MultilineText_IsTypedAsOneLineWithOneEnter()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} first\nsecond"));
        _h.Host.Typed(_h.PaneA).Should().Be("first second\r");
    }

    [Fact]
    public async Task Routing_SmartPunctuationNormalised_ByDefault()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} it\u2019s \u201Cok\u201D \u2014 go\u2026"));
        _h.Host.Typed(_h.PaneA).Should().Be("it's \"ok\" - go...\r");
    }

    [Fact]
    public async Task Routing_SmartPunctuationKept_WhenSettingOff()
    {
        _h.Options = _h.Options with { NormalizePunctuation = false };
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} it\u2019s"));
        _h.Host.Typed(_h.PaneA).Should().Be("it\u2019s\r");
    }

    [Fact]
    public async Task Routing_AnsweredCode_StillAcceptsFollowUpKeys()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} yes"));

        var d = await _h.Handle(_h.Msg($"#{code} !enter"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
    }

    [Fact]
    public async Task Routing_CodeSupersededByNewQuestion_OldCodeRejected()
    {
        var old = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{old} yes"));
        var fresh = _h.Issue(_h.PaneA, "Next question?");

        fresh.Should().NotBe(old);
        (await _h.Handle(_h.Msg($"#{old} late answer"))).Reason.Should().Be("expired code");
        (await _h.Handle(_h.Msg($"#{fresh} 1"))).Outcome.Should().Be(TeamsInboundOutcome.Routed);
    }

    // ── Commands ────────────────────────────────────────────────

    [Fact]
    public async Task Command_KeySequence_WritesEachKeySeparately()
    {
        var code = PairAndIssueA();

        var d = await _h.Handle(_h.Msg($"#{code} !down !enter"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
        var writes = _h.Host.Writes(_h.PaneA).Select(Encoding.UTF8.GetString).ToList();
        writes.Should().Equal("\u001b[B", "\r");
        InboundHarness.CardText(_h.LastCard).Should().Contain("sent ‘!down !enter’");
    }

    [Fact]
    public async Task Command_UnknownKey_RejectedWithHelp()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} !launch"));
        d.Reason.Should().Be("invalid command");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
        InboundHarness.CardText(_h.LastCard).Should().Contain("unknown key");
    }

    [Fact]
    public async Task Command_Screen_DisabledByDefault()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} !screen"));
        d.Reason.Should().Be("screen disabled");
        InboundHarness.CardText(_h.LastCard).Should().Contain("Allow screen replies");
    }

    [Fact]
    public async Task Command_Screen_WhenAllowed_PostsRedactedLinesAndWritesNothing()
    {
        _h.Options = _h.Options with { AllowScreen = true };
        var pane = new TeamsPaneRef("ws-3", "s-3", "p-3");
        _h.Host.Add(pane, "Ops", "shell", "PS C:\\> echo hi", "API_KEY=sk-abcdefghijklmnopqrstuvwxyz123456", "Do you want to proceed?", "", "");
        _h.PairDirect();
        var code = _h.Issue(pane);

        var d = await _h.Handle(_h.Msg($"#{code} !screen"));

        d.Outcome.Should().Be(TeamsInboundOutcome.ScreenSent);
        _h.Host.Writes(pane).Should().BeEmpty();
        var card = _h.LastCard;
        var text = InboundHarness.CardText(card);
        text.Should().Contain("Do you want to proceed?").And.Contain(@"API\_KEY=\[redacted\]").And.NotContain("sk-abcdefghij");
        text.Should().Contain("last 3 lines");
        card.ToJsonString().Should().Contain("Monospace");
    }

    [Fact]
    public async Task Command_Status_ListsActiveCodesAndWaitingState()
    {
        _h.PairDirect();
        var a = _h.Issue(_h.PaneA);
        var b = _h.Issue(_h.PaneB);
        await _h.Handle(_h.Msg($"#{a} ok"));

        var d = await _h.Handle(_h.Msg("Status"));

        d.Outcome.Should().Be(TeamsInboundOutcome.StatusSent);
        var text = InboundHarness.CardText(_h.LastCard);
        text.Should().Contain($"#{a}** → Backend / claude (answered)");
        text.Should().Contain($"#{b}** → Frontend / codex (waiting)");
    }

    [Fact]
    public async Task Command_CmuxStatus_AlsoWorks()
    {
        _h.PairDirect();
        (await _h.Handle(_h.Msg("cmux status"))).Outcome.Should().Be(TeamsInboundOutcome.StatusSent);
        InboundHarness.CardText(_h.LastCard).Should().Contain("No active reply codes");
    }

    // ── Security ────────────────────────────────────────────────

    [Fact]
    public async Task Security_Disabled_RejectsEverything()
    {
        var code = PairAndIssueA();
        _h.Options = _h.Options with { Enabled = false };
        var d = await _h.Handle(_h.Msg($"#{code} yes"));
        d.Reason.Should().Be("inbound disabled");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_Unpaired_RejectedWithoutReplyCard()
    {
        var d = await _h.Handle(_h.Msg("#ABC yes"));
        d.Reason.Should().Be("not paired");
        _h.Cards.Should().BeEmpty();
    }

    [Fact]
    public async Task Security_WrongSender_RejectedSilently()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", sender: "intruder"));
        d.Reason.Should().Be("sender is not the paired user");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
        _h.Cards.Should().BeEmpty();
    }

    [Fact]
    public async Task Security_WrongChat_Rejected()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", chat: "19:other@thread.v2"));
        d.Reason.Should().Be("message is not from the paired chat");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_MissingChatId_WhenPairedWithChat_Rejected()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", chat: null));
        d.Outcome.Should().Be(TeamsInboundOutcome.Rejected);
    }

    [Fact]
    public async Task Security_BotSender_IgnoredEvenWithValidCode()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", sender: "flow-bot", kind: TeamsSenderKind.Application));
        d.Outcome.Should().Be(TeamsInboundOutcome.Ignored);
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
        _h.Cards.Should().BeEmpty();
    }

    [Fact]
    public async Task Security_OwnCardTextFromUser_IgnoredAsLoop()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"✅ #{code} → _Backend / claude_: sent ‘yes’"));
        d.Outcome.Should().Be(TeamsInboundOutcome.Ignored);
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_ConfirmationCardEchoedBack_NeverTriggersAnything()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} yes"));
        var echoed = InboundHarness.CardText(_h.LastCard);
        var writesBefore = _h.Host.Writes(_h.PaneA).Count;

        var d = await _h.Handle(_h.Msg(echoed, sender: "flow-bot", kind: TeamsSenderKind.Application));

        d.Outcome.Should().Be(TeamsInboundOutcome.Ignored);
        _h.Host.Writes(_h.PaneA).Should().HaveCount(writesBefore);
    }

    [Fact]
    public async Task Security_UnknownSenderKind_Rejected()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", sender: null, kind: TeamsSenderKind.Unknown));
        d.Reason.Should().Be("no user sender");
    }

    [Fact]
    public async Task Security_TooOld_Rejected()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", created: _h.Now - TimeSpan.FromMinutes(16)));
        d.Reason.Should().StartWith("too old");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_MaxAgeIsConfigurable()
    {
        _h.Options = _h.Options with { MaxMessageAge = TimeSpan.FromHours(2) };
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} yes", created: _h.Now - TimeSpan.FromMinutes(90)));
        d.Outcome.Should().Be(TeamsInboundOutcome.Routed);
    }

    [Fact]
    public async Task Security_TooLong_Rejected()
    {
        var code = PairAndIssueA();
        var d = await _h.Handle(_h.Msg($"#{code} " + new string('x', 2001)));
        d.Reason.Should().StartWith("too long");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_DuplicateMessageId_ActedOnOnce()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} yes", id: "same"));
        var d = await _h.Handle(_h.Msg($"#{code} yes", id: "same"));
        d.Reason.Should().Be("duplicate message id");
        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
    }

    [Fact]
    public async Task Security_SystemEventMessage_Ignored()
    {
        PairAndIssueA();
        var d = await _h.Handle(_h.Msg("member added") with { MessageType = "systemEventMessage" });
        d.Outcome.Should().Be(TeamsInboundOutcome.Ignored);
    }

    [Fact]
    public async Task Security_LogRecordsDecisionButNeverMessageText()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} my-secret-answer-42"));
        await _h.Handle(_h.Msg("another private sentence"));

        var log = _h.LogText;
        log.Should().Contain("ROUTED").And.Contain($"code=#{code}").And.Contain("REJECTED").And.Contain("no code");
        log.Should().NotContain("my-secret-answer-42").And.NotContain("private sentence");
    }

    // ── Pairing ─────────────────────────────────────────────────

    [Fact]
    public async Task Pairing_CorrectCode_RecordsSenderAndChat()
    {
        var pairCode = _h.Processor.CreatePairingCode();

        var d = await _h.Handle(_h.Msg($"pair {pairCode.ToLowerInvariant()}", sender: "me", chat: "19:mine"));

        d.Outcome.Should().Be(TeamsInboundOutcome.Paired);
        _h.Processor.Pairing!.UserId.Should().Be("me");
        _h.Processor.Pairing!.ChatId.Should().Be("19:mine");
        _h.Processor.PendingPairing.Should().BeNull();
        InboundHarness.CardText(_h.LastCard).Should().Contain("paired with Tal");
    }

    [Fact]
    public async Task Pairing_WrongCode_Rejected_AndCodeBurnsAfterFiveAttempts()
    {
        var pairCode = _h.Processor.CreatePairingCode();
        for (var i = 0; i < TeamsInboundProcessor.MaxPairingAttempts; i++)
            (await _h.Handle(_h.Msg("pair ZZZZZZ"))).Reason.Should().Be("wrong pairing code");

        var d = await _h.Handle(_h.Msg($"pair {pairCode}"));

        d.Reason.Should().Be("no pairing code active");
        _h.Processor.Pairing.Should().BeNull();
    }

    [Fact]
    public async Task Pairing_ExpiredCode_Rejected()
    {
        var pairCode = _h.Processor.CreatePairingCode();
        _h.Now += TimeSpan.FromMinutes(11);
        var d = await _h.Handle(_h.Msg($"pair {pairCode}"));
        d.Reason.Should().Be("no pairing code active");
    }

    [Fact]
    public async Task Pairing_WithoutPendingCode_CannotHijackExistingPairing()
    {
        _h.PairDirect();
        var d = await _h.Handle(_h.Msg("pair ABCDEF", sender: "intruder"));
        d.Outcome.Should().Be(TeamsInboundOutcome.Rejected);
        _h.Processor.Pairing!.UserId.Should().Be(InboundHarness.User);
    }

    [Fact]
    public async Task Pairing_ThenRoutingWorks_AndOtherSendersStillRejected()
    {
        var pairCode = _h.Processor.CreatePairingCode();
        await _h.Handle(_h.Msg($"pair {pairCode}"));
        var code = _h.Issue(_h.PaneA);

        (await _h.Handle(_h.Msg($"#{code} yes"))).Outcome.Should().Be(TeamsInboundOutcome.Routed);
        (await _h.Handle(_h.Msg($"#{code} yes", sender: "other"))).Outcome.Should().Be(TeamsInboundOutcome.Rejected);
    }

    [Fact]
    public async Task Pairing_BotCannotPair()
    {
        var pairCode = _h.Processor.CreatePairingCode();
        var d = await _h.Handle(_h.Msg($"pair {pairCode}", kind: TeamsSenderKind.Application));
        d.Outcome.Should().Be(TeamsInboundOutcome.Ignored);
        _h.Processor.Pairing.Should().BeNull();
    }

    [Fact]
    public void Pairing_Unpair_ClearsPairing()
    {
        _h.PairDirect();
        _h.Processor.Unpair();
        _h.Processor.Pairing.Should().BeNull();
    }

    [Fact]
    public void Pairing_NoReplyCodesIssuedUntilPaired()
    {
        _h.Service.IssueReplyCode(_h.PaneA, "ws", "pane", "q").Should().BeNull();
        _h.PairDirect();
        _h.Service.IssueReplyCode(_h.PaneA, "ws", "pane", "q").Should().NotBeNull();
    }

    // ── Status line ─────────────────────────────────────────────

    [Fact]
    public async Task Status_ReflectsLastRoutedAndRejected()
    {
        var code = PairAndIssueA();
        await _h.Handle(_h.Msg($"#{code} yes"));
        _h.Processor.LastStatus.Should().StartWith($"Last: ✅ #{code} routed");

        await _h.Handle(_h.Msg("no code here"));
        _h.Processor.LastStatus.Should().StartWith("Last: rejected (no code)");

        await _h.Handle(_h.Msg("bot", kind: TeamsSenderKind.Application));
        _h.Processor.LastStatus.Should().StartWith("Last: rejected (no code)");
    }
}
