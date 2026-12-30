using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>Looks up the agent session last reported in a pane.</summary>
public interface IPaneAgentSessionSource
{
    AgentSessionInfo? Get(string paneId);
}
