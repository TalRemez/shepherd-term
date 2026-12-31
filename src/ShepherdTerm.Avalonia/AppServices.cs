using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;

namespace ShepherdTerm.Avalonia;

/// <summary>
/// App-wide services (the Avalonia counterpart of the WPF App's statics). Created once at startup;
/// every data path comes from <see cref="ShepherdInstance.Current"/> (separate instances work).
/// </summary>
public static class AppServices
{
    public static ShepherdInstance Instance { get; } = ShepherdInstance.Current;
    public static NotificationService Notifications { get; } = new();
    public static CommandLogService CommandLog { get; } = new();
    public static DaemonClient Daemon { get; } = new(Instance.DaemonPipeName);
    /// <summary>Agent chat threads (<c>&lt;home&gt;/agent</c>) and the runtime; its sterm_* tools use <see cref="AgentPipeHandler"/>.</summary>
    public static AgentConversationStoreService AgentConversations { get; } = new();
    /// <summary>The app's pipe command handler for the agent's sterm_* tools (set by the main view model).</summary>
    public static AgentPipeCommandHandler? AgentPipeHandler { get; set; }
    public static AgentRuntimeService AgentRuntime { get; } = new(AgentConversations, () => AgentPipeHandler);
    /// <summary>Connects to the instance's daemon (starting it if needed); panes wait for it before choosing daemon vs local.</summary>
    public static Task<bool> DaemonConnectTask { get; private set; } = Task.FromResult(false);
    /// <summary>Set at the start of shutdown, before the daemon client is torn down.</summary>
    public static bool IsShuttingDown { get; set; }

    public static void StartDaemonConnect(bool enabled = true)
    {
        if (!enabled)
            return;
        DaemonConnectTask = Task.Run(() =>
        {
            Log("[App] Connecting to daemon...");
            var connected = Daemon.ConnectOrStartDaemon(300);
            Services.StartupLog.Mark($"daemon connect done (connected={connected})");
            Log(connected
                ? $"[App] Daemon connected (outdated={Daemon.IsDaemonOutdated}, legacy={Daemon.IsLegacyDaemon})"
                : "[App] Daemon unavailable: local sessions");
            if (connected) Daemon.RaiseConnected();
            return connected;
        });
    }

    public static void Log(string message) => DaemonClient.LogDaemon(message);
}
