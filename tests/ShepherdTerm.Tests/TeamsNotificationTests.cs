using System.Net;
using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Tests for Microsoft Teams (Workflows webhook) forwarding. No real HTTP is ever sent:
/// every service uses <see cref="FakeHandler"/>.
/// </summary>
public class TeamsNotificationTests
{
    private const string Url =
        "https://prod-12.westeurope.logic.azure.com:443/workflows/abc123/triggers/manual/paths/invoke?api-version=2016-06-01&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=SECRETSIGNATURE123";

    // ── Fakes ───────────────────────────────────────────────────

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
        public List<(HttpMethod Method, Uri? Uri, string? ContentType, string Body)> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Fallback { get; set; }

        public FakeHandler Enqueue(HttpStatusCode code, Action<HttpResponseMessage>? configure = null, string? body = null)
        {
            _responses.Enqueue(_ =>
            {
                var r = new HttpResponseMessage(code) { Content = new StringContent(body ?? "") };
                configure?.Invoke(r);
                return r;
            });
            return this;
        }

        public FakeHandler EnqueueThrow(Exception ex)
        {
            _responses.Enqueue(_ => throw ex);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri, request.Content?.Headers.ContentType?.MediaType, body));
            if (_responses.Count > 0)
                return _responses.Dequeue()(request);
            return Fallback?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class Harness
    {
        public FakeHandler Handler { get; } = new();
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 13, 2, 0, TimeSpan.Zero);
        public List<TimeSpan> Delays { get; } = [];
        public TeamsNotificationOptions Options { get; set; } = new()
        {
            Enabled = true,
            WebhookUrl = Url,
            OnlyWhenInactive = true,
            OnlyAgentNotifications = false,
            MinIntervalSeconds = 10,
            IncludeWorkingDirectory = true,
        };

        public TeamsNotificationService Service { get; }

        public Harness()
        {
            Service = new TeamsNotificationService(
                () => Options,
                Handler,
                () => Now,
                (d, _) => { Delays.Add(d); return Task.CompletedTask; });
        }
    }

    private static TerminalNotification Notification(
        string title = "Claude Code",
        string body = "Waiting for your input",
        string? subtitle = null,
        string? paneId = "pane-1",
        DateTime? timestamp = null) => new()
        {
            WorkspaceId = "ws-1",
            SurfaceId = "surface-1",
            PaneId = paneId,
            Title = title,
            Subtitle = subtitle,
            Body = body,
            Source = NotificationSource.Osc777,
            Timestamp = timestamp ?? new DateTime(2026, 12, 29, 13, 2, 11, DateTimeKind.Utc),
        };

    private static TeamsNotificationContext Context(bool active = false, bool agent = true, string? cwd = @"C:\src\ShepherdTerm") => new()
    {
        WorkspaceName = "Backend",
        PaneTitle = "Agent pane",
        WorkingDirectory = cwd,
        IsAppActive = active,
        IsAgent = agent,
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement CardContent(string json) =>
        Parse(json).GetProperty("attachments")[0].GetProperty("content");

    private static List<string> Texts(string json) =>
        CardContent(json).GetProperty("body").EnumerateArray()
            .Select(b => b.GetProperty("text").GetString()!)
            .ToList();

    private static string Build(TerminalNotification? n = null, TeamsNotificationContext? ctx = null, bool cwd = true, int suppressed = 0) =>
        TeamsCardBuilder.BuildJson(n ?? Notification(), ctx ?? Context(), cwd, suppressed);

    // ── Card shape ──────────────────────────────────────────────

    [Fact]
    public void Card_MatchesWorkflowsMessageEnvelope()
    {
        var root = Parse(Build());

        root.GetProperty("type").GetString().Should().Be("message");
        var attachments = root.GetProperty("attachments");
        attachments.GetArrayLength().Should().Be(1);
        var attachment = attachments[0];
        attachment.GetProperty("contentType").GetString().Should().Be("application/vnd.microsoft.card.adaptive");
        attachment.TryGetProperty("contentUrl", out var contentUrl).Should().BeTrue();
        contentUrl.ValueKind.Should().Be(JsonValueKind.Null);

        var content = attachment.GetProperty("content");
        content.GetProperty("$schema").GetString().Should().Be("http://adaptivecards.io/schemas/adaptive-card.json");
        content.GetProperty("type").GetString().Should().Be("AdaptiveCard");
        content.GetProperty("version").GetString().Should().Be("1.4");
        content.GetProperty("body").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public void Card_AllBodyElementsAreWrappingTextBlocks()
    {
        var body = CardContent(Build(Notification(subtitle: "sub"), suppressed: 2)).GetProperty("body");
        body.GetArrayLength().Should().BeGreaterThan(3);
        foreach (var el in body.EnumerateArray())
        {
            el.GetProperty("type").GetString().Should().Be("TextBlock");
            el.GetProperty("wrap").GetBoolean().Should().BeTrue();
        }
    }

    [Fact]
    public void Card_TitleIsFirstAndBold()
    {
        var first = CardContent(Build()).GetProperty("body")[0];
        first.GetProperty("text").GetString().Should().Be("Claude Code");
        first.GetProperty("weight").GetString().Should().Be("Bolder");
    }

    [Fact]
    public void Card_ContainsBodyAndSubtitle()
    {
        var texts = Texts(Build(Notification(subtitle: "Permission needed")));
        texts.Should().Contain("Permission needed");
        texts.Should().Contain("Waiting for your input");
    }

    [Fact]
    public void Card_SourceLine_HasShepherdTermWorkspaceAndPane()
    {
        Texts(Build()).Should().Contain("Shepherd Term • Backend • Agent pane");
    }

    [Fact]
    public void Card_SourceLine_SkipsMissingParts()
    {
        TeamsCardBuilder.BuildSourceLine(new TeamsNotificationContext { WorkspaceName = "WS" }).Should().Be("Shepherd Term • WS");
        TeamsCardBuilder.BuildSourceLine(new TeamsNotificationContext()).Should().Be("Shepherd Term");
    }

    [Fact]
    public void Card_IncludesWorkingDirectory_WhenEnabled()
    {
        var body = CardContent(Build(cwd: true)).GetProperty("body").EnumerateArray().ToList();
        var cwdBlock = body.Single(b => b.GetProperty("text").GetString() == @"C:\src\ShepherdTerm");
        cwdBlock.GetProperty("fontType").GetString().Should().Be("Monospace");
    }

    [Fact]
    public void Card_OmitsWorkingDirectory_WhenDisabled()
    {
        Texts(Build(cwd: false)).Should().NotContain(t => t.Contains(@"C:\src\ShepherdTerm"));
    }

    [Fact]
    public void Card_TimestampIsLocalTime()
    {
        var utc = new DateTime(2026, 12, 29, 13, 2, 11, DateTimeKind.Utc);
        var expected = utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        Texts(Build(Notification(timestamp: utc))).Should().Contain(expected);
        TeamsCardBuilder.FormatTimestamp(utc).Should().Be(expected);
    }

    [Fact]
    public void Card_EmptyTitle_FallsBack()
    {
        CardContent(Build(Notification(title: "  ")))
            .GetProperty("body")[0].GetProperty("text").GetString().Should().Be("Shepherd Term notification");
    }

    [Fact]
    public void Card_ShowsSuppressedCount()
    {
        Texts(Build(suppressed: 3)).Should().Contain(t => t.Contains("+3 more notifications"));
        Texts(Build(suppressed: 0)).Should().NotContain(t => t.Contains("more notification"));
    }

    // ── Escaping / truncation ───────────────────────────────────

    [Fact]
    public void Card_Body_TruncatedTo2000Chars()
    {
        var json = Build(Notification(body: new string('a', 5000)));
        var bodyText = Texts(json).Single(t => t.StartsWith("aaa"));
        bodyText.Length.Should().Be(TeamsCardBuilder.MaxBodyLength);
        bodyText.Should().EndWith(TeamsCardBuilder.Ellipsis);
    }

    [Fact]
    public void Card_ShortBody_NotTruncated()
    {
        Texts(Build(Notification(body: new string('b', 2000)))).Should().Contain(new string('b', 2000));
    }

    [Fact]
    public void Card_Title_Truncated()
    {
        var title = CardContent(Build(Notification(title: new string('T', 1000)))).GetProperty("body")[0].GetProperty("text").GetString()!;
        title.Length.Should().Be(TeamsCardBuilder.MaxTitleLength);
    }

    [Fact]
    public void Truncate_DoesNotSplitSurrogatePairs()
    {
        var s = new string('x', 8) + "😀😀😀";
        var t = TeamsCardBuilder.Truncate(s, 10);
        t.Length.Should().BeLessThanOrEqualTo(10);
        char.IsHighSurrogate(t[^2]).Should().BeFalse();
        t.Should().EndWith(TeamsCardBuilder.Ellipsis);
    }

    [Fact]
    public void Card_EscapesMarkdown()
    {
        var texts = Texts(Build(Notification(body: "run *rm* [link](http://x) `code` ~x~ _u_")));
        texts.Should().Contain(@"run \*rm\* \[link\](http://x) \`code\` \~x\~ \_u\_");
    }

    [Fact]
    public void Card_JsonEscapesQuotesAndBackslashes_RoundTrip()
    {
        var json = Build(Notification(title: "say \"hi\"", body: "path C:\\x\\y and \"quotes\" and {braces}"));
        // Must parse (proper JSON escaping) and preserve content.
        var texts = Texts(json);
        texts[0].Should().Be("say \"hi\"");
        texts.Should().Contain("path C:\\x\\y and \"quotes\" and {braces}");
    }

    [Fact]
    public void Card_StripsAnsiAndControlCharacters()
    {
        var texts = Texts(Build(Notification(body: "\u001b[31mred\u001b[0m done\u0007\u0000 \u001b]0;title\u0007ok")));
        texts.Should().Contain("red done ok");
    }

    [Fact]
    public void Card_MultilineBody_UsesParagraphBreaks()
    {
        Texts(Build(Notification(body: "line1\r\nline2\n\n\nline3"))).Should().Contain("line1\n\nline2\n\nline3");
    }

    // ── URL validation ──────────────────────────────────────────

    [Theory]
    [InlineData(Url)]
    [InlineData("https://default123.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/x/triggers/manual/paths/invoke?sig=abc")]
    public void ValidateWebhookUrl_AcceptsHttps(string url)
    {
        TeamsNotificationService.ValidateWebhookUrl(url, out var error).Should().BeTrue();
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://prod-12.westeurope.logic.azure.com/workflows/x")]
    [InlineData("ftp://example.com/hook")]
    [InlineData("/relative/path")]
    [InlineData("not a url")]
    public void ValidateWebhookUrl_RejectsNonHttps(string? url)
    {
        TeamsNotificationService.ValidateWebhookUrl(url, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Dispatch_HttpUrl_NoRequest_AndStatusExplains()
    {
        var h = new Harness();
        h.Options = h.Options with { WebhookUrl = "http://prod-1.logic.azure.com/workflows/x?sig=abc" };

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.InvalidWebhookUrl);
        h.Handler.Requests.Should().BeEmpty();
        h.Service.LastStatus.Should().Contain("https");
        h.Service.LastStatus.Should().NotContain("sig=abc");
    }

    [Fact]
    public async Task Dispatch_NoUrl_NoRequest()
    {
        var h = new Harness();
        h.Options = h.Options with { WebhookUrl = null };
        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.NoWebhookUrl);
        h.Handler.Requests.Should().BeEmpty();
    }

    // ── Filters ─────────────────────────────────────────────────

    [Fact]
    public async Task Dispatch_Disabled_SendsNothing()
    {
        var h = new Harness();
        h.Options = h.Options with { Enabled = false };

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Disabled);
        h.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void OptionsFromSettings_Disabled_DoesNotReadSecret()
    {
        var called = false;
        var options = TeamsNotificationOptions.FromSettings(new ShepherdSettings(), () => { called = true; return Url; });
        options.Enabled.Should().BeFalse();
        options.WebhookUrl.Should().BeNull();
        called.Should().BeFalse();
    }

    [Fact]
    public void OptionsFromSettings_Enabled_MapsAllFields()
    {
        var s = new ShepherdSettings
        {
            TeamsNotificationsEnabled = true,
            TeamsOnlyWhenInactive = false,
            TeamsOnlyAgentNotifications = true,
            TeamsMinIntervalSeconds = 30,
            TeamsIncludeWorkingDirectory = false,
        };
        var o = TeamsNotificationOptions.FromSettings(s, () => Url);
        o.Should().BeEquivalentTo(new TeamsNotificationOptions
        {
            Enabled = true,
            WebhookUrl = Url,
            OnlyWhenInactive = false,
            OnlyAgentNotifications = true,
            MinIntervalSeconds = 30,
            IncludeWorkingDirectory = false,
        });
    }

    [Fact]
    public void Settings_Defaults()
    {
        var s = new ShepherdSettings();
        s.TeamsNotificationsEnabled.Should().BeFalse();
        s.TeamsOnlyWhenInactive.Should().BeTrue();
        s.TeamsOnlyAgentNotifications.Should().BeFalse();
        s.TeamsMinIntervalSeconds.Should().Be(10);
        s.TeamsIncludeWorkingDirectory.Should().BeTrue();
    }

    [Fact]
    public void Settings_WebhookUrlIsNotSerialized()
    {
        var json = JsonSerializer.Serialize(new ShepherdSettings { TeamsNotificationsEnabled = true });
        json.Should().Contain("TeamsNotificationsEnabled");
        json.Should().NotContainEquivalentOf("webhookurl");
    }

    [Fact]
    public async Task Dispatch_AppActive_SkippedWhenOnlyInactive()
    {
        var h = new Harness();
        (await h.Service.DispatchAsync(Notification(), Context(active: true))).Outcome
            .Should().Be(TeamsDispatchOutcome.SkippedAppActive);
        h.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispatch_AppActive_SentWhenFocusFilterOff()
    {
        var h = new Harness();
        h.Options = h.Options with { OnlyWhenInactive = false };
        (await h.Service.DispatchAsync(Notification(), Context(active: true))).Outcome
            .Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Dispatch_OnlyAgent_FiltersNonAgent()
    {
        var h = new Harness();
        h.Options = h.Options with { OnlyAgentNotifications = true };

        (await h.Service.DispatchAsync(Notification(), Context(agent: false))).Outcome
            .Should().Be(TeamsDispatchOutcome.SkippedNotAgent);
        h.Handler.Requests.Should().BeEmpty();

        (await h.Service.DispatchAsync(Notification(), Context(agent: true))).Outcome
            .Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Dispatch_AllNotifications_SendsNonAgent()
    {
        var h = new Harness();
        (await h.Service.DispatchAsync(Notification(), Context(agent: false))).Outcome
            .Should().Be(TeamsDispatchOutcome.Sent);
    }

    [Theory]
    [InlineData("Claude Code", null, true)]
    [InlineData("Terminal", "Codex finished", true)]
    [InlineData("aider", null, true)]
    [InlineData("Build finished", null, false)]
    [InlineData("Terminal", "claudette", false)]
    public void LooksLikeAgentNotification(string title, string? subtitle, bool expected)
    {
        TeamsNotificationService.LooksLikeAgentNotification(Notification(title: title, subtitle: subtitle))
            .Should().Be(expected);
    }

    // ── Rate limiting / collapsing ──────────────────────────────

    [Fact]
    public async Task RateLimit_CollapsesBurst_AndReportsCountInNextCard()
    {
        var h = new Harness();

        (await h.Service.DispatchAsync(Notification(body: "first"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Now = h.Now.AddSeconds(2);
        (await h.Service.DispatchAsync(Notification(body: "second"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        h.Now = h.Now.AddSeconds(5);
        (await h.Service.DispatchAsync(Notification(body: "third"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        h.Handler.Requests.Should().HaveCount(1);

        h.Now = h.Now.AddSeconds(4); // 11 s after the first send
        (await h.Service.DispatchAsync(Notification(body: "fourth"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(2);

        var texts = Texts(h.Handler.Requests[1].Body);
        texts.Should().Contain("fourth");
        texts.Should().Contain(t => t.Contains("+2 more notifications"));

        // Counter resets after being reported.
        h.Now = h.Now.AddSeconds(30);
        await h.Service.DispatchAsync(Notification(body: "fifth"), Context());
        Texts(h.Handler.Requests[2].Body).Should().NotContain(t => t.Contains("more notification"));
    }

    [Fact]
    public async Task RateLimit_IsPerPane()
    {
        var h = new Harness();
        await h.Service.DispatchAsync(Notification(paneId: "a"), Context());
        (await h.Service.DispatchAsync(Notification(paneId: "b"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        (await h.Service.DispatchAsync(Notification(paneId: "a"), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Suppressed);
        h.Handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task RateLimit_ZeroInterval_DisablesLimit()
    {
        var h = new Harness();
        h.Options = h.Options with { MinIntervalSeconds = 0 };
        for (var i = 0; i < 5; i++)
            (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(5);
    }

    [Fact]
    public async Task RateLimit_FilteredNotificationsDoNotConsumeBudget()
    {
        var h = new Harness();
        await h.Service.DispatchAsync(Notification(), Context(active: true)); // skipped (focused)
        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
    }

    // ── Sending / retries ───────────────────────────────────────

    [Fact]
    public async Task Send_PostsJsonToWebhook()
    {
        var h = new Harness();
        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        result.Send!.StatusCode.Should().Be(202);
        var req = h.Handler.Requests.Single();
        req.Method.Should().Be(HttpMethod.Post);
        req.Uri.Should().Be(new Uri(Url));
        req.ContentType.Should().Be("application/json");
        Parse(req.Body).GetProperty("type").GetString().Should().Be("message");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task Send_Any2xx_IsSuccess(HttpStatusCode code)
    {
        var h = new Harness();
        h.Handler.Enqueue(code);
        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Service.LastStatus.Should().StartWith("Last send: OK");
    }

    [Fact]
    public async Task Retry_429_HonorsRetryAfter()
    {
        var h = new Harness();
        h.Handler
            .Enqueue(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7)))
            .Enqueue(HttpStatusCode.Accepted);

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        result.Send!.Attempts.Should().Be(2);
        h.Handler.Requests.Should().HaveCount(2);
        h.Delays.Should().Equal(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task Retry_RetryAfterDate_IsHonored()
    {
        var h = new Harness();
        h.Handler
            .Enqueue(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(h.Now.AddSeconds(5)))
            .Enqueue(HttpStatusCode.Accepted);

        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Delays.Should().Equal(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Retry_RetryAfter_IsCapped()
    {
        var h = new Harness();
        h.Handler
            .Enqueue(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1)))
            .Enqueue(HttpStatusCode.Accepted);

        await h.Service.DispatchAsync(Notification(), Context());
        h.Delays.Should().Equal(TeamsNotificationService.MaxRetryDelay);
    }

    [Fact]
    public async Task Retry_500Then202_Succeeds()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.InternalServerError).Enqueue(HttpStatusCode.Accepted);

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(2);
        h.Delays.Should().Equal(TimeSpan.FromSeconds(1));
        h.Service.LastStatus.Should().StartWith("Last send: OK (202)");
    }

    [Fact]
    public async Task Retry_400_NoRetry()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.BadRequest, body: "{\"error\":{\"code\":\"InvalidRequestContent\"}}");

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Failed);
        result.Send!.StatusCode.Should().Be(400);
        h.Handler.Requests.Should().HaveCount(1);
        h.Delays.Should().BeEmpty();
        h.Service.LastStatus.Should().StartWith("Last error: 400");
        h.Service.LastStatus.Should().Contain("InvalidRequestContent");
    }

    [Fact]
    public async Task Retry_403_NoRetry()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.Forbidden);
        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Failed);
        h.Handler.Requests.Should().HaveCount(1);
        h.Service.LastStatus.Should().StartWith("Last error: 403 Forbidden");
    }

    [Fact]
    public async Task Retry_Persistent503_GivesUpAfterMaxRetries_WithExponentialBackoff()
    {
        var h = new Harness();
        h.Handler.Fallback = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var result = await h.Service.DispatchAsync(Notification(), Context());

        result.Outcome.Should().Be(TeamsDispatchOutcome.Failed);
        h.Handler.Requests.Should().HaveCount(1 + TeamsNotificationService.MaxRetries);
        h.Delays.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        h.Service.LastStatus.Should().Contain("503").And.Contain("after 4 attempts");
    }

    [Fact]
    public async Task Retry_NetworkError_IsRetried_AndRedacted()
    {
        var h = new Harness();
        h.Handler
            .EnqueueThrow(new HttpRequestException($"Connection refused ({Url})"))
            .Enqueue(HttpStatusCode.Accepted);

        (await h.Service.DispatchAsync(Notification(), Context())).Outcome.Should().Be(TeamsDispatchOutcome.Sent);
        h.Handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Dispatch_HandlerThrowsUnexpected_DoesNotThrow()
    {
        var h = new Harness();
        h.Handler.EnqueueThrow(new InvalidOperationException("boom"));

        var act = async () => await h.Service.DispatchAsync(Notification(), Context());

        (await act.Should().NotThrowAsync()).Subject.Outcome.Should().Be(TeamsDispatchOutcome.Failed);
    }

    [Fact]
    public async Task Enqueue_NeverThrows()
    {
        var h = new Harness();
        h.Handler.EnqueueThrow(new InvalidOperationException("boom"));
        var act = () => h.Service.Enqueue(Notification(), Context());
        act.Should().NotThrow();
        await Task.Delay(50);
    }

    // ── Secret hygiene ──────────────────────────────────────────

    [Fact]
    public async Task Status_NeverContainsWebhookUrl()
    {
        var h = new Harness();
        var statuses = new List<string>();
        h.Service.StatusChanged += statuses.Add;
        h.Options = h.Options with { MinIntervalSeconds = 0 };

        // Error body echoing the URL, a network error containing it, and a success.
        h.Handler.Enqueue(HttpStatusCode.BadRequest, body: $"bad request to {Url}");
        await h.Service.DispatchAsync(Notification(), Context());
        h.Handler.Fallback = _ => throw new HttpRequestException($"No such host is known. ({Url})");
        await h.Service.DispatchAsync(Notification(), Context());
        h.Handler.Fallback = null;
        await h.Service.DispatchAsync(Notification(), Context());
        await h.Service.SendTestAsync(Url);

        statuses.Should().HaveCountGreaterThanOrEqualTo(4);
        foreach (var s in statuses.Append(h.Service.LastStatus))
        {
            s.Should().NotContain("SECRETSIGNATURE123");
            s.Should().NotContain("logic.azure.com");
            s.Should().NotContain("/workflows/");
        }
    }

    [Fact]
    public void Redact_RemovesUrlAndSignature()
    {
        var redacted = TeamsNotificationService.Redact($"failed {Url} and sig=OTHERSIG", Url);
        redacted.Should().NotContain("SECRETSIGNATURE123").And.NotContain("OTHERSIG").And.NotContain("logic.azure.com");
    }

    [Fact]
    public async Task Card_DoesNotContainWebhookUrl()
    {
        var h = new Harness();
        await h.Service.DispatchAsync(Notification(), Context());
        h.Handler.Requests.Single().Body.Should().NotContain("SECRETSIGNATURE123");
    }

    // ── Test button ─────────────────────────────────────────────

    [Fact]
    public async Task SendTest_PostsCard_IgnoringFiltersAndEnabled()
    {
        var h = new Harness();
        h.Options = h.Options with { Enabled = false };

        var result = await h.Service.SendTestAsync(Url);

        result.Success.Should().BeTrue();
        result.Message.Should().StartWith("Last send: OK (202) at ");
        Texts(h.Handler.Requests.Single().Body)[0].Should().Be("Shepherd Term test notification");
    }

    [Fact]
    public async Task SendTest_InvalidUrl_NoRequest()
    {
        var h = new Harness();
        var result = await h.Service.SendTestAsync("http://insecure.example.com/hook");
        result.Success.Should().BeFalse();
        result.Message.Should().Contain("https");
        h.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task StatusChanged_RaisedOnSuccessAndFailure()
    {
        var h = new Harness();
        var statuses = new List<string>();
        h.Service.StatusChanged += statuses.Add;
        h.Options = h.Options with { MinIntervalSeconds = 0 };

        await h.Service.DispatchAsync(Notification(), Context());
        h.Handler.Enqueue(HttpStatusCode.NotFound);
        await h.Service.DispatchAsync(Notification(), Context());

        statuses.Should().HaveCount(2);
        statuses[0].Should().StartWith("Last send: OK");
        statuses[1].Should().StartWith("Last error: 404");
    }
}
