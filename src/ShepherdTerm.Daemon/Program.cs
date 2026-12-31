using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Daemon;

// Arguments: [--instance <name>] [--home <dir>] [--pipe <name>] [--idle-minutes <n>]
// --instance / STERM_INSTANCE picks the pipe "sterm-daemon-<name>" (and its mutex), --home /
// STERM_HOME the folder of daemon-debug.log (both read by ShepherdInstance.Current). An explicit
// --pipe still wins (tests).
// macOS/Linux: leave the app's session/process group so the daemon (and its shells) survive the
// terminal or session the app was started from, like the detached daemon on Windows.
ShepherdTerm.Core.Platform.UnixProcess.DetachFromTerminal();
// The first run after the rename copies the cmux-era data folder before anything is logged there.
ShepherdPaths.EnsureMigrated();
var pipeName = ShepherdInstance.Current.DaemonPipeName;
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
var mutexName = ShepherdInstance.DaemonMutexNameFor(pipeName);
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
    Log("sterm-daemon is already running (mutex held). Exiting.");
    return 1;
}

Log($"[sterm-daemon] Starting (PID {Environment.ProcessId}, pipe {pipeName}, idle timeout {idleTimeout.TotalMinutes} min)...");

using var sessionManager = new DaemonSessionManager();
using var pipeServer = new DaemonPipeServer(sessionManager, pipeName);
using var cts = new CancellationTokenSource();

Log($"[sterm-daemon] Version {pipeServer.Version}, build {pipeServer.BuildId ?? "?"}, protocol {pipeServer.ProtocolVersion}");

pipeServer.ClientConnected += () => Log($"[sterm-daemon] Client connected (total: {pipeServer.ConnectedClients})");
pipeServer.ClientDisconnected += () =>
    Log($"[sterm-daemon] Client disconnected (total: {pipeServer.ConnectedClients}, sessions: {sessionManager.ActiveSessionCount})");
pipeServer.ShutdownRequested += () =>
{
    Log("[sterm-daemon] Shutdown requested by client.");
    try { cts.Cancel(); } catch (ObjectDisposedException) { }
};
sessionManager.SessionCreated += paneId =>
    Log($"[sterm-daemon] Session created: {paneId} (total: {sessionManager.ActiveSessionCount})");
sessionManager.SessionExited += (paneId, exitCode) =>
    Log($"[sterm-daemon] Session exited: {paneId} code={exitCode} (total: {sessionManager.ActiveSessionCount})");

pipeServer.Start();
Log("[sterm-daemon] Pipe server started, waiting for connections...");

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
        Log("[sterm-daemon] Idle timeout reached. Shutting down.");
        break;
    }
}

Log($"[sterm-daemon] Shutting down (sessions: {sessionManager.ActiveSessionCount})...");
pipeServer.Stop();
sessionManager.Dispose();
try { mutex.ReleaseMutex(); } catch { }
Log("[sterm-daemon] Stopped.");
return 0;

// Log to the same daemon-debug.log used by the WPF client
static void Log(string message) => DaemonClient.LogDaemon(message);
