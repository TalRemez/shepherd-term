using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using ShepherdTerm.Core.IPC;
using static ShepherdTerm.Core.IPC.DaemonClient;

namespace ShepherdTerm.Daemon;

/// <summary>
/// Named-pipe front end of sterm-daemon. One reader thread and one writer task per client; all
/// writes to a client pipe (responses and events) go through that client's channel, so they are
/// never concurrent. See <see cref="DaemonMessageTypes"/> for the protocol.
/// </summary>
public sealed class DaemonPipeServer : IDisposable
{
    private sealed class ClientState(string id, NamedPipeServerStream pipe)
    {
        public readonly string Id = id;
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly Channel<OutboxItem> Outbox = Channel.CreateUnbounded<OutboxItem>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        public Task WriterTask = Task.CompletedTask;

        public void Send(string json) => Outbox.Writer.TryWrite(new OutboxItem(json, null, null));

        /// <summary>
        /// Shell output: queued raw, base64/JSON-encoded later by the writer task, so the ConPTY
        /// read thread that raised it only pays for an enqueue.
        /// </summary>
        public void SendOutput(string paneId, byte[] data) => Outbox.Writer.TryWrite(new OutboxItem(null, paneId, data));
    }

    /// <summary>A pre-serialized line (<see cref="Json"/>) or raw output of a pane.</summary>
    private readonly record struct OutboxItem(string? Json, string? PaneId, byte[]? Output)
    {
        public string ToJson() => Json ?? JsonSerializer.Serialize(new DaemonEvent
        {
            Type = DaemonMessageTypes.EventOutput,
            PaneId = PaneId,
            Data = Convert.ToBase64String(Output!),
        });
    }

    /// <summary>
    /// Adjacent output events of the same pane in one write batch are merged up to this many raw
    /// bytes (the size of one ConPTY read), so a burst reaches the app as a few large events
    /// instead of many small ones (each costs the app a JSON parse, a feed and a redraw request).
    /// </summary>
    internal const int MaxCoalescedOutputBytes = 64 * 1024;

    private const int MaxBatchBytes = 1024 * 1024;

    private readonly IDaemonSessionHost _host;
    private readonly ConcurrentDictionary<string, ClientState> _clients = new();
    private readonly Dictionary<string, ClientState> _owners = new(StringComparer.Ordinal);
    private readonly object _ownerLock = new();
    private readonly CancellationTokenSource _stopCts = new();
    private Thread? _acceptThread;
    private int _connectedClients;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;
    private string? _buildId;
    private bool _buildIdComputed;

    public DaemonPipeServer(IDaemonSessionHost host, string pipeName = DaemonProtocol.DefaultPipeName)
    {
        _host = host;
        PipeName = pipeName;

        _host.RawOutput += SendOutputToOwner;
        _host.SessionExited += (paneId, exitCode) =>
            SendToOwner(paneId, new DaemonEvent { Type = DaemonMessageTypes.EventExited, PaneId = paneId, Data = exitCode.ToString() });
        _host.TitleChanged += (paneId, title) =>
            SendToOwner(paneId, new DaemonEvent { Type = DaemonMessageTypes.EventTitleChanged, PaneId = paneId, Data = title });
        _host.CwdChanged += (paneId, dir) =>
            SendToOwner(paneId, new DaemonEvent { Type = DaemonMessageTypes.EventCwdChanged, PaneId = paneId, Data = dir });
        _host.BellReceived += paneId =>
            SendToOwner(paneId, new DaemonEvent { Type = DaemonMessageTypes.EventBell, PaneId = paneId });
    }

    public string PipeName { get; }

    public int ConnectedClients => Volatile.Read(ref _connectedClients);

    /// <summary>Protocol version reported by HELLO (overridable to simulate other builds in tests).</summary>
    public int ProtocolVersion { get; set; } = DaemonProtocol.Version;

    public string Version { get; set; } = DaemonBuildInfo.GetInformationalVersion(typeof(DaemonPipeServer).Assembly);

    /// <summary>Build id reported by HELLO; defaults to the hash of the binaries next to this assembly.</summary>
    public string? BuildId
    {
        get
        {
            if (!_buildIdComputed)
            {
                _buildId = DaemonBuildInfo.ComputeBuildId(Path.GetDirectoryName(typeof(DaemonPipeServer).Assembly.Location));
                _buildIdComputed = true;
            }
            return _buildId;
        }
        set { _buildId = value; _buildIdComputed = true; }
    }

