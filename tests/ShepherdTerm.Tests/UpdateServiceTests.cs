using System.Net;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Update check: version comparison, GitHub release parsing, error / rate-limit handling and
/// "Skip this version". No network: every request goes to <see cref="FakeHandler"/>.
/// </summary>
public class UpdateServiceTests
{
    // Trimmed copy of a real GET /repos/BurntSushi/ripgrep/releases/latest response (Dec 2026).
    internal const string RecordedRipgrepRelease = """
        {
          "url": "https://api.github.com/repos/BurntSushi/ripgrep/releases/454810829",
          "html_url": "https://github.com/BurntSushi/ripgrep/releases/tag/16.0.0",
          "id": 454810829,
          "tag_name": "16.0.0",
          "target_commitish": "master",
          "name": "16.0.0",
          "draft": false,
          "prerelease": false,
          "created_at": "2026-11-22T22:54:54Z",
          "published_at": "2026-11-22T22:59:48Z",
          "body": "[Sponsorship is appreciated!](https://github.com/sponsors/BurntSushi/)\r\n\r\n> In case you haven't heard of it before, ripg",
          "author": { "login": "github-actions[bot]", "type": "Bot" },
          "assets": [
            {
              "url": "https://api.github.com/repos/BurntSushi/ripgrep/releases/assets/780739355",
              "id": 780739355,
              "name": "ripgrep-16.0.0-x86_64-pc-windows-msvc.zip",
              "label": "",
              "content_type": "application/zip",
              "state": "uploaded",
              "size": 1782487,
              "digest": "sha256:f418ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931",
              "download_count": 592092,
              "created_at": "2026-11-22T22:56:51Z",
              "browser_download_url": "https://github.com/BurntSushi/ripgrep/releases/download/16.0.0/ripgrep-16.0.0-x86_64-pc-windows-msvc.zip"
            },
            {
              "url": "https://api.github.com/repos/BurntSushi/ripgrep/releases/assets/780739353",
              "id": 780739353,
              "name": "ripgrep-16.0.0-x86_64-pc-windows-msvc.zip.sha256",
              "label": "",
              "content_type": "application/octet-stream",
              "state": "uploaded",
              "size": 178,
              "digest": "sha256:de3e77194ed67b6c176326f6a7ff1551918e75d9234076ae64c4eedbd95864fc",
              "download_count": 13172,
              "created_at": "2026-11-22T22:56:51Z",
              "browser_download_url": "https://github.com/BurntSushi/ripgrep/releases/download/16.0.0/ripgrep-16.0.0-x86_64-pc-windows-msvc.zip.sha256"
            }
          ]
        }
        """;

    /// <summary>The same shape with Shepherd Term's asset names (what release.yml publishes).</summary>
    internal static string ShepherdReleaseJson(string tag, string? zipDigest = null, bool withChecksum = true, bool draft = false)
    {
        var version = tag.TrimStart('v');
        var zip = $"ShepherdTerm-{version}-win-x64.zip";
        var baseUrl = $"https://github.com/TalRemez/shepherd-term/releases/download/{tag}/";
        var digest = zipDigest == null ? "" : $"\"digest\": \"{zipDigest}\",";
        var checksum = withChecksum
            ? $$""",{ "name": "{{zip}}.sha256", "size": 90, "browser_download_url": "{{baseUrl}}{{zip}}.sha256" }"""
            : "";
        return $$"""
            {
              "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/{{tag}}",
              "tag_name": "{{tag}}",
              "name": "Shepherd Term {{version}}",
              "draft": {{(draft ? "true" : "false")}},
              "prerelease": false,
              "published_at": "2026-12-01T10:00:00Z",
              "body": "notes",
              "assets": [
                { "name": "{{zip}}", "size": 1000, {{digest}} "browser_download_url": "{{baseUrl}}{{zip}}" }{{checksum}}
              ]
            }
            """;
    }

    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        public List<HttpRequestMessage> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Fallback { get; set; }

        public FakeHandler Enqueue(HttpStatusCode code, string body = "", Action<HttpResponseMessage>? configure = null)
        {
            _responses.Enqueue((_, _) =>
            {
                var r = new HttpResponseMessage(code) { Content = new StringContent(body) };
                configure?.Invoke(r);
                return Task.FromResult(r);
            });
            return this;
        }

        public FakeHandler EnqueueThrow(Exception ex)
        {
            _responses.Enqueue((_, _) => throw ex);
            return this;
        }

