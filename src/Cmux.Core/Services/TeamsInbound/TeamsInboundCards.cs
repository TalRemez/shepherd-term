using System.Text.Json.Nodes;

namespace Cmux.Core.Services;

/// <summary>Cards cmux posts in reply to inbound messages (confirmations, help, status, screen).</summary>
public static class TeamsInboundCards
{
    /// <summary>Source line on every inbound card; also used for loop protection.</summary>
    public const string SourceLine = "cmux • Teams replies";
    public const int MaxEchoLength = 80;

    public static string PaneLabel(string? workspaceName, string? paneTitle)
    {
        var ws = string.IsNullOrWhiteSpace(workspaceName) ? "workspace" : workspaceName.Trim();
        var pane = string.IsNullOrWhiteSpace(paneTitle) ? "pane" : paneTitle.Trim();
        return $"{ws} / {pane}";
    }

    /// <summary>"✅ #K7Q → *workspace / pane*: sent 'yes, option 2'".</summary>
    public static JsonObject Confirmation(string code, string? workspaceName, string? paneTitle, string sentDescription)
    {
        var label = TeamsCardBuilder.Clean(PaneLabel(workspaceName, paneTitle), TeamsCardBuilder.MaxFieldLength);
        var sent = TeamsCardBuilder.Clean(sentDescription, MaxEchoLength);
        var text = $"✅ #{code} → _{label}_: sent ‘{sent}’";
        var body = new JsonArray
        {
            TeamsCardBuilder.TextBlock(text),
            TeamsCardBuilder.TextBlock(SourceLine, isSubtle: true, size: "Small"),
        };
        return TeamsCardBuilder.WrapCard(body, $"✅ #{code} sent");
    }

    /// <summary>Reply wasn't routed: why, the active codes, and the syntax.</summary>
    public static JsonObject Help(string reason, IReadOnlyList<TeamsReplyCodeEntry> activeCodes)
    {
        var body = new JsonArray
        {
            TeamsCardBuilder.TextBlock("⚠️ cmux: reply not delivered", weight: "Bolder"),
            TeamsCardBuilder.TextBlock(TeamsCardBuilder.Clean(reason, TeamsCardBuilder.MaxFieldLength)),
        };
        AddCodeList(body, activeCodes);
        body.Add(TeamsCardBuilder.TextBlock(TeamsCardBuilder.EscapeMarkdown(TeamsInboundCommands.SyntaxHelp), isSubtle: true, size: "Small", spacing: "Medium"));
        body.Add(TeamsCardBuilder.TextBlock(SourceLine, isSubtle: true, size: "Small"));
        return TeamsCardBuilder.WrapCard(body, "cmux: reply not delivered");
    }

    /// <summary>Answer to "status": active codes → pane, and whether each is waiting.</summary>
    public static JsonObject Status(IReadOnlyList<TeamsReplyCodeEntry> activeCodes)
    {
        var body = new JsonArray
        {
            TeamsCardBuilder.TextBlock("cmux status", weight: "Bolder"),
        };
        AddCodeList(body, activeCodes);
        body.Add(TeamsCardBuilder.TextBlock(SourceLine, isSubtle: true, size: "Small", spacing: "Medium"));
        return TeamsCardBuilder.WrapCard(body, "cmux status");
    }

    /// <summary>The pane's last lines, monospace, one TextBlock per line (Teams collapses single newlines).</summary>
    public static JsonObject Screen(string code, string? workspaceName, string? paneTitle, IReadOnlyList<string> lines)
    {
        var label = TeamsCardBuilder.Clean(PaneLabel(workspaceName, paneTitle), TeamsCardBuilder.MaxFieldLength);
        var body = new JsonArray
        {
            TeamsCardBuilder.TextBlock($"#{code} → _{label}_: last {lines.Count} lines", weight: "Bolder"),
        };
        if (lines.Count == 0)
            body.Add(TeamsCardBuilder.TextBlock("(screen is empty)", isSubtle: true));
        foreach (var line in lines)
        {
            // Leading spaces are layout; markdown would trim them, NBSP keeps them.
            var text = TeamsCardBuilder.EscapeMarkdown(TeamsCardBuilder.Truncate(line, 200));
            var indent = text.Length - text.TrimStart(' ').Length;
            text = new string('\u00A0', indent) + text.TrimStart(' ');
            var block = TeamsCardBuilder.TextBlock(text.Length == 0 ? " " : text, size: "Small", monospace: true, spacing: "None");
            block["wrap"] = false;
            body.Add(block);
        }
        body.Add(TeamsCardBuilder.TextBlock(SourceLine, isSubtle: true, size: "Small", spacing: "Medium"));
        return TeamsCardBuilder.WrapCard(body, $"#{code} screen");
    }

    public static JsonObject Paired(string? displayName)
    {
        var who = TeamsCardBuilder.Clean(string.IsNullOrWhiteSpace(displayName) ? "you" : displayName, TeamsCardBuilder.MaxFieldLength);
        var body = new JsonArray
        {
            TeamsCardBuilder.TextBlock($"✅ cmux paired with {who}", weight: "Bolder"),
            TeamsCardBuilder.TextBlock("Replies from you in this chat can now reach panes. Cards that accept replies show a code; answer with that code, e.g. #K7Q yes."),
            TeamsCardBuilder.TextBlock(SourceLine, isSubtle: true, size: "Small"),
        };
        return TeamsCardBuilder.WrapCard(body, "cmux paired");
    }

    private static void AddCodeList(JsonArray body, IReadOnlyList<TeamsReplyCodeEntry> codes)
    {
        if (codes.Count == 0)
        {
            body.Add(TeamsCardBuilder.TextBlock("No active reply codes. A code appears on the next notification from a pane.", isSubtle: true, spacing: "Medium"));
            return;
        }

        body.Add(TeamsCardBuilder.TextBlock("Active codes:", weight: "Bolder", spacing: "Medium"));
        foreach (var c in codes.OrderByDescending(c => c.LastNotifiedAt))
        {
            var label = TeamsCardBuilder.Clean(PaneLabel(c.WorkspaceName, c.PaneTitle), TeamsCardBuilder.MaxFieldLength);
            var state = c.IsWaiting ? "waiting" : "answered";
            var question = TeamsCardBuilder.Clean(c.QuestionSummary, 80);
            var line = $"**#{c.Code}** → {label} ({state})";
            if (question.Length > 0)
                line += $" — {question}";
            body.Add(TeamsCardBuilder.TextBlock(line, spacing: "Small"));
        }
    }
}