    /// <summary>Restrict the pipe DACL to the current user (default true).</summary>
    public bool RestrictToCurrentUser { get; set; } = true;

    /// <summary>Last time a client connected/disconnected or a request was handled (UTC).</summary>
    public DateTime LastActivityUtc => new(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    public event Action? ClientConnected;
    public event Action? ClientDisconnected;
    /// <summary>A client sent SHUTDOWN and it was accepted (no live sessions).</summary>
    public event Action? ShutdownRequested;

    /// <summary>Current owner (client id) of a pane, for diagnostics/tests.</summary>
    public string? GetPaneOwner(string paneId)
    {
        lock (_ownerLock) return _owners.TryGetValue(paneId, out var c) ? c.Id : null;
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    /// <summary>Starts the accept loop on a background thread.</summary>
    public void Start()
    {
        _acceptThread = new Thread(() => Run(_stopCts.Token)) { IsBackground = true, Name = "PipeServer-Accept" };
        _acceptThread.Start();
    }

    /// <summary>Accept loop. Blocks until <paramref name="ct"/> is cancelled or <see cref="Stop"/> is called.</summary>
    public void Run(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        var token = linked.Token;
        PipeEndpoint.RemoveStaleSocket(PipeName);
        LogDaemon($"[PipeServer] Listening on {PipeEndpoint.Describe(PipeName)}");
        int consecutiveErrors = 0;
        // Unix: .NET shares one listening socket between all server instances of a name and closes
        // (and unlinks) it when the last instance is disposed. A client that connects and vanishes
        // can be disposed before the next instance exists, which would drop the listener and reset
        // connections waiting in its backlog. This anchor instance never accepts; it keeps the
        // listening socket alive for the server's lifetime.
        using var anchor = OperatingSystem.IsWindows() ? null : CreatePipe();

        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                pipe.WaitForConnectionAsync(token).GetAwaiter().GetResult();
                consecutiveErrors = 0;

                var accepted = pipe;
                pipe = null;
                var thread = new Thread(() => HandleConnection(accepted))
                {
                    IsBackground = true,
                    Name = "PipeServer-Client",
                };
                thread.Start();
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                // Never let one failure (e.g. a client vanishing mid-connect) kill the server loop.
                pipe?.Dispose();
                consecutiveErrors++;
                LogDaemon($"[PipeServer] Accept error ({consecutiveErrors}): {ex.GetType().Name}: {ex.Message}");
                token.WaitHandle.WaitOne(Math.Min(5000, 50 * consecutiveErrors));
            }
        }
        LogDaemon("[PipeServer] Accept loop stopped.");
    }

