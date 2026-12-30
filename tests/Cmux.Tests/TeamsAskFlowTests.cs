using System.Net;
using System.Text.Json;
using Cmux.Core.Config;
using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>Outbound payloads: one shape that works for the old template and the ask &amp; answer flow.</summary>
public class TeamsAskPayloadTests
{
    private const string Url = "https://example.invalid/workflows/x/triggers/manual/paths/invoke?sig=SECRET";
    private const string QuestionId = "abcdefghijklmnopqrstuvwxyz";

    private static TerminalNotification Notification(string? paneId = "pane-a", bool ask = false, IReadOnlyList<string>? options = null, IReadOnlyList<string>? menu = null) => new()
    {
        WorkspaceId = "ws-1",
        SurfaceId = "surface-1",
        PaneId = paneId,
        Title = "Claude Code",
        Body = "Allow edit of Program.cs?",
        Source = NotificationSource.Osc9,
        Timestamp = new DateTime(2026, 12, 29, 13, 2, 11, DateTimeKind.Utc),
        Ask = ask,
        Options = options,
        Menu = menu,
    };

    private static readonly TeamsNotificationContext Context = new() { WorkspaceName = "Backend", PaneTitle = "Agent pane", WorkingDirectory = @"C:\src" };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static IEnumerable<JsonElement> SubmitActions(JsonElement card) =>
        card.GetProperty("body").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "ActionSet")
            .SelectMany(e => e.GetProperty("actions").EnumerateArray());

    [Fact]
    public void Notify_HasTemplateEnvelope_AndFlowFields()
    {
        var root = Parse(TeamsCardBuilder.BuildJson(Notification(), Context, true, 0, "me@contoso.com"));

        root.GetProperty("type").GetString().Should().Be("message");
        root.GetProperty("attachments")[0].GetProperty("contentType").GetString().Should().Be("application/vnd.microsoft.card.adaptive");
        root.GetProperty("kind").GetString().Should().Be("notify");
        root.TryGetProperty("questionId", out _).Should().BeFalse();
        root.GetProperty("title").GetString().Should().Be("Claude Code");
        root.GetProperty("text").GetString().Should().Be("Allow edit of Program.cs?");
        root.GetProperty("recipient").GetString().Should().Be("me@contoso.com");

        // "card" is a string holding the same Adaptive Card as the attachment.
        root.GetProperty("card").ValueKind.Should().Be(JsonValueKind.String);
        var card = Parse(root.GetProperty("card").GetString()!);
        card.GetProperty("type").GetString().Should().Be("AdaptiveCard");
        card.GetRawText().Should().Be(root.GetProperty("attachments")[0].GetProperty("content").GetRawText());
    }

    [Fact]
    public void Question_HasBothFormats_AndCardStringIsValidCardJson()
    {
        var root = Parse(TeamsCardBuilder.BuildQuestionJson(Notification(), Context, QuestionId, true, "me@contoso.com"));

        root.GetProperty("type").GetString().Should().Be("message");
        root.GetProperty("kind").GetString().Should().Be("question");
        root.GetProperty("questionId").GetString().Should().Be(QuestionId);
        root.GetProperty("recipient").GetString().Should().Be("me@contoso.com");
        var card = Parse(root.GetProperty("card").GetString()!);
        card.GetProperty("version").GetString().Should().Be("1.4");
        card.GetRawText().Should().Be(root.GetProperty("attachments")[0].GetProperty("content").GetRawText());
    }

    [Fact]
    public void Question_EveryButtonCarriesTheQuestionId()
    {
        var card = Parse(Parse(TeamsCardBuilder.BuildQuestionJson(Notification(), Context, QuestionId, true)).GetProperty("card").GetString()!);
        var actions = SubmitActions(card).ToList();
        actions.Should().NotBeEmpty();
        foreach (var a in actions)
        {
            a.GetProperty("type").GetString().Should().Be("Action.Submit");
            a.GetProperty("data").GetProperty("questionId").GetString().Should().Be(QuestionId);
        }
    }

    private static List<(string?, string?)> Buttons(JsonElement card) =>
        SubmitActions(card).Select(a => (a.GetProperty("title").GetString(), a.GetProperty("data").GetProperty("action").GetString())).ToList();

    private static JsonElement QuestionCard(TerminalNotification n) =>
        Parse(Parse(TeamsCardBuilder.BuildQuestionJson(n, Context, QuestionId, true)).GetProperty("card").GetString()!);

    [Fact]
    public void Question_DefaultButtons_AreSendThenLabelledKeyButtons()
    {
        var card = QuestionCard(Notification());
        Buttons(card).Should().Equal(
            ("Send (types + Enter)", "text"),
            ("⌨ 1", "!1"), ("⌨ 2", "!2"), ("⌨ 3", "!3"),
            ("⌨ y", "!y"), ("⌨ n", "!n"), ("⏎ Enter", "!enter"), ("Esc", "!esc"));

        var input = card.GetProperty("body").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "Input.Text");
        input.GetProperty("id").GetString().Should().Be("answer");
        input.GetProperty("placeholder").GetString().Should().Be("Type an answer…");
    }

    [Fact]
    public void Question_TextBoxAndSendComeFirst_ThenKeysHeading_ThenKeyRows()
    {
        var body = QuestionCard(Notification()).GetProperty("body").EnumerateArray().ToList();
        var input = body.FindIndex(e => e.GetProperty("type").GetString() == "Input.Text");
        var firstActionSet = body.FindIndex(e => e.GetProperty("type").GetString() == "ActionSet");
        var heading = body.FindIndex(e => e.GetProperty("type").GetString() == "TextBlock" && e.GetProperty("text").GetString()!.StartsWith("Keys", StringComparison.Ordinal));

        input.Should().BeLessThan(firstActionSet);
        body[firstActionSet].GetProperty("actions")[0].GetProperty("data").GetProperty("action").GetString().Should().Be("text");
        heading.Should().BeGreaterThan(firstActionSet);
        body.Skip(heading + 1).Should().OnlyContain(e => e.GetProperty("type").GetString() == "ActionSet");
    }

    [Fact]
    public void Question_Options_TypeTheirLabelThenEnter()
    {
        var card = QuestionCard(Notification(options: TeamsCardBuilder.ParseOptions("Yes,Yes don't ask again,No")));
        Buttons(card).Should().Equal(
            ("Send (types + Enter)", "text"),
            ("Yes", "text:Yes"), ("Yes don't ask again", "text:Yes don't ask again"), ("No", "text:No"));
        card.GetProperty("body").EnumerateArray().Should().Contain(e => e.GetProperty("type").GetString() == "Input.Text");
    }

    [Fact]
    public void Question_Menu_IsNumberedAndPressesDigitKeys()
    {
        var card = QuestionCard(Notification(menu: TeamsCardBuilder.ParseOptions("Yes,Yes always,No")));
        Buttons(card).Should().Equal(
            ("Send (types + Enter)", "text"),
            ("1) Yes", "!1"), ("2) Yes always", "!2"), ("3) No", "!3"));
        card.GetProperty("body").EnumerateArray().Should().Contain(e => e.GetProperty("type").GetString() == "Input.Text");
    }

    [Fact]
    public void Question_MenuWinsOverOptions()
    {
        var card = QuestionCard(Notification(options: ["a"], menu: ["b"]));
        Buttons(card).Should().Equal(("Send (types + Enter)", "text"), ("1) b", "!1"));
    }

    [Fact]
    public void Question_EveryOptionAction_ParsesBackToItsLabel()
    {
        foreach (var (label, action) in TeamsCardBuilder.OptionAnswers(["Yes", "maybe later", "No: stop"]))
        {
            var parsed = TeamsAnswerKeys.ParseAction(action);
            parsed.Kind.Should().Be(TeamsAnswerActionKind.Text);
            parsed.OptionText.Should().Be(label);
        }
    }

    [Fact]
    public void Question_ShowsTitleQuestionAndSourceLineWithTime()
    {
        var card = Parse(Parse(TeamsCardBuilder.BuildQuestionJson(Notification(), Context, QuestionId, false)).GetProperty("card").GetString()!);
        var texts = card.GetProperty("body").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "TextBlock")
            .Select(e => e.GetProperty("text").GetString()).ToList();
        texts[0].Should().Be("Claude Code");
        card.GetProperty("body")[0].GetProperty("weight").GetString().Should().Be("Bolder");
        texts.Should().Contain("Allow edit of Program.cs?");
        var time = new DateTime(2026, 12, 29, 13, 2, 11, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm");
        texts.Should().Contain($"cmux • Backend • Agent pane • {time}");
    }

    [Theory]
    [InlineData("notify")]
    [InlineData("question")]
    [InlineData("test")]
    public void EveryPayloadKind_HasNonEmptyCardString_RecipientAndAttachments(string which)
    {
        var json = which switch
        {
            "notify" => TeamsCardBuilder.BuildJson(Notification(), Context, true, 0, "me@contoso.com"),
            "question" => TeamsCardBuilder.BuildQuestionJson(Notification(), Context, QuestionId, true, "me@contoso.com"),
            _ => TeamsCardBuilder.BuildTestQuestionJson(QuestionId, DateTime.UtcNow, "me@contoso.com"),
        };
        var root = Parse(json);
        root.GetProperty("card").ValueKind.Should().Be(JsonValueKind.String);
        root.GetProperty("card").GetString().Should().NotBeNullOrWhiteSpace();
        Parse(root.GetProperty("card").GetString()!).GetProperty("type").GetString().Should().Be("AdaptiveCard");
        root.GetProperty("recipient").GetString().Should().Be("me@contoso.com");
        root.GetProperty("attachments").GetArrayLength().Should().Be(1, "old template flows still read attachments");
        root.GetProperty("kind").GetString().Should().Be(which == "notify" ? "notify" : "question");
    }

    [Fact]
    public void ParseOptions_TrimsAndDropsEmpty_MaxNine()
    {
        TeamsCardBuilder.ParseOptions(" a , ,b,").Should().Equal("a", "b");
        TeamsCardBuilder.ParseOptions(string.Join(',', Enumerable.Range(1, 12))).Should().HaveCount(9);
        TeamsCardBuilder.ParseOptions(null).Should().BeEmpty();
    }

    [Fact]
    public void TestQuestion_IsAQuestionCard()
    {
        var root = Parse(TeamsCardBuilder.BuildTestQuestionJson(QuestionId, DateTime.UtcNow, "me@contoso.com"));
        root.GetProperty("kind").GetString().Should().Be("question");
        root.GetProperty("questionId").GetString().Should().Be(QuestionId);
        var card = Parse(root.GetProperty("card").GetString()!);
        card.GetProperty("body")[0].GetProperty("text").GetString().Should().Be("cmux test: tap any button");
    }

    // ── Dispatch: which notifications become questions ─────────────

    private sealed class Dispatcher
    {
        public RecordingHttpHandler Handler { get; } = new();
        public TeamsNotificationOptions Options { get; set; } = new()
        {
            Enabled = true, WebhookUrl = Url, OnlyWhenInactive = false, MinIntervalSeconds = 10, TwoWay = true, Recipient = "me@contoso.com",
        };
        public int Issued;
        public TeamsNotificationService Service { get; }

        public Dispatcher(bool provide = true)
        {
            Service = new TeamsNotificationService(() => Options, Handler, () => DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
            if (provide)
                Service.QuestionProvider = (_, _) => { Issued++; return TeamsQuestionStore.NewId(); };
        }

        public string Kind(int i) => Parse(Handler.Bodies[i]).GetProperty("kind").GetString()!;
    }

    [Fact]
    public async Task PaneNotification_TwoWayOn_IsQuestion()
    {
        var d = new Dispatcher();
        var r = await d.Service.DispatchAsync(Notification(), Context);
        r.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        r.IsQuestion.Should().BeTrue();
        d.Kind(0).Should().Be("question");
        Parse(d.Handler.Bodies[0]).GetProperty("questionId").GetString().Should().Be(r.QuestionId);
    }

    [Fact]
    public async Task Questions_AreNeverRateLimited_ButNotifyIs()
    {
        var d = new Dispatcher();
        for (var i = 0; i < 3; i++)
            (await d.Service.DispatchAsync(Notification(), Context)).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        d.Handler.Bodies.Should().HaveCount(3);

        d.Options = d.Options with { TwoWay = false };
        (await d.Service.DispatchAsync(Notification(), Context)).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        (await d.Service.DispatchAsync(Notification(), Context)).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
    }

    [Fact]
    public async Task NoPane_IsNotify()
    {
        var d = new Dispatcher();
        (await d.Service.DispatchAsync(Notification(paneId: null), Context)).IsQuestion.Should().BeFalse();
        d.Kind(0).Should().Be("notify");
        d.Issued.Should().Be(0);
    }

    [Fact]
    public async Task TwoWayOff_EverythingIsNotify_ExceptExplicitAsk()
    {
        var d = new Dispatcher();
        d.Options = d.Options with { TwoWay = false };
        await d.Service.DispatchAsync(Notification(), Context);
        d.Kind(0).Should().Be("notify");

        (await d.Service.DispatchAsync(Notification(paneId: "pane-b", ask: true), Context)).IsQuestion.Should().BeTrue();
        d.Kind(1).Should().Be("question");
    }

    [Fact]
    public async Task ProviderDeclines_FallsBackToNotify()
    {
        var d = new Dispatcher(provide: false);
        d.Service.QuestionProvider = (_, _) => null;
        (await d.Service.DispatchAsync(Notification(), Context)).IsQuestion.Should().BeFalse();
        d.Kind(0).Should().Be("notify");
    }

    [Fact]
    public async Task OnlyAgentFilter_DoesNotBlockExplicitAsk()
    {
        var d = new Dispatcher();
        d.Options = d.Options with { OnlyAgentNotifications = true };
        var notAgent = Context with { IsAgent = false };
        (await d.Service.DispatchAsync(Notification(), notAgent)).Outcome.Should().Be(TeamsDispatchOutcome.SkippedNotAgent);
        (await d.Service.DispatchAsync(Notification(ask: true), notAgent)).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
    }

    [Fact]
    public async Task EveryPayload_CarriesRecipient()
    {
        var d = new Dispatcher();
        await d.Service.DispatchAsync(Notification(), Context);
        await d.Service.DispatchAsync(Notification(paneId: null), Context);
        d.Handler.Bodies.Select(b => Parse(b).GetProperty("recipient").GetString()).Should().AllBe("me@contoso.com");
    }

    [Fact]
    public async Task Payload_NeverContainsWebhookUrl()
    {
        var d = new Dispatcher();
        await d.Service.DispatchAsync(Notification(), Context);
        d.Handler.Bodies.Single().Should().NotContain("SECRET");
    }

    [Fact]
    public void OptionsFromSettings_MapsTwoWayAndRecipient()
    {
        var s = new CmuxSettings { TeamsNotificationsEnabled = true, TeamsTwoWayReplies = false };
        var o = TeamsNotificationOptions.FromSettings(s, () => Url, () => "me@contoso.com");
        o.TwoWay.Should().BeFalse();
        o.Recipient.Should().Be("me@contoso.com");
        new CmuxSettings().TeamsTwoWayReplies.Should().BeTrue("two-way is on by default once a URL is configured");
    }
}

