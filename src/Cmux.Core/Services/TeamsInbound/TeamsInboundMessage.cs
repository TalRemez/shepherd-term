using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cmux.Core.Services;

public enum TeamsSenderKind
{
    /// <summary>No sender information at all (treated as untrusted).</summary>
    Unknown,
    /// <summary>A human Teams user (<c>from.user</c>).</summary>
    User,
    /// <summary>A bot, flow, connector or other application (<c>from.application</c> etc.).</summary>
    Application,
}

/// <summary>An inbound Teams chat message, normalised from whatever JSON shape the flow wrote.</summary>
public sealed record TeamsInboundMessage
{
    public string? Id { get; init; }
    public string? ChatId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? SenderId { get; init; }
    public string? SenderName { get; init; }
    public TeamsSenderKind SenderKind { get; init; }
    /// <summary>Graph <c>messageType</c> ("message", "systemEventMessage", …); null if absent.</summary>
    public string? MessageType { get; init; }
    /// <summary>What the user typed (quotes removed), as plain text.</summary>
    public string ExplicitText { get; init; } = "";
    /// <summary>Text of quoted/replied-to messages (Teams "reply" blockquotes and messageReference previews).</summary>
    public string QuotedText { get; init; } = "";
    /// <summary>True when the message carries an Adaptive Card (typically our own outbound posts).</summary>
    public bool HasCardAttachment { get; init; }
}

/// <summary>
/// Tolerant parser for the JSON the Power Automate flow drops into the inbox. Accepts a raw Graph
/// chatMessage, wrappers like <c>{"body": {...chatMessage...}}</c>, and flat objects
/// (<c>content</c>/<c>text</c>, <c>from</c>/<c>fromId</c>/<c>senderId</c>, <c>senderName</c>, …).
/// Never throws.
/// </summary>
public static partial class TeamsInboundParser
{
    private static readonly string[] WrapperKeys = ["body", "message", "data", "value", "item", "outputs"];

    public static bool TryParse(string? json, out TeamsInboundMessage message, out string error)
    {
        message = new TeamsInboundMessage();
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "empty file";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 64,
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "JSON root is not an object";
                return false;
            }

