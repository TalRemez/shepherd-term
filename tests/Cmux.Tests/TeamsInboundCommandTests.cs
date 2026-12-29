using System.Text.Json;
using System.Text.Json.Nodes;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

public class TeamsInboundCommandTests
{
    [Theory]
    [InlineData("!enter", "\r")]
    [InlineData("!esc", "\u001b")]
    [InlineData("!up", "\u001b[A")]
    [InlineData("!down", "\u001b[B")]
    [InlineData("!right", "\u001b[C")]
    [InlineData("!left", "\u001b[D")]
    [InlineData("!tab", "\t")]
    [InlineData("!y", "y")]
    [InlineData("!n", "n")]
    [InlineData("!1", "1")]
    [InlineData("!5", "5")]
    [InlineData("!9", "9")]
    [InlineData("!ctrl-c", "\u0003")]
    [InlineData("!Ctrl+C", "\u0003")]
    [InlineData("!ENTER", "\r")]
    public void Keys_MapToVtBytes(string input, string expected)
    {
        var cmd = TeamsInboundCommands.Parse(input);
        cmd.Kind.Should().Be(TeamsInboundCommandKind.Keys);
        cmd.Keys.Should().ContainSingle();
        System.Text.Encoding.UTF8.GetString(TeamsInboundCommands.KeyBytes(cmd.Keys[0])).Should().Be(expected);
    }

    [Theory]
    [InlineData("!0")]
    [InlineData("!10")]
    [InlineData("!rm")]
    [InlineData("!")]
    [InlineData("!enter rm -rf")]
    public void Keys_UnknownOrMixed_Invalid(string input)
    {
        TeamsInboundCommands.Parse(input).Kind.Should().Be(TeamsInboundCommandKind.Invalid);
    }

    [Fact]
    public void Keys_TooMany_Invalid()
    {
        TeamsInboundCommands.Parse(string.Join(" ", Enumerable.Repeat("!down", 11))).Kind.Should().Be(TeamsInboundCommandKind.Invalid);
    }

    [Fact]
    public void Parse_Screen()
    {
        TeamsInboundCommands.Parse(" !Screen ").Kind.Should().Be(TeamsInboundCommandKind.Screen);
    }

    [Fact]
    public void Parse_PlainText_IsText()
    {
        var cmd = TeamsInboundCommands.Parse("  yes, do it!  ");
        cmd.Kind.Should().Be(TeamsInboundCommandKind.Text);
        cmd.Text.Should().Be("yes, do it!");
    }

    [Fact]
    public void Parse_Empty_IsEmpty()
    {
        TeamsInboundCommands.Parse("   ").Kind.Should().Be(TeamsInboundCommandKind.Empty);
    }

    [Fact]
    public void NormalizePunctuation_MapsMobileCharacters()
    {
        TeamsInboundCommands.NormalizePunctuation("\u2018a\u2019 \u201Cb\u201D c\u2013d\u2014e \u2026 f\u00A0g \uFF03K7Q \uFF01enter")
            .Should().Be("'a' \"b\" c-d-e ... f g #K7Q !enter");
    }

    [Fact]
    public void SanitizeTypedText_RemovesControlsAndJoinsLines()
    {
        TeamsInboundCommands.SanitizeTypedText("a\u001b[31mb\r\nc\td\u0007\u200Be  ").Should().Be("a[31mb c de");
    }

