namespace Cmux.Core.Models;

/// <summary>
/// Which agent session runs in a pane, as reported by its hooks (<c>cmux hook</c>). Kept so agents
/// can be resumed after a reboot or daemon restart. Ids, cwd and agent name only: never prompts,
/// messages or transcript content.
/// </summary>
public sealed record AgentSessionInfo
{
    /// <summary>"claude", "codex", …</summary>
    public string Agent { get; init; } = "";
    public string? SessionId { get; init; }
    public string? Cwd { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    /// <summary>The agent's command line arguments (filled by the resume feature; null here).</summary>
    public string[]? LaunchArgs { get; init; }
    /// <summary>Last hook event name ("Stop", "SessionEnd", …).</summary>
    public string? LastEvent { get; init; }
}