            var msg = Unwrap(root);
            message = Extract(msg);
            if (message.ExplicitText.Length == 0 && message.QuotedText.Length == 0
                && message.SenderId == null && message.Id == null && !message.HasCardAttachment)
            {
                error = "no recognisable message fields";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON ({ex.GetType().Name})";
            return false;
        }
        catch (Exception ex)
        {
            error = $"unreadable message ({ex.GetType().Name})";
            return false;
        }
    }

    /// <summary>Descends through wrapper objects until something that looks like a message is found.</summary>
    private static JsonElement Unwrap(JsonElement element)
    {
        for (var depth = 0; depth < 4; depth++)
        {
            if (LooksLikeMessage(element))
                return element;

            JsonElement? next = null;
            foreach (var key in WrapperKeys)
            {
                if (!TryGetProperty(element, key, out var child))
                    continue;
                if (child.ValueKind == JsonValueKind.Array && child.GetArrayLength() > 0)
                    child = child[0];
                if (child.ValueKind == JsonValueKind.Object && LooksLikeMessageOrWrapper(child))
                {
                    next = child;
                    break;
                }
            }

            if (next == null)
                return element;
            element = next.Value;
        }
        return element;
    }

    private static bool LooksLikeMessage(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object
        && (Has(e, "from") || Has(e, "chatId") || Has(e, "createdDateTime") || Has(e, "messageType")
            || Has(e, "senderId") || Has(e, "fromId") || Has(e, "content") || Has(e, "text")
            || (TryGetProperty(e, "body", out var b) && (b.ValueKind == JsonValueKind.String || IsContentBody(b))));

    /// <summary>A Graph itemBody (<c>{contentType, content}</c>) as opposed to a wrapped message.</summary>
    private static bool IsContentBody(JsonElement b) =>
        b.ValueKind == JsonValueKind.Object
        && (Has(b, "content") || Has(b, "contentType"))
        && !Has(b, "from") && !Has(b, "chatId") && !Has(b, "createdDateTime") && !Has(b, "id") && !Has(b, "body");

    private static bool LooksLikeMessageOrWrapper(JsonElement e) =>
        LooksLikeMessage(e) || WrapperKeys.Any(k => Has(e, k));

    private static TeamsInboundMessage Extract(JsonElement m)
    {
        var id = FirstString(m, "id", "messageId", "message_id");
        var chatId = FirstString(m, "chatId", "conversationId", "threadId");
        if (chatId == null && TryGetProperty(m, "channelIdentity", out var ci))
            chatId = FirstString(ci, "channelId");

        var created = ParseDate(FirstString(m, "createdDateTime", "createdAt", "created", "timestamp", "lastModifiedDateTime"));
        var messageType = FirstString(m, "messageType");

        // ── Sender ──
        string? senderId = null, senderName = null;
        var kind = TeamsSenderKind.Unknown;
        if (TryGetProperty(m, "from", out var from))
        {
            if (from.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(from, "user", out var user) && user.ValueKind == JsonValueKind.Object)
                {
                    senderId = FirstString(user, "id", "userId", "aadObjectId");
                    senderName = FirstString(user, "displayName", "name");
                    kind = TeamsSenderKind.User;
                }
                else if (IsNonNullObject(from, "application") || IsNonNullObject(from, "device") || IsNonNullObject(from, "bot"))
                {
                    var app = TryGetProperty(from, "application", out var a) && a.ValueKind == JsonValueKind.Object ? a
                        : TryGetProperty(from, "bot", out var bo) && bo.ValueKind == JsonValueKind.Object ? bo
                        : from;
                    senderId = FirstString(app, "id");
                    senderName = FirstString(app, "displayName", "name");
                    kind = TeamsSenderKind.Application;
                }
                else
                {
                    senderId = FirstString(from, "id", "userId");
                    senderName = FirstString(from, "displayName", "name");
                    if (senderId != null) kind = TeamsSenderKind.User;
                }
            }
            else if (from.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(from.GetString()))
            {
                senderId = from.GetString()!.Trim();
                kind = TeamsSenderKind.User;
            }
        }

        if (senderId == null)
        {
            senderId = FirstString(m, "fromId", "senderId", "userId", "fromUserId");
            if (senderId != null) kind = TeamsSenderKind.User;
        }
        senderName ??= FirstString(m, "senderName", "fromName", "fromDisplayName", "displayName", "userName");

        var senderType = FirstString(m, "senderType", "fromType", "userIdentityType");
        if (senderType != null && !senderType.Contains("user", StringComparison.OrdinalIgnoreCase))
            kind = TeamsSenderKind.Application;

        // ── Body ──
        string? content = null;
        string? contentType = null;
        if (TryGetProperty(m, "body", out var body))
        {
            if (body.ValueKind == JsonValueKind.Object)
            {
                content = FirstString(body, "content", "text");
                contentType = FirstString(body, "contentType");
            }
            else if (body.ValueKind == JsonValueKind.String)
            {
                content = body.GetString();
            }
        }
        content ??= FirstString(m, "content", "text", "message", "bodyContent", "messageText");
        contentType ??= FirstString(m, "contentType", "bodyContentType");

        var isHtml = contentType != null
            ? contentType.Equals("html", StringComparison.OrdinalIgnoreCase) || contentType.Contains("html", StringComparison.OrdinalIgnoreCase)
            : HtmlSniffRegex().IsMatch(content ?? "");

        string explicitText, quotedText;
        if (isHtml)
            (explicitText, quotedText) = SplitHtml(content ?? "");
        else
            (explicitText, quotedText) = (NormalizeWhitespace(content ?? ""), "");

        // ── Attachments ──
        var hasCard = false;
        var quotes = new List<string>();
        if (quotedText.Length > 0) quotes.Add(quotedText);
        if (TryGetProperty(m, "attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in attachments.EnumerateArray())
            {
                if (att.ValueKind != JsonValueKind.Object)
                    continue;
                var ct = FirstString(att, "contentType") ?? "";
                if (ct.Contains("card", StringComparison.OrdinalIgnoreCase))
                {
                    hasCard = true;
                }
                else if (ct.Equals("messageReference", StringComparison.OrdinalIgnoreCase))
                {
                    var preview = ReadMessageReferencePreview(att);
                    if (!string.IsNullOrWhiteSpace(preview))
                        quotes.Add(preview);
                }
            }
        }

        return new TeamsInboundMessage
        {
            Id = id,
            ChatId = chatId,
            CreatedAt = created,
            SenderId = senderId,
            SenderName = senderName,
            SenderKind = kind,
            MessageType = messageType,
            ExplicitText = explicitText,
            QuotedText = string.Join("\n", quotes.Distinct()),
            HasCardAttachment = hasCard,
        };
    }

    private static string? ReadMessageReferencePreview(JsonElement att)
    {
        if (!TryGetProperty(att, "content", out var content))
            return null;
        try
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                var raw = content.GetString();
                if (string.IsNullOrWhiteSpace(raw)) return null;
                using var doc = JsonDocument.Parse(raw);
                return doc.RootElement.ValueKind == JsonValueKind.Object ? FirstString(doc.RootElement, "messagePreview", "preview") : null;
            }
            if (content.ValueKind == JsonValueKind.Object)
                return FirstString(content, "messagePreview", "preview");
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>Splits Teams HTML into (typed text, quoted text). Quotes are &lt;blockquote&gt; elements.</summary>
    public static (string Explicit, string Quoted) SplitHtml(string html)
    {
        if (string.IsNullOrEmpty(html))
            return ("", "");

        var quoted = new List<string>();
        var rest = BlockquoteRegex().Replace(html, m =>
        {
            var q = HtmlToText(m.Groups[1].Value);
            if (q.Length > 0) quoted.Add(q);
            return "\n";
        });

        return (HtmlToText(rest), string.Join("\n", quoted));
    }

    /// <summary>Converts Teams message HTML to plain text (paragraphs/breaks → newlines, mentions → @Name, entities decoded).</summary>
    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return "";

        var s = html;
        s = ScriptStyleRegex().Replace(s, "");
        s = AttachmentRegex().Replace(s, "");
        s = MentionRegex().Replace(s, m => "@" + m.Groups[1].Value);
        s = EmojiRegex().Replace(s, m => m.Groups[1].Value);
        s = BreakRegex().Replace(s, "\n");
        s = BlockEndRegex().Replace(s, "\n");
        s = TagRegex().Replace(s, "");
        s = WebUtility.HtmlDecode(s);
        return NormalizeWhitespace(s);
    }

    /// <summary>NBSP → space, collapse runs of spaces per line, trim lines, drop blank-line runs.</summary>
    public static string NormalizeWhitespace(string s)
    {
        s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00A0', ' ').Replace('\u200B', ' ');
        var lines = s.Split('\n').Select(l => SpacesRegex().Replace(l, " ").Trim());
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                blank++;
                continue;
            }
            if (sb.Length > 0)
                sb.Append(blank > 0 ? "\n\n" : "\n");
            sb.Append(line);
            blank = 0;
        }
        return sb.ToString();
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
            return epoch > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch);
        return null;
    }

    private static bool Has(JsonElement e, string name) => TryGetProperty(e, name, out var v) && v.ValueKind != JsonValueKind.Null;

    private static bool IsNonNullObject(JsonElement e, string name) =>
        TryGetProperty(e, name, out var v) && v.ValueKind == JsonValueKind.Object;

    /// <summary>Case-insensitive property lookup (flows sometimes change casing).</summary>
    private static bool TryGetProperty(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        if (e.ValueKind != JsonValueKind.Object)
            return false;
        if (e.TryGetProperty(name, out value))
            return true;
        foreach (var p in e.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    private static string? FirstString(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(e, name, out var v))
                continue;
            var s = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(s))
                return s.Trim();
        }
        return null;
    }

    [GeneratedRegex(@"<blockquote\b[^>]*>(.*?)</blockquote>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<attachment\b[^>]*>.*?</attachment\s*>|<attachment\b[^>]*/>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AttachmentRegex();

    [GeneratedRegex(@"<at\b[^>]*>(.*?)</at\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"<emoji\b[^>]*\balt=""([^""]*)""[^>]*>(?:\s*</emoji\s*>)?", RegexOptions.IgnoreCase)]
    private static partial Regex EmojiRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@"</(p|div|li|tr|h[1-6]|pre|ul|ol|table)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEndRegex();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex SpacesRegex();

    [GeneratedRegex(@"<(p|div|br|at|span|blockquote|attachment|emoji|b|i|strong|em)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlSniffRegex();
}