/// <summary>Recipient resolution order: setting → Windows sign-in → learned from an answer.</summary>
public class TeamsRecipientResolverTests
{
    [Fact]
    public void Configured_Wins()
    {
        var r = new TeamsRecipientResolver(() => " me@set.com ", () => "me@windows.com", () => "me@learned.com").Resolve();
        r.Should().Be(new TeamsRecipient("me@set.com", TeamsRecipientSource.Configured));
    }

    [Fact]
    public void WindowsSignIn_IsNext()
    {
        var r = new TeamsRecipientResolver(() => "", () => "me@windows.com", () => "me@learned.com").Resolve();
        r.Should().Be(new TeamsRecipient("me@windows.com", TeamsRecipientSource.WindowsSignIn));
        r.Description.Should().Be("Teams messages go to: me@windows.com (your Windows sign-in)");
    }

    [Fact]
    public void Learned_IsLast()
    {
        var r = new TeamsRecipientResolver(() => null, () => null, () => "me@learned.com").Resolve();
        r.Should().Be(new TeamsRecipient("me@learned.com", TeamsRecipientSource.LearnedFromAnswer));
    }

    [Fact]
    public void Nothing_IsNone()
    {
        new TeamsRecipientResolver(() => null, () => throw new InvalidOperationException(), () => null).Resolve()
            .Source.Should().Be(TeamsRecipientSource.None);
    }

