using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// Inbox folder processing against a temp directory (never the real OneDrive or %LOCALAPPDATA%),
/// plus an end-to-end run through the outbound service with a fake HTTP handler.
/// </summary>
public class TeamsInboundInboxTests : IDisposable
{
    private readonly InboundHarness _h = new(DateTimeOffset.UtcNow);
    private readonly TeamsInboxWatcher _watcher;
    private int _fileNo;

    public TeamsInboundInboxTests()
    {
        Directory.CreateDirectory(_h.Inbox);
        _watcher = _h.Service.CreateWatcher(_h.Inbox);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _h.Dispose();
    }

    private string Processed => Path.Combine(_h.Inbox, TeamsInboxWatcher.ProcessedFolderName);
    private string Rejected => Path.Combine(_h.Inbox, TeamsInboxWatcher.RejectedFolderName);

    private static string GraphReply(string text, string user, string chat, DateTimeOffset created, string id, string? quotedHtml = null) =>
        JsonSerializer.Serialize(new
        {
            id,
            messageType = "message",
            createdDateTime = created.UtcDateTime.ToString("o"),
            chatId = chat,
            from = new { user = new { id = user, displayName = "Tal", userIdentityType = "aadUser" }, application = (object?)null },
            body = new { contentType = "html", content = (quotedHtml ?? "") + $"<p>{WebUtility.HtmlEncode(text)}</p>" },
        });

    private string Drop(string content, string? name = null)
    {
        var path = Path.Combine(_h.Inbox, name ?? $"20261229130000{++_fileNo:000}-msg{_fileNo}.json");
        File.WriteAllText(path, content);
        return path;
    }

    private string DropReply(string text, string? id = null, string user = InboundHarness.User, string chat = InboundHarness.Chat) =>
        Drop(GraphReply(text, user, chat, _h.Now, id ?? $"m{Guid.NewGuid():N}"));

    /// <summary>Two scans across the stability window: observe, then handle.</summary>
    private async Task<int> ScanStable()
    {
        var n = await _watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        return n + await _watcher.ScanOnceAsync();
    }

    private static string[] Files(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).ToArray() : [];

    [Fact]
    public async Task CompleteFile_IsHandledAfterStableWindow_AndMovedToProcessed()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        var path = DropReply($"#{code} yes");

        (await _watcher.ScanOnceAsync()).Should().Be(0, "a file is never handled on first sight");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();

