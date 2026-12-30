namespace ShepherdTerm.Core.Models;

public enum NotificationSource
{
    Osc9,
    Osc99,
    Osc777,
    Cli,
}

public record TerminalNotification
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public required string WorkspaceId { get; init; }
    public required string SurfaceId { get; init; }
    public string? PaneId { get; init; }
    public bool IsRead { get; set; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public required string Body { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public NotificationSource Source { get; init; }

    /// <summary>
    /// Expected answers (<c>--options "a,b,c"</c>): listed on the Teams card as a hint ("Reply with
    /// one of: a · b · c"). Cards have no answer buttons; the user types into the text box.
    /// </summary>
    public IReadOnlyList<string>? Options { get; init; }

    /// <summary>
    /// Numbered menu (<c>--menu "a,b,c"</c>): listed on the Teams card as "Reply with the number:
    /// 1) a  2) b …". A single-digit answer (1..n) is typed without Enter: single-key menus
    /// (<c>[Console]::ReadKey</c>, Claude Code / Codex) select on the digit, and an extra Enter would
    /// answer the next prompt. Any other answer is typed with Enter.
    /// Takes precedence over <see cref="Options"/>.
    /// </summary>
    public IReadOnlyList<string>? Menu { get; init; }

    /// <summary>
    /// <c>sterm ask</c>: forward to Teams as an answerable question even when two-way replies are
    /// off for ordinary notifications.
    /// </summary>
    public bool Ask { get; init; }

    /// <summary>
    /// An update that doesn't wait for a reply (<c>sterm notify --update</c>, or an OSC notification
    /// starting with <c>[update]</c>). Sent to Teams as an answerable card with an optional reply
    /// box, never deferred, rate limited like plain notifications, no "still waiting" follow-ups.
    /// The agent is not waiting: pane status trackers must not treat it as needing input.
    /// </summary>
    public bool IsUpdate { get; init; }
}

public record AppNotification
{
    public required string WorkspaceName { get; init; }
    public required string SurfaceName { get; init; }
    public required TerminalNotification Notification { get; init; }
}