    [Theory]
    [InlineData("export OPENAI_API_KEY=sk-proj-abcdefghijklmnop1234", "sk-proj")]
    [InlineData("password: hunter2hunter2", "hunter2")]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghijk", "eyJhbGci")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789", "ghp_")]
    [InlineData("https://prod.logic.azure.com/workflows/abc?sig=SECRET123&sv=1", "SECRET123")]
    [InlineData("AKIAABCDEFGHIJKLMNOP is aws", "AKIAABCDEF")]
    public void RedactSecrets_HidesLikelySecrets(string line, string secretPart)
    {
        TeamsInboundCommands.RedactSecrets(line).Should().NotContain(secretPart).And.Contain("[redacted]");
    }

    [Fact]
    public void RedactSecrets_LeavesOrdinaryTextAlone()
    {
        const string line = "Do you want to make this edit to Program.cs? 1. Yes  2. No";
        TeamsInboundCommands.RedactSecrets(line).Should().Be(line);
    }

    [Fact]
    public void PrepareScreen_TakesLastLinesStripsAnsiAndTrailingBlanks()
    {
        var lines = Enumerable.Range(1, 40).Select(i => $"\u001b[32mline {i}\u001b[0m   ").Concat(["", "  "]).ToList();
        var screen = TeamsInboundCommands.PrepareScreen(lines);
        screen.Should().HaveCount(25);
        screen[0].Should().Be("line 16");
        screen[^1].Should().Be("line 40");
    }

    // ── Cards ───────────────────────────────────────────────────

    private static List<string> Texts(JsonObject payload) =>
        payload["attachments"]![0]!["content"]!["body"]!.AsArray().Select(b => b!["text"]!.GetValue<string>()).ToList();

    [Fact]
    public void Cards_HaveWorkflowsPayloadShape()
    {
        var payload = TeamsInboundCards.Confirmation("K7Q", "ws", "pane", "yes");
        var json = JsonDocument.Parse(payload.ToJsonString()).RootElement;
        json.GetProperty("type").GetString().Should().Be("message");
        var att = json.GetProperty("attachments")[0];
        att.GetProperty("contentType").GetString().Should().Be("application/vnd.microsoft.card.adaptive");
        att.GetProperty("content").GetProperty("type").GetString().Should().Be("AdaptiveCard");
    }

    [Fact]
    public void Cards_Confirmation_EscapesMarkdownAndTruncatesEcho()
    {
        var payload = TeamsInboundCards.Confirmation("K7Q", "my_ws", "*pane*", "[click](http://x) " + new string('a', 200));
        var text = Texts(payload)[0];
        text.Should().StartWith("✅ #K7Q → _my\\_ws / \\*pane\\*_: sent ‘\\[click\\](http://x)");
        text.Should().Contain("…’");
        text.Length.Should().BeLessThan(150);
    }

    [Fact]
    public void Cards_Help_ListsCodesAndSyntax()
    {
        var codes = new List<TeamsReplyCodeEntry>
        {
            new() { Code = "K7Q", WorkspaceName = "Backend", PaneTitle = "claude", QuestionSummary = "Allow edit?", LastNotifiedAt = DateTimeOffset.UnixEpoch },
        };
        var texts = Texts(TeamsInboundCards.Help("No reply code found.", codes));
        texts.Should().Contain("No reply code found.");
        texts.Should().Contain(t => t.Contains("**#K7Q** → Backend / claude (waiting) — Allow edit?"));
        texts.Should().Contain(t => t.Contains("!enter"));
    }

    [Fact]
    public void Cards_Screen_UsesMonospaceAndKeepsIndentation()
    {
        var payload = TeamsInboundCards.Screen("K7Q", "ws", "p", ["  indented *x*", "plain"]);
        var body = payload["attachments"]![0]!["content"]!["body"]!.AsArray();
        var line = body[1]!;
        line["fontType"]!.GetValue<string>().Should().Be("Monospace");
        line["text"]!.GetValue<string>().Should().Be("\u00A0\u00A0indented \\*x\\*");
    }

    [Fact]
    public void Cards_AllCarryLoopProtectionMarker()
    {
        var cards = new[]
        {
            TeamsInboundCards.Confirmation("K7Q", "w", "p", "x"),
            TeamsInboundCards.Help("r", []),
            TeamsInboundCards.Status([]),
            TeamsInboundCards.Screen("K7Q", "w", "p", ["x"]),
            TeamsInboundCards.Paired("Tal"),
        };
        foreach (var card in cards)
            TeamsInboundProcessor.LooksLikeOwnCard(string.Join("\n", Texts(card))).Should().BeTrue();
    }
}
