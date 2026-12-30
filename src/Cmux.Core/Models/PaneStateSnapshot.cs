using Cmux.Core.Terminal;

namespace Cmux.Core.Models;

public class PaneStateSnapshot
{
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
    public string? WorkingDirectory { get; set; }
    public string? Shell { get; set; }
    public List<string> CommandHistory { get; set; } = [];
    public TerminalBufferSnapshot? BufferSnapshot { get; set; }

    /// <summary>The agent this pane was running when the snapshot was taken (null = none known).</summary>
    public AgentSessionInfo? AgentSession { get; set; }
}
