using Cmux.Core.Config;
using Cmux.Core.IPC;
using Cmux.Daemon;

// Arguments: [--instance <name>] [--home <dir>] [--pipe <name>] [--idle-minutes <n>]
// --instance / CMUX_INSTANCE picks the pipe "cmux-daemon-<name>" (and its mutex), --home /
// CMUX_HOME the folder of daemon-debug.log (both read by CmuxInstance.Current). An explicit
// --pipe still wins (tests).
var pipeName = CmuxInstance.Current.DaemonPipeName;
var idleTimeout = DaemonIdlePolicy.DefaultIdleTimeout;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--pipe") pipeName = args[++i];
    else if (args[i] == "--idle-minutes" && double.TryParse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture, out var mins))
    {
        idleTimeout = TimeSpan.FromMinutes(mins);
        i++;
    }
}

// Single-instance check via named mutex (one daemon per pipe name).
var mutexName = CmuxInstance.DaemonMutexNameFor(pipeName);
using var mutex = new Mutex(false, mutexName);
bool acquired;
try
{
    // Wait briefly: during an update the previous daemon may still be shutting down.
    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
}
catch (AbandonedMutexException)
{
    acquired = true; // previous daemon died without releasing; we own it now
}
if (!acquired)
{
    Log("cmux-daemon is already running (mutex held). Exiting.");
    return 1;
}

Log($"[cmux-daemon] Starting (PID {Environment.ProcessId}, pipe {pipeName}, idle timeout {idleTimeout.TotalMinutes} min)...");

using var sessionManager = new DaemonSessionManager();
using var pipeServer = new DaemonPipeServer(sessionManager, pipeName);
using var cts = new CancellationTokenSource();

Log($"[cmux-daemon] Version {pipeServer.Version}, build {pipeServer.BuildId ?? "?"}, protocol {pipeServer.ProtocolVersion}");

pipeServer.ClientConnected += () => Log($"[cmux-daemon] Client connected (total: {pipeServer.ConnectedClients})");
pipeServer.ClientDisconnected += () =>
    Log($"[cmux-daemon] Client disconnected (total: {pipeServer.ConnectedClients}, sessions: {sessionManager.ActiveSessionCount})");
pipeServer.ShutdownRequested += () =>
{
    Log("[cmux-daemon] Shutdown requested by client.");
    try { cts.Cancel(); } catch (ObjectDisposedException) { }
};
sessionManager.SessionCreated += paneId =>
    Log($"[cmux-daemon] Session created: {paneId} (total: {sessionManager.ActiveSessionCount})");
sessionManager.SessionExited += (paneId, exitCode) =>
    Log($"[cmux-daemon] Session exited: {paneId} code={exitCode} (total: {sessionManager.ActiveSessionCount})");

pipeServer.Start();
Log("[cmux-daemon] Pipe server started, waiting for connections...");

// Idle monitoring: exit when nobody is connected and no shell is running for idleTimeout.
var checkInterval = TimeSpan.FromSeconds(Math.Clamp(idleTimeout.TotalSeconds / 4, 1, 30));
var lastBusyUtc = DateTime.UtcNow;
while (!cts.Token.WaitHandle.WaitOne(checkInterval))
{
    var clients = pipeServer.ConnectedClients;
    var live = sessionManager.LiveSessionCount;
    var now = DateTime.UtcNow;
    if (clients > 0 || live > 0)
        lastBusyUtc = now; // idle time counts from when the last shell exited / client left

    var lastActivity = pipeServer.LastActivityUtc > lastBusyUtc ? pipeServer.LastActivityUtc : lastBusyUtc;
    if (DaemonIdlePolicy.ShouldExit(clients, live, lastActivity, now, idleTimeout))
    {
        Log("[cmux-daemon] Idle timeout reached. Shutting down.");
        break;
    }
}

Log($"[cmux-daemon] Shutting down (sessions: {sessionManager.ActiveSessionCount})...");
pipeServer.Stop();
sessionManager.Dispose();
try { mutex.ReleaseMutex(); } catch { }
Log("[cmux-daemon] Stopped.");
return 0;

// Log to the same daemon-debug.log used by the WPF client
static void Log(string message) => DaemonClient.LogDaemon(message);
