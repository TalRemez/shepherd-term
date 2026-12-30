using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Models;

public class PaneStateSnapshot
{
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
    public string? WorkingDirectory { get; set; }
    public string? Shell { get; set; }
    public List<string> CommandHistory { get; set; } = [];
    public TerminalBufferSnapshot? BufferSnapshot { get; set; }

    /// <summary>The agent this pane was running (from <c>sterm hook</c> or detection; null = none known). Serialized as <c>agentSession</c>.</summary>
    public AgentSessionInfo? AgentSession { get; set; }
}
