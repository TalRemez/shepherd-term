namespace ShepherdTerm.Avalonia.ViewModels;

// Agent chat: the runtime's sterm_* tools run the same pipe commands as `sterm …`.
public partial class MainViewModel
{
    /// <summary>The CLI pipe handler, for <see cref="AppServices.AgentPipeHandler"/> (works without the pipe server running).</summary>
    internal Task<string> HandleAgentPipeCommand(string command, Dictionary<string, string> args) =>
        HandlePipeCommand(command, args);
}
