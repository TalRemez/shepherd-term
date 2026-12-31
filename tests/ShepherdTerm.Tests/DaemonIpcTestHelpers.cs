#pragma warning disable CA2255 // ModuleInitializer in a test assembly is intentional
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Daemon;

namespace ShepherdTerm.Tests;

internal static class DaemonTestLogSetup
{
    /// <summary>Keep tests from appending to the user's real %LOCALAPPDATA%\ShepherdTerm\daemon-debug.log.</summary>
    [ModuleInitializer]
    internal static void Init() => DaemonClient.LogOverride = _ => { };
}

internal static class DaemonTestUtil
{
    public static string NewPipeName() => "sterm-test-" + Guid.NewGuid().ToString("N");

    public static bool WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    /// <summary>A client wired for tests: never launches a real daemon, no expected build unless given.</summary>
    public static DaemonClient NewClient(string pipeName, string? expectedBuild = null)
        => new(pipeName)
        {
            ExpectedBuildIdProvider = () => expectedBuild,
            DaemonLauncher = () => false,
        };
}

/// <summary>In-memory session host: records everything the pipe server asks it to do.</summary>
internal sealed class FakeSessionHost : IDaemonSessionHost
{
    private readonly ConcurrentDictionary<string, DaemonSessionInfo> _sessions = new();
    private readonly ConcurrentDictionary<string, MemoryStream> _written = new();

    public event Action<string, byte[]>? RawOutput;
    public event Action<string, int>? SessionExited;
    public event Action<string, string>? TitleChanged;
    public event Action<string, string>? CwdChanged;
    public event Action<string>? BellReceived;

    /// <summary>Ordered log of operations: "create:p", "write:p", "resize:p:80x24", "close:p".</summary>
    public ConcurrentQueue<string> Ops { get; } = new();
    public ConcurrentQueue<(string Pane, string? Cwd)> Creates { get; } = new();
    public ConcurrentQueue<(string Pane, IReadOnlyDictionary<string, string>? Env)> CreateEnvironments { get; } = new();

    /// <summary>When set, SESSION_SNAPSHOT blocks until it is signalled.</summary>
    public ManualResetEventSlim? SnapshotGate { get; set; }

    /// <summary>When set, SESSION_SNAPSHOT returns this JSON (e.g. a real <c>TerminalBufferSnapshot.ToJson()</c>).</summary>
    public Func<string, string?>? SnapshotJson { get; set; }

    /// <summary>Overrides LiveSessionCount when &gt;= 0.</summary>
    public int LiveOverride { get; set; } = -1;

    public int ActiveSessionCount => _sessions.Count;
    public int LiveSessionCount => LiveOverride >= 0 ? LiveOverride : _sessions.Values.Count(s => s.IsRunning);

    public DaemonSessionInfo CreateSession(string paneId, int cols, int rows, string? workingDirectory, string? command, IReadOnlyDictionary<string, string>? environment = null)
    {
        Ops.Enqueue("create:" + paneId);
        Creates.Enqueue((paneId, workingDirectory));
        CreateEnvironments.Enqueue((paneId, environment));
        if (_sessions.TryGetValue(paneId, out var existing))
        {
            return new DaemonSessionInfo
            {
                PaneId = paneId, Cols = existing.Cols, Rows = existing.Rows,
                WorkingDirectory = existing.WorkingDirectory, IsRunning = true, IsExisting = true,
            };
        }
        var info = new DaemonSessionInfo { PaneId = paneId, Cols = cols, Rows = rows, WorkingDirectory = workingDirectory ?? "", IsRunning = true };
        _sessions[paneId] = info;
        return info;
    }

    public void WriteToSession(string paneId, byte[] data)
    {
        Ops.Enqueue("write:" + paneId);
        var ms = _written.GetOrAdd(paneId, _ => new MemoryStream());
        lock (ms) ms.Write(data, 0, data.Length);
    }

    public void ResizeSession(string paneId, int cols, int rows) => Ops.Enqueue($"resize:{paneId}:{cols}x{rows}");

    public void CloseSession(string paneId)
    {
        Ops.Enqueue("close:" + paneId);
        _sessions.TryRemove(paneId, out _);
    }

    public List<DaemonSessionInfo> ListSessions() => _sessions.Values.ToList();

    public string? GetSnapshot(string paneId)
    {
        SnapshotGate?.Wait(TimeSpan.FromSeconds(30));
        if (SnapshotJson != null) return _sessions.ContainsKey(paneId) ? SnapshotJson(paneId) : null;
        return _sessions.ContainsKey(paneId) ? "{\"snapshot\":\"" + paneId + "\"}" : null;
    }

    public byte[] Written(string paneId)
    {
        if (!_written.TryGetValue(paneId, out var ms)) return [];
        lock (ms) return ms.ToArray();
    }

    public string WrittenText(string paneId) => Encoding.UTF8.GetString(Written(paneId));

    public void Output(string pane, byte[] data) => RawOutput?.Invoke(pane, data);
    public void Exit(string pane, int code) => SessionExited?.Invoke(pane, code);
    public void Title(string pane, string title) => TitleChanged?.Invoke(pane, title);
    public void Cwd(string pane, string dir) => CwdChanged?.Invoke(pane, dir);
    public void Bell(string pane) => BellReceived?.Invoke(pane);
}