        public FakeHandler EnqueueHang()
        {
            _responses.Enqueue(async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_responses.Count > 0)
                return _responses.Dequeue()(request, cancellationToken);
            if (Fallback != null)
                return Task.FromResult(Fallback(request));
            throw new InvalidOperationException($"Unexpected request {request.RequestUri}");
        }
    }

    private sealed class Harness
    {
        public FakeHandler Handler { get; } = new();
        public ShepherdSettings Settings { get; } = new();
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public UpdateService Service { get; }

        public Harness(string current = "1.0.6")
        {
            Service = new UpdateService(new HttpClient(Handler), SemVersion.Parse(current)!, () => Settings, () => Now)
            {
                RequestTimeout = TimeSpan.FromMilliseconds(200),
                // The check logic is OS-independent; production turns it off outside Windows (see below).
                IsSupported = true,
            };
        }
    }

    // ── Version comparison ──────────────────────────────────────

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("1.0.6+3dc5154abcdef", "1.0.6")]
    [InlineData("1.0.6.0", "1.0.6")]
    [InlineData("2.0.0-beta.1", "2.0.0-beta.1")]
    [InlineData("v2.0.0-rc.1+build.5", "2.0.0-rc.1")]
    [InlineData(" 1.2.3 ", "1.2.3")]
    public void SemVersion_Parse_AcceptsTagsAndInformationalVersions(string text, string expected)
    {
        SemVersion.Parse(text)!.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("latest")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.x.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-be$ta")]
    [InlineData("-1.2.3")]
    [InlineData("1..3")]
    [InlineData("99999999999.0.0")]
    [InlineData("1.0; rm -rf")]
    public void SemVersion_Parse_RejectsGarbage(string? text)
    {
        SemVersion.TryParse(text, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("1.0.10", "1.0.9")]
    [InlineData("1.1.0", "1.0.99")]
    [InlineData("2.0.0", "1.99.99")]
    [InlineData("1.0.0", "1.0.0-rc.1")]
    [InlineData("1.0.0-beta.11", "1.0.0-beta.2")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha")]
    [InlineData("1.0.0-alpha", "1.0.0-1")]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.5")]
    [InlineData("1.0.6.1", "1.0.6")]
    public void SemVersion_Compare_FollowsSemVerPrecedence(string higher, string lower)
    {
        var h = SemVersion.Parse(higher)!;
        var l = SemVersion.Parse(lower)!;
        (h > l).Should().BeTrue();
        (l < h).Should().BeTrue();
        h.Equals(l).Should().BeFalse();
    }

    [Fact]
    public void SemVersion_LeadingVAndBuildMetadata_DoNotMatter()
    {
        SemVersion.Parse("v1.0.6")!.Should().Be(SemVersion.Parse("1.0.6+abc")!);
    }

    [Fact]
    public void SemVersion_FromAssembly_MatchesTheAssemblyVersion()
    {
        // Version comes from Directory.Build.props (or -p:Version in release builds) for every project.
        var assembly = typeof(UpdateService).Assembly;
        var fromInformational = SemVersion.FromAssembly(assembly)!;
        var assemblyVersion = assembly.GetName().Version!;
        fromInformational.Major.Should().Be(assemblyVersion.Major);
        fromInformational.Minor.Should().Be(assemblyVersion.Minor);
        fromInformational.Patch.Should().Be(assemblyVersion.Build);
        fromInformational.Should().NotBe(SemVersion.Parse("1.0.0")!, "the version must be set, not the SDK default");
    }

    // ── Release parsing ─────────────────────────────────────────

    [Fact]
    public void ReleaseInfo_Parse_RecordedGitHubResponse()
    {
        var r = ReleaseInfo.Parse(RecordedRipgrepRelease)!;

        r.TagName.Should().Be("16.0.0");
        r.Version.Should().Be(SemVersion.Parse("16.0.0")!);
        r.HtmlUrl.Should().Be("https://github.com/BurntSushi/ripgrep/releases/tag/16.0.0");
        r.Prerelease.Should().BeFalse();
        r.PublishedAt.Should().Be(new DateTimeOffset(2026, 11, 22, 22, 59, 48, TimeSpan.Zero));
        r.Assets.Should().HaveCount(2);
        r.Assets[0].Size.Should().Be(1782487);
        r.Assets[0].Digest.Should().Be("sha256:f418ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931");
        r.ZipAsset.Should().BeNull("only ShepherdTerm-*-win-x64.zip counts");
    }

    [Fact]
    public void ReleaseInfo_Parse_FindsShepherdTermZipAndChecksum()
    {
        var r = ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!;

        r.Version.ToString().Should().Be("1.2.3");
        r.ZipAsset!.Name.Should().Be("ShepherdTerm-1.2.3-win-x64.zip");
        r.ChecksumAsset!.Name.Should().Be("ShepherdTerm-1.2.3-win-x64.zip.sha256");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"tag_name\": \"nightly\"}")]
    [InlineData("{\"tag_name\": 5}")]
    [InlineData("{\"message\": \"Not Found\"}")]
    public void ReleaseInfo_Parse_ReturnsNullForUnusableJson(string json)
    {
        ReleaseInfo.Parse(json).Should().BeNull();
    }

    [Fact]
    public void ReleaseInfo_Parse_IgnoresDrafts()
    {
        ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3", draft: true)).Should().BeNull();
    }

    [Fact]
    public void ReleaseInfo_Parse_DropsNonHttpsAssetsAndForeignReleasePages()
    {
        var json = """
            { "tag_name": "v1.2.3", "html_url": "https://evil.example/notes",
              "assets": [ { "name": "ShepherdTerm-1.2.3-win-x64.zip", "browser_download_url": "http://github.com/x.zip" },
                          { "name": "ShepherdTerm-1.2.3-win-x64.zip.sha256", "browser_download_url": "file:///C:/x.sha256" } ] }
            """;
        var r = ReleaseInfo.Parse(json)!;
        r.HtmlUrl.Should().BeEmpty();
        r.Assets.Should().BeEmpty();
    }

    // ── Checking ────────────────────────────────────────────────

    [Fact]
    public async Task Check_NewerRelease_IsAvailable_AndSendsGitHubHeaders()
    {
        var h = new Harness("1.0.6");
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.1.0"));

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.UpdateAvailable);
        result.Release!.Version.ToString().Should().Be("1.1.0");
        var request = h.Handler.Requests.Single();
        request.RequestUri.Should().Be(new Uri("https://api.github.com/repos/TalRemez/shepherd-term/releases/latest"));
        request.Headers.UserAgent.ToString().Should().Contain("shepherd-term/1.0.6");
        request.Headers.Accept.ToString().Should().Contain("application/vnd.github+json");
        h.Service.LastCheck.Should().Be(h.Now);
    }

    [Theory]
    [InlineData("v1.0.6")]
    [InlineData("v1.0.5")]
    [InlineData("v1.0.7-beta.1")]
    public async Task Check_SameOlderOrPrereleaseOfOlder_IsUpToDate(string tag)
    {
        var h = new Harness("1.0.7");
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson(tag));

        (await h.Service.CheckAsync()).Status.Should().Be(UpdateCheckStatus.UpToDate);
    }

    [Fact]
    public async Task Check_UsesConfiguredRepository()
    {
        var h = new Harness();
        h.Settings.UpdateRepository = "someone/sterm-fork";
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.0.6"));

        await h.Service.CheckAsync();

        h.Handler.Requests.Single().RequestUri!.AbsolutePath.Should().Be("/repos/someone/sterm-fork/releases/latest");
    }

    [Theory]
    [InlineData("TalRemez/shepherd-term", true)]
    [InlineData("a/b", true)]
    [InlineData("my-org/my.repo", true)]
    [InlineData("", false)]
    [InlineData("shepherd-term", false)]
    [InlineData("a/b/c", false)]
    [InlineData("../etc", false)]
    [InlineData("a/..", false)]
    [InlineData("https://github.com/a/b", false)]
    [InlineData("a/b?per_page=1", false)]
    [InlineData("a b/c", false)]
    [InlineData("-a/b", false)]
    public void IsValidRepository(string repo, bool valid)
    {
        UpdateService.IsValidRepository(repo).Should().Be(valid);
    }

    [Fact]
    public async Task Check_InvalidRepository_FailsWithoutARequest()
    {
        var h = new Harness();
        h.Settings.UpdateRepository = "evil.example/x/../../y";

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.Failed);
        h.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Check_404_MeansNoReleaseYet()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.NotFound, """{"message":"Not Found","status":"404"}""");

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.NoRelease);
        h.Service.LastCheck.Should().Be(h.Now);
    }

    [Fact]
    public async Task Check_403RateLimit_WaitsUntilReset_AndSendsNothingMeanwhile()
    {
        var h = new Harness();
        h.Now += UpdateService.StartupDelay;
        var reset = h.Now.AddMinutes(40);
        h.Handler.Enqueue(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""", r =>
        {
            r.Headers.Add("x-ratelimit-remaining", "0");
            r.Headers.Add("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString());
        });

        var first = await h.Service.CheckAsync();
        first.Status.Should().Be(UpdateCheckStatus.RateLimited);
        first.RetryAfter.Should().Be(reset);
        h.Service.IsCheckDue().Should().BeFalse();

        h.Now = reset.AddMinutes(-1);
        (await h.Service.CheckAsync(manual: true)).Status.Should().Be(UpdateCheckStatus.RateLimited);
        h.Handler.Requests.Should().HaveCount(1, "no request while rate limited, even a manual one");

        h.Now = reset;
        h.Service.IsCheckDue().Should().BeTrue();
    }

    [Fact]
    public async Task Check_429WithRetryAfter_RespectsIt()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.TooManyRequests, "", r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120)));

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.RateLimited);
        result.RetryAfter.Should().Be(h.Now.AddSeconds(120));
    }

    [Fact]
    public async Task Check_ServerError_FailsAndBacksOff()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.InternalServerError);

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.Failed);
        result.Message.Should().Contain("500");
        h.Service.NotBefore.Should().Be(h.Now + UpdateService.FailureRetry);
        h.Service.LastCheck.Should().BeNull();
    }

    [Fact]
    public async Task Check_NetworkError_NeverThrows()
    {
        var h = new Harness();
        h.Handler.EnqueueThrow(new HttpRequestException("No such host is known."));

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.Failed);
        result.Message.Should().Contain("HttpRequestException");
    }

    [Fact]
    public async Task Check_Timeout_Fails()
    {
        var h = new Harness();
        h.Handler.EnqueueHang();

        var result = await h.Service.CheckAsync();

        result.Status.Should().Be(UpdateCheckStatus.Failed);
        result.Message.Should().Contain("did not answer");
    }

    [Fact]
    public async Task Check_UnreadableJson_Fails()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "<html>oops</html>");

        (await h.Service.CheckAsync()).Status.Should().Be(UpdateCheckStatus.Failed);
    }

    // ── Skip this version ───────────────────────────────────────

    [Fact]
    public async Task Check_SkippedVersion_IsNotOfferedAutomatically_ButManualCheckShowsIt()
    {
        var h = new Harness("1.0.6");
        h.Settings.SkippedUpdateVersion = "1.1.0";
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.1.0"));
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.1.0"));

        (await h.Service.CheckAsync()).Status.Should().Be(UpdateCheckStatus.Skipped);
        (await h.Service.CheckAsync(manual: true)).Status.Should().Be(UpdateCheckStatus.UpdateAvailable);
    }

    [Fact]
    public async Task Check_NewerThanSkippedVersion_IsOffered()
    {
        var h = new Harness("1.0.6");
        h.Settings.SkippedUpdateVersion = "1.1.0";
        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.2.0"));

        (await h.Service.CheckAsync()).Status.Should().Be(UpdateCheckStatus.UpdateAvailable);
    }

    [Fact]
    public void Skip_StoresTheNormalizedVersion()
    {
        var settings = new ShepherdSettings();
        UpdateService.Skip(settings, ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.0"))!);

        settings.SkippedUpdateVersion.Should().Be("1.2.0");
        UpdateService.IsSkipped(settings, SemVersion.Parse("v1.2.0")!).Should().BeTrue();
        UpdateService.IsSkipped(settings, SemVersion.Parse("1.2.1")!).Should().BeFalse();
    }

    // ── Scheduling ──────────────────────────────────────────────

    [Fact]
    public async Task IsCheckDue_30sAfterStartup_ThenEvery4h()
    {
        var h = new Harness();
        h.Service.IsCheckDue().Should().BeFalse();
        h.Now += TimeSpan.FromSeconds(29);
        h.Service.IsCheckDue().Should().BeFalse();
        h.Now += TimeSpan.FromSeconds(1);
        h.Service.IsCheckDue().Should().BeTrue();

        h.Handler.Enqueue(HttpStatusCode.OK, ShepherdReleaseJson("v1.0.6"));
        await h.Service.CheckAsync();
        h.Service.IsCheckDue().Should().BeFalse();
        h.Now += TimeSpan.FromHours(3);
        h.Service.IsCheckDue().Should().BeFalse();
        h.Now += TimeSpan.FromHours(1);
        h.Service.IsCheckDue().Should().BeTrue();
    }

    [Fact]
    public void IsCheckDue_FalseWhenAutomaticChecksAreOff()
    {
        var h = new Harness();
        h.Settings.CheckForUpdatesAutomatically = false;
        h.Now += TimeSpan.FromDays(3);
        h.Service.IsCheckDue().Should().BeFalse();
    }

    [Fact]
    public void Settings_Defaults()
    {
        var s = new ShepherdSettings();
        s.CheckForUpdatesAutomatically.Should().BeTrue();
        s.SkippedUpdateVersion.Should().BeEmpty();
        s.UpdateRepository.Should().Be(UpdateService.DefaultRepository);
    }
}
