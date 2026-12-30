using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>Looks up the agent session last reported in a pane.</summary>
public interface IPaneAgentSessionSource
{
    AgentSessionInfo? Get(string paneId);
}
