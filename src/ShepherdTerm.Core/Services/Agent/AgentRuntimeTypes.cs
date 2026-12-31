namespace ShepherdTerm.Core.Services.Agent;

/// <summary>The pane a prompt belongs to; <see cref="WriteToPane"/> types agent replies into it as shell comments.</summary>
public sealed class AgentPaneContext
{
    public required string WorkspaceId { get; init; }
    public required string SurfaceId { get; init; }
    public required string PaneId { get; init; }
    public string? WorkingDirectory { get; init; }
    public required Action<string> WriteToPane { get; init; }
}

public enum AgentRuntimeUpdateType
{
    ThreadChanged,
    UserMessage,
    AssistantDelta,
    AssistantCompleted,
    Status,
    Error,
    ContextMetrics,
}

/// <summary>One event of a run (raised on a worker thread: UIs marshal it to their dispatcher).</summary>
public sealed class AgentRuntimeUpdate
{
    public AgentRuntimeUpdateType Type { get; set; }
    public string WorkspaceId { get; set; } = "";
    public string SurfaceId { get; set; } = "";
    public string PaneId { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string Message { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int TotalTokens { get; set; }
    public int EstimatedContextTokens { get; set; }
    public int ContextBudgetTokens { get; set; }
    public bool ContextNeedsCompaction { get; set; }
    public bool CompactionApplied { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>The app's CLI pipe command handler (same signature as <c>NamedPipeServer.OnCommand</c>).</summary>
public delegate Task<string> AgentPipeCommandHandler(string command, Dictionary<string, string> args);
