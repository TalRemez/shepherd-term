using System.Collections.Concurrent;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Terminal;
using static ShepherdTerm.Core.IPC.DaemonClient;

namespace ShepherdTerm.Daemon;

public sealed class DaemonSessionManager : IDaemonSessionHost, IDisposable
{
    private readonly ConcurrentDictionary<string, TerminalSession> _sessions = new();
    private readonly ConcurrentDictionary<string, OutputProgress> _progress = new();

    /// <summary>
    /// Chunks forwarded to the app vs. chunks the daemon's own session has parsed. The read loop
    /// forwards each chunk before parsing it (<c>TerminalSession.ProcessReadChunk</c>), so a
    /// snapshot first waits until every chunk already forwarded is parsed: it never misses output
    /// the app was sent before it (which the app's restore would otherwise overwrite). The
    /// snapshot itself is taken at a chunk boundary (<c>CreateBufferSnapshot</c> →
    /// <c>AtChunkBoundary</c>), so it holds whole chunks only.
    /// </summary>
    internal sealed class OutputProgress
    {
        private long _forwarded;
        private long _parsed;

        public long Forwarded => Interlocked.Read(ref _forwarded);
        public long Parsed => Interlocked.Read(ref _parsed);

        public void OnForwarded() => Interlocked.Increment(ref _forwarded);
        public void OnParsed() => Interlocked.Increment(ref _parsed);

        /// <summary>Waits (bounded) until everything forwarded so far has been parsed.</summary>
        public bool WaitForParsed(TimeSpan timeout)
        {
            long target = Forwarded;
            return SpinWait.SpinUntil(() => Parsed >= target, timeout);
        }
    }

    /// <summary>How long SESSION_SNAPSHOT waits for in-flight output to be parsed.</summary>
    internal static readonly TimeSpan SnapshotParseWait = TimeSpan.FromSeconds(1);

    public event Action<string>? SessionCreated;
    public event Action<string, int>? SessionExited;
    public event Action<string, string>? TitleChanged;
    public event Action<string, string>? CwdChanged;
    public event Action<string>? BellReceived;
    public event Action<string, byte[]>? RawOutput;

    public int ActiveSessionCount => _sessions.Count;

    public int LiveSessionCount => _sessions.Values.Count(s => s.IsRunning);

    public DaemonSessionInfo CreateSession(string paneId, int cols, int rows, string? workingDirectory, string? command, IReadOnlyDictionary<string, string>? environment = null)
    {
        // If session already exists, return its info (attach/reconnect semantics)
        if (_sessions.TryGetValue(paneId, out var existing))
        {
            LogDaemon($"[SessionMgr] Reconnecting to existing session: {paneId} (running={existing.IsRunning}, cwd={existing.WorkingDirectory})");
            return new DaemonSessionInfo
            {
                PaneId = paneId,
                Cols = existing.Buffer.Cols,
                Rows = existing.Buffer.Rows,
                WorkingDirectory = existing.WorkingDirectory ?? "",
                Title = existing.Title,
                IsRunning = existing.IsRunning,
                IsExisting = true,
                ProcessId = existing.ProcessId,
            };
        }

        LogDaemon($"[SessionMgr] Creating NEW session: {paneId} ({cols}x{rows}) cwd={workingDirectory} cmd={command}");
        var session = new TerminalSession(paneId, cols, rows);

        var progress = new OutputProgress();
        _progress[paneId] = progress;
        // RawOutputReceived = forwarded to the app (raised per chunk before the parse), OutputReceived =
        // parsed (raised after the chunk went through the parser). Both handlers stay O(1).
        session.RawOutputReceived += data =>
        {
            progress.OnForwarded();
            RawOutput?.Invoke(paneId, data);
        };
        session.OutputReceived += progress.OnParsed;

        session.ProcessExited += () =>
        {
            SessionExited?.Invoke(paneId, 0);
        };

        session.TitleChanged += title =>
        {
            TitleChanged?.Invoke(paneId, title);
        };

        session.WorkingDirectoryChanged += dir =>
        {
            CwdChanged?.Invoke(paneId, dir);
        };

        session.BellReceived += () =>
        {
            BellReceived?.Invoke(paneId);
        };

        _sessions[paneId] = session;
        session.Start(command: command, workingDirectory: workingDirectory, environment: environment);

        SessionCreated?.Invoke(paneId);

        return new DaemonSessionInfo
        {
            PaneId = paneId,
            Cols = cols,
            Rows = rows,
            WorkingDirectory = session.WorkingDirectory ?? "",
            IsRunning = session.IsRunning,
            ProcessId = session.ProcessId,
        };
    }

    public void WriteToSession(string paneId, byte[] data)
    {
        if (_sessions.TryGetValue(paneId, out var session))
            session.Write(data);
    }

    public void ResizeSession(string paneId, int cols, int rows)
    {
        if (_sessions.TryGetValue(paneId, out var session))
            session.Resize(cols, rows);
    }

    public void CloseSession(string paneId)
    {
        if (_sessions.TryRemove(paneId, out var session))
            session.Dispose();
        _progress.TryRemove(paneId, out _);
    }

    public List<DaemonSessionInfo> ListSessions()
    {
        return _sessions.Select(kvp => new DaemonSessionInfo
        {
            PaneId = kvp.Key,
            Cols = kvp.Value.Buffer.Cols,
            Rows = kvp.Value.Buffer.Rows,
            WorkingDirectory = kvp.Value.WorkingDirectory ?? "",
            Title = kvp.Value.Title,
            IsRunning = kvp.Value.IsRunning,
            ProcessId = kvp.Value.ProcessId,
        }).ToList();
    }

    public string? GetSnapshot(string paneId)
    {
        if (!_sessions.TryGetValue(paneId, out var session))
            return null;

        if (_progress.TryGetValue(paneId, out var progress) && !progress.WaitForParsed(SnapshotParseWait))
            LogDaemon($"[SessionMgr] Snapshot of {paneId}: output still being parsed after {SnapshotParseWait.TotalMilliseconds} ms");

        var snapshot = session.CreateBufferSnapshot(maxScrollbackLines: 3000);
        // Default JSON names: older apps read it with JsonSerializer defaults and ignore the style fields.
        return snapshot.ToJson();
    }

    public TerminalSession? GetSession(string paneId)
    {
        return _sessions.GetValueOrDefault(paneId);
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
            session.Dispose();
        _sessions.Clear();
        _progress.Clear();
    }
}
