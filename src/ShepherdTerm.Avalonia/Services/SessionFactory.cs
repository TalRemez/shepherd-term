using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// Starts pane sessions: daemon-backed when the instance's sterm-daemon is reachable (started if
/// needed), otherwise a local shell. Mirrors the WPF SurfaceViewModel wiring: the UI-side
/// session only mirrors the daemon's output (it never answers terminal queries, because
/// <c>DaemonWrite</c> is set), and input/resize go through the daemon.
/// </summary>
public sealed class SessionFactory : IDisposable
{
    private readonly Dictionary<string, TerminalSession> _daemonSessions = [];
    private readonly object _lock = new();

    public ShepherdInstance Instance { get; }
    public DaemonClient Daemon { get; }
    public Task<bool> DaemonReady { get; }

    public SessionFactory(ShepherdInstance instance, bool useDaemon = true)
    {
        Instance = instance;
        Daemon = new DaemonClient(instance.DaemonPipeName);
        Daemon.RawOutputReceived += OnDaemonOutput;
        Daemon.SessionExited += (pane, _) => { lock (_lock) _daemonSessions.Remove(pane); };
        DaemonReady = useDaemon
            ? Task.Run(() =>
            {
                var ok = Daemon.ConnectOrStartDaemon(300);
                StartupLog.Mark($"daemon connect done (connected={ok})");
                DaemonClient.LogDaemon($"[Avalonia] Daemon connected={ok}");
                if (ok) Daemon.RaiseConnected();
                return ok;
            })
            : Task.FromResult(false);
    }

    private void OnDaemonOutput(string paneId, byte[] data)
    {
        TerminalSession? session;
        lock (_lock)
            _daemonSessions.TryGetValue(paneId, out session);
        session?.FeedOutput(data);
    }

    /// <summary>Creates a pane session; the shell starts asynchronously (daemon) or right away (local).</summary>
    public TerminalSession Start(string paneId, string workspaceId, string surfaceId, int cols, int rows, string? cwd = null, string? shell = null)
    {
        shell ??= string.IsNullOrWhiteSpace(SettingsService.Current.DefaultShell) ? null : SettingsService.Current.DefaultShell;
        var env = StermPaneEnvironment.For(workspaceId, surfaceId, paneId, Instance.ShellEnvironment());
        bool daemon = false;
        try { daemon = DaemonReady.Wait(5000) && DaemonReady.Result; } catch { }

        var session = new TerminalSession(paneId, cols, rows);
        if (!daemon)
        {
            session.Start(command: shell, workingDirectory: cwd, environment: env);
            return session;
        }

        session.DaemonWrite = data => Daemon.WriteAsync(paneId, data);
        session.DaemonResize = (c, r) => Daemon.ResizeAsync(paneId, c, r);
        lock (_lock)
            _daemonSessions[paneId] = session;

        _ = Task.Run(async () =>
        {
            try
            {
                var info = await Daemon.CreateSessionAsync(paneId, cols, rows, cwd, command: shell, environment: env);
                if (info == null)
                {
                    FallBackToLocal();
                    return;
                }
                session.RemoteProcessId = info.ProcessId;
                if (!string.IsNullOrEmpty(info.WorkingDirectory))
                    session.WorkingDirectory = info.WorkingDirectory;
                if (info.IsExisting && info.IsRunning && await Daemon.GetSnapshotAsync(paneId) is { } json
                    && TerminalBufferSnapshot.FromJson(json) is { } snapshot)
                    session.RestoreBufferSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                DaemonClient.LogDaemon($"[Avalonia] Daemon session {paneId} failed: {ex.Message}");
                FallBackToLocal();
            }
        });
        return session;

        void FallBackToLocal()
        {
            lock (_lock)
                _daemonSessions.Remove(paneId);
            session.DaemonWrite = null;
            session.DaemonResize = null;
            session.Start(command: shell, workingDirectory: cwd, environment: env);
        }
    }

    public void Close(string paneId, TerminalSession session)
    {
        bool daemon;
        lock (_lock)
            daemon = _daemonSessions.Remove(paneId);
        if (daemon)
            _ = Daemon.CloseSessionAsync(paneId);
        session.Dispose();
    }

    /// <summary>Releases panes without closing their shells (they keep running in the daemon).</summary>
    public void Dispose() => Daemon.Dispose();
}