    [Fact]
    public void NonUpnValues_AreSkipped()
    {
        // A local account has no UPN; a bare user name is not an address the flow can use.
        new TeamsRecipientResolver(() => "jdoe", () => "CONTOSO\\jdoe", () => "me@learned.com").Resolve()
            .Source.Should().Be(TeamsRecipientSource.LearnedFromAnswer);
    }

    [Fact]
    public void WindowsLookup_IsCached()
    {
        var calls = 0;
        var resolver = new TeamsRecipientResolver(() => null, () => { calls++; return "me@windows.com"; }, () => null);
        resolver.Resolve();
        resolver.Resolve();
        calls.Should().Be(1);
    }

    [Fact]
    public void GetWindowsUpn_NeverThrows()
    {
        var upn = TeamsRecipientResolver.GetWindowsUpn();
        if (upn != null)
            upn.Should().Contain("@");
    }
}

/// <summary>The OneDrive-synced answers folder: stability, locking, temp names, rejected/ (temp folders only).</summary>
public class TeamsAnswerWatcherTests : IDisposable
{
    private readonly AskHarness _h = new();
    private readonly TeamsAnswerWatcher _watcher;

    public TeamsAnswerWatcherTests()
    {
        Directory.CreateDirectory(_h.Answers);
        _watcher = _h.Service.CreateWatcher(_h.Answers);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _h.Dispose();
    }

