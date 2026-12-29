using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>
/// Builds the Teams Workflows ("Post to a channel when a webhook request is received")
/// message payload: a single Adaptive Card attachment.
/// </summary>
public static partial class TeamsCardBuilder
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 2000;
    public const int MaxFieldLength = 300;
    public const string Ellipsis = "…";

    /// <summary>
    /// Builds the full webhook payload for a notification.
    /// </summary>
    public static JsonObject Build(
        TerminalNotification notification,
        TeamsNotificationContext context,
        bool includeWorkingDirectory,
        int suppressedCount,
        string? replyCode = null)
    {
        var body = new JsonArray();

        var title = Clean(notification.Title, MaxTitleLength);
        if (string.IsNullOrWhiteSpace(title))
            title = "cmux notification";

        body.Add(TextBlock(title, weight: "Bolder", size: "Medium"));

        // Several agents share one chat: the code is how a reply finds its way back to this pane.
        if (!string.IsNullOrEmpty(replyCode))
            body.Add(TextBlock(ReplyHint(replyCode), size: "Medium", color: "Accent"));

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

        var fallback = string.IsNullOrEmpty(replyCode) ? title : $"#{replyCode} {title}";
        return WrapCard(body, fallback);
    }

    /// <summary>"Reply with **#K7Q** …" line shown on cards that accept replies.</summary>
    public static string ReplyHint(string replyCode) =>
        $"Reply with **#{replyCode}** followed by your answer (or #{replyCode} !enter, !esc, !1…!9)";

    /// <summary>Wraps card body elements into the Workflows webhook message payload.</summary>
    public static JsonObject WrapCard(JsonArray body, string? fallbackText = null)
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

        return new JsonObject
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
        };
    }

    public static string BuildJson(
        TerminalNotification notification,
        TeamsNotificationContext context,
        bool includeWorkingDirectory,
        int suppressedCount,
        string? replyCode = null) =>
        Build(notification, context, includeWorkingDirectory, suppressedCount, replyCode)
            .ToJsonString(new JsonSerializerOptions { WriteIndented = false });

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
