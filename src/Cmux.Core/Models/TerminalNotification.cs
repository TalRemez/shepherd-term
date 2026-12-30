namespace Cmux.Core.Models;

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
    /// Explicit answers (<c>--options "a,b,c"</c>): each Teams button types its label, then Enter.
    /// Null = default key buttons (unless <see cref="Menu"/> is set).
    /// </summary>
    public IReadOnlyList<string>? Options { get; init; }

    /// <summary>
    /// Numbered menu (<c>--menu "a,b,c"</c>): buttons "1) a", "2) b", … press the digit key only
    /// (agent permission menus select on the digit). Takes precedence over <see cref="Options"/>.
    /// </summary>
    public IReadOnlyList<string>? Menu { get; init; }

    /// <summary>
    /// <c>cmux ask</c>: forward to Teams as an answerable question even when two-way replies are
    /// off for ordinary notifications.
    /// </summary>
    public bool Ask { get; init; }
}

public record AppNotification
{
    public required string WorkspaceName { get; init; }
    public required string SurfaceName { get; init; }
    public required TerminalNotification Notification { get; init; }
}
