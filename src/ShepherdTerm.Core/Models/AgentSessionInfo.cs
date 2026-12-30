namespace ShepherdTerm.Core.Models;

/// <summary>
/// The coding agent a pane was last known to run: which agent, its conversation/session id (from a
/// Claude Code hook via <c>sterm hook</c>, or detected), its working directory and the permission flags
/// it was launched with. Persisted per pane (<see cref="PaneStateSnapshot.AgentSession"/>) so Shepherd Term can
/// offer to resume it after the pane's shell is gone (reboot, killed daemon).
/// Never holds prompt text: <see cref="LaunchArgs"/> contains whitelisted flags only.
/// </summary>
public sealed record AgentSessionInfo
{
    public const string Claude = "claude";
    public const string Codex = "codex";

    /// <summary>"claude" or "codex".</summary>
    public string Agent { get; set; } = "";

    /// <summary>The agent's session id, or null when unknown (resume falls back to "continue last").</summary>
    public string? SessionId { get; set; }

    /// <summary>The agent's working directory (where its sessions are stored), when known.</summary>
    public string? Cwd { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whitelisted launch flags, e.g. <c>--dangerously-skip-permissions</c>. Never prompt text.</summary>
    public string[]? LaunchArgs { get; set; }

    /// <summary>Last hook event name ("Stop", "SessionEnd", …), when reported by <c>sterm hook</c>.</summary>
    public string? LastEvent { get; set; }

    public AgentSessionInfo Copy() => this with { LaunchArgs = LaunchArgs?.ToArray() };
}
