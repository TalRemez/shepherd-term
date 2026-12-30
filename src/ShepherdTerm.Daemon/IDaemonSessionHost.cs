using ShepherdTerm.Core.IPC;

namespace ShepherdTerm.Daemon;

/// <summary>
/// What <see cref="DaemonPipeServer"/> needs from the session layer. Implemented by
/// <see cref="DaemonSessionManager"/> (real ConPTY shells) and by fakes in tests.
/// </summary>
public interface IDaemonSessionHost
{
    event Action<string, byte[]>? RawOutput;
    event Action<string, int>? SessionExited;
    event Action<string, string>? TitleChanged;
    event Action<string, string>? CwdChanged;
    event Action<string>? BellReceived;

    /// <summary>All sessions, including ones whose shell has exited.</summary>
    int ActiveSessionCount { get; }

    /// <summary>Sessions whose shell is still running.</summary>
    int LiveSessionCount { get; }

    /// <param name="environment">Extra environment variables for a new shell (ignored when attaching).</param>
    DaemonSessionInfo CreateSession(string paneId, int cols, int rows, string? workingDirectory, string? command, IReadOnlyDictionary<string, string>? environment = null);
    void WriteToSession(string paneId, byte[] data);
    void ResizeSession(string paneId, int cols, int rows);
    void CloseSession(string paneId);
    List<DaemonSessionInfo> ListSessions();
    string? GetSnapshot(string paneId);
}

/// <summary>Decides when an unused daemon should exit on its own.</summary>
public static class DaemonIdlePolicy
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(10);

    public static bool ShouldExit(int connectedClients, int liveSessions, DateTime lastActivityUtc, DateTime nowUtc, TimeSpan idleTimeout)
        => connectedClients == 0 && liveSessions == 0 && nowUtc - lastActivityUtc >= idleTimeout;
}