        _h.Now += TimeSpan.FromSeconds(1.5);
        (await _watcher.ScanOnceAsync()).Should().Be(1);

        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
        File.Exists(path).Should().BeFalse();
        Files(Processed).Should().ContainSingle().Which.Should().Be(Path.GetFileName(path));
    }

    [Fact]
    public async Task GrowingFile_IsNotHandledUntilSizeIsStable()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        var full = GraphReply($"#{code} yes", InboundHarness.User, InboundHarness.Chat, _h.Now, "grow");
        var path = Drop(full[..20]);

        await _watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(1.5);
        File.WriteAllText(path, full[..60]);
        (await _watcher.ScanOnceAsync()).Should().Be(0, "the size changed since the last scan");
        File.WriteAllText(path, full);
        (await _watcher.ScanOnceAsync()).Should().Be(0);

        _h.Now += TimeSpan.FromSeconds(1.5);
        (await _watcher.ScanOnceAsync()).Should().Be(1);
        Files(Rejected).Should().BeEmpty("the partial content was never parsed");
        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
    }

    [Fact]
    public async Task LockedFile_IsRetriedUntilReadable()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        var path = DropReply($"#{code} yes");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await ScanStable()).Should().Be(0);
            _h.Now += TimeSpan.FromSeconds(5);
            (await _watcher.ScanOnceAsync()).Should().Be(0);
            File.Exists(path).Should().BeTrue();
        }

        (await _watcher.ScanOnceAsync()).Should().Be(1);
        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
    }

    [Theory]
    [InlineData("~$reply.json")]
    [InlineData("reply.json.tmp")]
    [InlineData(".~lock.reply.json")]
    [InlineData(".hidden.json")]
    [InlineData("reply.json.partial")]
    public async Task TemporaryAndPlaceholderNames_AreNeverTouched(string name)
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        var path = Drop(GraphReply($"#{code} yes", InboundHarness.User, InboundHarness.Chat, _h.Now, "tmp"), name);

        (await ScanStable()).Should().Be(0);
        _h.Now += TimeSpan.FromMinutes(5);
        (await _watcher.ScanOnceAsync()).Should().Be(0);

        File.Exists(path).Should().BeTrue();
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidJson_MovedToRejectedWithReasonFile()
    {
        var path = Drop("this is { not json");

        (await ScanStable()).Should().Be(1);

        File.Exists(path).Should().BeFalse();
        var name = Path.GetFileName(path);
        Files(Rejected).Should().BeEquivalentTo([name, name + TeamsInboxWatcher.ReasonSuffix]);
        File.ReadAllText(Path.Combine(Rejected, name + TeamsInboxWatcher.ReasonSuffix)).Should().Contain("invalid JSON");
    }

    [Fact]
    public async Task SecurityRejection_MovedToRejected()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        DropReply($"#{code} yes", user: "intruder");

        await ScanStable();

        Files(Rejected).Should().Contain(f => f.EndsWith(".reason.txt"));
        File.ReadAllText(Directory.GetFiles(Rejected, "*.reason.txt")[0]).Should().Contain("not the paired user");
        _h.Host.Writes(_h.PaneA).Should().BeEmpty();
    }

    [Fact]
    public async Task BotPost_IsIgnoredAndMovedToProcessed()
    {
        _h.PairDirect();
        Drop("""{ "id": "bot1", "messageType": "message", "createdDateTime": "2026-12-29T13:00:00Z", "from": { "user": null, "application": { "id": "flow", "displayName": "Workflows" } }, "body": { "contentType": "html", "content": "<attachment id=\"a\"></attachment>" }, "attachments": [ { "id": "a", "contentType": "application/vnd.microsoft.card.adaptive", "content": "{}" } ] }""");

        (await ScanStable()).Should().Be(1);

        Files(Processed).Should().ContainSingle();
        _h.Cards.Should().BeEmpty();
    }

    [Fact]
    public async Task DuplicateMessageId_InTwoFiles_TypedOnce()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        DropReply($"#{code} yes", id: "dup");
        DropReply($"#{code} yes", id: "dup");

        (await ScanStable()).Should().Be(2);

        _h.Host.Typed(_h.PaneA).Should().Be("yes\r");
        Files(Processed).Should().HaveCount(2);
    }

    [Fact]
    public async Task MissingCreatedDateTime_FallsBackToFileTime()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        Drop($$"""{ "id": "flat1", "chatId": "{{InboundHarness.Chat}}", "senderId": "{{InboundHarness.User}}", "content": "#{{code}} ok" }""");

        await ScanStable();

        _h.Host.Typed(_h.PaneA).Should().Be("ok\r");
    }

    [Fact]
    public async Task EmptyFile_EventuallyRejected()
    {
        var path = Drop("");
        (await ScanStable()).Should().Be(0);
        File.Exists(path).Should().BeTrue("OneDrive may still be filling it");
        _h.Now += TeamsInboxWatcher.EmptyFileTimeout;
        (await _watcher.ScanOnceAsync()).Should().Be(1);
        Files(Rejected).Should().Contain(Path.GetFileName(path));
    }

    [Fact]
    public async Task ProcessedFolder_KeepsOnlyNewestN()
    {
        using var watcher = new TeamsInboxWatcher(_h.Inbox, _h.Service.HandleFileAsync, () => _h.Now) { KeepFiles = 3 };
        for (var i = 0; i < 5; i++)
            Drop("""{ "id": "x", "from": { "application": { "id": "bot" } }, "text": "x" }""".Replace("\"x\"", $"\"x{i}\""));

        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(2);
        (await watcher.ScanOnceAsync()).Should().Be(5);

        Files(Processed).Should().HaveCount(3);
    }

    [Fact]
    public async Task SameFileNameTwice_DoesNotOverwriteProcessedCopy()
    {
        Drop("""{ "id": "a1", "from": { "application": { "id": "bot" } }, "text": "x" }""", "same.json");
        await ScanStable();
        Drop("""{ "id": "a2", "from": { "application": { "id": "bot" } }, "text": "x" }""", "same.json");
        await ScanStable();
        Files(Processed).Should().BeEquivalentTo(["same.json", "same-1.json"]);
    }

    [Fact]
    public async Task MissingFolder_ScanIsHarmless()
    {
        using var watcher = new TeamsInboxWatcher(Path.Combine(_h.Dir, "nope"), _h.Service.HandleFileAsync, () => _h.Now);
        (await watcher.ScanOnceAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Rescan_PicksUpFilesThatNeverRaisedAWatcherEvent()
    {
        // Real clock and timers: the file exists before Start, so FileSystemWatcher never reports it.
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA);
        DropReply($"#{code} picked up");

        using var service = new TeamsInboundService(
            () => _h.Options, _h.Host, (_, _) => Task.CompletedTask, _h.StatePath, _h.LogPath,
            delay: (_, _) => Task.CompletedTask)
        {
            StableFor = TimeSpan.FromMilliseconds(100),
            RescanInterval = TimeSpan.FromMilliseconds(150),
        };
        service.Apply();
        service.IsRunning.Should().BeTrue();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (_h.Host.Typed(_h.PaneA).Length == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        _h.Host.Typed(_h.PaneA).Should().Be("picked up\r");
        service.Stop();
        service.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Apply_DisabledOrNoFolder_DoesNotWatch()
    {
        _h.Options = _h.Options with { Enabled = false };
        _h.Service.Apply();
        _h.Service.IsRunning.Should().BeFalse();

        _h.Options = _h.Options with { Enabled = true, InboxFolder = null };
        _h.Service.Apply();
        _h.Service.IsRunning.Should().BeFalse();
    }

    // ── End to end ──────────────────────────────────────────────

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task EndToEnd_CardForPaneA_ReplyFileReachesOnlyPaneA()
    {
        var handler = new CapturingHandler();
        var outbound = new TeamsNotificationService(
            () => new TeamsNotificationOptions { Enabled = true, WebhookUrl = "https://example.invalid/workflows/test", OnlyWhenInactive = false, MinIntervalSeconds = 0 },
            handler,
            () => _h.Now,
            (_, _) => Task.CompletedTask);

        using var inbound = new TeamsInboundService(
            () => _h.Options, _h.Host,
            async (card, ct) => await outbound.SendCardAsync(card, ct),
            Path.Combine(_h.Dir, "e2e-state.json"), Path.Combine(_h.Dir, "e2e.log"),
            () => _h.Now, (_, _) => Task.CompletedTask);
        inbound.Store.Update(s => s.Pairing = new TeamsInboundPairing { UserId = InboundHarness.User, ChatId = InboundHarness.Chat, DisplayName = "Tal" });

        outbound.ReplyCodeProvider = (n, ctx) => inbound.IssueReplyCode(new TeamsPaneRef(n.WorkspaceId, n.SurfaceId, n.PaneId!), ctx.WorkspaceName, ctx.PaneTitle, n.Title);

        // 1. Pane A (Claude) and pane B (Codex) both ask something.
        await outbound.DispatchAsync(
            new TerminalNotification { WorkspaceId = "ws-1", SurfaceId = "surf-1", PaneId = "pane-a", Title = "Claude needs your permission", Body = "Allow edit?" },
            new TeamsNotificationContext { WorkspaceName = "Backend", PaneTitle = "claude" });
        await outbound.DispatchAsync(
            new TerminalNotification { WorkspaceId = "ws-2", SurfaceId = "surf-2", PaneId = "pane-b", Title = "Codex is waiting", Body = "Continue?" },
            new TeamsNotificationContext { WorkspaceName = "Frontend", PaneTitle = "codex" });

        handler.Bodies.Should().HaveCount(2);
        var codeA = Regex.Match(handler.Bodies[0], @"Reply with \*\*#([A-Z0-9]{3,4})\*\*").Groups[1].Value;
        var codeB = Regex.Match(handler.Bodies[1], @"Reply with \*\*#([A-Z0-9]{3,4})\*\*").Groups[1].Value;
        codeA.Should().NotBeEmpty();
        codeB.Should().NotBeEmpty().And.NotBe(codeA);

        // 2. The user replies to pane A's card from Teams (quoting it, and typing the code).
        var quote = $"<blockquote itemtype=\"http://schema.skype.com/Reply\"><p>Claude needs your permission. Reply with #{codeA} followed by your answer</p></blockquote>";
        var reply = GraphReply($"#{codeA} yes, option 2", InboundHarness.User, InboundHarness.Chat, _h.Now, "e2e-1", quote);
        File.WriteAllText(Path.Combine(_h.Inbox, $"20261229130300000-e2e-1.json"), reply);

        using var watcher = inbound.CreateWatcher(_h.Inbox);
        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(2);
        (await watcher.ScanOnceAsync()).Should().Be(1);

        // 3. Bytes reach pane A only, and a confirmation is posted to Teams.
        _h.Host.Typed(_h.PaneA).Should().Be("yes, option 2\r");
        _h.Host.Writes(_h.PaneB).Should().BeEmpty();
        handler.Bodies.Should().HaveCount(3);
        var confirmation = JsonNode.Parse(handler.Bodies[2])!.AsObject();
        InboundHarness.CardText(confirmation).Should().Contain($"✅ #{codeA} → _Backend / claude_: sent ‘yes, option 2’");

        // 4. The confirmation echoed back by the flow (bot sender) does nothing.
        var echo = JsonSerializer.Serialize(new
        {
            id = "echo-1",
            messageType = "message",
            createdDateTime = _h.Now.UtcDateTime.ToString("o"),
            chatId = InboundHarness.Chat,
            from = new { user = (object?)null, application = new { id = "flow", displayName = "Workflows" } },
            body = new { contentType = "html", content = $"<p>{WebUtility.HtmlEncode(InboundHarness.CardText(confirmation))}</p>" },
        });
        File.WriteAllText(Path.Combine(_h.Inbox, "20261229130301000-echo-1.json"), echo);
        await watcher.ScanOnceAsync();
        _h.Now += TimeSpan.FromSeconds(2);
        await watcher.ScanOnceAsync();

        _h.Host.Writes(_h.PaneA).Should().HaveCount(2);
        handler.Bodies.Should().HaveCount(3);
    }
}
