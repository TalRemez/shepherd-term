using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

public class TeamsInboundParserTests
{
    private const string GraphMessage = """
        {
          "id": "1735477380000",
          "replyToId": null,
          "messageType": "message",
          "createdDateTime": "2026-12-29T13:03:00.000Z",
          "chatId": "19:abc@thread.v2",
          "from": { "application": null, "device": null, "user": { "id": "aad-user-1", "displayName": "Tal Remez", "userIdentityType": "aadUser" } },
          "body": { "contentType": "html", "content": "<p>#K7Q yes, option&nbsp;2 &amp; more</p>" },
          "attachments": []
        }
        """;

    private static TeamsInboundMessage Parse(string json)
    {
        TeamsInboundParser.TryParse(json, out var m, out var error).Should().BeTrue(error);
        return m;
    }

    [Fact]
    public void Parse_RawGraphChatMessage_ExtractsAllFields()
    {
        var m = Parse(GraphMessage);

        m.Id.Should().Be("1735477380000");
        m.ChatId.Should().Be("19:abc@thread.v2");
        m.CreatedAt.Should().Be(new DateTimeOffset(2026, 12, 29, 13, 3, 0, TimeSpan.Zero));
        m.SenderId.Should().Be("aad-user-1");
        m.SenderName.Should().Be("Tal Remez");
        m.SenderKind.Should().Be(TeamsSenderKind.User);
        m.MessageType.Should().Be("message");
        m.ExplicitText.Should().Be("#K7Q yes, option 2 & more");
    }

    [Fact]
    public void Parse_BodyWrapper_Unwraps()
    {
        var m = Parse($$"""{ "statusCode": 200, "headers": {}, "body": {{GraphMessage}} }""");
        m.SenderId.Should().Be("aad-user-1");
        m.ExplicitText.Should().Be("#K7Q yes, option 2 & more");
    }

    [Fact]
    public void Parse_DoubleWrapper_Unwraps()
    {
        var m = Parse($$"""{ "body": { "value": [ {{GraphMessage}} ] } }""");
        m.Id.Should().Be("1735477380000");
    }

    [Fact]
    public void Parse_FlatObject_WithContentAndSenderId()
    {
        var m = Parse("""{ "id": "m1", "chatId": "c1", "createdDateTime": "2026-12-29T13:00:00Z", "senderId": "u1", "senderName": "Tal", "content": "#K7Q go" }""");
        m.SenderId.Should().Be("u1");
        m.SenderName.Should().Be("Tal");
        m.SenderKind.Should().Be(TeamsSenderKind.User);
        m.ExplicitText.Should().Be("#K7Q go");
    }

    [Fact]
    public void Parse_FlatObject_TextAndFromId()
    {
        var m = Parse("""{ "fromId": "u2", "text": "hello" }""");
        m.SenderId.Should().Be("u2");
        m.ExplicitText.Should().Be("hello");
    }

    [Fact]
    public void Parse_FromAsString_IsUserId()
    {
        var m = Parse("""{ "from": "u3", "text": "hi" }""");
        m.SenderId.Should().Be("u3");
        m.SenderKind.Should().Be(TeamsSenderKind.User);
    }

    [Fact]
    public void Parse_BodyAsPlainString()
    {
        var m = Parse("""{ "from": "u3", "body": "#ABC <yes>" }""");
        m.ExplicitText.Should().Be("#ABC <yes>");
    }

    [Fact]
    public void Parse_ApplicationSender_IsApplication()
    {
        var m = Parse("""{ "id": "x", "from": { "user": null, "application": { "id": "flow-app", "displayName": "Workflows" } }, "body": { "contentType": "html", "content": "<attachment id=\"abc\"></attachment>" }, "attachments": [ { "id": "abc", "contentType": "application/vnd.microsoft.card.adaptive", "content": "{}" } ] }""");
        m.SenderKind.Should().Be(TeamsSenderKind.Application);
        m.SenderName.Should().Be("Workflows");
        m.HasCardAttachment.Should().BeTrue();
        m.ExplicitText.Should().BeEmpty();
    }

    [Fact]
    public void Parse_SenderTypeBot_IsApplication()
    {
        var m = Parse("""{ "senderId": "b1", "senderType": "bot", "text": "x" }""");
        m.SenderKind.Should().Be(TeamsSenderKind.Application);
    }

