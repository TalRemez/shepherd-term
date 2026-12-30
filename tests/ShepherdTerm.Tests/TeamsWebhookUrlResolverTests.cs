using System.Net;
using System.Text;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Webhook URL resolution (sterm.env, then user env, then process env, then saved). Uses a temp env file and
/// fake environment lookups only; the real %LOCALAPPDATA%\ShepherdTerm\sterm.env and real environment are never read.
/// </summary>
public sealed class TeamsWebhookUrlResolverTests : IDisposable
{
    private const string FileUrl = "https://a.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/f/triggers/manual/paths/invoke?api-version=1&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=FILESIG";
    private const string UserUrl = "https://b.environment.api.powerplatform.com:443/workflows/u?sig=USERSIG";
    private const string ProcessUrl = "https://c.logic.azure.com/workflows/p?sig=PROCSIG";
    private const string SavedUrl = "https://d.logic.azure.com/workflows/s?sig=SAVEDSIG";
    private static readonly string Bom = ((char)0xFEFF).ToString();

    private readonly string _dir;
    private readonly string _envPath;

    public TeamsWebhookUrlResolverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sterm-teams-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _envPath = Path.Combine(_dir, "sterm.env");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TeamsWebhookUrlResolver Resolver(string? user = null, string? process = null, string? saved = null) => new(
        _envPath,
        name => name == TeamsWebhookUrlResolver.VariableName ? user : null,
        name => name == TeamsWebhookUrlResolver.VariableName ? process : null,
        () => saved);

