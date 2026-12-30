namespace Cmux.Core.Models;

/// <summary>
/// The coding agent a pane was last known to run: which agent, its conversation/session id (when
/// known, e.g. from a Claude Code hook), its working directory and the permission flags it was
/// launched with. Persisted per pane (<see cref="PaneStateSnapshot.AgentSession"/>) so cmux can
/// offer to resume it after the pane's shell is gone (reboot, killed daemon).
/// Never holds prompt text: <see cref="LaunchArgs"/> contains whitelisted flags only.
/// </summary>
public sealed class AgentSessionInfo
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

    public AgentSessionInfo Clone() => new()
    {
        Agent = Agent,
        SessionId = SessionId,
        Cwd = Cwd,
        UpdatedAt = UpdatedAt,
        LaunchArgs = LaunchArgs?.ToArray(),
    };
}