/// <summary>A real DaemonPipeServer over a FakeSessionHost on a random pipe name.</summary>
internal sealed class InProcDaemon : IDisposable
{
    private readonly List<DaemonClient> _clients = [];

    public string PipeName { get; }
    public FakeSessionHost Host { get; }
    public DaemonPipeServer Server { get; }

    public InProcDaemon(string? pipeName = null, string buildId = "build-A", FakeSessionHost? host = null)
    {
        PipeName = pipeName ?? DaemonTestUtil.NewPipeName();
        Host = host ?? new FakeSessionHost();
        Server = new DaemonPipeServer(Host, PipeName) { BuildId = buildId, Version = "test" };
        Server.Start();
        // Start() creates the pipe/socket on its accept thread. A client that checks for the pipe
        // right away (ConnectOrStartDaemon) could see none and try to launch a daemon instead; on
        // macOS CI that made Client_OutdatedDaemonWithSessions_IsKept_AndStatusSurfaced flaky.
        var deadline = Environment.TickCount64 + 5000;
        while (!NamedPipeClient.PipeNameExists(PipeName) && Environment.TickCount64 < deadline)
            Thread.Sleep(5);
    }

    public DaemonClient Connect(string? expectedBuild = null)
    {
        var c = DaemonTestUtil.NewClient(PipeName, expectedBuild);
        if (!c.TryConnect(5000))
            throw new InvalidOperationException("client failed to connect to in-proc daemon");
        lock (_clients) _clients.Add(c);
        return c;
    }

    public void Dispose()
    {
        Host.SnapshotGate?.Set();
        lock (_clients)
            foreach (var c in _clients) c.Dispose();
        Server.Dispose();
    }
}

public enum RawHelloMode { Modern, Legacy, Silent }

/// <summary>
/// Scriptable fake daemon: accepts one client, auto-answers HELLO, queues every other request so a
/// test can answer them (late, out of order, malformed, split...).
/// </summary>
internal sealed class RawDaemon : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Channel<DaemonRequest> _requests = Channel.CreateUnbounded<DaemonRequest>();
    private readonly Task _loop;

    public string PipeName { get; } = DaemonTestUtil.NewPipeName();
    public RawHelloMode Mode { get; }
    public ConcurrentQueue<string> RawLines { get; } = new();
    public string BuildId { get; set; } = "build-A";
    public int LiveSessions { get; set; }

    public RawDaemon(RawHelloMode mode = RawHelloMode.Modern)
    {
        Mode = mode;
        _pipe = new NamedPipeServerStream(PipeEndpoint.StreamName(PipeName), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        try
        {
            await _pipe.WaitForConnectionAsync();
            var reader = new PipeLineReader(_pipe);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                RawLines.Enqueue(line);
                var req = JsonSerializer.Deserialize<DaemonRequest>(line)!;
                if (req.Type == DaemonMessageTypes.Hello && Mode != RawHelloMode.Silent)
                {
                    if (Mode == RawHelloMode.Modern)
                    {
                        var info = new DaemonHelloInfo { ProtocolVersion = DaemonProtocol.Version, BuildId = BuildId, ProcessId = Environment.ProcessId, LiveSessions = LiveSessions, Clients = 1 };
                        await RespondAsync(req, JsonSerializer.Serialize(info));
                    }
                    else
                    {
                        await SendAsync(JsonSerializer.Serialize(new DaemonResponse { Success = false, Error = "Unknown command: HELLO" }));
                    }
                    continue;
                }
                _requests.Writer.TryWrite(req);
            }
        }
        catch (Exception) { }
        finally { _requests.Writer.TryComplete(); }
    }

    public async Task<DaemonRequest> NextAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await _requests.Reader.ReadAsync(cts.Token);
    }

    public bool TryNext(out DaemonRequest? req) => _requests.Reader.TryRead(out req);

    public async Task SendBytesAsync(byte[] bytes)
    {
        await _writeLock.WaitAsync();
        try
        {
            await _pipe.WriteAsync(bytes);
            await _pipe.FlushAsync();
        }
        finally { _writeLock.Release(); }
    }

    public Task SendAsync(string line) => SendBytesAsync(Encoding.UTF8.GetBytes(line + "\n"));

    /// <summary>Responds tagged (modern) or untagged (legacy) depending on <see cref="Mode"/>.</summary>
    public Task RespondAsync(DaemonRequest req, string? data = null, bool success = true, long? overrideId = null)
    {
        var id = overrideId ?? (Mode == RawHelloMode.Legacy ? null : req.Id);
        return SendAsync(JsonSerializer.Serialize(new DaemonResponse { Id = id, Success = success, Data = data }));
    }

    public Task SendEventAsync(string type, string? pane, string? data) =>
        SendAsync(JsonSerializer.Serialize(new DaemonEvent { Type = type, PaneId = pane, Data = data }));

    public void DisconnectClient()
    {
        try { _pipe.Disconnect(); } catch { }
    }

    public void Dispose()
    {
        try { _pipe.Dispose(); } catch { }
        try { _loop.Wait(2000); } catch { }
    }
}