    private void WriteEnv(string content, bool bom = false) =>
        File.WriteAllText(_envPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom));

    // ── Precedence ──────────────────────────────────────────────

    [Fact]
    public void Precedence_EnvFileWins()
    {
        WriteEnv($"STERM_TEAMS_WEBHOOK_URL={FileUrl}\n");
        var r = Resolver(UserUrl, ProcessUrl, SavedUrl).Resolve();
        r.Source.Should().Be(TeamsWebhookSource.EnvFile);
        r.Url.Should().Be(FileUrl);
    }

    [Fact]
    public void Precedence_UserEnvironment_WhenNoFile()
    {
        var r = Resolver(UserUrl, ProcessUrl, SavedUrl).Resolve();
        r.Source.Should().Be(TeamsWebhookSource.UserEnvironment);
        r.Url.Should().Be(UserUrl);
    }

    [Fact]
    public void Precedence_ProcessEnvironment_AfterUser()
    {
        var r = Resolver(null, ProcessUrl, SavedUrl).Resolve();
        r.Source.Should().Be(TeamsWebhookSource.ProcessEnvironment);
        r.Url.Should().Be(ProcessUrl);
    }

    [Fact]
    public void Precedence_SavedUrl_IsLowest()
    {
        var r = Resolver(null, null, SavedUrl).Resolve();
        r.Source.Should().Be(TeamsWebhookSource.SecretStore);
        r.Url.Should().Be(SavedUrl);
    }

    [Fact]
    public void Precedence_NothingConfigured()
    {
        var r = Resolver().Resolve();
        r.Source.Should().Be(TeamsWebhookSource.None);
        r.Url.Should().BeNull();
        r.Description.Should().Be("Not configured");
    }

    [Fact]
    public void Precedence_EmptyValuesFallThrough()
    {
        WriteEnv("STERM_TEAMS_WEBHOOK_URL=\nOTHER=x\n");
        var r = Resolver("   ", "", SavedUrl).Resolve();
        r.Source.Should().Be(TeamsWebhookSource.SecretStore);
    }

    [Fact]
    public void Precedence_EnvFileWithoutKey_FallsThrough()
    {
        WriteEnv("# only comments\nSOMETHING_ELSE=https://x\n");
        Resolver(UserUrl).Resolve().Source.Should().Be(TeamsWebhookSource.UserEnvironment);
    }

    [Fact]
    public void Precedence_ThrowingLookup_IsIgnored()
    {
        var resolver = new TeamsWebhookUrlResolver(_envPath, _ => throw new InvalidOperationException(), _ => ProcessUrl, null);
        resolver.Resolve().Source.Should().Be(TeamsWebhookSource.ProcessEnvironment);
    }

    [Fact]
    public void MissingEnvFile_IsFine()
    {
        TeamsWebhookUrlResolver.ReadEnvFileValue(Path.Combine(_dir, "nope.env"), TeamsWebhookUrlResolver.VariableName).Should().BeNull();
        TeamsWebhookUrlResolver.ReadEnvFileValue(null, TeamsWebhookUrlResolver.VariableName).Should().BeNull();
    }

    [Theory]
    [InlineData(TeamsWebhookSource.EnvFile, "Using STERM_TEAMS_WEBHOOK_URL from sterm.env")]
    [InlineData(TeamsWebhookSource.UserEnvironment, "Using STERM_TEAMS_WEBHOOK_URL from user environment")]
    [InlineData(TeamsWebhookSource.None, "Not configured")]
    public void Description_NeverContainsUrl(TeamsWebhookSource source, string expected)
    {
        var r = new TeamsWebhookResolution(FileUrl, source);
        r.Description.Should().Be(expected);
        r.ToString().Should().NotContain("FILESIG").And.NotContain("powerplatform");
    }

    // ── dotenv parsing ──────────────────────────────────────────

    [Theory]
    [InlineData("STERM_TEAMS_WEBHOOK_URL=\"https://h/x?a=1&b=2\"", "https://h/x?a=1&b=2")]
    [InlineData("STERM_TEAMS_WEBHOOK_URL='https://h/x?a=1'", "https://h/x?a=1")]
    [InlineData("  STERM_TEAMS_WEBHOOK_URL  =   https://h/x  ", "https://h/x")]
    [InlineData("STERM_TEAMS_WEBHOOK_URL = \" https://h/x \"", " https://h/x ")]
    [InlineData("export STERM_TEAMS_WEBHOOK_URL=https://h/x", "https://h/x")]
    [InlineData("STERM_TEAMS_WEBHOOK_URL=\"https://h/x", "\"https://h/x")]
    [InlineData("STERM_TEAMS_WEBHOOK_URL=https://h/x?sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=abc==", "https://h/x?sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=abc==")]
    public void ParseDotEnv_Values(string line, string expected)
    {
        TeamsWebhookUrlResolver.ParseDotEnv(line)[TeamsWebhookUrlResolver.VariableName].Should().Be(expected);
    }

    [Fact]
    public void ParseDotEnv_SkipsCommentsBlankAndMalformedLines()
    {
        var map = TeamsWebhookUrlResolver.ParseDotEnv("# comment\n\n   \n  # indented comment\nnot a pair\n=novalue\nA=1\n#B=2\n");
        map.Should().HaveCount(1);
        map["A"].Should().Be("1");
    }

    [Fact]
    public void ParseDotEnv_CrlfLineEndings()
    {
        var map = TeamsWebhookUrlResolver.ParseDotEnv("A=1\r\nSTERM_TEAMS_WEBHOOK_URL=https://h/x?a=b\r\nB=2\r\n");
        map[TeamsWebhookUrlResolver.VariableName].Should().Be("https://h/x?a=b");
        map["B"].Should().Be("2");
    }

    [Fact]
    public void ParseDotEnv_BomAtStart()
    {
        var map = TeamsWebhookUrlResolver.ParseDotEnv(Bom + "STERM_TEAMS_WEBHOOK_URL=https://h/x");
        map[TeamsWebhookUrlResolver.VariableName].Should().Be("https://h/x");
    }

    [Fact]
    public void ParseDotEnv_LaterKeyWins()
    {
        TeamsWebhookUrlResolver.ParseDotEnv("K=1\nK=2")["K"].Should().Be("2");
    }

    [Fact]
    public void EnvFile_WithBomAndCrlf_IsRead()
    {
        WriteEnv($"# Teams\r\nSTERM_TEAMS_WEBHOOK_URL=\"{FileUrl}\"\r\n", bom: true);
        File.ReadAllBytes(_envPath)[0].Should().Be(0xEF);
        Resolver().Resolve().Url.Should().Be(FileUrl);
    }

    [Fact]
    public void EnvFile_FirstLineKeyWithBom_IsRead()
    {
        WriteEnv($"STERM_TEAMS_WEBHOOK_URL={FileUrl}", bom: true);
        Resolver().Resolve().Source.Should().Be(TeamsWebhookSource.EnvFile);
    }

    [Fact]
    public void EnvFile_OpenByAnotherWriter_IsStillReadable()
    {
        WriteEnv($"STERM_TEAMS_WEBHOOK_URL={FileUrl}\n");
        using var held = new FileStream(_envPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Resolver().Resolve().Url.Should().Be(FileUrl);
    }

    // ── Live reload ─────────────────────────────────────────────

    [Fact]
    public void LiveReload_FileChangesBetweenResolves()
    {
        var resolver = Resolver(UserUrl);
        WriteEnv("STERM_TEAMS_WEBHOOK_URL=https://first.logic.azure.com/a?sig=1\n");
        resolver.Resolve().Url.Should().Be("https://first.logic.azure.com/a?sig=1");

        WriteEnv("STERM_TEAMS_WEBHOOK_URL=https://second.logic.azure.com/b?sig=2\n");
        resolver.Resolve().Url.Should().Be("https://second.logic.azure.com/b?sig=2");

        File.Delete(_envPath);
        resolver.Resolve().Source.Should().Be(TeamsWebhookSource.UserEnvironment);
    }

    [Fact]
    public void LiveReload_EnvironmentChangesBetweenResolves()
    {
        string? user = null;
        var resolver = new TeamsWebhookUrlResolver(_envPath, _ => user, null, null);
        resolver.Resolve().Source.Should().Be(TeamsWebhookSource.None);
        user = UserUrl;
        resolver.Resolve().Url.Should().Be(UserUrl);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        }
    }

    [Fact]
    public async Task LiveReload_ServicePostsToNewUrlAfterFileEdit()
    {
        var resolver = Resolver();
        var handler = new RecordingHandler();
        var service = new TeamsNotificationService(
            () => new TeamsNotificationOptions
            {
                Enabled = true,
                WebhookUrl = resolver.Resolve().Url,
                OnlyWhenInactive = false,
                MinIntervalSeconds = 0,
            },
            handler,
            delay: (_, _) => Task.CompletedTask);

        var notification = new TerminalNotification { WorkspaceId = "w", SurfaceId = "s", PaneId = "p", Title = "t", Body = "b" };
        var context = new TeamsNotificationContext();

        WriteEnv("STERM_TEAMS_WEBHOOK_URL=https://first.logic.azure.com/a?sig=1\n");
        (await service.DispatchAsync(notification, context)).Outcome.Should().Be(TeamsDispatchOutcome.Sent);

        WriteEnv("STERM_TEAMS_WEBHOOK_URL=https://second.logic.azure.com/b?sig=2\n");
        (await service.DispatchAsync(notification, context)).Outcome.Should().Be(TeamsDispatchOutcome.Sent);

        handler.Uris.Select(u => u.Host).Should().Equal("first.logic.azure.com", "second.logic.azure.com");
    }
}