    [Fact]
    public void Parse_NoSender_IsUnknown()
    {
        var m = Parse("""{ "id": "1", "text": "hi" }""");
        m.SenderKind.Should().Be(TeamsSenderKind.Unknown);
        m.SenderId.Should().BeNull();
    }

    [Fact]
    public void Parse_CaseInsensitivePropertyNames()
    {
        var m = Parse("""{ "ID": "m9", "From": { "User": { "Id": "u9", "DisplayName": "X" } }, "Body": { "ContentType": "text", "Content": "ok" } }""");
        m.Id.Should().Be("m9");
        m.SenderId.Should().Be("u9");
        m.ExplicitText.Should().Be("ok");
    }

    [Fact]
    public void Parse_NumericIdAndEpochTimestamp()
    {
        var m = Parse("""{ "id": 12345, "createdAt": "1798549380", "fromId": "u", "text": "a" }""");
        m.Id.Should().Be("12345");
        m.CreatedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1798549380));
    }

    [Fact]
    public void Parse_Utf8Bom_Accepted()
    {
        TeamsInboundParser.TryParse("\uFEFF" + GraphMessage, out _, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("\"just a string\"")]
    [InlineData("{ \"unrelated\": 1 }")]
    [InlineData("{ \"id\": ")]
    public void Parse_Invalid_ReturnsFalseWithReason(string json)
    {
        TeamsInboundParser.TryParse(json, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Parse_TextContentType_DoesNotStripAngleBrackets()
    {
        var m = Parse("""{ "fromId": "u", "body": { "contentType": "text", "content": "use <T> generics" } }""");
        m.ExplicitText.Should().Be("use <T> generics");
    }

    [Fact]
    public void Parse_HtmlWithoutContentType_IsSniffed()
    {
        var m = Parse("""{ "fromId": "u", "content": "<p>a</p><p>b</p>" }""");
        m.ExplicitText.Should().Be("a\nb");
    }

    [Fact]
    public void Parse_ReplyBlockquote_SplitsQuotedText()
    {
        const string html = "<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"1\"><strong itemprop=\"mri\">Workflows</strong><span itemprop=\"time\"></span><p itemprop=\"preview\">Claude needs input. Reply with #K7Q followed by your answer</p></blockquote><p>yes</p>";
        var m = Parse($$"""{ "fromId": "u", "body": { "contentType": "html", "content": {{System.Text.Json.JsonSerializer.Serialize(html)}} } }""");
        m.ExplicitText.Should().Be("yes");
        m.QuotedText.Should().Contain("#K7Q");
    }

    [Fact]
    public void Parse_MessageReferenceAttachment_PreviewIsQuoted()
    {
        var m = Parse("""
            { "fromId": "u", "body": { "contentType": "html", "content": "<attachment id=\"r1\"></attachment><p>2</p>" },
              "attachments": [ { "id": "r1", "contentType": "messageReference", "content": "{\"messageId\":\"r1\",\"messagePreview\":\"Reply with #M4X followed by your answer\"}" } ] }
            """);
        m.ExplicitText.Should().Be("2");
        m.QuotedText.Should().Contain("#M4X");
    }

    [Fact]
    public void Html_BreaksParagraphsAndEntities()
    {
        TeamsInboundParser.HtmlToText("<p>line&nbsp;1<br>line 2<br/>&lt;tag&gt; &quot;q&quot; &#39;s&#39;</p><div>next</div>")
            .Should().Be("line 1\nline 2\n<tag> \"q\" 's'\nnext");
    }

    [Fact]
    public void Html_Mentions_BecomeAtName()
    {
        TeamsInboundParser.HtmlToText("<p><at id=\"0\">Workflows</at> #K7Q yes</p>").Should().Be("@Workflows #K7Q yes");
    }

    [Fact]
    public void Html_EmojiUsesAltText()
    {
        TeamsInboundParser.HtmlToText("<p>ok <emoji id=\"1f44d\" alt=\"\U0001F44D\" title=\"Thumbs up\"></emoji></p>").Should().Be("ok \U0001F44D");
    }

    [Fact]
    public void Html_CollapsesWhitespaceAndBlankLines()
    {
        TeamsInboundParser.HtmlToText("<p>  a   b  </p><p></p><p></p><p>c</p>").Should().Be("a b\n\nc");
    }

    [Fact]
    public void Html_StripsScriptsAndUnknownTags()
    {
        TeamsInboundParser.HtmlToText("<script>alert(1)</script><span style=\"x\"><b>bold</b></span>").Should().Be("bold");
    }
}
