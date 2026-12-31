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
    /// <c>sterm ask</c>: a question the agent waits on (the timeline records it as a question; without
    /// a pane id it goes to the focused pane).
    /// </summary>
    public bool Ask { get; init; }

    /// <summary>
    /// An update that doesn't wait for a reply (<c>sterm notify --update</c>, or an OSC notification
    /// starting with <c>[update]</c>). The agent is not waiting: pane status trackers must not treat
    /// it as needing input.
    /// </summary>
    public bool IsUpdate { get; init; }
}

public record AppNotification
{
    public required string WorkspaceName { get; init; }
    public required string SurfaceName { get; init; }
    public required TerminalNotification Notification { get; init; }
}