    private NamedPipeServerStream CreatePipe()
    {
        // Asynchronous (overlapped) so the reader and writer can use the handle concurrently.
        if (!OperatingSystem.IsWindows())
        {
            // Unix domain socket (PipeEndpoint): CurrentUserOnly checks the peer's uid on accept,
            // the Unix counterpart of the current-user DACL below.
            return new NamedPipeServerStream(PipeEndpoint.StreamName(PipeName), PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                RestrictToCurrentUser ? PipeEndpoint.Options(PipeOptions.Asynchronous) : PipeOptions.Asynchronous);
        }

        if (!RestrictToCurrentUser)
        {
            return new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        }

        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 0, CreateCurrentUserSecurity());
    }

    /// <summary>DACL granting full control to the current user only (no Everyone/Anonymous/network).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static PipeSecurity CreateCurrentUserSecurity()
    {
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User
                   ?? throw new InvalidOperationException("No current user SID");
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private void HandleConnection(NamedPipeServerStream pipe)
    {
        var client = new ClientState(Guid.NewGuid().ToString("N")[..8], pipe);
        _clients[client.Id] = client;
        Interlocked.Increment(ref _connectedClients);
        Touch();
        try { ClientConnected?.Invoke(); } catch { }
        LogDaemon($"[PipeServer] Client {client.Id} connected (total: {ConnectedClients}).");

        client.WriterTask = Task.Run(() => WriterLoopAsync(client));

        try
        {
            var reader = new PipeLineReader(pipe);
            while (pipe.IsConnected && !_stopCts.IsCancellationRequested)
            {
                var line = reader.ReadLine();
                if (line == null) break;
                if (line.Length == 0) continue;

                string? response;
                try
                {
                    response = ProcessRequest(client, line);
                }
                catch (Exception ex)
                {
                    response = JsonSerializer.Serialize(new DaemonResponse { Success = false, Error = ex.Message });
                }
                if (response != null)
                    client.Send(response);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            LogDaemon($"[PipeServer:{client.Id}] Unexpected {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            DisconnectClient(client);
        }
    }

    private void DisconnectClient(ClientState client)
    {
        if (!_clients.TryRemove(client.Id, out _)) return;

        lock (_ownerLock)
        {
            foreach (var pane in _owners.Where(kv => kv.Value == client).Select(kv => kv.Key).ToList())
                _owners.Remove(pane);
        }

        client.Outbox.Writer.TryComplete();
        try { client.WriterTask.Wait(1000); } catch { }
        try { client.Pipe.Dispose(); } catch { }

        Interlocked.Decrement(ref _connectedClients);
        Touch();
        try { ClientDisconnected?.Invoke(); } catch { }
        LogDaemon($"[PipeServer] Client {client.Id} disconnected (remaining: {ConnectedClients}, sessions: {_host.ActiveSessionCount}).");
    }

    private static Task WriterLoopAsync(ClientState client) => WriterLoopCoreAsync(client, client.Pipe);

    private static async Task WriterLoopCoreAsync(ClientState client, Stream pipe)
    {
        var reader = client.Outbox.Reader;
        var batch = new MemoryStream();
        var json = new Utf8JsonWriter(batch);
        var output = new MemoryStream();
        string? outputPane = null;

        void FlushOutput()
        {
            if (outputPane == null) return;
            WriteOutputEvent(json, batch, outputPane, output.GetBuffer().AsSpan(0, (int)output.Length));
            outputPane = null;
            output.SetLength(0);
        }

        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.SetLength(0);
                while (batch.Length + output.Length * 4 / 3 < MaxBatchBytes && reader.TryRead(out var item))
                {
                    if (item.Output != null)
                    {
                        // Merge with the previous chunk of the same pane while nothing else came between.
                        if (outputPane != item.PaneId || output.Length + item.Output.Length > MaxCoalescedOutputBytes)
                        {
                            FlushOutput();
                            outputPane = item.PaneId;
                        }
                        output.Write(item.Output, 0, item.Output.Length);
                        continue;
                    }

                    FlushOutput();
                    var bytes = System.Text.Encoding.UTF8.GetBytes(item.Json!);
                    batch.Write(bytes, 0, bytes.Length);
                    batch.WriteByte((byte)'\n');
                }
                FlushOutput();
                if (batch.Length > 0)
                    await pipe.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Pipe broken: unblock the reader so the client gets cleaned up.
            client.Outbox.Writer.TryComplete();
            try { pipe.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Writes one <see cref="DaemonEvent"/> output line ({"Type","PaneId","Data"}, the shape
    /// <c>JsonSerializer.Serialize</c> produces) with the base64 written straight into the batch.
    /// </summary>
    private static void WriteOutputEvent(Utf8JsonWriter json, MemoryStream batch, string paneId, ReadOnlySpan<byte> data)
    {
        json.Reset(batch);
        json.WriteStartObject();
        json.WriteString(nameof(DaemonEvent.Type), DaemonMessageTypes.EventOutput);
        json.WriteString(nameof(DaemonEvent.PaneId), paneId);
        json.WriteBase64String(nameof(DaemonEvent.Data), data);
        json.WriteEndObject();
        json.Flush();
        batch.WriteByte((byte)'\n');
    }

    /// <summary>Test seam: what <see cref="WriterLoopAsync"/> puts on the wire for the queued items.</summary>
    internal static async Task<string> TestWriteBatchAsync(IEnumerable<(string? Json, string? PaneId, byte[]? Output)> items)
    {
        var pipe = new MemoryStream();
        var client = new ClientState("test", null!);
        foreach (var (j, pane, data) in items)
            client.Outbox.Writer.TryWrite(new OutboxItem(j, pane, data));
        client.Outbox.Writer.TryComplete();
        await WriterLoopCoreAsync(client, pipe).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(pipe.ToArray());
    }

    /// <summary>Processes a request as an anonymous client that owns nothing (diagnostics/tests).</summary>
    private string? ProcessRequest(string requestJson) => ProcessRequest(_anonymousClient.Value, requestJson);

    private readonly Lazy<ClientState> _anonymousClient = new(() => new ClientState("anon", null!));

    /// <summary>Test seam: registers a pseudo-client whose outgoing lines can be read from the returned reader.</summary>
    internal (string ClientId, ChannelReader<string> Lines) TestAddClient(string id)
    {
        var client = new ClientState(id, null!);
        _clients[id] = client;
        return (id, new SerializingReader(client.Outbox.Reader));
    }

    /// <summary>Test view of an outbox: one JSON line per queued item (no merging).</summary>
    private sealed class SerializingReader(ChannelReader<OutboxItem> inner) : ChannelReader<string>
    {
        public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string item)
        {
            if (inner.TryRead(out var queued))
            {
                item = queued.ToJson();
                return true;
            }
            item = null;
            return false;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);
    }

    /// <summary>Test seam: processes a request on behalf of a pseudo-client added with <see cref="TestAddClient"/>.</summary>
    internal string? TestProcess(string clientId, string requestJson) => ProcessRequest(_clients[clientId], requestJson);

    internal void TestSetOwner(string paneId, string clientId)
    {
        lock (_ownerLock) _owners[paneId] = _clients[clientId];
    }

    private string? ProcessRequest(ClientState client, string requestJson)
    {
        DaemonRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DaemonRequest>(requestJson);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request == null)
            return JsonSerializer.Serialize(new DaemonResponse { Success = false, Error = "Invalid request" });

        Touch();
        if (request.Type != DaemonMessageTypes.SessionWrite)
            LogDaemon($"[PipeServer:{client.Id}] Request: {request.Type} #{request.Id} pane={request.PaneId}");

        DaemonResponse response;
        try
        {
            response = request.Type switch
            {
                DaemonMessageTypes.Hello => HandleHello(),
                DaemonMessageTypes.SessionCreate => HandleSessionCreate(client, request),
                DaemonMessageTypes.SessionWrite => HandleSessionWrite(client, request),
                DaemonMessageTypes.SessionResize => HandleSessionResize(client, request),
                DaemonMessageTypes.SessionClose => HandleSessionClose(client, request),
                DaemonMessageTypes.SessionDetach => HandleSessionDetach(client, request),
                DaemonMessageTypes.SessionList => Ok(JsonSerializer.Serialize(_host.ListSessions())),
                DaemonMessageTypes.SessionSnapshot => HandleSessionSnapshot(request),
                DaemonMessageTypes.Ping => Ok("pong"),
                DaemonMessageTypes.Shutdown => HandleShutdown(),
                _ => Fail($"Unknown command: {request.Type}"),
            };
        }
        catch (Exception ex)
        {
            response = Fail(ex.Message);
        }

        if (request.NoReply == true)
        {
            if (!response.Success)
                LogDaemon($"[PipeServer:{client.Id}] {request.Type} pane={request.PaneId} failed: {response.Error}");
            return null;
        }

        response.Id = request.Id;
        return JsonSerializer.Serialize(response);
    }

    private static DaemonResponse Ok(string? data = null) => new() { Success = true, Data = data };
    private static DaemonResponse Fail(string error) => new() { Success = false, Error = error };

    private DaemonResponse HandleHello()
    {
        var info = new DaemonHelloInfo
        {
            ProtocolVersion = ProtocolVersion,
            Version = Version,
            BuildId = BuildId,
            ExePath = Environment.ProcessPath,
            ProcessId = Environment.ProcessId,
            LiveSessions = _host.LiveSessionCount,
            Clients = ConnectedClients,
        };
        return Ok(JsonSerializer.Serialize(info));
    }

    private DaemonResponse HandleShutdown()
    {
        var live = _host.LiveSessionCount;
        if (live > 0)
            return Fail($"Refusing to shut down: {live} live session(s)");

        LogDaemon("[PipeServer] Shutdown requested by client.");
        // Raise after the response has been queued (the caller enqueues it right after we return).
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfigureAwait(false);
            try { ShutdownRequested?.Invoke(); } catch { }
        });
        return Ok();
    }

    private DaemonResponse HandleSessionCreate(ClientState client, DaemonRequest request)
    {
        var paneId = request.PaneId ?? throw new ArgumentException("PaneId required");

        // Take ownership BEFORE creating, so the first output of a new shell is routed to us.
        ClientState? previous;
        lock (_ownerLock)
        {
            _owners.TryGetValue(paneId, out previous);
            _owners[paneId] = client;
        }
        if (previous != null && previous != client)
        {
            LogDaemon($"[PipeServer] Pane {paneId} taken over: {previous.Id} -> {client.Id}");
            previous.Send(JsonSerializer.Serialize(new DaemonEvent { Type = DaemonMessageTypes.EventDetached, PaneId = paneId }));
        }

        try
        {
            var info = _host.CreateSession(paneId, request.Cols ?? 120, request.Rows ?? 30, request.WorkingDirectory, request.Command, request.Environment);
            return Ok(JsonSerializer.Serialize(info));
        }
        catch
        {
            lock (_ownerLock)
            {
                if (_owners.TryGetValue(paneId, out var cur) && cur == client)
                    _owners.Remove(paneId);
            }
            throw;
        }
    }

    /// <summary>True if <paramref name="client"/> may drive the pane: it owns it, or nobody does.</summary>
    private bool MayControl(ClientState client, string paneId)
    {
        lock (_ownerLock)
            return !_owners.TryGetValue(paneId, out var owner) || owner == client;
    }

    private DaemonResponse HandleSessionWrite(ClientState client, DaemonRequest request)
    {
        if (request.PaneId == null) throw new ArgumentException("PaneId required");
        if (!MayControl(client, request.PaneId))
            return Fail("Pane is attached by another client");
        var data = request.Data != null ? Convert.FromBase64String(request.Data) : [];
        _host.WriteToSession(request.PaneId, data);
        return Ok();
    }

    private DaemonResponse HandleSessionResize(ClientState client, DaemonRequest request)
    {
        if (request.PaneId == null) throw new ArgumentException("PaneId required");
        if (!MayControl(client, request.PaneId))
            return Fail("Pane is attached by another client");
        _host.ResizeSession(request.PaneId, request.Cols ?? 120, request.Rows ?? 30);
        return Ok();
    }

    private DaemonResponse HandleSessionClose(ClientState client, DaemonRequest request)
    {
        if (request.PaneId == null) throw new ArgumentException("PaneId required");
        if (!MayControl(client, request.PaneId))
            return Fail("Pane is attached by another client");
        lock (_ownerLock) _owners.Remove(request.PaneId);
        _host.CloseSession(request.PaneId);
        return Ok();
    }

    private DaemonResponse HandleSessionDetach(ClientState client, DaemonRequest request)
    {
        if (request.PaneId == null) throw new ArgumentException("PaneId required");
        lock (_ownerLock)
        {
            if (_owners.TryGetValue(request.PaneId, out var owner) && owner == client)
                _owners.Remove(request.PaneId);
        }
        return Ok();
    }

    private DaemonResponse HandleSessionSnapshot(DaemonRequest request)
    {
        if (request.PaneId == null) throw new ArgumentException("PaneId required");
        return Ok(_host.GetSnapshot(request.PaneId));
    }

    private void SendOutputToOwner(string paneId, byte[] data)
    {
        ClientState? owner;
        lock (_ownerLock) _owners.TryGetValue(paneId, out owner);
        // Unowned panes keep running; their output is still parsed by the daemon-side session.
        owner?.SendOutput(paneId, data);
    }

    private void SendToOwner(string paneId, DaemonEvent evt)
    {
        try
        {
            ClientState? owner;
            lock (_ownerLock) _owners.TryGetValue(paneId, out owner);
            // Unowned panes (owner disconnected/detached) keep running; their output is
            // still parsed by the daemon-side session and available via SESSION_SNAPSHOT.
            owner?.Send(JsonSerializer.Serialize(evt));
        }
        catch (Exception ex)
        {
            LogDaemon($"[PipeServer] Event send failed: {ex.Message}");
        }
    }

    /// <summary>Stops accepting, flushes and disconnects all clients.</summary>
    public void Stop()
    {
        if (_stopCts.IsCancellationRequested) return;
        _stopCts.Cancel();
        foreach (var client in _clients.Values.ToList())
        {
            client.Outbox.Writer.TryComplete();
            try { client.WriterTask.Wait(500); } catch { }
            try { client.Pipe.Dispose(); } catch { }
        }
        _acceptThread?.Join(2000);
    }

    public void Dispose()
    {
        Stop();
        _stopCts.Dispose();
    }
}