    private string Processed => Path.Combine(_h.Answers, TeamsAnswerWatcher.ProcessedFolderName);
    private string Rejected => Path.Combine(_h.Answers, TeamsAnswerWatcher.RejectedFolderName);

    private static string[] Files(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).ToArray() : [];

    private async Task<int> ScanStable()
    {
        var n = await _watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        return n + await _watcher.ScanOnceAsync();
    }

    [Fact]
    public async Task CompleteFile_HandledAfterStableWindow_MovedToProcessed()
    {
        var q = _h.Ask(_h.PaneA);
        var path = _h.DropAnswer(q.Id, "!y");

        (await _watcher.ScanOnceAsync()).Should().Be(0, "a file is never handled on first sight");
        _h.Host.TotalWrites.Should().Be(0);
        _h.Now += TimeSpan.FromSeconds(1.5);
        (await _watcher.ScanOnceAsync()).Should().Be(1);

        _h.Host.Typed("pane-a").Should().Be("y");
        File.Exists(path).Should().BeFalse();
        Files(Processed).Should().Equal(Path.GetFileName(path));
    }

    [Fact]
    public async Task PartialFile_IsNotHandledUntilStable()
    {
        var q = _h.Ask(_h.PaneA);
        var full = AskHarness.AnswerJson(q.Id, "!1");
        var path = Path.Combine(_h.Answers, q.Id + ".json");
        File.WriteAllText(path, full[..20]);

        await _watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        File.WriteAllText(path, full[..60]);
        (await _watcher.ScanOnceAsync()).Should().Be(0, "the size changed since the last scan");
        File.WriteAllText(path, full);
        (await _watcher.ScanOnceAsync()).Should().Be(0);

        _h.Now += TimeSpan.FromSeconds(1.5);
        (await _watcher.ScanOnceAsync()).Should().Be(1);
        Files(Rejected).Should().BeEmpty("the partial content was never parsed");
        _h.Host.Typed("pane-a").Should().Be("1");
    }

