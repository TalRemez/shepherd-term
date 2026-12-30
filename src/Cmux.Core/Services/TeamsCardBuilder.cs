using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>
/// Builds the Teams webhook payload. One payload works with both flows: the "Send webhook alerts to
/// a chat" template reads <c>attachments</c> (and ignores the rest); the cmux ask &amp; answer flow
/// reads <c>kind</c>, <c>questionId</c> and <c>card</c> (the Adaptive Card as a JSON string, which
/// is what "Post adaptive card and wait for a response" takes as its Message).
/// </summary>
public static partial class TeamsCardBuilder
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 2000;
    public const int MaxFieldLength = 300;
    public const int MaxOptions = 9;
    public const int MaxOptionLabelLength = 40;
    public const string Ellipsis = "…";

    public const string KindNotify = "notify";
    public const string KindQuestion = "question";
    /// <summary>Id of the card's text input; the flow merges it into the submitted data.</summary>
    public const string AnswerInputId = "answer";

    /// <summary>
    /// Title of the card's only button: types the text input, then Enter (empty = Enter alone).
    /// Question cards have no other buttons: on a phone, key buttons that press one key without
    /// Enter (or type without Enter) left agents waiting, and the flow accepts a single response.
    /// </summary>
    public const string SendTitle = "Send";

    /// <summary>Placeholder of the card's text input.</summary>
    public const string AnswerPlaceholder = "Type your answer…";

    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    /// <summary>
    /// Builds the full webhook payload for a notification (<c>kind = notify</c>).
    /// </summary>
    public static JsonObject Build(
        TerminalNotification notification,
        TeamsNotificationContext context,
        bool includeWorkingDirectory,
        int suppressedCount,
        string? recipient = null)
    {
        var body = new JsonArray();

        var title = CardTitle(notification);
        body.Add(TextBlock(title, weight: "Bolder", size: "Medium"));

        var subtitle = Clean(notification.Subtitle, MaxFieldLength);
        if (!string.IsNullOrWhiteSpace(subtitle))
            body.Add(TextBlock(subtitle, isSubtle: true));

        var text = Clean(notification.Body, MaxBodyLength);
        if (!string.IsNullOrWhiteSpace(text))
            body.Add(TextBlock(ToMarkdownParagraphs(text)));

        if (suppressedCount > 0)
        {
            var noun = suppressedCount == 1 ? "notification" : "notifications";
            body.Add(TextBlock(
                $"+{suppressedCount} more {noun} from this pane collapsed since the last message",
                isSubtle: true, size: "Small"));
        }

        body.Add(TextBlock(BuildSourceLine(context), isSubtle: true, size: "Small", spacing: "Medium"));

        if (includeWorkingDirectory)
        {
            var cwd = Clean(context.WorkingDirectory, MaxFieldLength);
            if (!string.IsNullOrWhiteSpace(cwd))
                body.Add(TextBlock(cwd, isSubtle: true, size: "Small", monospace: true));
        }

        body.Add(TextBlock(FormatTimestamp(notification.Timestamp), isSubtle: true, size: "Small"));

        return Envelope(CreateCard(body, title), KindNotify, null, title, PlainText(notification.Body), recipient);
    }

    /// <summary>
    /// Builds the payload for a question card (<c>kind = question</c>): the question, the choices
    /// as a hint (<c>--options</c> / <c>--menu</c>), a text input and one Send button submitting
    /// <c>{questionId, action = "text"}</c> (the flow merges the input in as <c>answer</c>).
    /// </summary>
    public static JsonObject BuildQuestion(
        TerminalNotification notification,
        TeamsNotificationContext context,
        string questionId,
        bool includeWorkingDirectory,
        string? recipient = null)
    {
        var body = new JsonArray();
        var title = CardTitle(notification);
        body.Add(TextBlock(title, weight: "Bolder", size: "Medium"));

        var subtitle = Clean(notification.Subtitle, MaxFieldLength);
        if (!string.IsNullOrWhiteSpace(subtitle))
            body.Add(TextBlock(subtitle, isSubtle: true));

        var text = Clean(notification.Body, MaxBodyLength);
        if (!string.IsNullOrWhiteSpace(text))
            body.Add(TextBlock(ToMarkdownParagraphs(text)));

        var hint = ChoicesHint(notification);
        if (hint != null)
            body.Add(TextBlock(hint, isSubtle: true));

        body.Add(TextBlock(BuildSourceLine(context, notification.Timestamp), isSubtle: true, size: "Small", spacing: "Medium"));
        if (includeWorkingDirectory)
        {
            var cwd = Clean(context.WorkingDirectory, MaxFieldLength);
            if (!string.IsNullOrWhiteSpace(cwd))
                body.Add(TextBlock(cwd, isSubtle: true, size: "Small", monospace: true));
        }

        AddAnswerControls(body, questionId);
        return Envelope(CreateCard(body, title), KindQuestion, questionId, title, PlainText(notification.Body), recipient);
    }

    /// <summary>Settings → "Test round trip": a question card whose Send completes the test.</summary>
    public static JsonObject BuildTestQuestion(string questionId, DateTime timestamp, string? recipient = null)
    {
        const string title = "cmux test: tap Send";
        var body = new JsonArray
        {
            TextBlock(title, weight: "Bolder", size: "Medium"),
            TextBlock("Tap Send (the text box can stay empty). When cmux shows \"Round trip works\", answers from Teams reach your panes."),
            TextBlock(BuildSourceLine(new TeamsNotificationContext { WorkspaceName = "Settings", PaneTitle = "Test round trip" }, timestamp),
                isSubtle: true, size: "Small", spacing: "Medium"),
        };
        AddAnswerControls(body, questionId);
        return Envelope(CreateCard(body, title), KindQuestion, questionId, "cmux test", title, recipient);
    }

    public static string BuildTestQuestionJson(string questionId, DateTime timestamp, string? recipient = null) =>
        BuildTestQuestion(questionId, timestamp, recipient).ToJsonString(CompactJson);

    /// <summary>Number of <c>--menu</c> items shown on the card (0 when it isn't a menu question).</summary>
    public static int MenuCount(TerminalNotification notification) => CleanLabels(notification.Menu).Count;

    /// <summary>
    /// The choices as a line of text (no buttons): <c>--menu</c> → "Reply with the number: 1) a  2) b"
    /// (a single digit answer is typed without Enter, see <see cref="TeamsQuestion.MenuCount"/>);
    /// <c>--options</c> → "Reply with one of: a · b"; neither → null. Menu wins over options.
    /// </summary>
    public static string? ChoicesHint(TerminalNotification notification)
    {
        var menu = CleanLabels(notification.Menu);
        if (menu.Count > 0)
            return "Reply with the number: " + string.Join("  ", menu.Select((label, i) => $"{i + 1}) {EscapeMarkdown(label)}"));
        var options = CleanLabels(notification.Options);
        if (options.Count > 0)
            return "Reply with one of: " + string.Join(" · ", options.Select(EscapeMarkdown));
        return null;
    }

    private static List<string> CleanLabels(IReadOnlyList<string>? labels) =>
        (labels ?? [])
            .Select(o => Truncate(Sanitize(o).Replace('\n', ' '), MaxOptionLabelLength))
            .Where(o => o.Length > 0)
            .Take(MaxOptions)
            .ToList();

    /// <summary>Splits <c>"Yes,Yes don't ask again,No"</c> into options (empty parts dropped).</summary>
    public static IReadOnlyList<string> ParseOptions(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',').Select(o => o.Trim()).Where(o => o.Length > 0).Take(MaxOptions).ToList();

    /// <summary>The text input and the single Send button (types the text + Enter; empty = Enter alone).</summary>
    private static void AddAnswerControls(JsonArray body, string questionId)
    {
        body.Add(new JsonObject
        {
            ["type"] = "Input.Text",
            ["id"] = AnswerInputId,
            ["placeholder"] = AnswerPlaceholder,
            ["isMultiline"] = false,
            ["maxLength"] = MaxBodyLength,
            ["spacing"] = "Medium",
        });
        body.Add(new JsonObject
        {
            ["type"] = "ActionSet",
            ["actions"] = new JsonArray { SubmitAction(SendTitle, questionId, TeamsAnswerKeys.TextAction) },
        });
    }

    private static JsonObject SubmitAction(string title, string questionId, string action) => new()
    {
        ["type"] = "Action.Submit",
        ["title"] = title,
        ["data"] = new JsonObject
        {
            ["questionId"] = questionId,
            ["action"] = action,
        },
    };

    private static string CardTitle(TerminalNotification notification)
    {
        var title = Clean(notification.Title, MaxTitleLength);
        return string.IsNullOrWhiteSpace(title) ? "cmux notification" : title;
    }

    private static string PlainText(string? value) => Truncate(Sanitize(value), MaxBodyLength);

    /// <summary>An Adaptive Card 1.4 with the given body.</summary>
    public static JsonObject CreateCard(JsonArray body, string? fallbackText = null)
    {
        var card = new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = body,
        };
        if (!string.IsNullOrEmpty(fallbackText))
            card["fallbackText"] = fallbackText;
        return card;
    }

    /// <summary>
    /// The webhook payload: the Workflows message envelope (<c>type</c>, <c>attachments</c>) plus the
    /// fields the ask &amp; answer flow reads (<c>kind</c>, <c>questionId</c>, <c>card</c> as a string,
    /// <c>title</c>, <c>text</c>, <c>recipient</c>: the user's UPN, so the flow needs no hardcoded address).
    /// </summary>
    public static JsonObject Envelope(JsonObject card, string kind, string? questionId, string? title, string? text, string? recipient = null)
    {
        var cardJson = card.ToJsonString(CompactJson);
        var payload = new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray
            {
                new JsonObject
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["contentUrl"] = null,
                    ["content"] = card,
                },
            },
            ["kind"] = kind,
        };
        if (questionId != null)
            payload["questionId"] = questionId;
        payload["card"] = cardJson;
        payload["title"] = title ?? "";
        payload["text"] = text ?? "";
        payload["recipient"] = recipient ?? "";
        return payload;
    }

    public static string BuildJson(
        TerminalNotification notification,
        TeamsNotificationContext context,
        bool includeWorkingDirectory,
        int suppressedCount,
        string? recipient = null) =>
        Build(notification, context, includeWorkingDirectory, suppressedCount, recipient).ToJsonString(CompactJson);

    public static string BuildQuestionJson(
        TerminalNotification notification,
        TeamsNotificationContext context,
        string questionId,
        bool includeWorkingDirectory,
        string? recipient = null) =>
        BuildQuestion(notification, context, questionId, includeWorkingDirectory, recipient).ToJsonString(CompactJson);

    /// <summary>"cmux • workspace • pane • 14:02" (empty parts are skipped).</summary>
    public static string BuildSourceLine(TeamsNotificationContext context, DateTime timestamp)
    {
        var local = timestamp.Kind == DateTimeKind.Local ? timestamp : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc).ToLocalTime();
        return BuildSourceLine(context) + " • " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>"cmux • workspace • pane" (empty parts are skipped).</summary>
    public static string BuildSourceLine(TeamsNotificationContext context)
    {
        var parts = new List<string> { "cmux" };
        var ws = Clean(context.WorkspaceName, MaxFieldLength);
        if (!string.IsNullOrWhiteSpace(ws)) parts.Add(ws);
        var pane = Clean(context.PaneTitle, MaxFieldLength);
        if (!string.IsNullOrWhiteSpace(pane)) parts.Add(pane);
        return string.Join(" • ", parts);
    }

    /// <summary>Local time, e.g. "2026-12-29 14:02:11".</summary>
    public static string FormatTimestamp(DateTime timestamp)
    {
        var local = timestamp.Kind == DateTimeKind.Local ? timestamp : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc).ToLocalTime();
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>Sanitize → truncate → markdown-escape.</summary>
    public static string Clean(string? value, int maxLength) =>
        EscapeMarkdown(Truncate(Sanitize(value), maxLength));

    /// <summary>
    /// Removes ANSI/VT escape sequences and control characters (keeps \n and \t→space),
    /// normalizes line endings and trims.
    /// </summary>
    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var s = AnsiRegex().Replace(value, string.Empty);
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');

        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '\n') sb.Append(c);
            else if (c == '\t') sb.Append(' ');
            else if (char.IsControl(c)) continue;
            else sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Truncates to at most <paramref name="maxLength"/> characters (including the ellipsis),
    /// never splitting a surrogate pair.
    /// </summary>
    public static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value ?? string.Empty;
        if (maxLength <= Ellipsis.Length)
            return Ellipsis[..maxLength];

        var cut = maxLength - Ellipsis.Length;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return value[..cut].TrimEnd() + Ellipsis;
    }

    /// <summary>
    /// Neutralizes the markdown subset Teams renders in Adaptive Card TextBlocks
    /// (emphasis, code, links, strikethrough) so notification text is shown verbatim.
    /// JSON escaping is handled by the serializer.
    /// </summary>
    public static string EscapeMarkdown(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '*' or '_' or '`' or '[' or ']' or '~' or '<' or '>')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Teams collapses single newlines; use blank lines as paragraph breaks.</summary>
    private static string ToMarkdownParagraphs(string value) =>
        string.Join("\n\n", value.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0));

    public static JsonObject TextBlock(
        string text,
        string? weight = null,
        string? size = null,
        bool isSubtle = false,
        bool monospace = false,
        string? spacing = null,
        string? color = null)
    {
        var block = new JsonObject
        {
            ["type"] = "TextBlock",
            ["text"] = text,
            ["wrap"] = true,
        };
        if (weight != null) block["weight"] = weight;
        if (size != null) block["size"] = size;
        if (isSubtle) block["isSubtle"] = true;
        if (monospace) block["fontType"] = "Monospace";
        if (spacing != null) block["spacing"] = spacing;
        if (color != null) block["color"] = color;
        return block;
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)?|\x1B[PX^_][^\x1B]*(?:\x1B\\)?|\x1B[@-Z\\-_]|\x9B[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiRegex();
}