    [Fact]
    public async Task LockedFile_IsRetriedUntilReadable()
    {
        var q = _h.Ask(_h.PaneA);
        var path = _h.DropAnswer(q.Id, "!enter");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await ScanStable()).Should().Be(0);
            _h.Now += TimeSpan.FromSeconds(5);
            (await _watcher.ScanOnceAsync()).Should().Be(0);
        }

        (await _watcher.ScanOnceAsync()).Should().Be(1);
        _h.Host.Typed("pane-a").Should().Be("\r");
    }

    [Theory]
    [InlineData("~$abc.json")]
    [InlineData(".hidden.json")]
    [InlineData("answer.json.tmp")]
    [InlineData("answer.partial")]
    [InlineData("desktop.ini")]
    public async Task TemporaryAndPlaceholderNames_AreNeverTouched(string name)
    {
        var path = Path.Combine(_h.Answers, name);
        File.WriteAllText(path, "{}");
        (await ScanStable()).Should().Be(0);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task ExpiredAnswer_MovedToRejected_WithReason()
    {
        var q = _h.Ask(_h.PaneA);
        _h.Now += TimeSpan.FromHours(25);
        var path = _h.DropAnswer(q.Id, "!y");

        (await ScanStable()).Should().Be(1);
        _h.Host.TotalWrites.Should().Be(0);
        var name = Path.GetFileName(path);
        Files(Rejected).Should().BeEquivalentTo([name, name + TeamsAnswerWatcher.ReasonSuffix]);
        File.ReadAllText(Path.Combine(Rejected, name + TeamsAnswerWatcher.ReasonSuffix)).Trim().Should().Be("expired");
    }

    [Fact]
    public async Task UnknownQuestion_MovedToRejected()
    {
        _h.DropAnswer(TeamsQuestionStore.NewId(), "!y");
        (await ScanStable()).Should().Be(1);
        Files(Rejected).Should().HaveCount(2);
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task ProcessedAndRejectedFolders_AreCapped()
    {
        using var watcher = new TeamsAnswerWatcher(_h.Answers, f => Task.FromResult(new TeamsAnswerFileResult(false, "ok")), () => _h.Now)
        {
            StableFor = TimeSpan.FromSeconds(1),
            KeepFiles = 3,
        };
        for (var i = 0; i < 6; i++)
            File.WriteAllText(Path.Combine(_h.Answers, $"f{i}.json"), "{}");
        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        (await watcher.ScanOnceAsync()).Should().Be(6);
        Files(Processed).Should().HaveCount(3);
    }

    [Fact]
    public async Task Rescan_FindsFilesWithoutWatcherEvents_AndMissingFolderIsHarmless()
    {
        using var missing = _h.Service.CreateWatcher(Path.Combine(_h.Root, "nope"));
        (await missing.ScanOnceAsync()).Should().Be(0);

        var q = _h.Ask(_h.PaneB);
        _h.DropAnswer(q.Id, "!n");
        (await ScanStable()).Should().Be(1);
        _h.Host.Typed("pane-b").Should().Be("n");
    }

    [Fact]
    public void Apply_StartsOnlyWhenEnabledWithFolder_AndCreatesFolder()
    {
        var folder = Path.Combine(_h.Root, "created-by-cmux");
        _h.Options = _h.Options with { Enabled = false, AnswersFolder = folder };
        _h.Service.Apply();
        _h.Service.IsRunning.Should().BeFalse();

        _h.Options = _h.Options with { Enabled = true, AnswersFolder = null };
        _h.Service.Apply();
        _h.Service.IsRunning.Should().BeFalse();

        _h.Options = _h.Options with { AnswersFolder = folder };
        _h.Service.Apply();
        _h.Service.IsRunning.Should().BeTrue();
        _h.Service.WatchedFolder.Should().Be(folder);
        Directory.Exists(folder).Should().BeTrue();
        _h.Service.Stop();
    }

    [Theory]
    [InlineData("", "C:\\OD-Commercial", "C:\\OD", "C:\\OD-Commercial\\cmux\\answers")]
    [InlineData("", null, "C:\\OD", "C:\\OD\\cmux\\answers")]
    [InlineData("", null, null, null)]
    [InlineData("%OneDrive%\\custom", null, "C:\\OD", "C:\\OD\\custom")]
    public void ResolveAnswersFolder(string configured, string? commercial, string? personal, string? expected)
    {
        var env = new Dictionary<string, string?> { ["OneDriveCommercial"] = commercial, ["OneDrive"] = personal };
        TeamsAskOptions.ResolveAnswersFolder(configured, n => env.GetValueOrDefault(n)).Should().Be(expected);
    }
}

/// <summary>Two panes ask; an answer for pane B's question reaches only pane B.</summary>
public class TeamsAskEndToEndTests : IDisposable
{
    private readonly AskHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task TwoPanesAsk_AnswerForB_ReachesOnlyB()
    {
        var handler = new RecordingHttpHandler();
        var options = new TeamsNotificationOptions { Enabled = true, WebhookUrl = "https://example.invalid/hook", OnlyWhenInactive = false, TwoWay = true };
        var service = new TeamsNotificationService(() => options, handler, () => _h.Now, (_, _) => Task.CompletedTask)
        {
            QuestionProvider = (n, ctx) => _h.Service.IssueQuestion(new TeamsPaneRef(n.WorkspaceId, n.SurfaceId, n.PaneId!), ctx.WorkspaceName, ctx.PaneTitle)?.Id,
        };

        TerminalNotification Ask(TeamsPaneRef pane) => new()
        {
            WorkspaceId = pane.WorkspaceId, SurfaceId = pane.SurfaceId, PaneId = pane.PaneId,
            Title = "Claude Code", Body = "Proceed?", Source = NotificationSource.Osc9,
        };

        var a = await service.DispatchAsync(Ask(_h.PaneA), new TeamsNotificationContext { WorkspaceName = "Backend", PaneTitle = "Claude A" });
        var b = await service.DispatchAsync(Ask(_h.PaneB), new TeamsNotificationContext { WorkspaceName = "Backend", PaneTitle = "Claude B" });
        a.IsQuestion.Should().BeTrue();
        b.IsQuestion.Should().BeTrue();
        a.QuestionId.Should().NotBe(b.QuestionId);

        // The id on pane B's card, as the flow would see it.
        var cardB = JsonDocument.Parse(handler.Bodies[1]).RootElement;
        var idFromCard = cardB.GetProperty("questionId").GetString()!;
        idFromCard.Should().Be(b.QuestionId);

        using var watcher = _h.Service.CreateWatcher(_h.Answers);
        _h.DropAnswer(idFromCard, "text", "go ahead");
        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        (await watcher.ScanOnceAsync()).Should().Be(1);

        _h.Host.Writes("pane-b").Should().Equal("go ahead", "\r");
        _h.Host.Writes("pane-a").Should().BeEmpty();
        _h.Service.Store.Find(a.QuestionId!)!.AnsweredAt.Should().BeNull("pane A's question is still outstanding");
    }
}

/// <summary>Settings → "Test round trip" (non-UI logic).</summary>
public class TeamsRoundTripTests : IDisposable
{
    private readonly AskHarness _h = new();
    private readonly List<string> _sent = [];
    private TeamsSendResult _result = new(true, 202, "Last send: OK (202)", 1);

    public void Dispose() => _h.Dispose();

    private TeamsRoundTripTest NewTest() => new(
        _h.Service,
        json => { _sent.Add(json); return Task.FromResult(_result); },
        () => _h.Now,
        recipient: () => "me@contoso.com");

    [Fact]
    public async Task SendsQuestion_WaitsThen_ReportsSuccessWithElapsedSeconds()
    {
        using var test = NewTest();
        await test.StartAsync(_h.Answers);

        test.State.Should().Be(TeamsRoundTripState.Waiting);
        test.StatusText.Should().Be("Waiting for your answer in Teams…");
        var payload = JsonDocument.Parse(_sent.Single()).RootElement;
        payload.GetProperty("kind").GetString().Should().Be("question");
        payload.GetProperty("recipient").GetString().Should().Be("me@contoso.com");
        var id = payload.GetProperty("questionId").GetString()!;
        id.Should().Be(test.QuestionId);

        _h.Now += TimeSpan.FromSeconds(12);
        using var watcher = _h.Service.CreateWatcher(_h.Answers);
        _h.DropAnswer(id, "!enter");
        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        await watcher.ScanOnceAsync();

        test.State.Should().Be(TeamsRoundTripState.Succeeded);
        test.StatusText.Should().Be("✅ Round trip works (answered from Teams in 14 s)");
        _h.Host.TotalWrites.Should().Be(0, "the test question types nothing");
    }

    [Fact]
    public async Task NoAnswer_TimesOutAfterFiveMinutes_PointingToRunHistory()
    {
        using var test = NewTest();
        await test.StartAsync(_h.Answers);
        _h.Now += TimeSpan.FromMinutes(4);
        test.Tick();
        test.State.Should().Be(TeamsRoundTripState.Waiting);
        _h.Now += TimeSpan.FromMinutes(1);
        test.Tick();
        test.State.Should().Be(TeamsRoundTripState.TimedOut);
        test.StatusText.Should().Contain("Run history");
    }

    [Fact]
    public async Task SendFailure_IsReported()
    {
        _result = new TeamsSendResult(false, 404, "Last error: 404 Not Found", 1);
        using var test = NewTest();
        await test.StartAsync(_h.Answers);
        test.State.Should().Be(TeamsRoundTripState.SendFailed);
        test.StatusText.Should().Be("Last error: 404 Not Found");
    }

    [Fact]
    public async Task NoAnswersFolder_StillSends_ButExplains()
    {
        using var test = NewTest();
        await test.StartAsync(null);
        _sent.Should().ContainSingle();
        test.State.Should().Be(TeamsRoundTripState.NoAnswersFolder);
    }

    [Fact]
    public async Task OtherAnswers_DoNotCompleteTheTest()
    {
        using var test = NewTest();
        await test.StartAsync(_h.Answers);
        var q = _h.Ask(_h.PaneA);
        await _h.Answer(q.Id, "!y");
        test.State.Should().Be(TeamsRoundTripState.Waiting);
    }
}

/// <summary>Old inbound settings keys must load without errors.</summary>
public class TeamsSettingsMigrationTests
{
    [Fact]
    public void OldInboundKeys_AreIgnored_AndNewDefaultsApply()
    {
        const string json = """
            {
              "teamsNotificationsEnabled": true,
              "teamsInboundEnabled": true,
              "teamsInboundFolder": "C:\\x",
              "teamsInboundAllowScreen": true,
              "teamsInboundCodeLifetimeHours": 48,
              "teamsInboundMaxMessageAgeMinutes": 15,
              "teamsInboundNormalizePunctuation": false,
              "teamsInboundRequireRecentNotification": false
            }
            """;
        var s = SettingsService.Deserialize(json, out var recovered);
        recovered.Should().BeFalse();
        s.TeamsNotificationsEnabled.Should().BeTrue();
        s.TeamsTwoWayReplies.Should().BeTrue();
        s.TeamsAnswersFolder.Should().BeEmpty();
        s.TeamsQuestionLifetimeHours.Should().Be(24);
        s.TeamsRecipient.Should().BeEmpty();
    }

    [Fact]
    public void AskOptions_FromSettings()
    {
        var s = new CmuxSettings
        {
            TeamsNotificationsEnabled = true,
            TeamsAnswersFolder = @"D:\answers",
            TeamsQuestionLifetimeHours = 5,
            TeamsRecipient = " me@contoso.com ",
        };
        var o = TeamsAskOptions.FromSettings(s, _ => null);
        o.Enabled.Should().BeTrue();
        o.AnswersFolder.Should().Be(@"D:\answers");
        o.QuestionLifetime.Should().Be(TimeSpan.FromHours(5));
        o.MyAccount.Should().Be("me@contoso.com");
        o.EnterDelay.Should().Be(TimeSpan.FromMilliseconds(150));
    }
}
